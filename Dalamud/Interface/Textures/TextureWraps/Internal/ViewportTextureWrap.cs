using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Game;
using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.ImGuiBackend.Helpers.D3D11;
using Dalamud.Interface.ImGuiBackend.Renderers;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Textures.Internal;
using Dalamud.Logging.Internal;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Storage.Assets;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using NotSupportedException = System.NotSupportedException;

namespace Dalamud.Interface.Textures.TextureWraps.Internal;

/// <summary>Owns a texture containing a copy of an ImGui viewport's back buffer.</summary>
internal sealed partial class ViewportTextureWrap : IDalamudTextureWrap, IDeferredDisposable
{
    private static readonly ModuleLog Log = ModuleLog.Create<ViewportTextureWrap>();

    private readonly ImGuiViewportTextureArgs args;
    private readonly string? debugName;
    private readonly LocalPlugin? ownerPlugin;
    private readonly CancellationToken cancellationToken;
    private readonly CancellationToken renderQueueShutdown;
    private readonly CancellationTokenRegistration callerCancellation;
    private readonly CancellationTokenRegistration shutdownCancellation;
    private readonly TaskCompletionSource<IDalamudTextureWrap> firstUpdateTaskCompletionSource =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly Lock viewLock = new();
    private D3D11_TEXTURE2D_DESC desc;
    private ComPtr<ID3D11Texture2D> tex;
    private ComPtr<ID3D11ShaderResourceView> srv;
    private ComPtr<ID3D11RenderTargetView> rtv;

    private volatile bool registered;
    private volatile bool updatesStopped;
    private volatile UpdateQueue? updateQueue;
    private LinkedListNode<ViewportTextureWrap>? updateNode;
    private int disposed;

    /// <summary>Initializes a new instance of the <see cref="ViewportTextureWrap"/> class.</summary>
    /// <param name="args">The arguments for creating a texture.</param>
    /// <param name="debugName">Name for debug display purposes.</param>
    /// <param name="ownerPlugin">The owner plugin.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="renderQueueShutdown">Cancels pending captures even when there are no further framework ticks.</param>
    public ViewportTextureWrap(
        ImGuiViewportTextureArgs args, string? debugName, LocalPlugin? ownerPlugin, CancellationToken cancellationToken,
        CancellationToken renderQueueShutdown = default)
    {
        this.args = args;
        this.debugName = debugName;
        this.ownerPlugin = ownerPlugin;
        this.cancellationToken = cancellationToken;
        this.renderQueueShutdown = renderQueueShutdown;

        this.callerCancellation = cancellationToken.UnsafeRegister(Cancel, this);
        this.shutdownCancellation = renderQueueShutdown.UnsafeRegister(Cancel, this);
        this.registered = true;
        // Registration can invoke Cancel before both handles are available.
        if (this.FirstUpdateTask.IsCanceled)
            this.StopScheduling();

        static void Cancel(object? state, CancellationToken token)
        {
            // The presentation callback owns any in-flight resources until it leaves the graphics locks.
            var wrap = (ViewportTextureWrap)state!;
            wrap.firstUpdateTaskCompletionSource.TrySetCanceled(token);
            if (wrap.registered)
                wrap.StopScheduling();
        }
    }

    /// <summary>Finalizes an instance of the <see cref="ViewportTextureWrap"/> class.</summary>
    ~ViewportTextureWrap() => this.Release(defer: false);

    /// <inheritdoc/>
    public unsafe ImTextureID Handle
    {
        get
        {
            var t = (nint)this.srv.Get();
            return t == nint.Zero ? Service<DalamudAssetManager>.Get().Empty4X4.Handle : new ImTextureID(t);
        }
    }

    /// <inheritdoc/>
    public int Width => (int)this.desc.Width;

    /// <inheritdoc/>
    public int Height => (int)this.desc.Height;

    /// <summary>Gets the task for the initial viewport capture.</summary>
    public Task<IDalamudTextureWrap> FirstUpdateTask => this.firstUpdateTaskCompletionSource.Task;

    private bool StopRequested => this.updatesStopped || this.cancellationToken.IsCancellationRequested ||
                                  this.renderQueueShutdown.IsCancellationRequested;

    /// <inheritdoc/>
    public unsafe IDalamudTextureWrap CreateWrapSharingLowLevelResource()
    {
        lock (this.viewLock)
            return new UnknownTextureWrap((IUnknown*)this.srv.Get(), this.Width, this.Height, true);
    }

    /// <summary>Schedules a viewport copy before or after a subsequent render through the framework queue.</summary>
    public void QueueUpdate()
    {
        if (this.StopRequested)
            return;

        try
        {
            if (this.updateQueue is { } queue)
                queue.Enqueue(this);
            else
                Service<Framework>.Get().RunOnTick(this.QueueCopy, cancellationToken: this.cancellationToken);
        }
        catch (Exception e)
        {
            this.StopUpdates(e);
        }
    }

    /// <summary>Queues the texture for disposal through <see cref="InterfaceManager.DeferUntilFrameRetired"/>.</summary>
    public void Dispose()
    {
        this.Release(defer: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Releases the wrapped D3D resources.</summary>
    void IDeferredDisposable.RealDispose()
    {
        _ = this.FirstUpdateTask.Exception;
        using var oldSrv = default(ComPtr<ID3D11ShaderResourceView>);
        using var oldRtv = default(ComPtr<ID3D11RenderTargetView>);
        using var oldTex = default(ComPtr<ID3D11Texture2D>);
        lock (this.viewLock)
        {
            oldSrv.Swap(ref this.srv);
            oldRtv.Swap(ref this.rtv);
            oldTex.Swap(ref this.tex);
        }
    }

    private void QueueCopy()
    {
        if (this.StopRequested)
            return;

        try
        {
            var manager = Service<InterfaceManager>.Get();
            if (TextureManager.GetRenderDeviceError(manager.Backend) is { } error)
                this.StopUpdates(error);
            else if (this.args.TakeBeforeImGuiRender)
                manager.RunBeforeImGuiRender(this.Update, this.cancellationToken);
            else
                manager.RunAfterImGuiRender(this.Update, this.cancellationToken);
        }
        catch (Exception e)
        {
            this.StopUpdates(e);
        }
    }

    /// <summary>Copies the viewport during a serialized presentation callback.</summary>
    private void Update()
    {
        if (this.StopRequested)
            return;

        try
        {
            var backend = Service<InterfaceManager>.Get().Backend
                          ?? throw new InvalidOperationException("The ImGui backend is not available.");
            var manager = Service<TextureManager>.GetNullable()
                          ?? throw new InvalidOperationException("The texture manager is not available.");
            using var operation = manager.EnterRenderOperation(this.cancellationToken);
            var textureChanged = false;
            if (!backend.TryReadViewportBackBuffer(this.args.ViewportId, handle => textureChanged = this.UpdateFromBackBuffer(handle, backend)))
            {
                if (TextureManager.GetRenderDeviceError(backend) is { } error)
                    throw error;

                // Retry suspended captures even when automatic updates are disabled.
                this.QueueUpdate();
                return;
            }

            // Keep tracking locks and task completion outside the backend graphics locks.
            this.cancellationToken.ThrowIfCancellationRequested();
            this.renderQueueShutdown.ThrowIfCancellationRequested();
            if (textureChanged)
            {
                manager.Blame(this, this.ownerPlugin);
                manager.BlameSetName(
                    this,
                    this.debugName ?? $"{nameof(ViewportTextureWrap)}({this.args})");
            }

            if (!this.FirstUpdateTask.IsCompletedSuccessfully)
            {
                // Cancellation and publication compete for the same task. A successful handoff
                // transfers ownership to the caller for the rest of the automatic updates.
                this.cancellationToken.ThrowIfCancellationRequested();
                this.renderQueueShutdown.ThrowIfCancellationRequested();
                if (!this.firstUpdateTaskCompletionSource.TrySetResult(this))
                {
                    this.Release(defer: false);
                    return;
                }

                if (!this.args.AutoUpdate)
                {
                    this.StopScheduling();
                    return;
                }

                this.updateNode = new(this);
                this.updateQueue = manager.ViewportUpdates;
            }

            this.QueueUpdate();
        }
        catch (Exception e)
        {
            this.StopUpdates(e);
        }
    }

    private void StopScheduling()
    {
        this.updatesStopped = true;
        this.updateQueue?.Remove(this);
        this.callerCancellation.Unregister();
        this.shutdownCancellation.Unregister();
    }

    private void StopUpdates(Exception error)
    {
        this.StopScheduling();
        if (this.FirstUpdateTask.IsCompletedSuccessfully)
        {
            if (!this.renderQueueShutdown.IsCancellationRequested &&
                (error is not OperationCanceledException || !this.cancellationToken.IsCancellationRequested))
                Log.Warning(error, "Stopped automatic capture of viewport {ViewportId}", this.args.ViewportId);
            return;
        }

        if (this.cancellationToken.IsCancellationRequested)
            this.firstUpdateTaskCompletionSource.TrySetCanceled(this.cancellationToken);
        else if (this.renderQueueShutdown.IsCancellationRequested)
            this.firstUpdateTaskCompletionSource.TrySetCanceled(this.renderQueueShutdown);
        else
            this.firstUpdateTaskCompletionSource.TrySetException(error);

        // No snapshot can borrow an unpublished texture. Release it after the copy unwinds
        // even when no further frame will be available for retirement.
        this.Release(defer: false);
    }

    /// <summary>Copies a borrowed back buffer under the backend's graphics and snapshot locks.</summary>
    /// <param name="backBufferHandle">The texture pointer, valid only during this callback.</param>
    /// <param name="backend">The backend holding the graphics guards for this copy.</param>
    /// <returns>Whether the destination texture was replaced.</returns>
    private unsafe bool UpdateFromBackBuffer(nint backBufferHandle, IImGuiBackend backend)
    {
        var backBuffer = (ID3D11Texture2D*)backBufferHandle;
        D3D11_TEXTURE2D_DESC newDesc;
        backBuffer->GetDesc(&newDesc);

        if (newDesc.SampleDesc.Count > 1)
            throw new NotSupportedException("Multisampling is not expected");

        // The game backend verified this texture on its retained device. A wrapper's GetDevice
        // may expose another proxy whose context differs from the one holding the device guard.
        using var device = backend is Dx11Win32Backend { IsGameBackend: true }
                               ? new ComPtr<ID3D11Device>((ID3D11Device*)backend.DeviceHandle)
                               : default;
        if (device.IsEmpty())
            backBuffer->GetDevice(device.GetAddressOf());
        if (device.IsEmpty())
            throw new InvalidOperationException("The viewport texture has no device.");

        using var context = default(ComPtr<ID3D11DeviceContext>);
        device.Get()->GetImmediateContext(context.GetAddressOf());

        var copyBox = new D3D11_BOX
        {
            left = (uint)MathF.Round(newDesc.Width * this.args.Uv0.X),
            top = (uint)MathF.Round(newDesc.Height * this.args.Uv0.Y),
            right = (uint)MathF.Round(newDesc.Width * this.args.Uv1Effective.X),
            bottom = (uint)MathF.Round(newDesc.Height * this.args.Uv1Effective.Y),
            front = 0,
            back = 1,
        };

        var textureChanged = this.desc.Width != copyBox.right - copyBox.left
                             || this.desc.Height != copyBox.bottom - copyBox.top
                             || this.desc.Format != newDesc.Format;
        if (textureChanged)
        {
            var texDesc = new D3D11_TEXTURE2D_DESC
            {
                Width = copyBox.right - copyBox.left,
                Height = copyBox.bottom - copyBox.top,
                MipLevels = 1,
                ArraySize = 1,
                Format = newDesc.Format,
                SampleDesc = new(1, 0),
                Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE |
                                   D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET),
                CPUAccessFlags = 0u,
                MiscFlags = 0u,
            };

            using var texTemp = default(ComPtr<ID3D11Texture2D>);
            device.Get()->CreateTexture2D(&texDesc, null, texTemp.GetAddressOf()).ThrowOnError();

            var rtvDesc = new D3D11_RENDER_TARGET_VIEW_DESC(
                texTemp,
                D3D11_RTV_DIMENSION.D3D11_RTV_DIMENSION_TEXTURE2D);
            using var rtvTemp = default(ComPtr<ID3D11RenderTargetView>);
            device.Get()->CreateRenderTargetView(
                (ID3D11Resource*)texTemp.Get(),
                &rtvDesc,
                rtvTemp.GetAddressOf()).ThrowOnError();

            var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC(
                texTemp,
                D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D);
            using var srvTemp = default(ComPtr<ID3D11ShaderResourceView>);
            device.Get()->CreateShaderResourceView(
                    (ID3D11Resource*)texTemp.Get(),
                    &srvDesc,
                    srvTemp.GetAddressOf())
                .ThrowOnError();

            lock (this.viewLock)
            {
                this.desc = texDesc;
                srvTemp.Swap(ref this.srv);
                rtvTemp.Swap(ref this.rtv);
                texTemp.Swap(ref this.tex);
            }

            if (!srvTemp.IsEmpty() && Service<InterfaceManager>.GetNullable(ExceptionPropagationMode.None) is { } manager)
            {
                // Retain replaced resources until snapshots stop borrowing the old SRV.
                var retiredSrv = srvTemp;
                var retiredRtv = rtvTemp;
                var retiredTex = texTemp;
                srvTemp.Detach();
                rtvTemp.Detach();
                texTemp.Detach();
                manager.DeferUntilFrameRetired(
                    () =>
                    {
                        retiredSrv.Dispose();
                        retiredRtv.Dispose();
                        retiredTex.Dispose();
                    });
            }
        }

        using var copy = FrameTimingDetail.Begin(DetailPhase.ViewportCopy, DetailGroup.Readback, target: this.args.ViewportId);
        using (new D3D11PredicationScope(context.Get()))
        using (copy.Id != 0 && backend.Renderer is Dx11Renderer renderer ? renderer.BeginViewportCopy(context.Get(), copy) : default)
        {
            context.Get()->CopySubresourceRegion(
                (ID3D11Resource*)this.tex.Get(),
                0,
                0,
                0,
                0,
                (ID3D11Resource*)backBuffer,
                0,
                &copyBox);
        }

        copy.End(value: textureChanged ? 1 : 0);

        if (!this.args.KeepTransparency)
        {
            // TryReadViewportBackBuffer already owns the device guard for this context.
            var drawer = Service<TextureManager>.Get().SimpleDrawer;
            var graphics = drawer.GetGraphicsContext(device.Get(), context.Get());
            using var backup = graphics.Backup();
            var rtvLocal = this.rtv.Get();
            context.Get()->OMSetRenderTargets(1u, &rtvLocal, null);
            if (!drawer.StripAlpha(context.Get()))
                throw new InvalidOperationException("Could not make the viewport copy opaque.");
        }

        return textureChanged;
    }

    private void Release(bool defer)
    {
        if (Interlocked.Exchange(ref this.disposed, 1) != 0)
            return;

        this.StopScheduling();
        if (defer && Service<InterfaceManager>.GetNullable(ExceptionPropagationMode.None) is { } manager)
            manager.EnqueueDeferredDispose(this);
        else
            ((IDeferredDisposable)this).RealDispose();
    }
}
