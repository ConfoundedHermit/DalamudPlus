using System.Diagnostics.CodeAnalysis;
using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using Dalamud.Bindings.ImPlot;
using Dalamud.Interface.ImGuiBackend.Delegates;
using Dalamud.Interface.ImGuiBackend.Helpers;
using Dalamud.Interface.ImGuiBackend.InputHandler;
using Dalamud.Interface.ImGuiBackend.Renderers;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Utility;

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
    private readonly Dx11Renderer imguiRenderer;
    private readonly Win32InputHandler imguiInput;
    private readonly (Lock Guard, Func<ComPtr<ID3D11Texture2D>> Acquire)? gameTarget;

    private ComPtr<IDXGISwapChain> swapChainPossiblyWrapped;
    private ComPtr<IDXGISwapChain> swapChain;
    private ComPtr<ID3D11Device> device;
    private ComPtr<ID3D11DeviceContext> deviceContext;
    private ComPtr<ID3D11Multithread> multithread;
    private bool requestProtection;
    private bool restoreProtection;
    private nint gameTextureId;
    private DXGI_FORMAT gameTextureFormat;
    private ImDrawDataPtr pendingGameDraw;
    private bool imguiContextCreated;
    private bool implotContextCreated;

    private int targetWidth;
    private int targetHeight;

    /// <summary>
    /// Initializes a new instance of the <see cref="Dx11Win32Backend"/> class.
    /// </summary>
    /// <param name="swapChain">The pointer to an instance of <see cref="IDXGISwapChain"/>. The reference is copied.</param>
    /// <param name="gameTexture">The game's render target when drawing before native Present.</param>
    /// <param name="requestProtection">Whether NvPresent owns the current chain.</param>
    /// <param name="gameTarget">Guards the live back buffer against resize while drawing or copying it.</param>
    public Dx11Win32Backend(
        IDXGISwapChain* swapChain,
        ID3D11Texture2D* gameTexture = null,
        bool requestProtection = false,
        (Lock Guard, Func<ComPtr<ID3D11Texture2D>> Acquire)? gameTarget = null)
    {
        try
        {
            this.swapChain = new(swapChain);
            this.gameTarget = gameTarget;
            var textureDesc = default(D3D11_TEXTURE2D_DESC);
            if (this.UsesGameTexture)
            {
                if (gameTexture == null || !TryDescribeGameTexture(gameTexture, out textureDesc))
                    throw new InvalidOperationException("The game back buffer is unavailable.");

                fixed (ID3D11Device** pp = &this.device.GetPinnableReference())
                    gameTexture->GetDevice(pp);
                if (this.device.IsEmpty())
                    throw new InvalidOperationException("The game back buffer has no device.");

                if (!this.TryCreateGameView(gameTexture, out var status))
                    throw new GameViewUnavailableException(status);

                this.gameTextureId = (nint)gameTexture;
                this.gameTextureFormat = textureDesc.Format;
            }
            else
            {
                this.swapChainPossiblyWrapped = new(swapChain);
                fixed (ComPtr<IDXGISwapChain>* ppSwapChain = &this.swapChain)
                    ReShadePeeler.PeelSwapChain(ppSwapChain);

                fixed (Guid* guid = &IID.IID_ID3D11Device)
                fixed (ID3D11Device** pp = &this.device.GetPinnableReference())
                    this.swapChain.Get()->GetDevice(guid, (void**)pp).ThrowOnError();
            }

            fixed (ID3D11DeviceContext** pp = &this.deviceContext.GetPinnableReference())
                this.device.Get()->GetImmediateContext(pp);

            using var buffer = default(ComPtr<ID3D11Resource>);
            if (this.UsesGameTexture)
            {
                this.requestProtection = requestProtection;
                _ = this.deviceContext.As(ref this.multithread);
                this.ApplyProtection();
            }
            else
            {
                fixed (Guid* guid = &IID.IID_ID3D11Resource)
                    this.swapChain.Get()->GetBuffer(0, guid, (void**)buffer.GetAddressOf()).ThrowOnError();
            }

            var desc = default(DXGI_SWAP_CHAIN_DESC);
            this.swapChain.Get()->GetDesc(&desc).ThrowOnError();
            this.targetWidth = (int)(this.UsesGameTexture ? textureDesc.Width : desc.BufferDesc.Width);
            this.targetHeight = (int)(this.UsesGameTexture ? textureDesc.Height : desc.BufferDesc.Height);
            this.WindowHandle = desc.OutputWindow;

            var ctx = ImGui.CreateContext();
            this.imguiContextCreated = true;
            ImGuizmo.SetImGuiContext(ctx);
            ImPlot.SetImGuiContext(ctx);
            ImPlot.CreateContext();
            this.implotContextCreated = true;

            ImGui.GetIO().ConfigFlags |= ImGuiConfigFlags.DockingEnable | ImGuiConfigFlags.ViewportsEnable;

            this.imguiRenderer = new(this.SwapChain, this.Device, this.DeviceContext, textureDesc.Format);
            this.imguiInput = new(this.WindowHandle);
        }
        catch
        {
            this.Dispose();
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

    /// <summary>Gets a value indicating whether the game owns the main viewport target.</summary>
    internal bool UsesGameTexture => this.gameTarget.HasValue;

    /// <summary>Gets a value indicating whether the game and detached viewports have stopped drawing.</summary>
    internal bool IsGameFrameSuspended => this.UsesGameTexture && this.gameTextureId == 0;

    /// <summary>Gets the guard that delays a worker resize until the game texture is released.</summary>
    internal Lock GameTargetLock => this.gameTarget!.Value.Guard;

    /// <summary>Gets a value indicating whether the main draw is awaiting a synchronous ReShade event.</summary>
    internal bool HasPendingGameDraw => !this.pendingGameDraw.IsNull;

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
    public void Render() => this.Render(deferGameDraw: false);

    /// <inheritdoc/>
    public void OnPreResize() => this.imguiRenderer.OnPreResize();

    /// <inheritdoc/>
    public void OnPostResize(int newWidth, int newHeight)
    {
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
        AreIUnknownEqual(this.swapChain.Get(), (IUnknown*)targetHandle)
        || AreIUnknownEqual(this.swapChainPossiblyWrapped.Get(), (IUnknown*)targetHandle);

    /// <inheritdoc/>
    public bool IsMainViewportFullScreen()
    {
        BOOL fullscreen;
        this.swapChain.Get()->GetFullscreenState(&fullscreen, null);
        return fullscreen;
    }

    /// <summary>Builds the UI and renders detached windows on the game thread.</summary>
    /// <param name="deferGameDraw">Leave the main draw for ReShade during this same native Present.</param>
    internal void Render(bool deferGameDraw)
    {
        this.imguiRenderer.OnNewFrame();
        this.NewRenderFrame?.Invoke();
        this.imguiInput.NewFrame(this.targetWidth, this.targetHeight);
        this.NewInputFrame?.Invoke();

        ImGui.NewFrame();
        ImGuizmo.BeginFrame();

        this.BuildUi?.Invoke();

        ImGui.Render();

        try
        {
            if (this.UsesGameTexture)
            {
                // ImGui owns these lists until NewFrame. The outer game call prevents reentry and
                // consumes or discards them before returning. Never carry a back buffer into Present.
                this.pendingGameDraw = ImGui.GetDrawData();
                if (!deferGameDraw)
                    this.DrawPendingGameFrame();
            }
            else
            {
                this.imguiRenderer.RenderDrawData(ImGui.GetDrawData());
            }
        }
        catch when (this.UsesGameTexture)
        {
            // A failed main draw skips all detached windows for this frame.
            var viewports = ImGui.GetPlatformIO().Viewports;
            for (var i = 1; i < viewports.Size; i++)
                Dx11Renderer.ReturnPendingBlurData(viewports[i].DrawData);
            throw;
        }
        finally
        {
            // A failed main draw must still complete the platform frame before the next NewFrame.
            ImGui.UpdatePlatformWindows();
        }

        ImGui.RenderPlatformWindowsDefault();
    }

    /// <summary>Consumes one prepared draw after validating the live game buffer.</summary>
    /// <param name="admission">For an event draw, the reservation to consume once the target is held.</param>
    /// <returns>Whether the main target and the reservation remained valid.</returns>
    internal bool DrawPendingGameFrame(ReShadeEventAdmission? admission = null)
    {
        if (!this.HasPendingGameDraw)
            return false;

        using var target = this.GameTargetLock.EnterScope();
        using var texture = this.AcquireGameTexture();
        using var guard = this.EnterGameDevice();
        if (texture.IsEmpty() || (admission != null && !admission.TryConsume()))
        {
            this.DiscardPendingGameFrame();
            return false;
        }

        var data = this.pendingGameDraw;
        this.pendingGameDraw = default;
        this.imguiRenderer.RenderGameTexture(data, texture.Get());
        return true;
    }

    /// <summary>Releases callback payloads when resize or a missed event prevents a main draw.</summary>
    internal void DiscardPendingGameFrame()
    {
        var data = this.pendingGameDraw;
        this.pendingGameDraw = default;
        Dx11Renderer.ReturnPendingBlurData(data);
    }

    /// <summary>Stops capturing input and the old back buffer until a compatible target returns.</summary>
    internal void SuspendGameFrame()
    {
        this.gameTextureId = 0;
        this.imguiInput.Suspend();
    }

    /// <summary>Acquires a short reference to the validated game back buffer for drawing or capture.</summary>
    /// <returns>An empty pointer if the game replaced the target during this frame.</returns>
    internal ComPtr<ID3D11Texture2D> AcquireGameTexture()
    {
        if (this.gameTextureId == 0)
            return default;

        var texture = this.gameTarget!.Value.Acquire();
        if ((nint)texture.Get() == this.gameTextureId)
            return texture;

        texture.Dispose();
        return default;
    }

    /// <summary>Checks the live game target before starting an ImGui frame, including after failed resize.</summary>
    /// <param name="chain">The current game swap chain.</param>
    /// <param name="texture">The current kernel back buffer.</param>
    /// <param name="requestProtection">Whether NvPresent participation has been confirmed for this chain.</param>
    /// <returns>Whether this backend can draw the current frame.</returns>
    internal bool PrepareGameFrame(IDXGISwapChain* chain, ID3D11Texture2D* texture, bool requestProtection)
    {
        this.requestProtection = requestProtection;
        if (chain == null || texture == null)
            return false;

        if (this.SwapChain != chain)
        {
            DXGI_SWAP_CHAIN_DESC chainDesc;
            if (chain->GetDesc(&chainDesc).FAILED || chainDesc.OutputWindow != this.WindowHandle)
                return false;
        }

        if (!TryDescribeGameTexture(texture, out var desc))
            return false;

        using var device = default(ComPtr<ID3D11Device>);
        texture->GetDevice(device.GetAddressOf());

        // Resize can reuse an address with a different format. A proxy can also change device identity.
        var changed = this.gameTextureId != (nint)texture || this.gameTextureFormat != desc.Format || this.SwapChain != chain;
        if ((changed || (device.Get() != this.Device && !AreIUnknownEqual(device.Get(), this.Device))) &&
            !this.TryCreateGameView(texture, out _))
            return false;

        using var current = this.gameTarget!.Value.Acquire();
        if (current.Get() != texture)
            return false;

        this.imguiRenderer.UpdateGameSwapChain(chain, desc.Format);
        if (this.SwapChain != chain)
        {
            this.swapChain.Reset();
            this.swapChain = new(chain);
        }

        this.ApplyProtection();
        this.gameTextureId = (nint)texture;
        this.gameTextureFormat = desc.Format;
        this.targetWidth = (int)desc.Width;
        this.targetHeight = (int)desc.Height;
        return true;
    }

    /// <summary>Enters the native guard for a direct game draw or viewport copy.</summary>
    /// <returns>A scope released before any native presentation.</returns>
    internal GameDeviceScope EnterGameDevice() => new(this);

    private static bool TryDescribeGameTexture(ID3D11Texture2D* texture, out D3D11_TEXTURE2D_DESC desc)
    {
        D3D11_TEXTURE2D_DESC value;
        texture->GetDesc(&value);
        desc = value;
        return desc.Width > 0 && desc.Height > 0 && desc.MipLevels == 1 && desc.ArraySize == 1 &&
               desc.SampleDesc.Count == 1 && desc.Format != DXGI_FORMAT.DXGI_FORMAT_UNKNOWN &&
               (desc.BindFlags & (uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET) != 0;
    }

    private static bool AreIUnknownEqual<T1, T2>(T1* punk1, T2* punk2)
        where T1 : unmanaged, IUnknown.Interface
        where T2 : unmanaged, IUnknown.Interface
    {
        // https://learn.microsoft.com/en-us/windows/win32/api/unknwn/nf-unknwn-iunknown-queryinterface(refiid_void)
        // For any given COM object (also known as a COM component), a specific query for the IUnknown interface on any
        // of the object's interfaces must always return the same pointer value.

        if (punk1 is null || punk2 is null)
            return false;

        fixed (Guid* iid = &IID.IID_IUnknown)
        {
            using var u1 = default(ComPtr<IUnknown>);
            if (punk1->QueryInterface(iid, (void**)u1.GetAddressOf()).FAILED)
                return false;

            using var u2 = default(ComPtr<IUnknown>);
            if (punk2->QueryInterface(iid, (void**)u2.GetAddressOf()).FAILED)
                return false;

            return u1.Get() == u2.Get();
        }
    }

    private bool TryCreateGameView(ID3D11Texture2D* texture, out HRESULT status)
    {
        using var view = default(ComPtr<ID3D11RenderTargetView>);
        status = this.Device->CreateRenderTargetView((ID3D11Resource*)texture, null, view.GetAddressOf());
        return status.SUCCEEDED && !view.IsEmpty();
    }

    private void ApplyProtection()
    {
        // Middleware can temporarily enable protection and restore it later. Only undo our own transition.
        if (this.requestProtection && !this.multithread.IsEmpty() && !this.multithread.Get()->SetMultithreadProtected(BOOL.TRUE))
            this.restoreProtection = true;
    }

    private void ReleaseUnmanagedResources()
    {
        if (this.device.IsEmpty())
        {
            this.swapChain.Reset();
            this.swapChainPossiblyWrapped.Reset();
            return;
        }

        this.DiscardPendingGameFrame();
        this.imguiRenderer?.Dispose();
        this.imguiInput?.Dispose();

        if (this.implotContextCreated)
            ImPlot.DestroyContext();
        if (this.imguiContextCreated)
            ImGui.DestroyContext();

        if (this.restoreProtection)
            this.multithread.Get()->SetMultithreadProtected(BOOL.FALSE);
        this.multithread.Reset();
        this.swapChain.Dispose();
        this.swapChainPossiblyWrapped.Dispose();
        this.deviceContext.Dispose();
        this.device.Dispose();
    }

    /// <summary>Protects changes to the game's immediate context.</summary>
    internal readonly ref struct GameDeviceScope
    {
        private readonly ID3D11Multithread* gate;

        /// <summary>Initializes a new instance of the <see cref="GameDeviceScope"/> struct.</summary>
        /// <param name="backend">The backend owning the context.</param>
        internal GameDeviceScope(Dx11Win32Backend backend)
        {
            this.gate = backend.multithread.Get();
            if (this.gate != null)
            {
                this.gate->Enter();
                backend.ApplyProtection();
            }
        }

        /// <summary>Leaves the native guard.</summary>
        public void Dispose()
        {
            if (this.gate != null)
                this.gate->Leave();
        }
    }

    /// <summary>The initial game texture could not supply a render target view.</summary>
    /// <param name="status">The result of creating the view.</param>
    internal sealed class GameViewUnavailableException(HRESULT status)
        : InvalidOperationException($"The game texture has no render target view (0x{status.Value:X8}).");
}
