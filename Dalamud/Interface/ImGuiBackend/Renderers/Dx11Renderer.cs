using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Game;
using Dalamud.Interface.ImGuiBackend.Helpers;
using Dalamud.Interface.ImGuiBackend.Helpers.D3D11;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Textures.TextureWraps.Internal;
using Dalamud.Interface.Utility;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using static TerraFX.Interop.Windows.Windows;

namespace Dalamud.Interface.ImGuiBackend.Renderers;

/// <summary>
/// Deals with rendering ImGui using DirectX 11.
/// See https://github.com/ocornut/imgui/blob/master/examples/imgui_impl_dx11.cpp for the original implementation.
/// </summary>
[SuppressMessage(
    "StyleCop.CSharp.LayoutRules",
    "SA1519:Braces should not be omitted from multi-line child statement",
    Justification = "Multiple fixed/using scopes")]
internal unsafe partial class Dx11Renderer : IImGuiRenderer
{
    private readonly D3D_FEATURE_LEVEL featureLevel;
    private readonly ViewportHandler viewportHandler;
    private readonly nint renderNamePtr;
    private readonly ViewportData mainViewport;
    private IDalamudTextureWrap[] fontTextures = [];
    private bool fontsDirty = true;
    private DXGI_FORMAT rtvFormat;

    // The backend serializes graphics work. Only invalidation can race the owner.
    private volatile FrameTimingGpuPool? gpuTiming;
    private int gpuTimingDeviceLost;
    private volatile int removalReason;
    private bool releaseUnmanagedResourceCalled;

    private ComPtr<ID3D11Device> device;
    private ComPtr<ID3D11DeviceContext> context;
    private ComPtr<ID3D11DeviceContext1> constantBufferContext;
    private ComPtr<ID3D11VertexShader> vertexShader;
    private ComPtr<ID3D11PixelShader> pixelShader;
    private ComPtr<ID3D11SamplerState> sampler;
    private ComPtr<ID3D11InputLayout> inputLayout;
    private ComPtr<ID3D11Buffer> vertexConstantBuffer;
    private ComPtr<ID3D11BlendState> blendState;
    private ComPtr<ID3D11RasterizerState> rasterizerState;
    private ComPtr<ID3D11DepthStencilState> depthStencilState;
    private ComPtr<ID3D11Buffer> vertexBuffer;
    private ComPtr<ID3D11Buffer> indexBuffer;
    private int vertexBufferSize;
    private int indexBufferSize;

    private ComPtr<ID3D11VertexShader> blurFullscreenVertexShader;
    private ComPtr<ID3D11PixelShader> kawaseDownsamplePixelShader;
    private ComPtr<ID3D11PixelShader> kawaseUpsamplePixelShader;
    private ComPtr<ID3D11PixelShader> kawaseUpsampleCompositePixelShader;
    private ComPtr<ID3D11Buffer> blurConstantBuffer;
    private ComPtr<ID3D11SamplerState> blurClampSampler;
    private ComPtr<ID3D11BlendState> blurBlendState;

    private ComPtr<ID3D11Texture2D> blurCaptureTexture;
    private ComPtr<ID3D11ShaderResourceView> blurCaptureSrv;
    private ComPtr<ID3D11Texture2D> blurHalfTexture;
    private ComPtr<ID3D11ShaderResourceView> blurHalfSrv;
    private ComPtr<ID3D11RenderTargetView> blurHalfRtv;
    private ComPtr<ID3D11Texture2D> blurQuarterTexture;
    private ComPtr<ID3D11ShaderResourceView> blurQuarterSrv;
    private ComPtr<ID3D11RenderTargetView> blurQuarterRtv;
    private ComPtr<ID3D11Texture2D> blurEighthTexture;
    private ComPtr<ID3D11ShaderResourceView> blurEighthSrv;
    private ComPtr<ID3D11RenderTargetView> blurEighthRtv;
    private ComPtr<ID3D11Texture2D> blurNoiseTexture;
    private ComPtr<ID3D11ShaderResourceView> blurNoiseSrv;
    private int blurTexWidth;
    private int blurTexHeight;
    private DXGI_FORMAT blurTexFormat;

    private ComPtr<IDCompositionDevice> dcompDevice;

    /// <summary>
    /// Initializes a new instance of the <see cref="Dx11Renderer"/> class.
    /// </summary>
    /// <param name="swapChain">The swap chain.</param>
    /// <param name="device">A pointer to an instance of <see cref="ID3D11Device"/>.</param>
    /// <param name="context">A pointer to an instance of <see cref="ID3D11DeviceContext"/>.</param>
    public Dx11Renderer(IDXGISwapChain* swapChain, ID3D11Device* device, ID3D11DeviceContext* context)
        : this(swapChain, device, context, null)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="Dx11Renderer"/> class.</summary>
    /// <param name="swapChain">The main chain for display and secondary window queries.</param>
    /// <param name="device">The target texture's device.</param>
    /// <param name="context">The device's immediate context.</param>
    /// <param name="gameTarget">The actual game texture description, absent for display replay.</param>
    internal Dx11Renderer(
        IDXGISwapChain* swapChain,
        ID3D11Device* device,
        ID3D11DeviceContext* context,
        D3D11_TEXTURE2D_DESC? gameTarget)
    {
        try
        {
            var io = ImGui.GetIO();
            if (io.Handle->BackendRendererName is not null)
                throw new InvalidOperationException("ImGui backend renderer seems to be have been already attached.");

            if (gameTarget.HasValue)
            {
                this.rtvFormat = gameTarget.Value.Format;
            }
            else
            {
                DXGI_SWAP_CHAIN_DESC desc;
                swapChain->GetDesc(&desc).ThrowOnError();
                this.rtvFormat = desc.BufferDesc.Format;
            }

            this.device = new(device);
            this.context = new(context);
            this.featureLevel = device->GetFeatureLevel();

            this.constantBufferContext = D3D11GraphicsContext.GetRangeContext(device, context);

            io.BackendFlags |= ImGuiBackendFlags.RendererHasVtxOffset | ImGuiBackendFlags.RendererHasViewports;

            this.renderNamePtr = Marshal.StringToHGlobalAnsi("imgui_impl_dx11_c#");
            io.Handle->BackendRendererName = (byte*)this.renderNamePtr;

            if (io.ConfigFlags.HasFlag(ImGuiConfigFlags.ViewportsEnable))
            {
                try
                {
                    fixed (IDCompositionDevice** pp = &this.dcompDevice.GetPinnableReference())
                    fixed (Guid* piidDCompositionDevice = &IID.IID_IDCompositionDevice)
                        DirectX.DCompositionCreateDevice(null, piidDCompositionDevice, (void**)pp).ThrowOnError();
                }
                catch
                {
                    // Use standard swap chains when DirectComposition is unavailable.
                }

                this.viewportHandler = new(this);
            }

            this.mainViewport = new(this, swapChain, gameTarget);
            var vp = ImGui.GetPlatformIO().Viewports[0];
            vp.RendererUserData = this.mainViewport.Handle;
        }
        catch
        {
            // Release partial state while the backend's ImGui context is still current.
            this.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Finalizes an instance of the <see cref="Dx11Renderer"/> class.
    /// </summary>
    ~Dx11Renderer() => this.ReleaseUnmanagedResources();

    /// <summary>Gets the first confirmed device removal reason, or zero while unconfirmed.</summary>
    internal int RemovalReason => this.removalReason;

    /// <inheritdoc/>
    public void Dispose()
    {
        this.ReleaseUnmanagedResources();
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc/>
    public void OnNewFrame()
    {
        this.EnsureDeviceObjects();
    }

    /// <inheritdoc/>
    public void OnPreResize()
    {
        this.gpuTiming?.Dispose();
        this.ReleaseCallbackLayers();
        this.mainViewport.ResetBuffers();
    }

    /// <inheritdoc/>
    public void OnPostResize(int width, int height) => this.mainViewport.ResizeBuffers(width, height, false);

    /// <inheritdoc/>
    public void RenderDrawData(ImDrawDataPtr drawData) =>
        this.mainViewport.Draw(drawData, this.MainCallbackPass);

    /// <inheritdoc/>
    public void RenderViewport(nint rendererUserData, ImDrawDataPtr drawData) =>
        this.RenderViewport(rendererUserData, drawData, default);

    /// <inheritdoc cref="IImGuiRenderer.RenderViewport"/>
    /// <param name="rendererUserData">The viewport's borrowed renderer handle.</param>
    /// <param name="drawData">The viewport's live draw data.</param>
    /// <param name="probe">The timing probe for secondary viewport work in this step.</param>
    /// <returns>The outcome of drawing and presenting this window.</returns>
    public FrameTimingOutcome RenderViewport(nint rendererUserData, ImDrawDataPtr drawData, FrameTimingProbe probe)
    {
        ThreadSafety.AssertMainThread();

        // Missing-data checks do not validate the lifetime of the borrowed renderer handle.
        var vp = ViewportData.TryAttach((void*)rendererUserData);
        if (vp is null)
            return FrameTimingOutcome.Skipped;

        var result = vp.DrawSecondary(drawData, probe);
        return result == FrameTimingOutcome.Completed ? vp.PresentSecondary(probe) : result;
    }

    /// <summary>
    /// Rebuilds font texture.
    /// </summary>
    public void RebuildFontTexture()
    {
        this.fontsDirty = true;
        this.CreateFontsTexture();
    }

    /// <inheritdoc/>
    public IDalamudTextureWrap CreateTexture2D(
        ReadOnlySpan<byte> data,
        RawImageSpecification specs,
        bool cpuRead,
        bool cpuWrite,
        bool allowRenderTarget,
        [CallerMemberName] string debugName = "")
    {
        if (cpuRead && cpuWrite)
            throw new ArgumentException("cpuRead and cpuWrite cannot be set at the same time.");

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

        var texDesc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)specs.Width,
            Height = (uint)specs.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = specs.Format,
            SampleDesc = new(1, 0),
            Usage = usage,
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE |
                               (allowRenderTarget ? D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET : 0)),
            CPUAccessFlags = (uint)cpuaf,
            MiscFlags = 0,
        };
        using var texture = default(ComPtr<ID3D11Texture2D>);
        if (data.IsEmpty)
        {
            Marshal.ThrowExceptionForHR(this.device.Get()->CreateTexture2D(&texDesc, null, texture.GetAddressOf()));
        }
        else
        {
            fixed (void* dataPtr = data)
            {
                var subrdata = new D3D11_SUBRESOURCE_DATA { pSysMem = dataPtr, SysMemPitch = (uint)specs.Pitch };
                Marshal.ThrowExceptionForHR(
                    this.device.Get()->CreateTexture2D(&texDesc, &subrdata, texture.GetAddressOf()));
            }
        }

        texture.Get()->SetDebugName($"Texture:{debugName}:SRV");

        using var srvTemp = default(ComPtr<ID3D11ShaderResourceView>);
        var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC(
            texture,
            D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D);
        this.device.Get()->CreateShaderResourceView((ID3D11Resource*)texture.Get(), &srvDesc, srvTemp.GetAddressOf())
            .ThrowOnError();
        srvTemp.Get()->SetDebugName($"Texture:{debugName}:SRV");

        return new UnknownTextureWrap((IUnknown*)srvTemp.Get(), specs.Width, specs.Height, true);
    }

    /// <summary>Polls older work under the existing device and snapshot guards, before issuing new ranges.</summary>
    /// <param name="backend">The owner whose resize announcement can race polling.</param>
    internal void PollGpuTiming(Dx11Win32Backend backend)
    {
        var pool = this.gpuTiming;
        var enabled = FrameTimingRecorder.Instance.GpuTiming;
        if (pool is null)
        {
            if (!enabled || Volatile.Read(ref this.gpuTimingDeviceLost) != 0)
                return;

            try
            {
                this.gpuTiming = pool = new FrameTimingGpuPool(new GpuQueries(this.device.Get(), this.context.Get()));
                // Pair with NotifyDeviceLost so either it sees the new pool or we see the loss.
                if (Interlocked.CompareExchange(ref this.gpuTimingDeviceLost, 0, 0) != 0)
                    pool.DeviceLost();
            }
            catch (Exception)
            {
                // Diagnostics allocation must not prevent the frame from rendering.
                return;
            }
        }

        pool.Poll(enabled);
        if (backend.IsResizeInProgress)
            pool.Invalidate();
    }

    /// <summary>Updates the game viewport from an independently validated texture descriptor.</summary>
    /// <param name="chain">The current game chain for window queries.</param>
    /// <param name="desc">The actual game texture descriptor.</param>
    internal void OnPostResize(IDXGISwapChain* chain, D3D11_TEXTURE2D_DESC desc)
    {
        this.mainViewport.ReplaceGameChain(chain);
        this.rtvFormat = desc.Format;
        this.OnPostResize((int)desc.Width, (int)desc.Height);
    }

    /// <summary>Revokes pending associations before resize waits for graphics ownership.</summary>
    internal void InvalidateGpuTiming() => this.gpuTiming?.Invalidate();

    /// <summary>Shares confirmed removal across the game, offscreen and renderer callback paths.</summary>
    /// <param name="gpu">Optional capture receiving the observation.</param>
    /// <param name="check">The boundary where the device was checked.</param>
    /// <param name="reason">The GetDeviceRemovedReason result.</param>
    internal void RecordDeviceCheck(FrameTimingGpuBuffer? gpu, RendererDeviceCheck check, int reason)
    {
        if (GpuQueries.IsRemovalReason(reason))
        {
            Interlocked.CompareExchange(ref this.removalReason, reason, 0);
            this.NotifyDeviceLost();
        }

        gpu?.ObserveDevice(check, reason);
    }

    /// <summary>Stops GPU sampling after a graphics failure without assuming removal.</summary>
    internal void NotifyDeviceLost()
    {
        if (Interlocked.Exchange(ref this.gpuTimingDeviceLost, 1) == 0)
            this.gpuTiming?.DeviceLost();
    }

    /// <summary>Samples only copies on this renderer's immediate context under the viewport read guards.</summary>
    /// <param name="context">The context already acquired by the copy operation.</param>
    /// <param name="copy">The CPU copy operation.</param>
    /// <returns>A scope for a sampled copy or an inactive scope.</returns>
    internal FrameTimingGpuScope BeginViewportCopy(ID3D11DeviceContext* context, in DetailScope copy) =>
        context == this.context.Get() ? this.BeginGpu(DetailPhase.ViewportCopy, DetailPass.Unknown, copy) : default;

    /// <inheritdoc cref="RenderDrawData(ImDrawDataPtr,FrameTimingProbe,FrameTimingSnapshot,FrameTimingRecorder,ID3D11Texture2D*)"/>
    internal void RenderDrawData(
        ImDrawDataPtr drawData, FrameTimingProbe render, FrameTimingSnapshot snapshot, FrameTimingRecorder? captureRecorder) =>
        this.RenderDrawData(drawData, render, snapshot, captureRecorder, null);

    /// <summary>Enters the renderer with the main snapshot under the backend's read lock.</summary>
    /// <param name="drawData">The stable main snapshot draw data.</param>
    /// <param name="render">The parent render probe, if one is active.</param>
    /// <param name="snapshot">The timing metadata for that snapshot.</param>
    /// <param name="captureRecorder">The recorder that can observe entry independently of the parent probe.</param>
    /// <param name="gameTexture">The game texture retained for this draw only, or null for display replay.</param>
    internal void RenderDrawData(
        ImDrawDataPtr drawData, FrameTimingProbe render, FrameTimingSnapshot snapshot, FrameTimingRecorder? captureRecorder,
        ID3D11Texture2D* gameTexture)
    {
        // Record from inside the renderer. This point can fill the capture without implying that the
        // draw body completed, and it still records entry for an inactive or older parent probe.
        long entryTick;
        FrameTimingActiveCapture.Replay entry;
        var observation = captureRecorder?.BeginCapturePoint() ?? default;
        try
        {
            entryTick = observation.IsActive ? observation.SampleReplayEntryTick() : render.SampleReplayEntryTick(snapshot);
            entry = observation.RecordReplay(snapshot, entryTick, render);
        }
        finally
        {
            observation.Dispose();
        }

        // Entry exists even if the draw later fails. Measure the draw separately from point publication.
        var detail = FrameTimingDetail.BeginReplay(entry, snapshot);
        var replay = render.Begin(FrameTimingSpan.MainReplay);
        var outcome = FrameTimingOutcome.Failed;
        try
        {
            var pass = this.callbackLayerCount == 0 ? DetailPass.Direct :
                this.wholeFrameLayer ? DetailPass.CompositeWhole : DetailPass.CompositeSegmented;
            using (this.BeginGpu(DetailPhase.MainReplay, pass, detail))
            {
                if (gameTexture is not null)
                    this.mainViewport.DrawGameTexture(gameTexture, drawData);
                else
                    this.RenderDrawData(drawData);
            }

            // A begun replay can only complete or fail in the capture file. Its parent reports suspension.
            if (this.removalReason == 0)
                outcome = FrameTimingOutcome.Completed;
        }
        finally
        {
            replay.EndReplay(entry, snapshot, entryTick, outcome, detail);
        }
    }

    /// <summary>Bounds the final blur draw in target pixels, including the shader's half-pixel coverage fringe.</summary>
    /// <param name="mask">The display-relative blur rectangle.</param>
    /// <param name="rounding">The corner radius in pixels.</param>
    /// <param name="full">The full-resolution scissor starting at the origin.</param>
    /// <returns>The clipped scissor with exclusive right and bottom edges.</returns>
    internal static RECT GetBlurScissor(Vector4 mask, float rounding, RECT full)
    {
        // Leave non-finite values and large coordinates that can lose precision in the shader to the full pass.
        const float limit = D3D11.D3D11_VIEWPORT_BOUNDS_MAX;
        if (!Vector4.LessThanOrEqualAll(Vector4.Abs(mask), new Vector4(limit)) || !(rounding >= 0 && rounding <= limit))
            return full;

        var expanded = mask + new Vector4(-0.5f, -0.5f, 0.5f, 0.5f);
        var bounds = Vector4.Clamp(expanded, Vector4.Zero, new Vector4(full.right, full.bottom, full.right, full.bottom));
        return new RECT(
            (int)MathF.Floor(bounds.X), (int)MathF.Floor(bounds.Y),
            (int)MathF.Ceiling(bounds.Z), (int)MathF.Ceiling(bounds.W));
    }

    private FrameTimingGpuScope BeginGpu(DetailPhase phase, DetailPass pass, in DetailScope operation) =>
        operation.Id != 0 && this.gpuTiming is { } pool ? pool.Begin(phase, pass, operation) : default;

    private bool CheckCallbackDevice(FrameTimingGpuBuffer gpu, RendererDeviceCheck check)
    {
        var reason = (int)this.device.Get()->GetDeviceRemovedReason();
        this.RecordDeviceCheck(gpu, check, reason);
        return reason == S.S_OK;
    }

    private void RenderDrawDataInternal(
        ID3D11Texture2D* renderTargetTexture,
        ID3D11RenderTargetView* renderTargetView,
        ImDrawDataPtr drawData,
        CallbackPass pass,
        bool secondary = false)
    {
        // Do nothing when there's nothing to draw
        if (drawData.IsNull || !drawData.Valid)
            return;

        // Avoid rendering when minimized
        if (drawData.DisplaySize.X <= 0 || drawData.DisplaySize.Y <= 0)
            return;

        // Save before target binding so empty draw lists and setup failures also restore the caller's state.
        using var oldState = new D3D11DeviceContextStateBackup(this.featureLevel, this.context.Get(), this.constantBufferContext.Get());

        // Set up render target
        if (pass != CallbackPass.Capture)
            this.context.Get()->OMSetRenderTargets(1, &renderTargetView, null);
        if (secondary)
        {
            var color = default(Vector4);
            this.context.Get()->ClearRenderTargetView(renderTargetView, (float*)&color);
        }

        // The common callback frame has no blur. Replay it without uploading any geometry again.
        if (pass == CallbackPass.Composite && this.wholeFrameLayer)
        {
            this.SetupRenderState(drawData);
            this.CompositeLayer(drawData, this.callbackLayers[0].Source, DetailPass.CompositeWhole, 0);
            return;
        }

        // Stop if there's nothing to draw
        var cmdLists = new Span<ImDrawListPtr>(drawData.Handle->CmdLists, drawData.Handle->CmdListsCount);
        if (cmdLists.IsEmpty)
            return;

        var detailPass = pass switch
        {
            CallbackPass.Capture => this.wholeFrameLayer ? DetailPass.CaptureWhole : DetailPass.CaptureSegmented,
            CallbackPass.Composite => DetailPass.CompositeSegmented,
            _ => secondary ? DetailPass.Secondary : DetailPass.Direct,
        };
        // Only live secondary data has an owning viewport. Never consult live ImGui state on replay.
        var viewportId = secondary && FrameTimingDetail.Enabled(DetailGroup.Renderer | DetailGroup.Blur) && !drawData.OwnerViewport.IsNull
                             ? drawData.OwnerViewport.ID
                             : 0u;

        // The main snapshot stays fixed across presents. A secondary viewport shares these
        // buffers and projection, so invalidate before any upload, including one that fails.
        if (pass != CallbackPass.Composite || !this.callbackGeometryUploaded)
        {
            this.callbackGeometryUploaded = false;
            try
            {
                this.UploadGeometry(drawData, cmdLists, detailPass, viewportId);
            }
            catch (OutOfMemoryException) when (pass == CallbackPass.Capture)
            {
                // The layer fit but the dynamic buffers did not. No callback has run yet.
                this.DeferCallbackCapture();
                return;
            }

            this.callbackGeometryUploaded = pass != CallbackPass.Direct;
        }
        else
        {
            using var reuse = FrameTimingDetail.Begin(DetailPhase.ReuseGeometry, DetailGroup.Renderer, detailPass);
            this.SetupRenderState(drawData);
            reuse.End(DetailResult.Reused);
        }

        // One layer may span several lists. Close it at the next blur, end of stream or unwind.
        var layer = default(DetailScope);
        var gpuLayer = default(FrameTimingGpuScope);
        try
        {
            this.RenderCommands(renderTargetTexture, renderTargetView, drawData, cmdLists, pass, detailPass, viewportId, ref layer, ref gpuLayer);
            gpuLayer.Dispose();
            layer.End(this.removalReason == 0 ? DetailResult.Completed : DetailResult.Suspended);
        }
        finally
        {
            gpuLayer.Dispose();
            layer.Dispose();
        }
    }

    private void UploadGeometry(ImDrawDataPtr drawData, Span<ImDrawListPtr> cmdLists, DetailPass pass, uint viewportId)
    {
        using var upload = FrameTimingDetail.Begin(DetailPhase.UploadGeometry, DetailGroup.Renderer, pass, target: viewportId);

        // Create and grow vertex/index buffers if needed
        if (this.vertexBufferSize < drawData.TotalVtxCount || this.vertexBuffer.Get() is null)
        {
            using var growth = FrameTimingDetail.Begin(DetailPhase.GrowVertices, DetailGroup.Renderer, pass);
            this.vertexBuffer.Dispose();
            this.vertexBufferSize = drawData.TotalVtxCount + 8192;
            var desc = new D3D11_BUFFER_DESC(
                (uint)(sizeof(ImDrawVert) * this.vertexBufferSize),
                (uint)D3D11_BIND_FLAG.D3D11_BIND_VERTEX_BUFFER,
                D3D11_USAGE.D3D11_USAGE_DYNAMIC,
                (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE);
            var buffer = default(ID3D11Buffer*);
            this.device.Get()->CreateBuffer(&desc, null, &buffer).ThrowOnError();
            this.vertexBuffer.Attach(buffer);
            growth.End(DetailResult.Created, count: this.vertexBufferSize);
        }

        if (this.indexBufferSize < drawData.TotalIdxCount || this.indexBuffer.Get() is null)
        {
            using var growth = FrameTimingDetail.Begin(DetailPhase.GrowIndices, DetailGroup.Renderer, pass);
            this.indexBuffer.Dispose();
            this.indexBufferSize = drawData.TotalIdxCount + 16384;
            var desc = new D3D11_BUFFER_DESC(
                (uint)(sizeof(ushort) * this.indexBufferSize),
                (uint)D3D11_BIND_FLAG.D3D11_BIND_INDEX_BUFFER,
                D3D11_USAGE.D3D11_USAGE_DYNAMIC,
                (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE);
            var buffer = default(ID3D11Buffer*);
            this.device.Get()->CreateBuffer(&desc, null, &buffer).ThrowOnError();
            this.indexBuffer.Attach(buffer);
            growth.End(DetailResult.Created, count: this.indexBufferSize);
        }

        // Setup desired DX state
        this.SetupRenderState(drawData);

        var vertexData = default(D3D11_MAPPED_SUBRESOURCE);
        var indexData = default(D3D11_MAPPED_SUBRESOURCE);
        var constantBufferData = default(D3D11_MAPPED_SUBRESOURCE);
        try
        {
            // Upload vertex/index data into a single contiguous GPU buffer.
            using var mapVertices = FrameTimingDetail.Begin(DetailPhase.MapVertices, DetailGroup.Renderer, pass);
            this.context.Get()->Map(
                (ID3D11Resource*)this.vertexBuffer.Get(),
                0,
                D3D11_MAP.D3D11_MAP_WRITE_DISCARD,
                0,
                &vertexData).ThrowOnError();
            mapVertices.End();
            using var mapIndices = FrameTimingDetail.Begin(DetailPhase.MapIndices, DetailGroup.Renderer, pass);
            this.context.Get()->Map(
                (ID3D11Resource*)this.indexBuffer.Get(),
                0,
                D3D11_MAP.D3D11_MAP_WRITE_DISCARD,
                0,
                &indexData).ThrowOnError();
            mapIndices.End();

            using var copy = FrameTimingDetail.Begin(DetailPhase.CopyGeometry, DetailGroup.Renderer, pass);
            var targetVertices = new Span<ImDrawVert>(vertexData.pData, this.vertexBufferSize);
            var targetIndices = new Span<ushort>(indexData.pData, this.indexBufferSize);
            foreach (ref var cmdList in cmdLists)
            {
                var vertices = new ImVectorWrapper<ImDrawVert>(cmdList.Handle->VtxBuffer.ToUntyped());
                var indices = new ImVectorWrapper<ushort>(cmdList.Handle->IdxBuffer.ToUntyped());

                vertices.DataSpan.CopyTo(targetVertices);
                indices.DataSpan.CopyTo(targetIndices);

                targetVertices = targetVertices[vertices.Length..];
                targetIndices = targetIndices[indices.Length..];
            }

            copy.End(DetailResult.Completed, value: drawData.TotalVtxCount, count: drawData.TotalIdxCount);

            // Setup orthographic projection matrix into our constant buffer.
            // Our visible imgui space lies from DisplayPos (LT) to DisplayPos+DisplaySize (RB).
            // DisplayPos is (0,0) for single viewport apps.
            using var mapProjection = FrameTimingDetail.Begin(DetailPhase.MapProjection, DetailGroup.Renderer, pass);
            this.context.Get()->Map(
                (ID3D11Resource*)this.vertexConstantBuffer.Get(),
                0,
                D3D11_MAP.D3D11_MAP_WRITE_DISCARD,
                0,
                &constantBufferData).ThrowOnError();
            mapProjection.End();
            *(Matrix4x4*)constantBufferData.pData = Matrix4x4.CreateOrthographicOffCenter(
                drawData.DisplayPos.X,
                drawData.DisplayPos.X + drawData.DisplaySize.X,
                drawData.DisplayPos.Y + drawData.DisplaySize.Y,
                drawData.DisplayPos.Y,
                1f,
                0f);
        }
        finally
        {
            if (vertexData.pData != null)
                this.UnmapGeometry(this.vertexBuffer.Get(), pass, 0);
            if (indexData.pData != null)
                this.UnmapGeometry(this.indexBuffer.Get(), pass, 1);
            if (constantBufferData.pData != null)
                this.UnmapGeometry(this.vertexConstantBuffer.Get(), pass, 2);
        }

        upload.End();
    }

    private void UnmapGeometry(ID3D11Buffer* buffer, DetailPass pass, int ordinal)
    {
        using var unmap = FrameTimingDetail.Begin(DetailPhase.UnmapGeometry, DetailGroup.Renderer, pass, ordinal: ordinal);
        // Only the stream interval around Unmap is observable. CPU mapping and copying stay separate.
        using (this.BeginGpu(DetailPhase.UnmapGeometry, pass, unmap))
            this.context.Get()->Unmap((ID3D11Resource*)buffer, 0);
        unmap.End();
    }

    private void RenderCommands(
        ID3D11Texture2D* renderTargetTexture,
        ID3D11RenderTargetView* renderTargetView,
        ImDrawDataPtr drawData,
        Span<ImDrawListPtr> cmdLists,
        CallbackPass pass,
        DetailPass detailPass,
        uint viewportId,
        ref DetailScope layerDraw,
        ref FrameTimingGpuScope gpuLayer)
    {
        // Because we merged all buffers into a single one, we maintain our own offset into them.
        var range = 0;
        var layerIndex = 0;
        var inLayer = false;
        var vertexOffset = 0;
        var indexOffset = 0;
        var commandOffset = 0;
        var clipOff = new Vector4(drawData.DisplayPos, drawData.DisplayPos.X, drawData.DisplayPos.Y);
        foreach (ref var cmdList in cmdLists)
        {
            var commands = new ImVectorWrapper<ImDrawCmd>(cmdList.Handle->CmdBuffer.ToUntyped()).DataSpan;
            for (var i = 0; i < commands.Length; i++)
            {
                ref var cmd = ref commands[i];
                if (pass != CallbackPass.Direct)
                {
                    // Capture and replay visit complementary ranges. Blurs always run on the live scene.
                    if ((nint)cmd.UserCallback == (nint)CustomImDrawCallbackEnum.Blur)
                    {
                        gpuLayer.Dispose();
                        layerDraw.End();
                        range++;
                        inLayer = false;
                    }
                    else if (!inLayer && layerIndex < this.callbackLayerCount &&
                             this.callbackLayers[layerIndex].Range == range)
                    {
                        inLayer = true;
                        ref var layer = ref this.callbackLayers[layerIndex++];
                        if (pass == CallbackPass.Capture)
                        {
                            layerDraw = FrameTimingDetail.Begin(
                                DetailPhase.LayerDraw, DetailGroup.Renderer, detailPass, ordinal: commandOffset + i, layer: layerIndex - 1);
                            gpuLayer = this.BeginGpu(DetailPhase.LayerDraw, detailPass, layerDraw);
                            renderTargetView = layer.Target.Get();
                            // A callback in the preceding layer can suppress even the next clear.
                            if (layerIndex > 1)
                                this.ResetRenderState(drawData, renderTargetView);
                            else
                                this.context.Get()->OMSetRenderTargets(1, &renderTargetView, null);
                            var transparent = default(Vector4);
                            this.context.Get()->ClearRenderTargetView(renderTargetView, (float*)&transparent);
                        }
                        else
                        {
                            this.CompositeLayer(drawData, layer.Source, detailPass, layerIndex - 1);
                            this.SetupRenderState(drawData);
                        }
                    }

                    if (inLayer != (pass == CallbackPass.Capture))
                        continue;
                }

                switch ((ImDrawCallbackEnum)(nint)cmd.UserCallback)
                {
                    case ImDrawCallbackEnum.Empty:
                    {
                        var clipV4 = cmd.ClipRect - clipOff;
                        var clipRect = new RECT((int)clipV4.X, (int)clipV4.Y, (int)clipV4.Z, (int)clipV4.W);

                        // Skip the draw if nothing would be visible
                        if (clipRect.left >= clipRect.right || clipRect.top >= clipRect.bottom)
                            continue;

                        this.context.Get()->RSSetScissorRects(1, &clipRect);

                        // Bind texture and draw
                        var srv = (ID3D11ShaderResourceView*)cmd.TextureId.Handle;
                        this.context.Get()->PSSetShaderResources(0, 1, &srv);
                        this.context.Get()->DrawIndexed(
                            cmd.ElemCount,
                            (uint)(cmd.IdxOffset + indexOffset),
                            (int)(cmd.VtxOffset + vertexOffset));
                        break;
                    }

                    case ImDrawCallbackEnum.ResetRenderState:
                    {
                        this.ResetRenderState(drawData, renderTargetView);
                        break;
                    }

                    default:
                    {
                        if ((nint)cmd.UserCallback == (nint)CustomImDrawCallbackEnum.Blur)
                        {
                            // The command borrows this payload; frame retirement returns it after repeated renders.
                            var data = (BlurCallbackData*)cmd.UserCallbackData;
                            var blurStrength = data->BlurStrength;
                            var rounding = data->Rounding;
                            var tintColor = data->TintColor;
                            var luminosityColor = data->LuminosityColor;
                            var noiseOpacity = data->NoiseOpacity;

                            var blurV4 = cmd.ClipRect - clipOff;
                            if (blurV4.X >= blurV4.Z || blurV4.Y >= blurV4.W)
                                break;

                            using var blur = FrameTimingDetail.Begin(
                                DetailPhase.Blur, DetailGroup.Blur, detailPass, ordinal: commandOffset + i, target: viewportId);
                            var w = (int)drawData.DisplaySize.X;
                            var h = (int)drawData.DisplaySize.Y;

                            // Query format from the live RT texture and ensure intermediates exist
                            D3D11_TEXTURE2D_DESC rtDesc;
                            renderTargetTexture->GetDesc(&rtDesc);
                            this.EnsureBlurTextures(w, h, rtDesc.Format);

                            // Clear all bindings from previous commands
                            ID3D11ShaderResourceView* nullSrv = null;
                            for (uint s = 0; s < 8; s++)
                                this.context.Get()->PSSetShaderResources(s, 1, &nullSrv);
                            this.context.Get()->OMSetRenderTargets(0, null, null);

                            // Snapshot the current RT into the capture texture
                            using (this.BeginGpu(DetailPhase.Blur, detailPass, blur))
                            {
                                this.context.Get()->CopyResource(
                                    (ID3D11Resource*)this.blurCaptureTexture.Get(),
                                    (ID3D11Resource*)renderTargetTexture);
                            }

                            D3D11_MAPPED_SUBRESOURCE cbMap;

                            // 6-pass dual kawase, last upsample uses composite shader that applies SDF mask and effects
                            var halfW = Math.Max(1, w / 2);
                            var halfH = Math.Max(1, h / 2);
                            var quarterW = Math.Max(1, w / 4);
                            var quarterH = Math.Max(1, h / 4);
                            var eighthW = Math.Max(1, w / 8);
                            var eighthH = Math.Max(1, h / 8);

                            var vpFull = new D3D11_VIEWPORT(0, 0, w, h);
                            var vpHalf = new D3D11_VIEWPORT(0, 0, halfW, halfH);
                            var vpQuarter = new D3D11_VIEWPORT(0, 0, quarterW, quarterH);
                            var vpEighth = new D3D11_VIEWPORT(0, 0, eighthW, eighthH);
                            var scFull = new RECT(0, 0, w, h);
                            var scHalf = new RECT(0, 0, halfW, halfH);
                            var scQuarter = new RECT(0, 0, quarterW, quarterH);
                            var scEighth = new RECT(0, 0, eighthW, eighthH);

                            // Common pipeline state for all passes
                            this.context.Get()->RSSetState(this.rasterizerState);
                            this.context.Get()->IASetInputLayout(null);
                            this.context.Get()->IASetPrimitiveTopology(
                                D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
                            this.context.Get()->VSSetShader(this.blurFullscreenVertexShader, null, 0);
                            var blurCb = this.blurConstantBuffer.Get();
                            this.context.Get()->PSSetConstantBuffers(0, 1, &blurCb);
                            // s0 = clamp (blur), s1 = wrap (noise in composite pass)
                            var clampSampler = this.blurClampSampler.Get();
                            var wrapSampler = this.sampler.Get();
                            this.context.Get()->PSSetSamplers(0, 1, &clampSampler);
                            this.context.Get()->PSSetSamplers(1, 1, &wrapSampler);
                            this.context.Get()->OMSetBlendState(null, null, 0xffffffff);

                            // Pass 1, downsample full-res to half-res
                            this.context.Get()->Map(
                                (ID3D11Resource*)this.blurConstantBuffer.Get(), 0,
                                D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &cbMap).ThrowOnError();
                            ((float*)cbMap.pData)[0] = 1f / w;
                            ((float*)cbMap.pData)[1] = 1f / h;
                            ((float*)cbMap.pData)[2] = blurStrength;
                            this.context.Get()->Unmap((ID3D11Resource*)this.blurConstantBuffer.Get(), 0);

                            this.context.Get()->RSSetViewports(1, &vpHalf);
                            this.context.Get()->RSSetScissorRects(1, &scHalf);
                            this.context.Get()->PSSetShader(this.kawaseDownsamplePixelShader, null, 0);
                            var capSrv = this.blurCaptureSrv.Get();
                            this.context.Get()->PSSetShaderResources(0, 1, &capSrv);
                            var halfRtv = this.blurHalfRtv.Get();
                            this.context.Get()->OMSetRenderTargets(1, &halfRtv, null);
                            this.context.Get()->Draw(3, 0);
                            this.context.Get()->OMSetRenderTargets(0, null, null);
                            this.context.Get()->PSSetShaderResources(0, 1, &nullSrv);

                            // Pass 2, downsample half-res to quarter-res
                            this.context.Get()->Map(
                                (ID3D11Resource*)this.blurConstantBuffer.Get(), 0,
                                D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &cbMap).ThrowOnError();
                            ((float*)cbMap.pData)[0] = 2f / w;
                            ((float*)cbMap.pData)[1] = 2f / h;
                            ((float*)cbMap.pData)[2] = blurStrength;
                            this.context.Get()->Unmap((ID3D11Resource*)this.blurConstantBuffer.Get(), 0);

                            this.context.Get()->RSSetViewports(1, &vpQuarter);
                            this.context.Get()->RSSetScissorRects(1, &scQuarter);
                            var halfSrv = this.blurHalfSrv.Get();
                            this.context.Get()->PSSetShaderResources(0, 1, &halfSrv);
                            var quarterRtv = this.blurQuarterRtv.Get();
                            this.context.Get()->OMSetRenderTargets(1, &quarterRtv, null);
                            this.context.Get()->Draw(3, 0);
                            this.context.Get()->OMSetRenderTargets(0, null, null);
                            this.context.Get()->PSSetShaderResources(0, 1, &nullSrv);

                            // Pass 3, downsample quarter-res to eighth-res
                            this.context.Get()->Map(
                                (ID3D11Resource*)this.blurConstantBuffer.Get(), 0,
                                D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &cbMap).ThrowOnError();
                            ((float*)cbMap.pData)[0] = 4f / w;
                            ((float*)cbMap.pData)[1] = 4f / h;
                            ((float*)cbMap.pData)[2] = blurStrength;
                            this.context.Get()->Unmap((ID3D11Resource*)this.blurConstantBuffer.Get(), 0);

                            this.context.Get()->RSSetViewports(1, &vpEighth);
                            this.context.Get()->RSSetScissorRects(1, &scEighth);
                            var quarterSrv = this.blurQuarterSrv.Get();
                            this.context.Get()->PSSetShaderResources(0, 1, &quarterSrv);
                            var eighthRtv = this.blurEighthRtv.Get();
                            this.context.Get()->OMSetRenderTargets(1, &eighthRtv, null);
                            this.context.Get()->Draw(3, 0);
                            this.context.Get()->OMSetRenderTargets(0, null, null);
                            this.context.Get()->PSSetShaderResources(0, 1, &nullSrv);

                            // Pass 4, upsample eighth-resto quarter-res
                            this.context.Get()->RSSetViewports(1, &vpQuarter);
                            this.context.Get()->RSSetScissorRects(1, &scQuarter);
                            this.context.Get()->PSSetShader(this.kawaseUpsamplePixelShader, null, 0);
                            var eighthSrv = this.blurEighthSrv.Get();
                            this.context.Get()->PSSetShaderResources(0, 1, &eighthSrv);
                            this.context.Get()->OMSetRenderTargets(1, &quarterRtv, null);
                            this.context.Get()->Draw(3, 0);
                            this.context.Get()->OMSetRenderTargets(0, null, null);
                            this.context.Get()->PSSetShaderResources(0, 1, &nullSrv);

                            // Pass 5, upsample quarter-res to half-res
                            this.context.Get()->Map(
                                (ID3D11Resource*)this.blurConstantBuffer.Get(), 0,
                                D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &cbMap).ThrowOnError();
                            ((float*)cbMap.pData)[0] = 2f / w;
                            ((float*)cbMap.pData)[1] = 2f / h;
                            ((float*)cbMap.pData)[2] = blurStrength;
                            this.context.Get()->Unmap((ID3D11Resource*)this.blurConstantBuffer.Get(), 0);

                            this.context.Get()->RSSetViewports(1, &vpHalf);
                            this.context.Get()->RSSetScissorRects(1, &scHalf);
                            this.context.Get()->PSSetShaderResources(0, 1, &quarterSrv);
                            this.context.Get()->OMSetRenderTargets(1, &halfRtv, null);
                            this.context.Get()->Draw(3, 0);
                            this.context.Get()->OMSetRenderTargets(0, null, null);
                            this.context.Get()->PSSetShaderResources(0, 1, &nullSrv);

                            // Pass 6, upsample and composite half-res to full-res
                            this.context.Get()->Map(
                                (ID3D11Resource*)this.blurConstantBuffer.Get(), 0,
                                D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &cbMap).ThrowOnError();
                            {
                                var cb = (float*)cbMap.pData;
                                cb[0] = 1f / w;
                                cb[1] = 1f / h;
                                cb[2] = blurStrength;
                                cb[3] = noiseOpacity;
                                cb[4] = blurV4.X / w;
                                cb[5] = blurV4.Y / h;
                                cb[6] = blurV4.Z / w;
                                cb[7] = blurV4.W / h;
                                cb[8] = rounding;
                                // cb[9..11] = _pad1 (zero from WRITE_DISCARD)
                                cb[12] = tintColor.X;
                                cb[13] = tintColor.Y;
                                cb[14] = tintColor.Z;
                                cb[15] = tintColor.W;
                                cb[16] = luminosityColor.X;
                                cb[17] = luminosityColor.Y;
                                cb[18] = luminosityColor.Z;
                                cb[19] = luminosityColor.W;
                            }

                            this.context.Get()->Unmap((ID3D11Resource*)this.blurConstantBuffer.Get(), 0);

                            var scComposite = GetBlurScissor(blurV4, rounding, scFull);
                            this.context.Get()->RSSetViewports(1, &vpFull);
                            this.context.Get()->RSSetScissorRects(1, &scComposite);
                            var blendColor = default(Vector4);
                            this.context.Get()->OMSetBlendState(
                                this.blurBlendState, (float*)&blendColor, 0xffffffff);
                            this.context.Get()->PSSetShader(this.kawaseUpsampleCompositePixelShader, null, 0);
                            this.context.Get()->PSSetShaderResources(0, 1, &halfSrv);
                            var noiseSrv = this.blurNoiseSrv.Get();
                            this.context.Get()->PSSetShaderResources(1, 1, &noiseSrv);
                            this.context.Get()->OMSetRenderTargets(1, &renderTargetView, null);
                            this.context.Get()->Draw(3, 0);

                            // SetupRenderState leaves the scissor visible to the next callback.
                            if (scComposite != scFull)
                                this.context.Get()->RSSetScissorRects(1, &scFull);

                            // Clean up all bindings before SetupRenderState restores ImGui state
                            this.context.Get()->PSSetShaderResources(0, 1, &nullSrv);
                            this.context.Get()->PSSetShaderResources(1, 1, &nullSrv);
                            ID3D11SamplerState* nullSampler = null;
                            this.context.Get()->PSSetSamplers(1, 1, &nullSampler);

                            // Restore full ImGui render state for subsequent draw commands in this frame
                            this.SetupRenderState(drawData);
                            blur.End(DetailResult.Completed, count: 1);
                            break;
                        }

                        // The native command has no registration identity. Never infer a plugin from
                        // a callback pointer, borrowed payload or surrounding Draw dispatch.
                        var userCb = (delegate* unmanaged<ImDrawListPtr, ImDrawCmdPtr, void>)cmd.UserCallback;
                        using var callback = FrameTimingDetail.Begin(
                            DetailPhase.CustomCallback, DetailGroup.Renderer, detailPass,
                            ordinal: commandOffset + i, layer: inLayer ? layerIndex - 1 : -1, target: viewportId);
                        using (this.BeginGpu(DetailPhase.CustomCallback, detailPass, callback))
                        {
                            // Sparse timestamps can miss a one-shot callback. Check inside the markers so
                            // a failed query setup cannot be mistaken for a change during the callback.
                            var gpu = callback.Cursor.Buffer?.Gpu;
                            var check = gpu is { IsOpen: true } && Volatile.Read(ref this.gpuTimingDeviceLost) == 0;
                            var healthyEntry = check && this.CheckCallbackDevice(gpu!, RendererDeviceCheck.CallbackEntry);
                            if (this.removalReason != 0)
                            {
                                callback.End(DetailResult.Suspended, value: this.removalReason);
                                return;
                            }

                            userCb(cmdList, (ImDrawCmdPtr)Unsafe.AsPointer(ref cmd));
                            if (check && this.removalReason == 0)
                                this.CheckCallbackDevice(gpu!, RendererDeviceCheck.CallbackReturn);
                            if (this.removalReason != 0)
                            {
                                // Only a healthy entry establishes a transition during this invocation.
                                callback.End(healthyEntry ? DetailResult.Completed : DetailResult.Suspended, value: this.removalReason, count: 1);
                                return;
                            }
                        }

                        callback.End(DetailResult.Completed, count: 1);
                        break;
                    }
                }
            }

            indexOffset += cmdList.IdxBuffer.Size;
            vertexOffset += cmdList.VtxBuffer.Size;
            commandOffset += commands.Length;
        }
    }

    /// <summary>
    /// Lazily creates (or recreates) intermediate textures used for blur commands.
    /// No-ops when the requested dimensions and format already match the cached textures.
    /// </summary>
    /// <param name="width">Render-target width in pixels.</param>
    /// <param name="height">Render-target height in pixels.</param>
    /// <param name="format">DXGI format matching the active render target.</param>
    private void EnsureBlurTextures(int width, int height, DXGI_FORMAT format)
    {
        if (this.blurTexWidth == width && this.blurTexHeight == height && this.blurTexFormat == format)
            return;

        // A failed allocation can be followed by another replay of the same snapshot.
        // Keep the cache invalid until every texture and view is ready.
        this.blurTexWidth = -1;
        this.blurCaptureTexture.Reset();
        this.blurCaptureSrv.Reset();
        this.blurHalfTexture.Reset();
        this.blurHalfSrv.Reset();
        this.blurHalfRtv.Reset();
        this.blurQuarterTexture.Reset();
        this.blurQuarterSrv.Reset();
        this.blurQuarterRtv.Reset();
        this.blurEighthTexture.Reset();
        this.blurEighthSrv.Reset();
        this.blurEighthRtv.Reset();

        var halfWidth = Math.Max(1, width / 2);
        var halfHeight = Math.Max(1, height / 2);
        var quarterWidth = Math.Max(1, width / 4);
        var quarterHeight = Math.Max(1, height / 4);
        var eighthWidth = Math.Max(1, width / 8);
        var eighthHeight = Math.Max(1, height / 8);

        var texDesc = new D3D11_TEXTURE2D_DESC
        {
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleDesc = new(1, 0),
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            CPUAccessFlags = 0,
            MiscFlags = 0,
        };

        // Full-res SRV-only capture snapshot
        texDesc.Width = (uint)width;
        texDesc.Height = (uint)height;
        texDesc.BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE;
        fixed (ID3D11Texture2D** pp = &this.blurCaptureTexture.GetPinnableReference())
            this.device.Get()->CreateTexture2D(&texDesc, null, pp).ThrowOnError();
        var capSrvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC(
            this.blurCaptureTexture, D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D);
        fixed (ID3D11ShaderResourceView** pp = &this.blurCaptureSrv.GetPinnableReference())
            this.device.Get()->CreateShaderResourceView(
                (ID3D11Resource*)this.blurCaptureTexture.Get(), &capSrvDesc, pp).ThrowOnError();

        texDesc.BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE |
                                   D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET);

        // Half-res: written by DS pass 1 and US pass 5; read by DS pass 2 and US+Comp pass 6
        texDesc.Width = (uint)halfWidth;
        texDesc.Height = (uint)halfHeight;
        fixed (ID3D11Texture2D** pp = &this.blurHalfTexture.GetPinnableReference())
            this.device.Get()->CreateTexture2D(&texDesc, null, pp).ThrowOnError();
        var halfSrvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC(
            this.blurHalfTexture, D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D);
        fixed (ID3D11ShaderResourceView** pp = &this.blurHalfSrv.GetPinnableReference())
            this.device.Get()->CreateShaderResourceView(
                (ID3D11Resource*)this.blurHalfTexture.Get(), &halfSrvDesc, pp).ThrowOnError();
        fixed (ID3D11RenderTargetView** pp = &this.blurHalfRtv.GetPinnableReference())
            this.device.Get()->CreateRenderTargetView(
                (ID3D11Resource*)this.blurHalfTexture.Get(), null, pp).ThrowOnError();

        // Quarter-res: written by DS pass 2 and US pass 4; read by DS pass 3 and US pass 5
        texDesc.Width = (uint)quarterWidth;
        texDesc.Height = (uint)quarterHeight;
        fixed (ID3D11Texture2D** pp = &this.blurQuarterTexture.GetPinnableReference())
            this.device.Get()->CreateTexture2D(&texDesc, null, pp).ThrowOnError();
        var quarterSrvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC(
            this.blurQuarterTexture, D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D);
        fixed (ID3D11ShaderResourceView** pp = &this.blurQuarterSrv.GetPinnableReference())
            this.device.Get()->CreateShaderResourceView(
                (ID3D11Resource*)this.blurQuarterTexture.Get(), &quarterSrvDesc, pp).ThrowOnError();
        fixed (ID3D11RenderTargetView** pp = &this.blurQuarterRtv.GetPinnableReference())
            this.device.Get()->CreateRenderTargetView(
                (ID3D11Resource*)this.blurQuarterTexture.Get(), null, pp).ThrowOnError();

        // Eighth-res: written by DS pass 3; read by US pass 4
        texDesc.Width = (uint)eighthWidth;
        texDesc.Height = (uint)eighthHeight;
        fixed (ID3D11Texture2D** pp = &this.blurEighthTexture.GetPinnableReference())
            this.device.Get()->CreateTexture2D(&texDesc, null, pp).ThrowOnError();
        var eighthSrvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC(
            this.blurEighthTexture, D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D);
        fixed (ID3D11ShaderResourceView** pp = &this.blurEighthSrv.GetPinnableReference())
            this.device.Get()->CreateShaderResourceView(
                (ID3D11Resource*)this.blurEighthTexture.Get(), &eighthSrvDesc, pp).ThrowOnError();
        fixed (ID3D11RenderTargetView** pp = &this.blurEighthRtv.GetPinnableReference())
            this.device.Get()->CreateRenderTargetView(
                (ID3D11Resource*)this.blurEighthTexture.Get(), null, pp).ThrowOnError();

        this.blurTexWidth = width;
        this.blurTexHeight = height;
        this.blurTexFormat = format;
    }

    /// <summary>
    /// Builds fonts as necessary, and uploads the built data onto the GPU.<br />
    /// No-op if it has already been done.
    /// </summary>
    private void CreateFontsTexture()
    {
        ObjectDisposedException.ThrowIf(this.device.IsEmpty(), this);

        if (!this.fontsDirty)
            return;

        if (Service<Framework>.GetNullable() is not { IsFrameworkUnloading: false })
            return;

        var fonts = ImGui.GetIO().Fonts;
        if (fonts.Textures.Size == 0 && !fonts.Build())
            throw new InvalidOperationException("Could not build the ImGui font atlas.");

        // ClearTexData leaves the published pages intact. Rebuilding an existing atlas here
        // would require its original font inputs to still be alive.
        if (fonts.Textures.Size == this.fontTextures.Length && fonts.Textures.Size > 0 &&
            fonts.Textures[0].TexPixelsAlpha8 == null && fonts.Textures[0].TexPixelsRGBA32 == null)
        {
            for (var i = 0; i < this.fontTextures.Length; i++)
            {
                if (fonts.Textures[i].TexID != this.fontTextures[i].Handle)
                    throw new InvalidOperationException($"Missing ImGui font page {i}.");
            }

            this.fontsDirty = false;
            return;
        }

        var pages = new IDalamudTextureWrap[fonts.Textures.Size];
        try
        {
            for (var i = 0; i < pages.Length; i++)
            {
                int width = 0, height = 0, bytespp = 0;
                byte* pixels = null;
                fonts.GetTexDataAsRGBA32(i, &pixels, ref width, ref height, ref bytespp);
                if (pixels == null)
                    throw new InvalidOperationException($"Missing ImGui font page {i}.");

                pages[i] = this.CreateTexture2D(
                    new(pixels, width * height * bytespp),
                    new(width, height, (int)DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM, width * bytespp),
                    false,
                    false,
                    false,
                    $"Font#{i}");
            }
        }
        catch
        {
            // These pages were never exposed. A repeated failure can prevent frame retirement.
            foreach (var page in pages)
                ((IDeferredDisposable?)page)?.RealDispose();
            throw;
        }

        var previous = this.fontTextures;
        for (var i = 0; i < pages.Length; i++)
            fonts.SetTexID(i, pages[i].Handle);
        this.fontTextures = pages;
        this.fontsDirty = false;
        fonts.ClearTexData();
        foreach (var page in previous)
            page.Dispose();
    }

    private void ResetRenderState(ImDrawDataPtr drawData, ID3D11RenderTargetView* target)
    {
        var ctx = this.context.Get();
        ctx->SetPredication(null, false);
        D3D11DeviceContextStateBackup.ComputeShaderState.UnbindOutputs(this.featureLevel, ctx);
        ctx->OMSetRenderTargets(1, &target, null);
        this.SetupRenderState(drawData);
    }

    /// <summary>
    /// Initializes the device context's render state to what we would use for rendering ImGui by default.
    /// </summary>
    /// <param name="drawData">The relevant ImGui draw data.</param>
    private void SetupRenderState(ImDrawDataPtr drawData)
    {
        var ctx = this.context.Get();
        ctx->IASetInputLayout(this.inputLayout);
        var buffer = this.vertexBuffer.Get();
        var stride = (uint)sizeof(ImDrawVert);
        var offset = 0u;
        ctx->IASetVertexBuffers(0, 1, &buffer, &stride, &offset);
        ctx->IASetIndexBuffer(this.indexBuffer, DXGI_FORMAT.DXGI_FORMAT_R16_UINT, 0);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);

        var viewport = new D3D11_VIEWPORT(0, 0, drawData.DisplaySize.X, drawData.DisplaySize.Y);
        ctx->RSSetState(this.rasterizerState);
        ctx->RSSetViewports(1, &viewport);

        var blendColor = default(Vector4);
        ctx->OMSetBlendState(this.blendState, (float*)&blendColor, 0xffffffff);
        ctx->OMSetDepthStencilState(this.depthStencilState, 0);

        ctx->VSSetShader(this.vertexShader.Get(), null, 0);
        buffer = this.vertexConstantBuffer.Get();
        ctx->VSSetConstantBuffers(0, 1, &buffer);

        ctx->PSSetShader(this.pixelShader, null, 0);
        ctx->PSSetSamplers(0, 1, this.sampler.GetAddressOf());

        ctx->GSSetShader(null, null, 0);
        ctx->HSSetShader(null, null, 0);
        ctx->DSSetShader(null, null, 0);
        ctx->CSSetShader(null, null, 0);
    }

    /// <summary>
    /// Creates objects from the device as necessary.<br />
    /// No-op if objects already are built.
    /// </summary>
    private void EnsureDeviceObjects()
    {
        ObjectDisposedException.ThrowIf(this.device.IsEmpty(), this);

        // Create the vertex shader
        if (this.vertexShader.IsEmpty() || this.inputLayout.IsEmpty())
        {
            using var stream = typeof(Dx11Renderer).Assembly.GetManifestResourceStream("imgui-vertex.hlsl.bytes")!;
            using var code = MemoryPool<byte>.Shared.Rent((int)stream.Length);
            stream.ReadExactly(code.Memory.Span[..(int)stream.Length]);
            using var shader = default(ComPtr<ID3D11VertexShader>);
            using var layout = default(ComPtr<ID3D11InputLayout>);
            fixed (byte* pArray = code.Memory.Span)
            fixed (void* pszPosition = "POSITION"u8)
            fixed (void* pszTexCoord = "TEXCOORD"u8)
            fixed (void* pszColor = "COLOR"u8)
            {
                this.device.Get()->CreateVertexShader(pArray, (nuint)stream.Length, null, shader.GetAddressOf()).ThrowOnError();

                var ied = stackalloc D3D11_INPUT_ELEMENT_DESC[]
                {
                    new()
                    {
                        SemanticName = (sbyte*)pszPosition,
                        Format = DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT,
                        AlignedByteOffset = uint.MaxValue,
                    },
                    new()
                    {
                        SemanticName = (sbyte*)pszTexCoord,
                        Format = DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT,
                        AlignedByteOffset = uint.MaxValue,
                    },
                    new()
                    {
                        SemanticName = (sbyte*)pszColor,
                        Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
                        AlignedByteOffset = uint.MaxValue,
                    },
                };
                this.device.Get()->CreateInputLayout(ied, 3, pArray, (nuint)stream.Length, layout.GetAddressOf())
                    .ThrowOnError();
            }

            shader.Swap(ref this.vertexShader);
            layout.Swap(ref this.inputLayout);
        }

        // Create the pixel shader
        if (this.pixelShader.IsEmpty())
            this.CreatePixelShader("imgui-frag.hlsl.bytes", ref this.pixelShader);

        // Create the sampler state
        if (this.sampler.IsEmpty())
        {
            var samplerDesc = new D3D11_SAMPLER_DESC
            {
                Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
                AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP,
                AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP,
                AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP,
                MipLODBias = 0,
                MaxAnisotropy = 0,
                ComparisonFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS,
                MinLOD = 0,
                MaxLOD = 0,
            };

            fixed (ID3D11SamplerState** ppSampler = &this.sampler.GetPinnableReference())
                this.device.Get()->CreateSamplerState(&samplerDesc, ppSampler).ThrowOnError();
        }

        // Dedicated sampler for blur passes to avoid sampling from opposite side of the screen at borders
        if (this.blurClampSampler.IsEmpty())
        {
            var clampDesc = new D3D11_SAMPLER_DESC
            {
                Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
                AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                MipLODBias = 0,
                MaxAnisotropy = 0,
                ComparisonFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS,
                MinLOD = 0,
                MaxLOD = 0,
            };

            fixed (ID3D11SamplerState** ppSampler = &this.blurClampSampler.GetPinnableReference())
                this.device.Get()->CreateSamplerState(&clampDesc, ppSampler).ThrowOnError();
        }

        // Create the constant buffer
        if (this.vertexConstantBuffer.IsEmpty())
        {
            var bufferDesc = new D3D11_BUFFER_DESC(
                (uint)sizeof(Matrix4x4),
                (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
                D3D11_USAGE.D3D11_USAGE_DYNAMIC,
                (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE);
            fixed (ID3D11Buffer** ppBuffer = &this.vertexConstantBuffer.GetPinnableReference())
                this.device.Get()->CreateBuffer(&bufferDesc, null, ppBuffer).ThrowOnError();
        }

        // Create the blending setup
        if (this.blendState.IsEmpty())
        {
            var blendStateDesc = new D3D11_BLEND_DESC
            {
                RenderTarget =
                {
                    e0 =
                    {
                        BlendEnable = true,
                        SrcBlend = D3D11_BLEND.D3D11_BLEND_SRC_ALPHA,
                        DestBlend = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA,
                        BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
                        SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_INV_DEST_ALPHA,
                        DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE,
                        BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
                        RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL,
                    },
                },
            };
            fixed (ID3D11BlendState** ppBlendState = &this.blendState.GetPinnableReference())
                this.device.Get()->CreateBlendState(&blendStateDesc, ppBlendState).ThrowOnError();
        }

        // Create the rasterizer state
        if (this.rasterizerState.IsEmpty())
        {
            var rasterizerDesc = new D3D11_RASTERIZER_DESC
            {
                FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID,
                CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE,
                ScissorEnable = true,
                DepthClipEnable = true,
            };
            fixed (ID3D11RasterizerState** ppRasterizerState = &this.rasterizerState.GetPinnableReference())
                this.device.Get()->CreateRasterizerState(&rasterizerDesc, ppRasterizerState).ThrowOnError();
        }

        // Create the depth-stencil State
        if (this.depthStencilState.IsEmpty())
        {
            var dsDesc = new D3D11_DEPTH_STENCIL_DESC
            {
                DepthEnable = false,
                DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL,
                DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS,
                StencilEnable = false,
                StencilReadMask = byte.MaxValue,
                StencilWriteMask = byte.MaxValue,
                FrontFace =
                {
                    StencilFailOp = D3D11_STENCIL_OP.D3D11_STENCIL_OP_KEEP,
                    StencilDepthFailOp = D3D11_STENCIL_OP.D3D11_STENCIL_OP_KEEP,
                    StencilPassOp = D3D11_STENCIL_OP.D3D11_STENCIL_OP_KEEP,
                    StencilFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS,
                },
                BackFace =
                {
                    StencilFailOp = D3D11_STENCIL_OP.D3D11_STENCIL_OP_KEEP,
                    StencilDepthFailOp = D3D11_STENCIL_OP.D3D11_STENCIL_OP_KEEP,
                    StencilPassOp = D3D11_STENCIL_OP.D3D11_STENCIL_OP_KEEP,
                    StencilFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS,
                },
            };
            fixed (ID3D11DepthStencilState** ppDepthStencilState = &this.depthStencilState.GetPinnableReference())
                this.device.Get()->CreateDepthStencilState(&dsDesc, ppDepthStencilState).ThrowOnError();
        }

        // Create the blur fullscreen vertex shader
        if (this.blurFullscreenVertexShader.IsEmpty())
        {
            using var stream = typeof(Dx11Renderer).Assembly.GetManifestResourceStream("blur-fullscreen.vs.bytes")!;
            using var code = MemoryPool<byte>.Shared.Rent((int)stream.Length);
            stream.ReadExactly(code.Memory.Span[..(int)stream.Length]);
            using var shader = default(ComPtr<ID3D11VertexShader>);
            fixed (byte* pArray = code.Memory.Span)
                this.device.Get()->CreateVertexShader(pArray, (nuint)stream.Length, null, shader.GetAddressOf()).ThrowOnError();
            shader.Swap(ref this.blurFullscreenVertexShader);
        }

        // Create the Kawase downsample pixel shader
        if (this.kawaseDownsamplePixelShader.IsEmpty())
            this.CreatePixelShader("kawase-downsample.ps.bytes", ref this.kawaseDownsamplePixelShader);

        // Create the Kawase intermediate upsample pixel shader
        if (this.kawaseUpsamplePixelShader.IsEmpty())
            this.CreatePixelShader("kawase-upsample.ps.bytes", ref this.kawaseUpsamplePixelShader);

        // Create the Kawase upsample + composite pixel shader
        if (this.kawaseUpsampleCompositePixelShader.IsEmpty())
            this.CreatePixelShader("kawase-upsample-composite.ps.bytes", ref this.kawaseUpsampleCompositePixelShader);

        // Create the blur constant buffer
        if (this.blurConstantBuffer.IsEmpty())
        {
            var bufferDesc = new D3D11_BUFFER_DESC(
                80,
                (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
                D3D11_USAGE.D3D11_USAGE_DYNAMIC,
                (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE);
            fixed (ID3D11Buffer** ppBuffer = &this.blurConstantBuffer.GetPinnableReference())
                this.device.Get()->CreateBuffer(&bufferDesc, null, ppBuffer).ThrowOnError();
        }

        if (this.blurNoiseTexture.IsEmpty() || this.blurNoiseSrv.IsEmpty())
            this.CreateNoiseTexture(MemoryPool<byte>.Shared);

        // Create the blur composite blend state with straight-alpha compositing
        if (this.blurBlendState.IsEmpty())
        {
            var blurBlendDesc = new D3D11_BLEND_DESC
            {
                RenderTarget =
                {
                    e0 =
                    {
                        BlendEnable = true,
                        SrcBlend = D3D11_BLEND.D3D11_BLEND_SRC_ALPHA,
                        DestBlend = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA,
                        BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
                        SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE,
                        DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA,
                        BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
                        RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL,
                    },
                },
            };
            fixed (ID3D11BlendState** ppBlendState = &this.blurBlendState.GetPinnableReference())
                this.device.Get()->CreateBlendState(&blurBlendDesc, ppBlendState).ThrowOnError();
        }

        this.CreateFontsTexture();
    }

    private void CreatePixelShader(string name, ref ComPtr<ID3D11PixelShader> target)
    {
        using var stream = typeof(Dx11Renderer).Assembly.GetManifestResourceStream(name)!;
        using var code = MemoryPool<byte>.Shared.Rent((int)stream.Length);
        stream.ReadExactly(code.Memory.Span[..(int)stream.Length]);
        using var shader = default(ComPtr<ID3D11PixelShader>);
        fixed (byte* bytes = code.Memory.Span)
            this.device.Get()->CreatePixelShader(bytes, (nuint)stream.Length, null, shader.GetAddressOf()).ThrowOnError();
        shader.Swap(ref target);
    }

    private void CreateNoiseTexture(MemoryPool<byte> pool)
    {
        using var pngStream = typeof(Dx11Renderer).Assembly.GetManifestResourceStream("blur-noise.png")!;
        using var pngBytes = pool.Rent((int)pngStream.Length);
        pngStream.ReadExactly(pngBytes.Memory.Span[..(int)pngStream.Length]);

        // WIC borrows the memory until the decoder and its stream are released.
        fixed (byte* pBytes = pngBytes.Memory.Span)
        {
            using var wicFactory = default(ComPtr<IWICImagingFactory>);
            fixed (Guid* pclsid = &CLSID.CLSID_WICImagingFactory)
            fixed (Guid* piid = &IID.IID_IWICImagingFactory)
                CoCreateInstance(pclsid, null, (uint)CLSCTX.CLSCTX_INPROC_SERVER, piid,
                    (void**)wicFactory.GetAddressOf()).ThrowOnError();

            using var wicStream = default(ComPtr<IWICStream>);
            wicFactory.Get()->CreateStream(wicStream.GetAddressOf()).ThrowOnError();
            wicStream.Get()->InitializeFromMemory(pBytes, (uint)pngStream.Length).ThrowOnError();

            using var decoder = default(ComPtr<IWICBitmapDecoder>);
            wicFactory.Get()->CreateDecoderFromStream(
                    (IStream*)wicStream.Get(), null,
                    WICDecodeOptions.WICDecodeMetadataCacheOnDemand,
                    decoder.GetAddressOf()).ThrowOnError();

            using var frame = default(ComPtr<IWICBitmapFrameDecode>);
            decoder.Get()->GetFrame(0, frame.GetAddressOf()).ThrowOnError();

            // Convert to BGRA32 for easy D3D11 upload
            var targetFmt = GUID.GUID_WICPixelFormat32bppBGRA;
            using var converter = default(ComPtr<IWICFormatConverter>);
            wicFactory.Get()->CreateFormatConverter(converter.GetAddressOf()).ThrowOnError();
            converter.Get()->Initialize(
                    (IWICBitmapSource*)frame.Get(), &targetFmt,
                    WICBitmapDitherType.WICBitmapDitherTypeNone,
                    null, 0.0, WICBitmapPaletteType.WICBitmapPaletteTypeCustom).ThrowOnError();

            uint noiseW, noiseH;
            converter.Get()->GetSize(&noiseW, &noiseH).ThrowOnError();
            var pitch = noiseW * 4;
            var size = checked((int)(noiseH * pitch));
            using var pixelBytes = pool.Rent(size);
            using var texture = default(ComPtr<ID3D11Texture2D>);
            fixed (byte* pPixels = pixelBytes.Memory.Span)
            {
                converter.Get()->CopyPixels(null, pitch, (uint)size, pPixels).ThrowOnError();

                var noiseDesc = new D3D11_TEXTURE2D_DESC
                {
                    Width = noiseW,
                    Height = noiseH,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                    SampleDesc = new(1, 0),
                    Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
                    BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
                };
                var subData = new D3D11_SUBRESOURCE_DATA { pSysMem = pPixels, SysMemPitch = pitch };
                this.device.Get()->CreateTexture2D(&noiseDesc, &subData, texture.GetAddressOf()).ThrowOnError();
            }

            using var view = default(ComPtr<ID3D11ShaderResourceView>);
            this.device.Get()->CreateShaderResourceView(
                (ID3D11Resource*)texture.Get(), null, view.GetAddressOf()).ThrowOnError();

            texture.Swap(ref this.blurNoiseTexture);
            view.Swap(ref this.blurNoiseSrv);
        }
    }

    private void ReleaseUnmanagedResources()
    {
        if (this.releaseUnmanagedResourceCalled)
            return;
        this.releaseUnmanagedResourceCalled = true;
        this.gpuTiming?.Dispose();

        if (this.mainViewport is not null)
        {
            this.mainViewport.Dispose();
            var vp = ImGui.GetPlatformIO().Viewports[0];
            vp.RendererUserData = null;
        }

        if (this.viewportHandler is not null)
        {
            // Viewport destruction still needs the registered renderer callbacks.
            ImGui.DestroyPlatformWindows();
            this.viewportHandler.Dispose();
        }

        // Earlier construction failures have no renderer registration or font IDs to clear.
        if (this.renderNamePtr != 0)
        {
            var io = ImGui.GetIO();
            if (io.Handle->BackendRendererName == (void*)this.renderNamePtr)
                io.Handle->BackendRendererName = null;
            Marshal.FreeHGlobal(this.renderNamePtr);

            foreach (var i in Enumerable.Range(0, io.Fonts.Textures.Size))
                io.Fonts.SetTexID(i, ImTextureID.Null);
        }

        foreach (var fontResourceView in this.fontTextures)
            fontResourceView.Dispose();

        this.device.Reset();
        this.constantBufferContext.Reset();
        this.context.Reset();
        this.vertexShader.Reset();
        this.pixelShader.Reset();
        this.sampler.Reset();
        this.inputLayout.Reset();
        this.vertexConstantBuffer.Reset();
        this.blendState.Reset();
        this.rasterizerState.Reset();
        this.depthStencilState.Reset();
        this.vertexBuffer.Reset();
        this.indexBuffer.Reset();
        this.ReleaseCallbackLayers();
        this.makeStraightShader.Reset();
        this.blurFullscreenVertexShader.Reset();
        this.kawaseDownsamplePixelShader.Reset();
        this.kawaseUpsamplePixelShader.Reset();
        this.kawaseUpsampleCompositePixelShader.Reset();
        this.blurConstantBuffer.Reset();
        this.blurClampSampler.Reset();
        this.blurBlendState.Reset();
        this.blurCaptureTexture.Reset();
        this.blurCaptureSrv.Reset();
        this.blurHalfTexture.Reset();
        this.blurHalfSrv.Reset();
        this.blurHalfRtv.Reset();
        this.blurQuarterTexture.Reset();
        this.blurQuarterSrv.Reset();
        this.blurQuarterRtv.Reset();
        this.blurEighthTexture.Reset();
        this.blurEighthSrv.Reset();
        this.blurEighthRtv.Reset();
        this.blurNoiseTexture.Reset();
        this.blurNoiseSrv.Reset();
        this.dcompDevice.Reset();
    }
}
