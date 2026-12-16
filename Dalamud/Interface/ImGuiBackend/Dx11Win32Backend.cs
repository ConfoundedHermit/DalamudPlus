using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using Dalamud.Bindings.ImPlot;
using Dalamud.Interface.ImGuiBackend.Delegates;
using Dalamud.Interface.ImGuiBackend.Helpers;
using Dalamud.Interface.ImGuiBackend.InputHandler;
using Dalamud.Interface.ImGuiBackend.Renderers;
using Dalamud.Interface.Internal;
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
internal sealed unsafe class Dx11Win32Backend : IWin32Backend
{
    private static int nextGuardId;
    private readonly uint guardId = unchecked((uint)Interlocked.Increment(ref nextGuardId));
    private readonly Dx11Renderer imguiRenderer;
    private readonly Win32InputHandler imguiInput;
    private readonly bool enableMultithreadProtection;
#if DEBUG
    // Reproduce the game-thread capture path without changing D3D11 context protection.
    private readonly bool forceGameThreadCallbackCapture =
        Environment.GetEnvironmentVariable("DALAMUD_FORCE_GAME_THREAD_CALLBACK_CAPTURE") == "1";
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
    private int renderDepth;

    // Owned native contexts and initialized companion bindings.
    private ImGuiContextPtr imguiContext;
    private ImPlotContextPtr implotContext;
    private bool imguizmoContextSet;
    private bool implotImGuiContextSet;
    private bool disposed;

    // Protected by drawDataLock. Timing metadata belongs to the same published draw data.
    private bool hasSnapshot;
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

    // Retain the input interface for presentation-target identity checks, even when drawing uses a peeled chain.
    private ComPtr<IDXGISwapChain> swapChainPossiblyWrapped;
    // Separately retained and ReShade-peeled interface used to acquire drawing resources.
    private ComPtr<IDXGISwapChain> swapChain;
    private ComPtr<ID3D11Device> device;
    private ComPtr<ID3D11DeviceContext> deviceContext;
    private ComPtr<ID3D11Multithread> deviceMultithread;
    private bool restoreMultithreadProtection;
    private int presentLossReported;
    private int presentSuccessAfterLossReported;
    private volatile int rendererRemovalReason;

    private int targetWidth;
    private int targetHeight;

    /// <summary>
    /// Initializes a new instance of the <see cref="Dx11Win32Backend"/> class.
    /// </summary>
    /// <param name="swapChain">The pointer to an instance of <see cref="IDXGISwapChain"/>. The reference is copied.</param>
    /// <param name="enableMultithreadProtection">Whether NvPresent participation requires automatic context protection.</param>
    public Dx11Win32Backend(IDXGISwapChain* swapChain, bool enableMultithreadProtection)
    {
        this.enableMultithreadProtection = enableMultithreadProtection;
        var previousImGuiContext = default(ImGuiContextPtr);
        var previousImPlotContext = default(ImPlotContextPtr);
        try
        {
            this.swapChainPossiblyWrapped = new(swapChain);
            this.swapChain = new(swapChain);
            fixed (ComPtr<IDXGISwapChain>* ppSwapChain = &this.swapChain)
                ReShadePeeler.PeelSwapChain(ppSwapChain);

            fixed (Guid* guid = &IID.IID_ID3D11Device)
            fixed (ID3D11Device** pp = &this.device.GetPinnableReference())
                this.swapChain.Get()->GetDevice(guid, (void**)pp).ThrowOnError();

            fixed (ID3D11DeviceContext** pp = &this.deviceContext.GetPinnableReference())
                this.device.Get()->GetImmediateContext(pp);

            // Native lock ordering applies in every mode, independently of automatic context protection.
            fixed (Guid* guid = &IID.IID_ID3D11Multithread)
            fixed (ID3D11Multithread** pp = &this.deviceMultithread.GetPinnableReference())
            {
                if (this.deviceContext.Get()->QueryInterface(guid, (void**)pp).FAILED)
                    this.deviceMultithread.Reset();
            }

            if (enableMultithreadProtection && !this.deviceMultithread.IsEmpty())
            {
                using (new DeviceLock(this))
                {
                    Log.Information(
                        "D3D11 multithread protection enabled for NvPresent (was already protected: {Already}).",
                        !this.restoreMultithreadProtection);
                }
            }
            else if (enableMultithreadProtection)
            {
                Log.Warning(
                    "D3D11 multithread protection NOT enabled for NvPresent: ID3D11Multithread unavailable.");
            }

            using var buffer = default(ComPtr<ID3D11Resource>);
            fixed (Guid* guid = &IID.IID_ID3D11Resource)
                this.swapChain.Get()->GetBuffer(0, guid, (void**)buffer.GetAddressOf()).ThrowOnError();

            var desc = default(DXGI_SWAP_CHAIN_DESC);
            this.swapChain.Get()->GetDesc(&desc).ThrowOnError();
            this.targetWidth = (int)desc.BufferDesc.Width;
            this.targetHeight = (int)desc.BufferDesc.Height;
            this.WindowHandle = desc.OutputWindow;

            // Successful construction leaves these contexts current; rollback restores the previous ones.
            previousImGuiContext = ImGui.GetCurrentContext();
            this.imguiContext = ImGui.CreateContext();
            ImGui.SetCurrentContext(this.imguiContext);
            ImGuizmo.SetImGuiContext(this.imguiContext);
            this.imguizmoContextSet = true;
            ImPlot.SetImGuiContext(this.imguiContext);
            this.implotImGuiContextSet = true;
            previousImPlotContext = ImPlot.GetCurrentContext();
            this.implotContext = ImPlot.CreateContext();
            ImPlot.SetCurrentContext(this.implotContext);

            ImGui.GetIO().ConfigFlags |= ImGuiConfigFlags.DockingEnable | ImGuiConfigFlags.ViewportsEnable;

            this.imguiRenderer = new(this.SwapChain, this.Device, this.DeviceContext);
            this.imguiInput = new(this.WindowHandle);
        }
        catch
        {
            var restoreImGuiContext = this.imguiContext.Handle is not null;
            var restoreImPlotContext = this.implotContext.Handle is not null;
            try
            {
                this.Dispose();
            }
            catch (Exception exception)
            {
                // Preserve the initialization exception if rollback also fails.
                Log.Error(exception, "Error cleaning up a partially initialized ImGui backend.");
            }
            finally
            {
                // Suppress finalizer retries even if synchronous rollback failed.
                GC.SuppressFinalize(this);
                if (restoreImPlotContext)
                    ImPlot.SetCurrentContext(previousImPlotContext);
                if (restoreImGuiContext)
                    this.SetCurrentImGuiContext(previousImGuiContext);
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
    public bool IsDeviceLost => this.rendererRemovalReason != 0;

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
    public bool IsAttachedToPresentationTarget(nint targetHandle) =>
        AreIUnknownEqual(this.swapChain.Get(), (IUnknown*)targetHandle) == true
        || AreIUnknownEqual(this.swapChainPossiblyWrapped.Get(), (IUnknown*)targetHandle) == true;

    /// <inheritdoc/>
    public bool IsMainViewportFullScreen()
    {
        BOOL fullscreen;
        this.swapChain.Get()->GetFullscreenState(&fullscreen, null);
        return fullscreen;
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
        var rendererReason = this.rendererRemovalReason;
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
        var reason = this.rendererRemovalReason;
        if (reason != 0)
            return reason;

        this.imguiRenderer?.NotifyDeviceLost();
        if (this.Device is null)
            return S.S_OK;

        return this.ObserveDevice(FrameTimingRecorder.Instance.Details?.Gpu, RendererDeviceCheck.FailureCheck);
    }

    private bool DetectDeviceLoss(FrameTimingGpuBuffer? gpu, RendererDeviceCheck check)
    {
        if (gpu is not { IsOpen: true } || this.Device is null)
            return false;

        this.ObserveDevice(gpu, check);
        return this.IsDeviceLost;
    }

    private int ObserveDevice(FrameTimingGpuBuffer? gpu, RendererDeviceCheck check)
    {
        var reason = (int)this.Device->GetDeviceRemovedReason();
        if (Dx11Renderer.GpuQueries.IsDeviceLost(reason) || reason == DXGI.DXGI_ERROR_INVALID_CALL)
        {
            this.rendererRemovalReason = reason;
            this.imguiRenderer?.NotifyDeviceLost();
        }

        gpu?.ObserveDevice(check, reason);
        return reason;
    }

    private bool TryReadViewportBackBufferCore(uint viewportId, Action<nint> reader)
    {
        if (this.IsDeviceLost || this.IsResizeInProgress)
            return false;

        using (new DeviceLock(this))
        using (new FrameTimingRenderLock(this.renderLock, ref this.renderDepth, this.guardId))
        using (new SnapshotLock(this, write: false))
        {
            if (this.IsDeviceLost || this.IsResizeInProgress)
                return false;

            // The surrounding presentation/framework transaction excludes live ImGui platform mutations.
            var viewports = ImGui.GetPlatformIO().Viewports;
            for (var i = 0; i < viewports.Size; i++)
            {
                var viewport = viewports[i];
                if (viewport.ID != viewportId)
                    continue;

                using var texture = i == 0
                                        ? GetMainViewportBackBuffer()
                                        : this.imguiRenderer.GetViewportBackBuffer((nint)viewport.RendererUserData);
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
        try
        {
            var outcome = this.StepCore(step);
            if (outcome == FrameTimingOutcome.Completed && this.DetectDeviceLoss(step.Gpu, RendererDeviceCheck.KernelHandoff))
                outcome = FrameTimingOutcome.Suspended;

            span.End(outcome);
            return outcome;
        }
        catch (Exception e) when (Dx11Renderer.GpuQueries.IsDeviceLost(e.HResult))
        {
            this.CheckDeviceLoss();
            throw;
        }
    }

    private FrameTimingOutcome StepCore(FrameTimingProbe step)
    {
        ThreadSafety.AssertMainThread();

        if (this.IsDeviceLost)
        {
            // Leave ImGui and window operations on the game thread. Stop generating plugin
            // draw packets, but keep retiring deferred releases under writer exclusion.
            if (this.imguiInput.SuspendForDeviceLoss())
                this.RendererDeviceLost?.Invoke(this.rendererRemovalReason);

            using var device = new DeviceLock(this);
            using var snapshotWriter = new SnapshotLock(this, write: true);
            this.hasSnapshot = false;
            this.RetireFrame(step);
            return FrameTimingOutcome.Suspended;
        }

        // Sample before callbacks to detect resize even if it finishes during UI construction.
        var generation = Volatile.Read(ref this.resizeGeneration);

        if (this.IsResizeInProgress)
            return FrameTimingOutcome.Suspended;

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
            this.imguiRenderer.OnNewFrame();
            this.NewRenderFrame?.Invoke();
            this.imguiInput.NewFrame(this.targetWidth, this.targetHeight);
            this.NewInputFrame?.Invoke();

            ImGui.NewFrame();
            ImGuizmo.BeginFrame();

            // Build live UI before acquiring snapshot write access. Resources referenced by the previous snapshot
            // must remain valid until retirement, even if UI construction requests their disposal.
            this.BuildUi?.Invoke();
            uiBuild.End();
        }

        // Replay age is measured from draw-data finalization, even if publication occurs later.
        long finalizedTick;
        using (var uiFinalize = new FrameTimingSpanScope(step.Begin(FrameTimingSpan.UiFinalize)))
        {
            ImGui.Render();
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

            // ImGui requires platform completion before the next NewFrame, even if resize discards this capture.
            using (var platform = new FrameTimingSpanScope(step.Begin(FrameTimingSpan.Platform)))
            {
                ImGui.UpdatePlatformWindows();
                platform.End();
            }

            // Discard construction overlapping resize without publishing or advancing resource retirement.
            if (this.IsDeviceLost || this.IsResizeInProgress || generation != Volatile.Read(ref this.resizeGeneration))
                return FrameTimingOutcome.Suspended;

            using (var copy = new FrameTimingSpanScope(step.Begin(FrameTimingSpan.SnapshotCopy)))
            {
                this.snapshot.CopyFrom(ImGui.GetDrawData().Handle);
                copy.End();
            }

            this.imguiRenderer.PollGpuTiming(this);

            // NvPresent may present a single game frame more than once, including on worker threads.
            var captureCallbacks = this.enableMultithreadProtection;
#if DEBUG
            captureCallbacks |= this.forceGameThreadCallbackCapture;
#endif
            if (captureCallbacks)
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

                    this.imguiRenderer.RenderViewport(rendererUserData, viewport.DrawData, secondary);
                    submission.End();
                }

                secondaryWork.End();
            }

            // Retire previous-frame resources after replay readers drain and live secondary drawing completes.
            this.RetireFrame(step);

            // Publish only after main capture, secondary presentation, and retirement succeed.
            if (this.DetectDeviceLoss(step.Gpu, RendererDeviceCheck.BeforePublication))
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

    private FrameTimingOutcome MeasureRender(FrameTimingProbe render)
    {
        using var span = new FrameTimingSpanScope(render, FrameTimingTarget.Display);
        try
        {
            var outcome = this.RenderCore(render);
            span.End(outcome);
            return outcome;
        }
        catch (Exception e) when (Dx11Renderer.GpuQueries.IsDeviceLost(e.HResult))
        {
            this.CheckDeviceLoss();
            // Finish the overlay transaction so queued work and the game's own Present
            // still run. Keep the replay error separate from the native Present HRESULT.
            span.End(FrameTimingOutcome.Failed, e.HResult);
            return FrameTimingOutcome.Failed;
        }
    }

    private FrameTimingOutcome RenderCore(FrameTimingProbe render)
    {
        // Skip work on a lost device or while resize is announced.
        if (this.IsDeviceLost || this.IsResizeInProgress)
            return FrameTimingOutcome.Suspended;

        const FrameTimingTarget target = FrameTimingTarget.Display;
        using var deviceLock = new DeviceLock(this, render.Begin(FrameTimingSpan.ReplayDeviceGuard), target);
        using var renderGuard = new FrameTimingSpanScope(render.Begin(FrameTimingSpan.ReplayRenderGuard), target);
        using var renderLock = new FrameTimingRenderLock(this.renderLock, ref this.renderDepth, this.guardId);
        renderGuard.End();

        // Resize may have been announced while waiting for the graphics locks.
        if (this.IsDeviceLost || this.IsResizeInProgress)
            return FrameTimingOutcome.Suspended;

        // Hold the main snapshot stable for the complete render pass.
        using var reader = new FrameTimingSpanScope(render.Begin(FrameTimingSpan.ReplayReaderGuard), target);
        using (new SnapshotLock(this, write: false))
        {
            reader.End();

            // Resize invalidates the captured presentation target; wait for a complete, fresh capture.
            if (this.IsDeviceLost || this.IsResizeInProgress)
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

            this.imguiRenderer.RenderDrawData(
                new ImDrawDataPtr(this.snapshot.Handle), render, this.snapshotTiming, FrameTimingRecorder.Instance);
            return FrameTimingOutcome.Completed;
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

            // Disable protection only if this backend enabled it from a previously disabled state.
            if (this.enableMultithreadProtection && this.restoreMultithreadProtection && !this.deviceMultithread.IsEmpty())
                this.deviceMultithread.Get()->SetMultithreadProtected(BOOL.FALSE);
            this.deviceMultithread.Dispose();

            this.swapChain.Dispose();
            this.deviceContext.Dispose();
            this.device.Dispose();
            this.swapChainPossiblyWrapped.Dispose();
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

            this.multithread->Enter();
            wait.End();
            this.hold = FrameTimingDetail.Begin(DetailPhase.DeviceHold, DetailGroup.Synchronization, target: backend.guardId);

            // ReShade may restore temporary protection after backend initialization. Reassert the NvPresent
            // policy before context use and remember disabled-to-enabled transitions for disposal.
            using var protection = FrameTimingDetail.Begin(
                DetailPhase.DeviceProtection, DetailGroup.Synchronization, target: backend.guardId);
            if (backend.enableMultithreadProtection)
            {
                var wasProtected = this.multithread->SetMultithreadProtected(BOOL.TRUE);
                if (!wasProtected)
                    backend.restoreMultithreadProtection = true;
                protection.End(value: wasProtected ? 1 : 0);
            }
            else
            {
                protection.End(DetailResult.Bypassed);
            }

            acquisition.End();
        }

        public void Dispose()
        {
            if (this.multithread is not null)
            {
                this.multithread->Leave();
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
