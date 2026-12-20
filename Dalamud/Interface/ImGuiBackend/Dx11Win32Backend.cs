using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using Dalamud.Bindings.ImPlot;
using Dalamud.Interface.ImGuiBackend.Delegates;
using Dalamud.Interface.ImGuiBackend.Helpers;
using Dalamud.Interface.ImGuiBackend.Helpers.D3D11;
using Dalamud.Interface.ImGuiBackend.InputHandler;
using Dalamud.Interface.ImGuiBackend.Renderers;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using Serilog;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Interface.ImGuiBackend;

/// <summary>
/// Backend for ImGui, using <see cref="Dx11Renderer"/> and <see cref="Win32InputHandler"/>.
/// </summary>
[SuppressMessage(
    "StyleCop.CSharp.LayoutRules",
    "SA1519:Braces should not be omitted from multi-line child statement",
    Justification = "Multiple fixed/using scopes")]
internal sealed unsafe partial class Dx11Win32Backend : IWin32Backend
{
    private static int nextGuardId;
    private readonly uint guardId = unchecked((uint)Interlocked.Increment(ref nextGuardId));
    private readonly Dx11Renderer imguiRenderer;
    private readonly Win32InputHandler imguiInput;
    private readonly bool forceGameThreadCallbackCapture;
#if DEBUG
    private readonly bool bypassMultithreadProtection =
        Environment.GetEnvironmentVariable("DALAMUD_BYPASS_D3D11_MULTITHREAD_PROTECTION") == "1";
#endif

    // Snapshot synchronization: presentation threads may replay the main snapshot multiple times per Step.
    // Graphics operations take the native device lock first, matching callbacks that already hold it.
    // Render and viewport reads then take renderLock -> snapshot read; Step takes snapshot write for
    // platform updates, main capture, secondary presentation, and retirement. Serializing readers first
    // avoids blocking pending writers.
    // Resize scopes suspend replay/capture without retaining a lock across reallocation. Begin/end take
    // snapshot write alone; resource changes take device -> snapshot write. All readers recheck suspension.
    // The snapshot lock is non-recursive: do not begin/end resize scopes or re-enter graphics while holding it.
    private readonly Lock renderLock = new();
    private readonly ReaderWriterLockSlim drawDataLock = new(LockRecursionPolicy.NoRecursion);
    private readonly DrawDataSnapshot snapshot = new();
    private readonly ImGuiContextPtr previousImGuiContext;
    private readonly ImPlotContextPtr previousImPlotContext;
    private int renderDepth;

    // Owned native contexts and initialized companion bindings.
    private ImGuiContextPtr imguiContext;
    private ImPlotContextPtr implotContext;
    private bool imguizmoContextSet;
    private bool implotImGuiContextSet;
    private bool disposed;
    private volatile bool frameInterrupted;
    private bool retryingUiBuild;
    private int rendererSetupFailures;
    private int rendererStepsToSkip;

    // Protected by drawDataLock. Timing metadata belongs to the same published draw data.
    private volatile bool hasSnapshot;
    private bool checkFirstReplay;
    private FrameTimingSnapshot snapshotTiming;
    private long capturePublicationId;
    private long capturePublicationVisibility;

    // Step runs on the game thread. Only the first observation of an already visible state needs a point.
    private long captureVisibleId;
    private long captureVisibleState;

    // Detects resize during UI construction, which runs outside drawDataLock.
    private long resizeGeneration;

    // Counts pending and active resize scopes, regardless of their acquiring or completing thread.
    private int resizeRequests;

    // The game route keeps only the unmodified chain for window/description queries.
    private ComPtr<IDXGISwapChain> swapChain;
    private ComPtr<ID3D11Device> device;
    private ComPtr<ID3D11DeviceContext> deviceContext;
    private ComPtr<ID3D11Multithread> deviceMultithread;
    private volatile bool enableMultithreadProtection;
    private bool restoreMultithreadProtection;
#if DEBUG
    private int protectionSamples;
    private int protectedSamples;
#endif
    private int presentLossReported;
    private int presentSuccessAfterLossReported;

    private int targetWidth;
    private int targetHeight;

    /// <summary>
    /// Initializes a new instance of the <see cref="Dx11Win32Backend"/> class.
    /// </summary>
    /// <param name="swapChain">The pointer to an instance of <see cref="IDXGISwapChain"/>. The reference is copied.</param>
    /// <param name="enableMultithreadProtection">Whether to request automatic context protection.</param>
    public Dx11Win32Backend(IDXGISwapChain* swapChain, bool enableMultithreadProtection)
        : this(swapChain, enableMultithreadProtection, null, null)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="Dx11Win32Backend"/> class.</summary>
    /// <param name="swapChain">The current game chain, retained for window queries.</param>
    /// <param name="enableMultithreadProtection">Whether to request automatic protection.</param>
    /// <param name="gameTexture">The current game back buffer. Only legacy display fixtures omit it.</param>
    /// <param name="getGameTarget">Reads live game pointers under target lifetime protection.</param>
    internal Dx11Win32Backend(
        IDXGISwapChain* swapChain,
        bool enableMultithreadProtection,
        ID3D11Texture2D* gameTexture,
        Func<(nint Kernel, nint Chain, nint Texture)>? getGameTarget = null)
    {
#if DEBUG
        this.forceGameThreadCallbackCapture = Environment.GetEnvironmentVariable("DALAMUD_FORCE_GAME_THREAD_CALLBACK_CAPTURE") == "1";
        if (this.bypassMultithreadProtection)
            Log.Information("Debug bypass of automatic D3D11 multithread protection is active. Device locking remains enabled.");
#else
        this.forceGameThreadCallbackCapture = false;
#endif
        this.SetMultithreadProtectionRequest(enableMultithreadProtection);

        try
        {
            if (swapChain is null || (gameTexture is null && getGameTarget != null))
                throw new InvalidOperationException("The game presentation target is unavailable.");

            this.swapChain = new(swapChain);
            var gameTargetDescriptor = default(D3D11_TEXTURE2D_DESC);
            if (gameTexture is not null)
            {
                this.getGameTarget = getGameTarget ?? SwapChainHelper.GetGameTarget;
                var live = this.getGameTarget();
                if (live.Chain != (nint)swapChain || live.Texture != (nint)gameTexture)
                    throw new OperationCanceledException("The game presentation target changed during acquisition.");

                using var texture = new ComPtr<ID3D11Texture2D>((ID3D11Texture2D*)live.Texture);
                if (!TryDescribeGameTexture(texture, out gameTargetDescriptor))
                    throw new InvalidOperationException("The game back buffer is not a drawable 2D texture.");

                fixed (ID3D11Device** pp = &this.device.GetPinnableReference())
                    texture.Get()->GetDevice(pp);
                if (this.device.IsEmpty())
                    throw new InvalidOperationException("The game texture has no D3D11 device.");

                if (!TryCreateGameView(this.Device, texture, out var status))
                {
                    status.ThrowOnError();
                    throw new InvalidOperationException("The game texture has no render target view.");
                }

                this.gameTextureId = (nint)gameTexture;
                this.gameFormat = gameTargetDescriptor.Format;
            }
            else
            {
                fixed (ComPtr<IDXGISwapChain>* ppSwapChain = &this.swapChain)
                    ReShadePeeler.PeelSwapChain(ppSwapChain);

                fixed (Guid* guid = &IID.IID_ID3D11Device)
                fixed (ID3D11Device** pp = &this.device.GetPinnableReference())
                    this.swapChain.Get()->GetDevice(guid, (void**)pp).ThrowOnError();
            }

            fixed (ID3D11DeviceContext** pp = &this.deviceContext.GetPinnableReference())
                this.device.Get()->GetImmediateContext(pp);

            // Native lock ordering applies in every mode, independently of automatic context protection.
            fixed (Guid* guid = &IID.IID_ID3D11Multithread)
            fixed (ID3D11Multithread** pp = &this.deviceMultithread.GetPinnableReference())
            {
                if (this.deviceContext.Get()->QueryInterface(guid, (void**)pp).FAILED)
                    this.deviceMultithread.Reset();
            }

            if (this.MultithreadProtected is { } initial)
            {
                bool? effective;
                using (new DeviceLock(this))
                    effective = this.MultithreadProtected;

                Log.Information(
                    "D3D11 multithread protection requested {Requested}, before {Initial}, after {Effective}. Callback capture {Capture}.",
                    this.enableMultithreadProtection, initial, effective, this.forceGameThreadCallbackCapture);
            }
            else
            {
                Log.Warning(
                    "ID3D11Multithread unavailable. Protection requested {Requested}. Callback capture {Capture}.",
                    this.enableMultithreadProtection, this.forceGameThreadCallbackCapture);
            }

            using var buffer = default(ComPtr<ID3D11Resource>);
            if (!this.IsGameBackend)
            {
                fixed (Guid* guid = &IID.IID_ID3D11Resource)
                    this.swapChain.Get()->GetBuffer(0, guid, (void**)buffer.GetAddressOf()).ThrowOnError();
            }

            var desc = default(DXGI_SWAP_CHAIN_DESC);
            this.swapChain.Get()->GetDesc(&desc).ThrowOnError();
            this.targetWidth = (int)(this.IsGameBackend ? gameTargetDescriptor.Width : desc.BufferDesc.Width);
            this.targetHeight = (int)(this.IsGameBackend ? gameTargetDescriptor.Height : desc.BufferDesc.Height);
            this.WindowHandle = desc.OutputWindow;
            if (this.IsGameBackend && this.WindowHandle == nint.Zero)
                throw new InvalidOperationException("The game chain has no output window.");

            // Successful construction leaves these contexts current; rollback restores the previous ones.
            this.previousImGuiContext = ImGui.GetCurrentContext();
            this.imguiContext = ImGui.CreateContext();
            ImGui.SetCurrentContext(this.imguiContext);
            ImGuizmo.SetImGuiContext(this.imguiContext);
            this.imguizmoContextSet = true;
            ImPlot.SetImGuiContext(this.imguiContext);
            this.implotImGuiContextSet = true;
            this.previousImPlotContext = ImPlot.GetCurrentContext();
            this.implotContext = ImPlot.CreateContext();
            ImPlot.SetCurrentContext(this.implotContext);

            ImGui.GetIO().ConfigFlags |= ImGuiConfigFlags.DockingEnable | ImGuiConfigFlags.ViewportsEnable;

            this.imguiRenderer = new(this.SwapChain, this.Device, this.DeviceContext, this.IsGameBackend ? gameTargetDescriptor : null);
            this.imguiInput = new(this.WindowHandle);
        }
        catch
        {
            try
            {
                this.DisposeUnpublished();
            }
            catch (Exception exception)
            {
                // Preserve the initialization exception if rollback also fails.
                Log.Error(exception, "Error cleaning up a partially initialized ImGui backend.");
            }

            throw;
        }
    }

    /// <summary>
    /// Finalizes an instance of the <see cref="Dx11Win32Backend"/> class.
    /// </summary>
    ~Dx11Win32Backend() => this.ReleaseUnmanagedResources();

    /// <inheritdoc/>
    public event ImGuiBuildUiDelegate? BuildUi;

    /// <inheritdoc/>
    public event ImGuiNewInputFrameDelegate? NewInputFrame;

    /// <inheritdoc/>
    public event ImGuiNewRenderFrameDelegate? NewRenderFrame;

    /// <inheritdoc/>
    public event Action? PostCopy;

    /// <summary>Raised once on the game thread before retiring frames on a lost device.</summary>
    internal event Action<int>? RendererDeviceLost;

    /// <summary>Raised on the game thread if a replacement requires a different renderer device.</summary>
    internal event Action? TargetIncompatible;

    /// <summary>Raised on the game thread when ImGui cannot safely start another frame.</summary>
    internal event Action? FrameInterrupted;

    private enum FrameProgress
    {
        Idle,
        InsideNativeCall,
        Building,
        AwaitingPlatformUpdate,
    }

    /// <inheritdoc/>
    public bool UpdateCursor
    {
        get => this.imguiInput.UpdateCursor;
        set => this.imguiInput.UpdateCursor = value;
    }

    /// <inheritdoc/>
    public string? IniPath
    {
        get => this.imguiInput.IniPath;
        set => this.imguiInput.IniPath = value;
    }

    /// <inheritdoc/>
    public IImGuiInputHandler InputHandler => this.imguiInput;

    /// <inheritdoc/>
    public IImGuiRenderer Renderer => this.imguiRenderer;

    /// <inheritdoc/>
    public bool IsResizeInProgress => Volatile.Read(ref this.resizeRequests) != 0;

    /// <inheritdoc/>
    public bool IsDeviceLost => this.RemovalReason != 0;

    /// <inheritdoc/>
    public bool IsRenderingTerminated => this.IsDeviceLost || this.IsTargetIncompatible || this.frameInterrupted;

    /// <summary>
    /// Gets the pointer to an instance of <see cref="IDXGISwapChain"/>.
    /// </summary>
    public IDXGISwapChain* SwapChain => this.swapChain;

    /// <summary>
    /// Gets the pointer to an instance of <see cref="ID3D11Device"/>.
    /// </summary>
    public ID3D11Device* Device => this.device;

    /// <summary>
    /// Gets the pointer to an instance of <see cref="ID3D11Device"/>, in <see cref="nint"/>.
    /// </summary>
    public nint DeviceHandle => (nint)this.device.Get();

    /// <summary>
    /// Gets the pointer to an instance of <see cref="ID3D11DeviceContext"/>.
    /// </summary>
    public ID3D11DeviceContext* DeviceContext => this.deviceContext;

    /// <summary>
    /// Gets the window handle.
    /// </summary>
    public HWND WindowHandle { get; }

    /// <summary>Gets a value indicating whether this renderer captures callbacks during Step.</summary>
    internal bool CaptureCallbacks => this.forceGameThreadCallbackCapture;

    /// <summary>Gets the current shared protection state without changing it, or null if unavailable.</summary>
    internal bool? MultithreadProtected =>
        this.deviceMultithread.IsEmpty() ? null : (bool)this.deviceMultithread.Get()->GetMultithreadProtected();

    // The renderer also observes the device inside callbacks, before returning to the backend.
    private int RemovalReason => this.imguiRenderer?.RemovalReason ?? 0;

    /// <inheritdoc/>
    public void Dispose()
    {
        this.ReleaseUnmanagedResources();
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc/>
    public nint? ProcessWndProcW(HWND hWnd, uint msg, WPARAM wParam, LPARAM lParam) =>
        this.imguiInput.ProcessWndProcW(hWnd, msg, wParam, lParam);

    /// <inheritdoc/>
    public void Step() => this.MeasureStep(FrameTimingRecorder.Instance.Begin(FrameTimingSpan.Step, out _));

    /// <inheritdoc/>
    public FrameTimingOutcome Step(FrameTimingProbe probe) => this.MeasureStep(probe.Begin(FrameTimingSpan.Step));

    /// <inheritdoc/>
    public void Render() => this.MeasureRender(FrameTimingRecorder.Instance.Begin(FrameTimingSpan.MainRender, out _));

    /// <inheritdoc/>
    public FrameTimingOutcome Render(FrameTimingProbe probe) => this.MeasureRender(probe.Begin(FrameTimingSpan.MainRender));

    /// <inheritdoc/>
    public bool TryReadViewportBackBuffer(uint viewportId, Action<nint> reader)
    {
        using var readback = FrameTimingDetail.Begin(DetailPhase.ViewportReadback, DetailGroup.Readback, target: viewportId);
        try
        {
            var read = this.TryReadViewportBackBufferCore(viewportId, reader);
            readback.End(read ? DetailResult.Completed : DetailResult.Skipped);
            return read;
        }
        catch (Exception e) when (Dx11Renderer.GpuQueries.IsDeviceLost(e.HResult))
        {
            this.CheckDeviceLoss();
            throw;
        }
    }

    /// <inheritdoc/>
    public IDisposable BeginResize()
    {
        var scope = new ResizeScope(this);
        // Announce before draining readers. Every pending or active scope must finish before capture resumes.
        Interlocked.Increment(ref this.resizeRequests);
        try
        {
            this.imguiRenderer?.InvalidateGpuTiming();
            using var writer = new SnapshotLock(this, write: true);
            // Deferred resources survive resize because an already-started Step can still use them.
            this.hasSnapshot = false;
            Interlocked.Increment(ref this.resizeGeneration);
        }
        catch
        {
            Interlocked.Decrement(ref this.resizeRequests);
            throw;
        }

        return scope;
    }

    /// <inheritdoc/>
    public void OnPreResize()
    {
        using var deviceLock = new DeviceLock(this);
        using var writer = new SnapshotLock(this, write: true);
        if (this.IsGameBackend)
            this.InvalidateGameTarget();
        this.imguiRenderer.OnPreResize();
    }

    /// <inheritdoc/>
    public void OnPostResize(int newWidth, int newHeight)
    {
        using var deviceLock = new DeviceLock(this);
        using var writer = new SnapshotLock(this, write: true);
        this.imguiRenderer.OnPostResize(newWidth, newHeight);
        this.targetWidth = newWidth;
        this.targetHeight = newHeight;
    }

    /// <inheritdoc/>
    public void InvalidateFonts() => this.imguiRenderer.RebuildFontTexture();

    /// <inheritdoc/>
    public bool IsImGuiCursor(nint cursorHandle) => this.imguiInput.IsImGuiCursor(cursorHandle);

    /// <inheritdoc/>
    public bool IsMainViewportFullScreen()
    {
        // Step queries the window before it owns the snapshot writer. Keep the old
        // chain alive through this query even if replacement publishes a new one.
        using var chain = this.AcquireWindowChain();
        BOOL fullscreen = default;
        return chain.IsEmpty() || chain.Get()->GetFullscreenState(&fullscreen, null).FAILED || fullscreen;
    }

    /// <summary>Updates future device entries without toggling the shared setting or losing restoration history.</summary>
    /// <param name="requested">Whether the current chain requests automatic protection.</param>
    internal void SetMultithreadProtectionRequest(bool requested)
    {
#if DEBUG
        requested &= !this.bypassMultithreadProtection;

        // A replacement starts a new measurement window even when its policy is unchanged.
        this.protectionSamples = this.protectedSamples = 0;
#endif
        this.enableMultithreadProtection = requested;
    }

    /// <summary>Checks for a shared multithread guard even if middleware wraps the device or context.</summary>
    /// <param name="gate">The guard acquired from the texture's immediate context.</param>
    /// <returns>Whether the operation holds this backend's guard.</returns>
    internal bool UsesMultithreadGuard(ID3D11Multithread* gate) =>
        gate != null && gate == this.deviceMultithread.Get();

    /// <summary>Applies the current policy while holding this device's multithread guard.</summary>
    internal void ApplyMultithreadProtection()
    {
        // Middleware may restore temporary protection after initialization. Track transitions even
        // when an offscreen draw is the first operation to reassert protection.
        using var protection = FrameTimingDetail.Begin(
            DetailPhase.DeviceProtection, DetailGroup.Synchronization, target: this.guardId);
        if (this.enableMultithreadProtection && !this.deviceMultithread.IsEmpty())
        {
            var wasProtected = this.deviceMultithread.Get()->SetMultithreadProtected(BOOL.TRUE);
            if (!wasProtected)
                this.restoreMultithreadProtection = true;
            protection.End(value: wasProtected ? 1 : 0);
        }
        else
        {
            protection.End(DetailResult.Bypassed);
        }
    }

#if DEBUG
    /// <summary>Samples outside native presentation, before Step can reassert protection.</summary>
    internal void ObserveProtectionBeforeStep()
    {
        if (this.IsRenderingTerminated || this.MultithreadProtected is not { } enabled)
            return;

        if (enabled)
            this.protectedSamples++;

        // Keep steady-state comparisons separate from initialization and temporary middleware scopes.
        if (++this.protectionSamples == 1024)
        {
            Log.Information(
                "D3D11 multithread protection requested {Requested}, protected before Step on {Protected} of {Samples} game frames.",
                this.enableMultithreadProtection, this.protectedSamples, this.protectionSamples);
            this.protectionSamples = this.protectedSamples = 0;
        }
    }
#endif

    /// <summary>Draws once under the callback that admitted this publication.</summary>
    /// <param name="timing">The active game or presentation callback.</param>
    /// <param name="admission">Optional event reservation to consume inside the snapshot reader.</param>
    /// <param name="generation">Game generation assigned to this publication.</param>
    /// <returns>The outcome of this draw attempt.</returns>
    internal FrameTimingOutcome RenderGameFrame(FrameTimingProbe timing, ReShadeEventAdmission? admission, int generation) =>
        this.MeasureRender(timing.Begin(FrameTimingSpan.MainRender), admission, generation);

    /// <summary>Releases an unpublished backend and restores the caller's current contexts on the owner thread.</summary>
    internal void DisposeUnpublished()
    {
        var restoreImGuiContext = this.imguiContext.Handle is not null;
        var restoreImPlotContext = this.implotContext.Handle is not null;
        try
        {
            this.Dispose();
        }
        finally
        {
            GC.SuppressFinalize(this);
            if (restoreImPlotContext)
                ImPlot.SetCurrentContext(this.previousImPlotContext);
            if (restoreImGuiContext)
                this.SetCurrentImGuiContext(this.previousImGuiContext);
        }
    }

    /// <summary>Checks the retained device before consulting a potentially missing game back buffer.</summary>
    /// <param name="gpu">Optional capture receiving the observation.</param>
    internal void ObserveBeforeStep(FrameTimingGpuBuffer? gpu)
    {
        if (!this.IsRenderingTerminated && this.Device != null)
            this.ObserveDevice(gpu, RendererDeviceCheck.BeforeStep);
    }

    /// <summary>Records a failed removal check made by an offscreen operation on this device.</summary>
    /// <param name="reason">The retained device's GetDeviceRemovedReason result.</param>
    internal void ReportDeviceFailure(int reason) =>
        this.imguiRenderer.RecordDeviceCheck(FrameTimingRecorder.Instance.Details?.Gpu, RendererDeviceCheck.FailureCheck, reason);

    /// <summary>Confirms removal on the retained device while the failing operation still owns it.</summary>
    /// <param name="status">The original operation's HRESULT, which must be returned to its caller.</param>
    internal void CheckDeviceFailure(int status)
    {
        if (!Dx11Renderer.GpuQueries.IsDeviceLost(status) || this.IsDeviceLost || this.Device is null)
            return;

        try
        {
            // A readback can use a plugin's device. Keep sampling a healthy renderer.
            this.ObserveDevice(FrameTimingRecorder.Instance.Details?.Gpu, RendererDeviceCheck.FailureCheck);
        }
        catch (Exception)
        {
            // A diagnostic failure must never replace the original HRESULT or exception.
        }
    }

    /// <summary>Records the first device-loss return from display Present for this backend.</summary>
    /// <param name="presenting">The caller's swap chain, which may wrap the rendering target.</param>
    /// <param name="status">The original Present HRESULT.</param>
    internal void NotifyPresentDeviceLost(IDXGISwapChain* presenting, int status)
    {
        if (this.IsDeviceLost && Volatile.Read(ref this.presentLossReported) != 0)
            return;

        // A matching output window does not establish device identity. Query both devices
        // while the callback owns their lifetime, without entering the immediate context.
        try
        {
            var rendererReason = this.CheckDeviceLoss();
            if (Interlocked.Exchange(ref this.presentLossReported, 1) != 0)
                return;

            var (hr, presentReason, sameDevice) = this.InspectPresentingDevice(presenting, rendererReason);
            if (presentReason is null)
            {
                Log.Error(
                    "Display Present failed 0x{Status:X8}. Renderer removal reason 0x{RendererReason:X8}. " +
                    "Presenting device unavailable (GetDevice 0x{DeviceStatus:X8}).",
                    status, rendererReason, hr);
                return;
            }

            Log.Error(
                "Display Present failed 0x{Status:X8}. Presenting device removal reason 0x{PresentReason:X8}, " +
                "renderer removal reason 0x{RendererReason:X8}, same COM device {SameDevice}.",
                status, presentReason, rendererReason, sameDevice);
        }
        catch (Exception)
        {
            // A diagnostic failure must never replace the original Present result.
        }
    }

    /// <summary>Records the first display Present returning S_OK while the renderer is suspended after loss.</summary>
    /// <param name="presenting">The caller's swap chain, valid for this callback only.</param>
    internal void NotifyPresentAfterDeviceLoss(IDXGISwapChain* presenting)
    {
        var rendererReason = this.RemovalReason;
        if (rendererReason == 0 || Volatile.Read(ref this.presentSuccessAfterLossReported) != 0 ||
            Interlocked.Exchange(ref this.presentSuccessAfterLossReported, 1) != 0)
            return;

        try
        {
            // Observe only the device exposed by the caller. A wrapper can have its own COM identity.
            var (hr, presentReason, sameDevice) = this.InspectPresentingDevice(presenting);
            Log.Warning(
                "Display Present returned S_OK after renderer loss 0x{RendererReason:X8}. " +
                "GetDevice 0x{DeviceStatus:X8}, presenting device removal reason {PresentReason:l}, " +
                "same COM device {SameDevice:l}. Overlay remains suspended.",
                rendererReason, hr, presentReason is int reason ? $"0x{reason:X8}" : "unknown", sameDevice?.ToString() ?? "unknown");
        }
        catch (Exception)
        {
            // A diagnostic failure must never replace the original Present result.
        }
    }

    private static bool? AreIUnknownEqual<T1, T2>(T1* punk1, T2* punk2)
        where T1 : unmanaged, IUnknown.Interface
        where T2 : unmanaged, IUnknown.Interface
    {
        // https://learn.microsoft.com/en-us/windows/win32/api/unknwn/nf-unknwn-iunknown-queryinterface(refiid_void)
        // For any given COM object (also known as a COM component), a specific query for the IUnknown interface on any
        // of the object's interfaces must always return the same pointer value.

        if (punk1 is null || punk2 is null)
            return null;

        fixed (Guid* iid = &IID.IID_IUnknown)
        {
            using var u1 = default(ComPtr<IUnknown>);
            if (punk1->QueryInterface(iid, (void**)u1.GetAddressOf()).FAILED || u1.IsEmpty())
                return null;

            using var u2 = default(ComPtr<IUnknown>);
            if (punk2->QueryInterface(iid, (void**)u2.GetAddressOf()).FAILED || u2.IsEmpty())
                return null;

            return u1.Get() == u2.Get();
        }
    }

    private (int Status, int? RemovalReason, bool? SameDevice) InspectPresentingDevice(
        IDXGISwapChain* presenting, int? knownRendererReason = null)
    {
        using var device = default(ComPtr<ID3D11Device>);
        HRESULT hr;
        fixed (Guid* iid = &IID.IID_ID3D11Device)
            hr = presenting->GetDevice(iid, (void**)device.GetAddressOf());

        if (hr.FAILED || device.IsEmpty())
            return ((int)hr, null, null);

        // Only reuse the removal reason sampled during this call. A later success needs a fresh query.
        var samePointer = device.Get() == this.Device;
        var reason = samePointer && knownRendererReason.HasValue ? knownRendererReason.Value : (int)device.Get()->GetDeviceRemovedReason();
        return ((int)hr, reason, samePointer ? true : AreIUnknownEqual(device.Get(), this.Device));
    }

    private int CheckDeviceLoss()
    {
        // A wrapper or a single operation can fail while our renderer is healthy. Stop
        // GPU sampling on failure, but only suspend rendering on confirmed device loss.
        var reason = this.RemovalReason;
        if (reason != 0)
            return reason;

        this.imguiRenderer?.NotifyDeviceLost();
        if (this.Device is null)
            return S.S_OK;

        return this.ObserveDevice(FrameTimingRecorder.Instance.Details?.Gpu, RendererDeviceCheck.FailureCheck);
    }

    private bool DetectDeviceLoss(FrameTimingGpuBuffer? gpu, RendererDeviceCheck check)
    {
        if (this.IsDeviceLost)
            return true;

        if (gpu is not { IsOpen: true } || this.Device is null)
            return false;

        this.ObserveDevice(gpu, check);
        return this.IsDeviceLost;
    }

    private int ObserveDevice(FrameTimingGpuBuffer? gpu, RendererDeviceCheck check)
    {
        var reason = (int)this.Device->GetDeviceRemovedReason();
        this.imguiRenderer.RecordDeviceCheck(gpu, check, reason);
        return reason;
    }

    private bool TryReadViewportBackBufferCore(uint viewportId, Action<nint> reader)
    {
        if (this.RenderingSuspended)
            return false;

        using (new DeviceLock(this))
        using (new FrameTimingRenderLock(this.renderLock, ref this.renderDepth, this.guardId))
        using (new SnapshotLock(this, write: false))
        {
            if (this.RenderingSuspended)
                return false;

            // The surrounding presentation/framework transaction excludes live ImGui platform mutations.
            var viewports = ImGui.GetPlatformIO().Viewports;
            for (var i = 0; i < viewports.Size; i++)
            {
                var viewport = viewports[i];
                if (viewport.ID != viewportId)
                    continue;

                using var texture = i != 0
                                        ? this.imguiRenderer.GetViewportBackBuffer((nint)viewport.RendererUserData)
                                        : this.IsGameBackend ? this.AcquireGameTexture() : GetMainViewportBackBuffer();
                if (texture.IsEmpty())
                    return false;
                reader((nint)texture.Get());
                return true;
            }

            throw new ArgumentOutOfRangeException(nameof(viewportId), viewportId, "Could not find a viewport with the given ID.");
        }

        static ComPtr<ID3D11Texture2D> GetMainViewportBackBuffer()
        {
            // Middleware can make the effective display chain differ from the raw game swap chain.
            var texture = default(ComPtr<ID3D11Texture2D>);
            try
            {
                fixed (Guid* piid = &IID.IID_ID3D11Texture2D)
                {
                    SwapChainHelper.GameDisplaySwapChain->GetBuffer(0, piid, (void**)texture.GetAddressOf())
                        .ThrowOnError();
                }

                return texture;
            }
            catch
            {
                texture.Dispose();
                throw;
            }
        }
    }

    private FrameTimingOutcome MeasureStep(FrameTimingProbe step)
    {
        using var span = new FrameTimingSpanScope(step);
        var progress = FrameProgress.Idle;
        try
        {
            var outcome = this.StepCore(step, ref progress);
            if (outcome == FrameTimingOutcome.Completed && this.DetectDeviceLoss(step.Gpu, RendererDeviceCheck.KernelHandoff))
                outcome = FrameTimingOutcome.Suspended;

            span.End(outcome);
            return outcome;
        }
        catch (Exception e)
        {
            if (Dx11Renderer.GpuQueries.IsDeviceLost(e.HResult))
                this.CheckDeviceLoss();

            if (progress == FrameProgress.Idle)
                throw;

            this.hasSnapshot = false;
            var finished = !this.IsRenderingTerminated && this.TryFinishInterruptedFrame(progress);
            if (finished && (progress != FrameProgress.Building || !this.retryingUiBuild))
            {
                // A failed build skips retirement and both render queues. Give the UI one
                // retry before suspending so a persistent subscriber cannot strand that work.
                this.retryingUiBuild = progress == FrameProgress.Building;
                throw;
            }

            // A partially executed native call cannot be retried. Keep the ordinary loss
            // classification if a device check already established the cause.
            this.frameInterrupted = !this.IsRenderingTerminated;
            Log.Error(e, finished ? "Repeated failure building the ImGui frame." : "Could not safely finish the interrupted ImGui frame.");
            if (ImGui.GetCurrentContext() != this.imguiContext)
                this.SetCurrentImGuiContext(this.imguiContext);
            this.SuspendRendering(step);
            span.End(FrameTimingOutcome.Suspended);
            return FrameTimingOutcome.Suspended;
        }
    }

    private bool TryFinishInterruptedFrame(FrameProgress progress)
    {
        try
        {
            var context = ImGui.GetCurrentContext();
            if (progress == FrameProgress.InsideNativeCall || context != this.imguiContext)
                return false;

            using var device = new DeviceLock(this);
            using var writer = new SnapshotLock(this, write: true);
            if (context.WithinFrameScope)
            {
                if (progress != FrameProgress.Building || !CanEndFrame(context))
                    return false;

                // EndFrame balances the implicit window without rendering interrupted draw data.
                ImGui.EndFrame();
            }

            if (context.WithinFrameScope || context.FrameCountEnded != context.FrameCount || this.IsRenderingTerminated)
                return false;

            // ImGui records platform completion on entry. Never repeat an update that already started.
            if (context.FrameCountPlatformEnded < context.FrameCount)
                ImGui.UpdatePlatformWindows();
            return context.FrameCountPlatformEnded == context.FrameCount && !this.IsRenderingTerminated;
        }
        catch (Exception e)
        {
            if (Dx11Renderer.GpuQueries.IsDeviceLost(e.HResult))
                this.CheckDeviceLoss();
            Log.Error(e, "Error completing the interrupted ImGui frame.");
            return false;
        }

        static bool CanEndFrame(ImGuiContextPtr context)
        {
            // End() pops the inner clip rectangle and reads the underlying host rectangle.
            if (!context.WithinFrameScopeWithImplicitWindow || context.FrameCountEnded >= context.FrameCount ||
                context.CurrentWindowStack.Size != 1 || context.CurrentWindow.Handle is null ||
                context.CurrentWindowStack[0].Window != context.CurrentWindow.Handle || !context.CurrentWindow.IsFallbackWindow ||
                context.CurrentWindow.DrawList.Handle is null || context.CurrentWindow.DrawList.ClipRectStack.Size != 2 ||
                context.DragDropWithinSource || context.DragDropWithinTarget || context.TablesTempDataStacked != 0 ||
                context.CurrentTabBarStack.Size != 0 || context.ClipperTempDataStacked != 0)
                return false;

            // Compare all stacks checked by ImGui::End() without triggering its native assertions.
            var sizes = default(ImGuiStackSizes);
            ImGuiP.SetToCurrentState(ref sizes);
            return sizes.Equals(context.CurrentWindowStack[0].StackSizesOnBegin);
        }
    }

    private void SuspendRendering(FrameTimingProbe step)
    {
        // Release input on the game thread before acquiring the non-recursive writer.
        if (this.imguiInput.SuspendForDeviceLoss())
        {
            if (this.IsDeviceLost)
                this.RendererDeviceLost?.Invoke(this.RemovalReason);
            else if (this.IsTargetIncompatible)
                this.TargetIncompatible?.Invoke();
            else
                this.FrameInterrupted?.Invoke();
        }

        using var device = new DeviceLock(this);
        using var snapshotWriter = new SnapshotLock(this, write: true);
        this.hasSnapshot = false;
        this.RetireFrame(step);
    }

    private FrameTimingOutcome StepCore(FrameTimingProbe step, ref FrameProgress progress)
    {
        ThreadSafety.AssertMainThread();

        if (this.IsGameBackend)
            this.hasSnapshot = false;

        if (this.IsRenderingTerminated)
        {
            this.SuspendRendering(step);
            return FrameTimingOutcome.Suspended;
        }

        // Sample before callbacks to detect resize even if it finishes during UI construction.
        var generation = Volatile.Read(ref this.resizeGeneration);

        if (this.IsResizeInProgress || (this.IsGameBackend && Volatile.Read(ref this.gameTextureId) == 0))
            return FrameTimingOutcome.Suspended;

        // Renderer setup can fail before ImGui advances its frame count. Count eligible Steps instead.
        var setupFailures = this.rendererSetupFailures;
        if (setupFailures != 0)
        {
            if (this.rendererStepsToSkip > 0)
            {
                this.rendererStepsToSkip--;
                return FrameTimingOutcome.Skipped;
            }

            this.rendererSetupFailures = 0;
        }

        var captureId = step.CaptureObservationId;
        // The capture can arm during UI construction. Snapshot visibility does not depend on capture admission.
        var controls = FrameTimingCaptureControls.Instance;
        var controlsAtBuild = controls.State;
        var controlsGeneration = FrameTimingCaptureControls.GetGeneration(controlsAtBuild);
        var hiddenObservedTick = captureId != 0 && FrameTimingCaptureControls.IsHidden(controlsAtBuild) ? Stopwatch.GetTimestamp() : 0;
        if (captureId != 0 && FrameTimingCaptureControls.IsVisible(controlsAtBuild) &&
            (captureId != this.captureVisibleId || controlsAtBuild != this.captureVisibleState) &&
            step.RecordVisibleControls(controls, controlsAtBuild, captureId))
        {
            this.captureVisibleId = captureId;
            this.captureVisibleState = controlsAtBuild;
        }

        using (var uiBuild = new FrameTimingSpanScope(step.Begin(FrameTimingSpan.UiBuild)))
        {
            try
            {
                this.imguiRenderer.OnNewFrame();
            }
            catch
            {
                this.hasSnapshot = false;
                // Retry the first three failures immediately, then double the interval up to 16 Steps.
                this.rendererSetupFailures = Math.Min(setupFailures + 1, 7);
                this.rendererStepsToSkip = (1 << Math.Max(0, this.rendererSetupFailures - 3)) - 1;
                throw;
            }

            this.NewRenderFrame?.Invoke();
            this.imguiInput.NewFrame(this.targetWidth, this.targetHeight);
            this.NewInputFrame?.Invoke();

            progress = FrameProgress.InsideNativeCall;
            ImGui.NewFrame();
            progress = FrameProgress.Building;
            ImGuizmo.BeginFrame();

            // Build live UI before acquiring snapshot write access. Resources referenced by the previous snapshot
            // must remain valid until retirement, even if UI construction requests their disposal.
            this.BuildUi?.Invoke();
            this.retryingUiBuild = false;
            uiBuild.End();
        }

        // Replay age is measured from draw-data finalization, even if publication occurs later.
        long finalizedTick;
        using (var uiFinalize = new FrameTimingSpanScope(step.Begin(FrameTimingSpan.UiFinalize)))
        {
            progress = FrameProgress.InsideNativeCall;
            ImGui.Render();
            progress = FrameProgress.AwaitingPlatformUpdate;
            finalizedTick = uiFinalize.End();
        }

        var controlsAtFinalize = controls.State;
        var controlsWereVisible = FrameTimingCaptureControls.IsVisible(controlsAtBuild) ||
                                  FrameTimingCaptureControls.IsVisible(controlsAtFinalize) ||
                                  (FrameTimingCaptureControls.IsHidden(controlsAtBuild) && controlsAtBuild != controlsAtFinalize);

        // Complete platform updates, main capture, and secondary presentation under write exclusion.
        // Native factory hooks may acquire the device lock, so enter it first to preserve lock ordering.
        using var deviceLock = new DeviceLock(this, step.Begin(FrameTimingSpan.StepDeviceGuard));
        using var writer = new FrameTimingSpanScope(step.Begin(FrameTimingSpan.StepWriterGuard));
        using (new SnapshotLock(this, write: true))
        {
            writer.End();

            // Platform-window mutation or a partial copy can invalidate the previous snapshot even if Step fails.
            this.hasSnapshot = false;

            // A plugin can catch an offscreen failure during BuildUi. A terminal frame never starts another NewFrame.
            if (this.IsRenderingTerminated)
            {
                progress = FrameProgress.Idle;
                this.RetireFrame(step);
                return FrameTimingOutcome.Suspended;
            }

            // ImGui requires platform completion before the next NewFrame, even if resize discards this capture.
            using (var platform = new FrameTimingSpanScope(step.Begin(FrameTimingSpan.Platform)))
            {
                progress = FrameProgress.InsideNativeCall;
                ImGui.UpdatePlatformWindows();
                progress = FrameProgress.Idle;
                platform.End();
            }

            if (this.IsDeviceLost)
            {
                this.RetireFrame(step);
                return FrameTimingOutcome.Suspended;
            }

            // Discard construction overlapping resize without publishing or advancing resource retirement.
            if (this.RenderingSuspended || generation != Volatile.Read(ref this.resizeGeneration))
                return FrameTimingOutcome.Suspended;

            using (var copy = new FrameTimingSpanScope(step.Begin(FrameTimingSpan.SnapshotCopy)))
            {
                this.snapshot.CopyFrom(ImGui.GetDrawData().Handle);
                copy.End();
            }

            this.imguiRenderer.PollGpuTiming(this);

            if (this.forceGameThreadCallbackCapture)
            {
                this.imguiRenderer.CaptureCallbacks(new ImDrawDataPtr(this.snapshot.Handle));
                if (this.DetectDeviceLoss(step.Gpu, RendererDeviceCheck.CaptureComplete))
                {
                    // The previous snapshot is already revoked. Preserve post-copy cleanup
                    // under writer exclusion without submitting more work to the lost device.
                    this.RetireFrame(step);
                    return FrameTimingOutcome.Suspended;
                }
            }
            else if (FrameTimingDetail.Enabled(DetailGroup.Renderer))
            {
                using var skipped = FrameTimingDetail.Begin(DetailPhase.CaptureCallbacks, DetailGroup.Renderer);
                skipped.End(DetailResult.Skipped);
            }

            // Keep live secondary draw data and its resources stable through presentation.
            var secondary = step.Begin(FrameTimingSpan.SecondaryWork);
            using (var secondaryWork = new FrameTimingSpanScope(secondary))
            {
                var viewports = ImGui.GetPlatformIO().Viewports;
                for (var i = 1; i < viewports.Size; i++)
                {
                    var viewport = viewports[i];

                    // Secondary draw data belongs to this Step, even if main publication subsequently fails.
                    using var submission = FrameTimingDetail.Enabled(DetailGroup.Secondary)
                                               ? FrameTimingDetail.Begin(
                                                   DetailPhase.SecondaryViewport, DetailGroup.Secondary,
                                                   pass: DetailPass.Secondary, ordinal: i, target: viewport.ID)
                                               : default;
                    if ((viewport.Flags & ImGuiViewportFlags.Minimized) != 0)
                    {
                        submission.End(DetailResult.Skipped);
                        continue;
                    }

                    var rendererUserData = (nint)viewport.RendererUserData;
                    if (rendererUserData == nint.Zero)
                    {
                        submission.End(DetailResult.Skipped);
                        continue;
                    }

                    var secondaryResult = this.imguiRenderer.RenderViewport(rendererUserData, viewport.DrawData, secondary);
                    if (this.IsDeviceLost)
                    {
                        submission.End(DetailResult.Suspended);
                        secondaryWork.End(FrameTimingOutcome.Suspended);
                        this.RetireFrame(step);
                        return FrameTimingOutcome.Suspended;
                    }

                    submission.End(secondaryResult switch
                    {
                        FrameTimingOutcome.Completed => DetailResult.Completed,
                        FrameTimingOutcome.Failed => DetailResult.Failed,
                        _ => DetailResult.Skipped,
                    });
                }

                secondaryWork.End();
            }

            // A native resize can reenter from a secondary submission while this writer is held.
            if (this.IsGameBackend && (this.RenderingSuspended || generation != Volatile.Read(ref this.resizeGeneration)))
                return FrameTimingOutcome.Suspended;

            // Retire previous-frame resources after replay readers drain and live secondary drawing completes.
            this.RetireFrame(step);

            // Publish only after main capture, secondary presentation, and retirement succeed.
            if (this.DetectDeviceLoss(step.Gpu, RendererDeviceCheck.BeforePublication) ||
                (this.IsGameBackend && generation != Volatile.Read(ref this.resizeGeneration)))
                return FrameTimingOutcome.Suspended;

            this.snapshotTiming = step.CreateSnapshot(finalizedTick) with { HasCaptureControls = controlsWereVisible };
            this.checkFirstReplay = step.Gpu is not null;
            this.hasSnapshot = true;
            step.RecordPublication(this.snapshotTiming);
            if (hiddenObservedTick != 0 && controlsAtBuild == controlsAtFinalize && this.snapshotTiming.Id > 0 &&
                (captureId != this.capturePublicationId || controlsAtBuild != this.capturePublicationVisibility) &&
                step.RecordCapturePoint(FrameTimingSpan.CaptureHiddenPublication, this.snapshotTiming, hiddenObservedTick, captureId,
                                        controlsGeneration: controlsGeneration))
            {
                this.capturePublicationId = captureId;
                this.capturePublicationVisibility = controlsAtBuild;
            }

            return FrameTimingOutcome.Completed;
        }
    }

    private void RetireFrame(FrameTimingProbe step)
    {
        using var retirement = new FrameTimingSpanScope(step.Begin(FrameTimingSpan.Retirement));
        this.PostCopy?.Invoke();
        retirement.End();
    }

    private FrameTimingOutcome MeasureRender(FrameTimingProbe render, ReShadeEventAdmission? admission = null, int generation = 0)
    {
        using var span = new FrameTimingSpanScope(render, FrameTimingTarget.Display);
        try
        {
            var outcome = this.RenderCore(render, admission, generation);
            span.End(outcome);
            return outcome;
        }
        catch (Exception e) when (Dx11Renderer.GpuQueries.IsDeviceLost(e.HResult))
        {
            this.CheckDeviceLoss();
            // Finish the overlay transaction so queued work and the game's own Present
            // still run. Keep the replay error separate from the native Present HRESULT.
            var outcome = this.IsDeviceLost ? FrameTimingOutcome.Suspended : FrameTimingOutcome.Failed;
            span.End(outcome, e.HResult);
            return outcome;
        }
    }

    private FrameTimingOutcome RenderCore(FrameTimingProbe render, ReShadeEventAdmission? admission, int generation)
    {
        // Skip work on a lost device or while resize is announced.
        if (this.RenderingSuspended)
            return FrameTimingOutcome.Suspended;

        const FrameTimingTarget target = FrameTimingTarget.Display;
        using var deviceLock = new DeviceLock(this, render.Begin(FrameTimingSpan.ReplayDeviceGuard), target);
        using var renderGuard = new FrameTimingSpanScope(render.Begin(FrameTimingSpan.ReplayRenderGuard), target);
        using var renderLock = new FrameTimingRenderLock(this.renderLock, ref this.renderDepth, this.guardId);
        renderGuard.End();

        // Resize may have been announced while waiting for the graphics locks.
        if (this.RenderingSuspended)
            return FrameTimingOutcome.Suspended;

        // Hold the main snapshot stable for the complete render pass.
        using var reader = new FrameTimingSpanScope(render.Begin(FrameTimingSpan.ReplayReaderGuard), target);
        using (new SnapshotLock(this, write: false))
        {
            reader.End();

            // Resize invalidates the captured presentation target; wait for a complete, fresh capture.
            if (this.RenderingSuspended)
                return FrameTimingOutcome.Suspended;

            // Replay readers are serialized by renderLock. Only the first reader of a
            // published snapshot needs this check, before even the first query poll.
            if (this.checkFirstReplay && this.hasSnapshot)
            {
                this.checkFirstReplay = false;
                if (this.DetectDeviceLoss(render.Gpu, RendererDeviceCheck.FirstReplay))
                    return FrameTimingOutcome.Suspended;
            }

            this.imguiRenderer?.PollGpuTiming(this);
            if (!this.hasSnapshot)
                return FrameTimingOutcome.MissingSnapshot;

            if (admission != null && !admission.CanDraw(generation))
                return FrameTimingOutcome.Suspended;

            // Consume before acquisition or any custom command can fail.
            if (this.IsGameBackend)
                this.hasSnapshot = false;

            using var texture = this.IsGameBackend ? this.AcquireGameTexture() : default;
            if (this.IsGameBackend && (texture.IsEmpty() || this.RenderingSuspended))
                return FrameTimingOutcome.Suspended;

            this.imguiRenderer.RenderDrawData(
                new ImDrawDataPtr(this.snapshot.Handle), render, this.snapshotTiming, FrameTimingRecorder.Instance, texture.Get());
            return this.IsDeviceLost ? FrameTimingOutcome.Suspended : FrameTimingOutcome.Completed;
        }
    }

    private void EndResize()
    {
        using var writer = new SnapshotLock(this, write: true);
        // Reject construction that began anywhere within this scope, even if no capture was attempted then.
        Interlocked.Increment(ref this.resizeGeneration);
        Interlocked.Decrement(ref this.resizeRequests);
    }

    private void ReleaseUnmanagedResources()
    {
        // Cleanup is idempotent even when construction fails before device acquisition.
        if (this.disposed)
            return;
        this.disposed = true;

        try
        {
            this.ReleaseImGuiResources();
        }
        finally
        {
            // Release the snapshot and device references even if ImGui teardown fails.
            // The snapshot may be unassigned if a field initializer threw.
            this.snapshot?.Dispose();

            // A shared Boolean cannot tell us which other components now rely on protection.
            // Restore only after Set(TRUE) actually reported a disabled-to-enabled transition.
            if (this.restoreMultithreadProtection && !this.deviceMultithread.IsEmpty())
                this.deviceMultithread.Get()->SetMultithreadProtected(BOOL.FALSE);
            this.deviceMultithread.Dispose();

            this.swapChain.Dispose();
            this.deviceContext.Dispose();
            this.device.Dispose();
        }
    }

    private void ReleaseImGuiResources()
    {
        // Early construction failure can leave native bindings unloaded and another context current.
        if (this.imguiContext.Handle is null)
            return;

        var context = this.imguiContext;
        var previousContext = ImGui.GetCurrentContext();
        // Renderer and input teardown require the owned context to remain current and alive.
        this.SetCurrentImGuiContext(context);
        try
        {
            try
            {
                this.imguiRenderer?.Dispose();
            }
            finally
            {
                this.imguiInput?.Dispose();
            }
        }
        finally
        {
            try
            {
                if (this.implotContext.Handle is not null)
                    ImPlot.DestroyContext(this.implotContext);
            }
            finally
            {
                this.implotContext = default;
                ImGui.DestroyContext(context);
                this.imguiContext = default;
                this.SetCurrentImGuiContext(previousContext != context ? previousContext : default);
            }
        }
    }

    private void SetCurrentImGuiContext(ImGuiContextPtr context)
    {
        ImGui.SetCurrentContext(context);
        // Companion DLLs have separate ImGui globals; touch only successfully initialized bindings.
        if (this.imguizmoContextSet)
            ImGuizmo.SetImGuiContext(context);
        if (this.implotImGuiContextSet)
            ImPlot.SetImGuiContext(context);
    }

    private readonly ref struct SnapshotLock
    {
        private readonly ReaderWriterLockSlim gate;
        private readonly bool write;
        private readonly DetailScope hold;

        public SnapshotLock(Dx11Win32Backend backend, bool write)
        {
            this.gate = backend.drawDataLock;
            this.write = write;
            using var wait = FrameTimingDetail.Begin(
                write ? DetailPhase.SnapshotWriteWait : DetailPhase.SnapshotReadWait,
                DetailGroup.Synchronization, ordinal: 1, target: backend.guardId);
            if (write)
                this.gate.EnterWriteLock();
            else
                this.gate.EnterReadLock();
            wait.End();

            // ReaderWriterLockSlim disallows recursion for this backend.
            this.hold = FrameTimingDetail.Begin(
                write ? DetailPhase.SnapshotWriteHold : DetailPhase.SnapshotReadHold,
                DetailGroup.Synchronization, ordinal: 1, target: backend.guardId);
        }

        public void Dispose()
        {
            if (this.write)
                this.gate.ExitWriteLock();
            else
                this.gate.ExitReadLock();
            this.hold.End();
        }
    }

    private readonly ref struct DeviceLock
    {
        private readonly ID3D11Multithread* multithread;
        private readonly D3D11GraphicsContext.DeviceGuard guard;
        private readonly DetailScope hold;

        public DeviceLock(
            Dx11Win32Backend backend,
            FrameTimingProbe probe = default,
            FrameTimingTarget target = FrameTimingTarget.Unknown)
        {
            using var acquisition = new FrameTimingSpanScope(probe, target);
            this.multithread = backend.deviceMultithread.Get();
            // Middleware may own the native gate on entry. Never infer a recursion depth
            // or an outside holder from these observations alone.
            using var wait = FrameTimingDetail.Begin(DetailPhase.DeviceEnter, DetailGroup.Synchronization, target: backend.guardId);
            if (this.multithread is null)
            {
                wait.End(DetailResult.Unavailable);
                acquisition.End(FrameTimingOutcome.Skipped);
                return;
            }

            this.guard = new(this.multithread);
            wait.End();
            this.hold = FrameTimingDetail.Begin(DetailPhase.DeviceHold, DetailGroup.Synchronization, target: backend.guardId);

            backend.ApplyMultithreadProtection();
            acquisition.End();
        }

        public void Dispose()
        {
            if (this.multithread is not null)
            {
                this.guard.Dispose();
                this.hold.End();
            }
        }
    }

    private sealed class ResizeScope(Dx11Win32Backend backend) : IDisposable
    {
        private readonly Lock disposeLock = new();
        private Dx11Win32Backend? backend = backend;

        public void Dispose()
        {
            using (this.disposeLock.EnterScope())
            {
                // Clear only after release succeeds, so an invalid recursive call does not lose its ownership.
                this.backend?.EndResize();
                this.backend = null;
            }
        }
    }
}
