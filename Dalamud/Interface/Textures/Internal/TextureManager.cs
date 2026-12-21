using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Configuration.Internal;
using Dalamud.Data;
using Dalamud.Game;
using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Textures.TextureWraps.Internal;
using Dalamud.IoC.Internal;
using Dalamud.Logging.Internal;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Services;
using Dalamud.Storage.Assets;
using Dalamud.Utility;
using Dalamud.Utility.TerraFxCom;

using Lumina.Data;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Tex.Buffers;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Interface.Textures.Internal;

/// <summary>Service responsible for loading and disposing ImGui texture wraps.</summary>
[ServiceManager.EarlyLoadedService]
[InherentDependency<DrawListTextureWrap.Renderer>] // One-shot draws need the renderer as soon as this service is published.
internal sealed partial class TextureManager
    : IInternalAsyncDisposableService,
      ITextureProvider,
      ITextureSubstitutionProvider,
      ITextureReadbackProvider
{
    private static readonly ModuleLog Log = ModuleLog.Create<TextureManager>();

    [ServiceManager.ServiceDependency]
    private readonly Dalamud dalamud = Service<Dalamud>.Get();

    [ServiceManager.ServiceDependency]
    private readonly DalamudConfiguration dalamudConfiguration = Service<DalamudConfiguration>.Get();

    [ServiceManager.ServiceDependency]
    private readonly DataManager dataManager = Service<DataManager>.Get();

    [ServiceManager.ServiceDependency]
    private readonly Framework framework = Service<Framework>.Get();

    [ServiceManager.ServiceDependency]
    private readonly GameLifecycle gameLifecycle = Service<GameLifecycle>.Get();

    [ServiceManager.ServiceDependency]
    private readonly InterfaceManager interfaceManager = Service<InterfaceManager>.Get();

    private readonly CancellationTokenSource disposeCts = new();
    private TaskCompletionSource? renderDrained;
    private int activeRenderOperations;

    private DynamicPriorityQueueLoader? dynamicPriorityTextureLoader;
    private SharedTextureManager? sharedTextureManager;
    private WicManager? wicManager;
    private ComPtr<ID3D11Device> device;

    [ServiceManager.ServiceConstructor]
    private unsafe TextureManager(InterfaceManager.InterfaceManagerWithScene withScene)
    {
        using var failsafe = new DisposeSafety.ScopedFinalizer();
        this.ViewportUpdates = new(this.framework.GetTaskFactory(), this.interfaceManager.RenderQueueShutdown);
        this.device = new((ID3D11Device*)withScene.Manager.Backend!.DeviceHandle);
        failsafe.Add(this.ReleaseUnmanagedResources);
        failsafe.Add(this.dynamicPriorityTextureLoader = new(Math.Max(1, Environment.ProcessorCount - 1)));
        failsafe.Add(this.sharedTextureManager = new(this));
        failsafe.Add(this.wicManager = new(this));
        failsafe.Add(this.simpleDrawer = new());
        this.framework.Update += this.BlameTrackerUpdate;
        failsafe.Add(() => this.framework.Update -= this.BlameTrackerUpdate);
        this.simpleDrawer.Setup(this.device.Get());

        failsafe.Cancel();
    }

    /// <summary>Finalizes an instance of the <see cref="TextureManager"/> class.</summary>
    ~TextureManager() => this.ReleaseUnmanagedResources();

    /// <summary>Gets the dynamic-priority queue texture loader.</summary>
    public DynamicPriorityQueueLoader DynamicPriorityTextureLoader
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => this.dynamicPriorityTextureLoader ?? throw new ObjectDisposedException(nameof(TextureManager));
    }

    /// <summary>Gets a simpler drawer.</summary>
    public SimpleDrawerImpl SimpleDrawer
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => this.simpleDrawer ?? throw new ObjectDisposedException(nameof(TextureManager));
    }

    /// <summary>Gets the shared texture manager.</summary>
    public SharedTextureManager Shared
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => this.sharedTextureManager ?? throw new ObjectDisposedException(nameof(TextureManager));
    }

    /// <summary>Gets the WIC manager.</summary>
    public WicManager Wic
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => this.wicManager ?? throw new ObjectDisposedException(nameof(TextureManager));
    }

    /// <summary>Gets the shared framework wakeup for published automatic viewport captures.</summary>
    internal ViewportTextureWrap.UpdateQueue ViewportUpdates { get; }

    /// <inheritdoc/>
    async Task IInternalAsyncDisposableService.DisposeServiceAsync()
    {
        lock (this.disposeCts)
        {
            if (this.renderDrained is not null)
                return;

            this.renderDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (this.activeRenderOperations == 0)
                this.renderDrained.SetResult();
        }

        // A loader worker can be waiting on the last missed Present. Stop both queues before
        // joining workers and let already admitted draws restore their caller's state.
        this.interfaceManager.CloseRenderQueues();
        this.disposeCts.Cancel();
        this.framework.Update -= this.BlameTrackerUpdate;
        this.BlameTracker.Close();

        if (Interlocked.Exchange(ref this.dynamicPriorityTextureLoader, null) is { } loader)
            await Task.Run(loader.Dispose).ConfigureAwait(false);
        await this.interfaceManager.OptionalRenderQueue.Drained.ConfigureAwait(false);
        await this.renderDrained.Task.ConfigureAwait(false);
        Interlocked.Exchange(ref this.simpleDrawer, null)?.Dispose();
        Interlocked.Exchange(ref this.sharedTextureManager, null)?.Dispose();
        Interlocked.Exchange(ref this.wicManager, null)?.Dispose();
        this.ReleaseUnmanagedResources();
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc/>
    public Task<IDalamudTextureWrap> CreateFromImageAsync(
        ReadOnlyMemory<byte> bytes,
        string? debugName = null,
        CancellationToken cancellationToken = default) =>
        this.DynamicPriorityTextureLoader.LoadAsync(
            null,
            ct => Task.Run(
                () =>
                    this.BlameSetName(
                        this.NoThrottleCreateFromImage(bytes.ToArray(), ct),
                        debugName ??
                        $"{nameof(this.CreateFromImageAsync)}({bytes.Length:n0}b)"),
                ct),
            cancellationToken);

    /// <inheritdoc/>
    public Task<IDalamudTextureWrap> CreateFromImageAsync(
        Stream stream,
        bool leaveOpen = false,
        string? debugName = null,
        CancellationToken cancellationToken = default) =>
        this.LoadStreamAsync(
            stream,
            leaveOpen,
            async ct =>
            {
                await using var ms = stream.CanSeek ? new MemoryStream((int)stream.Length) : new();
                await stream.CopyToAsync(ms, ct).ConfigureAwait(false);
                return this.BlameSetName(
                    this.NoThrottleCreateFromImage(ms.GetBuffer(), ct),
                    debugName ??
                    $"{nameof(this.CreateFromImageAsync)}(stream)");
            },
            cancellationToken);

    /// <inheritdoc/>
    // It probably doesn't make sense to throttle this, as it copies the passed bytes to GPU without any transformation.
    public IDalamudTextureWrap CreateFromRaw(
        RawImageSpecification specs,
        ReadOnlySpan<byte> bytes,
        string? debugName = null) =>
        this.BlameSetName(
            this.NoThrottleCreateFromRaw(specs, bytes),
            debugName ?? $"{nameof(this.CreateFromRaw)}({specs}, {bytes.Length:n0})");

    /// <inheritdoc/>
    public Task<IDalamudTextureWrap> CreateFromRawAsync(
        RawImageSpecification specs,
        ReadOnlyMemory<byte> bytes,
        string? debugName = null,
        CancellationToken cancellationToken = default) =>
        this.DynamicPriorityTextureLoader.LoadAsync(
            null,
            _ => Task.FromResult(
                this.BlameSetName(
                    this.NoThrottleCreateFromRaw(specs, bytes.Span),
                    debugName ??
                    $"{nameof(this.CreateFromRawAsync)}({specs}, {bytes.Length:n0})")),
            cancellationToken);

    /// <inheritdoc/>
    public Task<IDalamudTextureWrap> CreateFromRawAsync(
        RawImageSpecification specs,
        Stream stream,
        bool leaveOpen = false,
        string? debugName = null,
        CancellationToken cancellationToken = default) =>
        this.LoadStreamAsync(
            stream,
            leaveOpen,
            async ct =>
            {
                await using var ms = stream.CanSeek ? new MemoryStream((int)stream.Length) : new();
                await stream.CopyToAsync(ms, ct).ConfigureAwait(false);
                return this.BlameSetName(
                    this.NoThrottleCreateFromRaw(specs, ms.GetBuffer().AsSpan(0, (int)ms.Length)),
                    debugName ??
                    $"{nameof(this.CreateFromRawAsync)}({specs}, stream)");
            },
            cancellationToken);

    /// <inheritdoc/>
    // Step runs Draw before presentation queues drain; loader workers may be waiting on those queues.
    // Synchronous creation must progress independently of loader availability.
    public IDalamudTextureWrap CreateFromTexFile(TexFile file) =>
        this.BlameSetName(
            this.NoThrottleCreateFromTexFile(file.Header, file.TextureBuffer),
            $"{nameof(this.CreateFromTexFile)}({nameof(file)})");

    /// <inheritdoc/>
    public Task<IDalamudTextureWrap> CreateFromTexFileAsync(
        TexFile file,
        string? debugName = null,
        CancellationToken cancellationToken = default)
    {
        return this.DynamicPriorityTextureLoader.LoadAsync(
            null,
            _ => Task.FromResult(
                this.BlameSetName(
                    this.NoThrottleCreateFromTexFile(file.Header, file.TextureBuffer),
                    debugName ?? $"{nameof(this.CreateFromTexFile)}({ForceNullable(file.FilePath)?.Path})")),
            cancellationToken);

        static T? ForceNullable<T>(T s) => s;
    }

    /// <inheritdoc/>
    public unsafe IDalamudTextureWrap CreateEmpty(
        RawImageSpecification specs,
        bool cpuRead,
        bool cpuWrite,
        string? debugName = null)
    {
        if (cpuRead && cpuWrite)
            throw new ArgumentException("cpuRead and cpuWrite cannot be set at the same time.");

        this.CheckRenderDevice();
        var cpuaf = default(D3D11_CPU_ACCESS_FLAG);
        if (cpuRead)
            cpuaf |= D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
        if (cpuWrite)
            cpuaf |= D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE;

        D3D11_USAGE usage;
        if (cpuRead)
            usage = D3D11_USAGE.D3D11_USAGE_STAGING;
        else if (cpuWrite)
            usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC;
        else
            usage = D3D11_USAGE.D3D11_USAGE_DEFAULT;

        using var texture = this.device.CreateTexture2D(
            new()
            {
                Width = (uint)specs.Width,
                Height = (uint)specs.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = specs.Format,
                SampleDesc = new(1, 0),
                Usage = usage,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
                CPUAccessFlags = (uint)cpuaf,
                MiscFlags = 0,
            });
        using var view = this.device.CreateShaderResourceView(
            texture,
            new(texture, D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D));

        var wrap = new UnknownTextureWrap((IUnknown*)view.Get(), specs.Width, specs.Height, true);
        this.BlameSetName(wrap, debugName ?? $"{nameof(this.CreateEmpty)}({specs})");
        return wrap;
    }

    /// <inheritdoc/>
    public IDrawListTextureWrap CreateDrawListTexture(string? debugName = null) => this.CreateDrawListTexture(null, debugName);

    /// <summary><inheritdoc cref="CreateDrawListTexture(string?)" path="/summary"/></summary>
    /// <param name="plugin">Plugin that created the draw list.</param>
    /// <param name="debugName"><inheritdoc cref="CreateDrawListTexture(string?)" path="/param[name=debugName]"/></param>
    /// <returns><inheritdoc cref="CreateDrawListTexture(string?)" path="/returns"/></returns>
    public IDrawListTextureWrap CreateDrawListTexture(LocalPlugin? plugin, string? debugName = null)
    {
        this.CheckRenderDevice();
        return new DrawListTextureWrap(
            new(this.device),
            this,
            Service<DalamudAssetManager>.Get().Empty4X4,
            plugin,
            debugName ?? $"{nameof(this.CreateDrawListTexture)}");
    }

    /// <inheritdoc/>
    bool ITextureProvider.IsDxgiFormatSupported(int dxgiFormat) =>
        this.IsDxgiFormatSupported((DXGI_FORMAT)dxgiFormat);

    /// <inheritdoc cref="ITextureProvider.IsDxgiFormatSupported"/>
    public unsafe bool IsDxgiFormatSupported(DXGI_FORMAT dxgiFormat)
    {
        D3D11_FORMAT_SUPPORT supported;
        if (this.device.Get()->CheckFormatSupport(dxgiFormat, (uint*)&supported).FAILED)
            return false;

        const D3D11_FORMAT_SUPPORT required = D3D11_FORMAT_SUPPORT.D3D11_FORMAT_SUPPORT_TEXTURE2D;
        return (supported & required) == required;
    }

    /// <summary>Gets the failure for a texture operation after rendering permanently stops.</summary>
    /// <param name="backend">The published rendering backend.</param>
    /// <returns>The terminal error, or null if the operation may proceed.</returns>
    internal static InvalidOperationException? GetRenderDeviceError(IImGuiBackend? backend) => backend switch
    {
        { IsDeviceLost: true } => new("The texture rendering device was lost."),
        { IsTargetIncompatible: true } => new("The current target is incompatible with the texture rendering device."),
        { IsRenderingTerminated: true } => new("The renderer stopped after an interrupted frame."),
        _ => null,
    };

    /// <summary>Rejects work on a lost device or one that can no longer render to the game target.</summary>
    internal void CheckRenderDevice()
    {
        if (GetRenderDeviceError(this.interfaceManager.Backend) is { } error)
            throw error;
    }

    /// <summary>Retains the device and drawer for one synchronous operation, including conversion setup.</summary>
    /// <param name="cancellationToken">The request's cancellation token.</param>
    /// <returns>A scope to release before waiting for presentation.</returns>
    internal RenderOperation EnterRenderOperation(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        this.CheckRenderDevice();
        lock (this.disposeCts)
        {
            this.interfaceManager.RenderQueueShutdown.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(this.renderDrained is not null, this);
            this.activeRenderOperations++;
            return new(this);
        }
    }

    /// <summary>Applies the backend's policy and checks the offscreen device under its native guard.</summary>
    /// <param name="device">The device used by the offscreen target.</param>
    /// <returns>The backend owning this device, if any, for reporting subsequent failures.</returns>
    internal unsafe Dx11Win32Backend? CheckOffscreenDevice(ID3D11Device* device)
    {
        var backend = this.ApplyTextureDeviceProtection(device);
        var reason = device->GetDeviceRemovedReason();
        if (reason.FAILED)
            backend?.ReportDeviceFailure((int)reason);

        reason.ThrowOnError();
        return backend;
    }

    /// <inheritdoc cref="ITextureProvider.CreateFromRaw"/>
    internal unsafe IDalamudTextureWrap NoThrottleCreateFromRaw(
        RawImageSpecification specs,
        ReadOnlySpan<byte> bytes)
    {
        this.CheckRenderDevice();
        var texd = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)specs.Width,
            Height = (uint)specs.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = specs.Format,
            SampleDesc = new(1, 0),
            Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            CPUAccessFlags = 0,
            MiscFlags = 0,
        };
        using var texture = default(ComPtr<ID3D11Texture2D>);
        fixed (void* dataPtr = bytes)
        {
            var subrdata = new D3D11_SUBRESOURCE_DATA { pSysMem = dataPtr, SysMemPitch = (uint)specs.Pitch };
            this.device.Get()->CreateTexture2D(&texd, &subrdata, texture.GetAddressOf()).ThrowOnError();
        }

        var viewDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = texd.Format,
            ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D,
            Texture2D = new() { MipLevels = texd.MipLevels },
        };
        using var view = default(ComPtr<ID3D11ShaderResourceView>);
        this.device.Get()->CreateShaderResourceView((ID3D11Resource*)texture.Get(), &viewDesc, view.GetAddressOf())
            .ThrowOnError();

        var wrap = new UnknownTextureWrap((IUnknown*)view.Get(), specs.Width, specs.Height, true);
        this.BlameSetName(wrap, $"{nameof(this.NoThrottleCreateFromRaw)}({specs}, {bytes.Length:n0})");
        return wrap;
    }

    /// <summary>Creates a texture from the given <see cref="TexFile"/> without using the load throttler.</summary>
    /// <param name="header">Header of a <c>.tex</c> file.</param>
    /// <param name="buffer">Texture buffer.</param>
    /// <returns>The loaded texture.</returns>
    internal IDalamudTextureWrap NoThrottleCreateFromTexFile(TexFile.TexHeader header, TextureBuffer buffer)
    {
        ObjectDisposedException.ThrowIf(this.disposeCts.IsCancellationRequested, this);

        var (dxgiFormat, conversion) = TexFile.GetDxgiFormatFromTextureFormat(header.Format, false);
        if (conversion != TexFile.DxgiFormatConversion.NoConversion ||
            !this.IsDxgiFormatSupported((DXGI_FORMAT)dxgiFormat))
        {
            dxgiFormat = (int)DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;
            buffer = buffer.Filter(0, 0, TexFile.TextureFormat.B8G8R8A8);
        }

        var wrap = this.NoThrottleCreateFromRaw(new(buffer.Width, buffer.Height, dxgiFormat), buffer.RawData);
        this.BlameSetName(wrap, $"{nameof(this.NoThrottleCreateFromTexFile)}({header.Width} x {header.Height})");
        return wrap;
    }

    /// <summary>Creates a texture from the given <paramref name="fileBytes"/>, trying to interpret it as a
    /// <see cref="TexFile"/>.</summary>
    /// <param name="fileBytes">The file bytes.</param>
    /// <returns>The loaded texture.</returns>
    internal unsafe IDalamudTextureWrap NoThrottleCreateFromTexFile(ReadOnlySpan<byte> fileBytes)
    {
        ObjectDisposedException.ThrowIf(this.disposeCts.IsCancellationRequested, this);

        if (!TexFileExtensions.IsPossiblyTexFile2D(fileBytes))
            throw new InvalidDataException("The file is not a TexFile.");

        TexFile.TexHeader header;
        TextureBuffer buffer;
        fixed (byte* p = fileBytes)
        {
            var lbr = new LuminaBinaryReader(new UnmanagedMemoryStream(p, fileBytes.Length));
            header = lbr.ReadStructure<TexFile.TexHeader>();
            buffer = TextureBuffer.FromStream(header, lbr);
        }

        var wrap = this.NoThrottleCreateFromTexFile(header, buffer);
        this.BlameSetName(wrap, $"{nameof(this.NoThrottleCreateFromTexFile)}({fileBytes.Length:n0})");
        return wrap;
    }

    private void ReleaseUnmanagedResources() => this.device.Reset();

    // Middleware may restore protection before the pre-render queue runs. Apply our policy
    // after entering the device guard, leaving unrelated plugin devices untouched.
    private unsafe Dx11Win32Backend? ApplyTextureDeviceProtection(ID3D11Device* device, ID3D11Multithread* gate = null)
    {
        if (this.interfaceManager.Backend is not Dx11Win32Backend backend ||
            (backend.Device != device && !backend.UsesMultithreadGuard(gate)))
            return null;

        backend.ApplyMultithreadProtection();
        return backend;
    }

    private Task<IDalamudTextureWrap> LoadStreamAsync(
        Stream stream,
        bool leaveOpen,
        Func<CancellationToken, Task<IDalamudTextureWrap>> load,
        CancellationToken cancellationToken)
    {
        // The loader owns the stream even on rejection, but shutdown may already have detached it.
        if (this.dynamicPriorityTextureLoader is { } loader)
            return loader.LoadAsync(null, load, cancellationToken, leaveOpen ? null : stream);

        if (!leaveOpen)
            ReleaseConversionInput(stream);
        return Task.FromException<IDalamudTextureWrap>(new ObjectDisposedException(nameof(TextureManager)));
    }

    private Task RunDuringPresent(Action action, CancellationToken cancellationToken = default) =>
        this.RunDuringPresent(() =>
        {
            action();
            return true;
        }, cancellationToken);

    private async Task<T> RunDuringPresent<T>(Func<T> func, CancellationToken cancellationToken = default)
    {
        if (this.interfaceManager.IsCurrentThreadInPresent)
            return Execute();

        this.CheckRenderDevice();
        return await this.interfaceManager.RunBeforeImGuiRender(Execute, cancellationToken).ConfigureAwait(false);

        T Execute()
        {
            using var operation = this.EnterRenderOperation(cancellationToken);
            try
            {
                return func();
            }
            catch (Exception error)
            {
                // The queue reports exceptions to the caller. Confirm device loss here so
                // subsequent requests in this same frame see the renderer's terminal state.
                if (this.interfaceManager.Backend is Dx11Win32Backend backend)
                    backend.CheckDeviceFailure(error.HResult);
                throw;
            }
        }
    }

    /// <summary>Protects active texture work without holding an admission lock across GPU calls.</summary>
    internal readonly ref struct RenderOperation(TextureManager owner)
    {
        /// <summary>Releases the resources for shutdown after the last operation returns.</summary>
        public void Dispose()
        {
            lock (owner.disposeCts)
            {
                if (--owner.activeRenderOperations == 0)
                    owner.renderDrained?.SetResult();
            }
        }
    }
}
