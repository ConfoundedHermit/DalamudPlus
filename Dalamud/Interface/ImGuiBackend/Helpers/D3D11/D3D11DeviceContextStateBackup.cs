using System.Runtime.InteropServices;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Interface.ImGuiBackend.Helpers.D3D11;

/// <summary>
/// Captures states of a <see cref="ID3D11DeviceContext"/>.
/// </summary>
internal unsafe struct D3D11DeviceContextStateBackup : IDisposable
{
    private InputAssemblerState inputAssemblerState;
    private RasterizerState rasterizerState;
    private OutputMergerState outputMergerState;
    private ConstantBufferState constantBufferState;
    private VertexShaderState vertexShaderState;
    private HullShaderState hullShaderState;
    private DomainShaderState domainShaderState;
    private GeometryShaderState geometryShaderState;
    private PixelShaderState pixelShaderState;
    private ComputeShaderState computeShaderState;
    private D3D11PredicationScope predication;

    /// <summary>
    /// Initializes a new instance of the <see cref="D3D11DeviceContextStateBackup"/> struct,
    /// by capturing all states of a <see cref="ID3D11DeviceContext"/>.
    /// </summary>
    /// <param name="featureLevel">The feature level.</param>
    /// <param name="ctx">The device context.</param>
    /// <param name="ranges">The same context with constant buffer offsetting support, or null.</param>
    public D3D11DeviceContextStateBackup(D3D_FEATURE_LEVEL featureLevel, ID3D11DeviceContext* ctx, ID3D11DeviceContext1* ranges)
    {
        this.inputAssemblerState = InputAssemblerState.From(ctx);
        this.rasterizerState = RasterizerState.From(ctx);
        this.outputMergerState = OutputMergerState.From(featureLevel, ctx);
        this.constantBufferState = ConstantBufferState.From(ctx, ranges);
        this.vertexShaderState = VertexShaderState.From(ctx);
        this.hullShaderState = HullShaderState.From(ctx);
        this.domainShaderState = DomainShaderState.From(ctx);
        this.geometryShaderState = GeometryShaderState.From(ctx);
        this.pixelShaderState = PixelShaderState.From(ctx);
        this.computeShaderState = ComputeShaderState.From(featureLevel, ctx);
        this.predication = new(ctx, restoreUnbound: true);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        // D3D11 rejects input bindings that overlap a writable view left by the pass.
        this.predication.Dispose();
        this.outputMergerState.Dispose();
        this.computeShaderState.Dispose();
        this.inputAssemblerState.Dispose();
        this.rasterizerState.Dispose();
        this.constantBufferState.Dispose();
        this.vertexShaderState.Dispose();
        this.hullShaderState.Dispose();
        this.domainShaderState.Dispose();
        this.geometryShaderState.Dispose();
        this.pixelShaderState.Dispose();
    }

    /// <summary>
    /// Captures Input Assembler states of a <see cref="ID3D11DeviceContext"/>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct InputAssemblerState : IDisposable
    {
        private const int BufferCount = TerraFX.Interop.DirectX.D3D11.D3D11_IA_VERTEX_INPUT_RESOURCE_SLOT_COUNT;

        private ComPtr<ID3D11DeviceContext> context;
        private ComPtr<ID3D11InputLayout> layout;
        private ComPtr<ID3D11Buffer> indexBuffer;
        private DXGI_FORMAT indexFormat;
        private uint indexOffset;
        private D3D_PRIMITIVE_TOPOLOGY topology;
        private fixed ulong buffers[BufferCount];
        private fixed uint strides[BufferCount];
        private fixed uint offsets[BufferCount];

        /// <summary>
        /// Creates a new instance of <see cref="InputAssemblerState"/> from <paramref name="ctx"/>.
        /// </summary>
        /// <param name="ctx">The device context.</param>
        /// <returns>The captured state.</returns>
        public static InputAssemblerState From(ID3D11DeviceContext* ctx)
        {
            var state = default(InputAssemblerState);
            state.context.Attach(ctx);
            ctx->AddRef();
            ctx->IAGetInputLayout(state.layout.GetAddressOf());
            ctx->IAGetPrimitiveTopology(&state.topology);
            ctx->IAGetIndexBuffer(state.indexBuffer.GetAddressOf(), &state.indexFormat, &state.indexOffset);
            ctx->IAGetVertexBuffers(0, BufferCount, (ID3D11Buffer**)state.buffers, state.strides, state.offsets);
            return state;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            var ctx = this.context.Get();
            if (ctx is null)
                return;

            fixed (InputAssemblerState* pThis = &this)
            {
                ctx->IASetInputLayout(pThis->layout);
                ctx->IASetPrimitiveTopology(pThis->topology);
                ctx->IASetIndexBuffer(pThis->indexBuffer, pThis->indexFormat, pThis->indexOffset);
                ctx->IASetVertexBuffers(0, BufferCount, (ID3D11Buffer**)pThis->buffers, pThis->strides, pThis->offsets);

                pThis->context.Dispose();
                pThis->layout.Dispose();
                pThis->indexBuffer.Dispose();
                foreach (ref var b in new Span<ComPtr<ID3D11Buffer>>(pThis->buffers, BufferCount))
                    b.Dispose();
            }
        }
    }

    /// <summary>
    /// Captures Rasterizer states of a <see cref="ID3D11DeviceContext"/>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RasterizerState : IDisposable
    {
        private const int Capacity = TerraFX.Interop.DirectX.D3D11.D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE;

        private ComPtr<ID3D11DeviceContext> context;
        private ComPtr<ID3D11RasterizerState> state;
        private uint viewportCount;
        private uint scissorRectCount;
        private fixed byte viewports[24 * Capacity];
        private fixed byte scissorRects[16 * Capacity];

        /// <summary>
        /// Creates a new instance of <see cref="RasterizerState"/> from <paramref name="ctx"/>.
        /// </summary>
        /// <param name="ctx">The device context.</param>
        /// <returns>The captured state.</returns>
        public static RasterizerState From(ID3D11DeviceContext* ctx)
        {
            var state = default(RasterizerState);
            state.context.Attach(ctx);
            ctx->AddRef();
            ctx->RSGetState(state.state.GetAddressOf());

            // Each getter replaces the buffer capacity with its own number of bound slots.
            state.viewportCount = Capacity;
            ctx->RSGetViewports(&state.viewportCount, (D3D11_VIEWPORT*)state.viewports);
            state.scissorRectCount = Capacity;
            ctx->RSGetScissorRects(&state.scissorRectCount, (RECT*)state.scissorRects);
            return state;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            var ctx = this.context.Get();
            if (ctx is null)
                return;

            fixed (RasterizerState* pThis = &this)
            {
                ctx->RSSetState(pThis->state);
                ctx->RSSetViewports(pThis->viewportCount, (D3D11_VIEWPORT*)pThis->viewports);
                ctx->RSSetScissorRects(pThis->scissorRectCount, (RECT*)pThis->scissorRects);

                pThis->context.Dispose();
                pThis->state.Dispose();
            }
        }
    }

    /// <summary>
    /// Captures Output Merger states of a <see cref="ID3D11DeviceContext"/>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct OutputMergerState : IDisposable
    {
        private const int RtvCount = TerraFX.Interop.DirectX.D3D11.D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT;
        private const int UavCountMax = TerraFX.Interop.DirectX.D3D11.D3D11_1_UAV_SLOT_COUNT;

        private ComPtr<ID3D11DeviceContext> context;
        private ComPtr<ID3D11BlendState> blendState;
        private fixed float blendFactor[4];
        private uint sampleMask;
        private uint stencilRef;
        private ComPtr<ID3D11DepthStencilState> depthStencilState;
        private fixed ulong rtvs[RtvCount]; // ID3D11RenderTargetView*[RtvCount]
        private ComPtr<ID3D11DepthStencilView> dsv;
        private fixed ulong uavs[UavCountMax]; // ID3D11UnorderedAccessView*[UavCount]
        private int uavCount;

        /// <summary>
        /// Creates a new instance of <see cref="OutputMergerState"/> from <paramref name="ctx"/>.
        /// </summary>
        /// <param name="featureLevel">The feature level.</param>
        /// <param name="ctx">The device context.</param>
        /// <returns>The captured state.</returns>
        public static OutputMergerState From(D3D_FEATURE_LEVEL featureLevel, ID3D11DeviceContext* ctx)
        {
            var state = default(OutputMergerState);
            state.uavCount = featureLevel >= D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_1
                                 ? TerraFX.Interop.DirectX.D3D11.D3D11_1_UAV_SLOT_COUNT
                                 : TerraFX.Interop.DirectX.D3D11.D3D11_PS_CS_UAV_REGISTER_COUNT;
            state.context.Attach(ctx);
            ctx->AddRef();
            ctx->OMGetBlendState(state.blendState.GetAddressOf(), state.blendFactor, &state.sampleMask);
            ctx->OMGetDepthStencilState(state.depthStencilState.GetAddressOf(), &state.stencilRef);
            ctx->OMGetRenderTargetsAndUnorderedAccessViews(
                RtvCount,
                (ID3D11RenderTargetView**)state.rtvs,
                state.dsv.GetAddressOf(),
                0,
                (uint)state.uavCount,
                (ID3D11UnorderedAccessView**)state.uavs);
            return state;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            var ctx = this.context.Get();
            if (ctx is null)
                return;

            fixed (OutputMergerState* pThis = &this)
            {
                ctx->OMSetBlendState(pThis->blendState, pThis->blendFactor, pThis->sampleMask);
                ctx->OMSetDepthStencilState(pThis->depthStencilState, pThis->stencilRef);
                // Render targets and UAVs share output slots; trim null bounds without overlapping their ranges.
                var rtvc = (uint)RtvCount;
                while (rtvc > 0 && pThis->rtvs[rtvc - 1] == 0)
                    rtvc--;

                var uavlb = rtvc;
                while (uavlb < this.uavCount && pThis->uavs[uavlb] == 0)
                    uavlb++;

                var uavc = (uint)this.uavCount;
                while (uavc > uavlb && pThis->uavs[uavc - 1] == 0)
                    uavc--;
                uavc -= uavlb;

                if (uavc == 0)
                {
                    // The combined setter requires UAVStartSlot >= NumRTVs even for an empty UAV range.
                    ctx->OMSetRenderTargets(rtvc, (ID3D11RenderTargetView**)pThis->rtvs, pThis->dsv);
                }
                else
                {
                    // The UAV pointer starts at the first restored slot, matching UAVStartSlot.
                    var preserveCounters = stackalloc uint[UavCountMax];
                    new Span<uint>(preserveCounters, (int)uavc).Fill(uint.MaxValue);
                    ctx->OMSetRenderTargetsAndUnorderedAccessViews(
                        rtvc,
                        (ID3D11RenderTargetView**)pThis->rtvs,
                        pThis->dsv,
                        uavlb,
                        uavc,
                        (ID3D11UnorderedAccessView**)pThis->uavs + uavlb,
                        preserveCounters);
                }

                this.context.Reset();
                this.blendState.Reset();
                this.depthStencilState.Reset();
                this.dsv.Reset();
                foreach (ref var b in new Span<ComPtr<ID3D11RenderTargetView>>(pThis->rtvs, RtvCount))
                    b.Dispose();
                foreach (ref var b in new Span<ComPtr<ID3D11UnorderedAccessView>>(pThis->uavs, this.uavCount))
                    b.Dispose();
            }
        }
    }

    /// <summary>
    /// Captures the constant buffer bindings of all six shader stages. The legacy setters reset
    /// the shader-visible range even when the buffer pointer is unchanged.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ConstantBufferState : IDisposable
    {
        private const int SlotCount = TerraFX.Interop.DirectX.D3D11.D3D11_COMMONSHADER_CONSTANT_BUFFER_API_SLOT_COUNT;
        private const int Vertex = 0;
        private const int Hull = Vertex + SlotCount;
        private const int Domain = Hull + SlotCount;
        private const int Geometry = Domain + SlotCount;
        private const int Pixel = Geometry + SlotCount;
        private const int Compute = Pixel + SlotCount;
        private const int Total = Compute + SlotCount;

        private ComPtr<ID3D11DeviceContext> context;
        private ComPtr<ID3D11DeviceContext1> rangeContext;
        private fixed ulong buffers[Total];
        private fixed uint firstConstants[Total];
        private fixed uint constantCounts[Total];

        /// <summary>Captures every slot using the most capable available interface.</summary>
        /// <param name="ctx">The device context.</param>
        /// <param name="ranges">The same context with constant buffer offsetting support, or null.</param>
        /// <returns>The captured state.</returns>
        public static ConstantBufferState From(ID3D11DeviceContext* ctx, ID3D11DeviceContext1* ranges)
        {
            var state = default(ConstantBufferState);
            var buffers = (ID3D11Buffer**)state.buffers;
            if (ranges is null)
            {
                state.context = new(ctx);
                ctx->VSGetConstantBuffers(0, SlotCount, buffers + Vertex);
                ctx->HSGetConstantBuffers(0, SlotCount, buffers + Hull);
                ctx->DSGetConstantBuffers(0, SlotCount, buffers + Domain);
                ctx->GSGetConstantBuffers(0, SlotCount, buffers + Geometry);
                ctx->PSGetConstantBuffers(0, SlotCount, buffers + Pixel);
                ctx->CSGetConstantBuffers(0, SlotCount, buffers + Compute);
            }
            else
            {
                state.rangeContext = new(ranges);
                var first = state.firstConstants;
                var counts = state.constantCounts;
                ranges->VSGetConstantBuffers1(0, SlotCount, buffers + Vertex, first + Vertex, counts + Vertex);
                ranges->HSGetConstantBuffers1(0, SlotCount, buffers + Hull, first + Hull, counts + Hull);
                ranges->DSGetConstantBuffers1(0, SlotCount, buffers + Domain, first + Domain, counts + Domain);
                ranges->GSGetConstantBuffers1(0, SlotCount, buffers + Geometry, first + Geometry, counts + Geometry);
                ranges->PSGetConstantBuffers1(0, SlotCount, buffers + Pixel, first + Pixel, counts + Pixel);
                ranges->CSGetConstantBuffers1(0, SlotCount, buffers + Compute, first + Compute, counts + Compute);
            }

            return state;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            fixed (ConstantBufferState* state = &this)
            {
                var buffers = (ID3D11Buffer**)state->buffers;
                var ranges = state->rangeContext.Get();
                if (ranges is null)
                {
                    var ctx = state->context.Get();
                    if (ctx is null)
                        return;

                    ctx->VSSetConstantBuffers(0, SlotCount, buffers + Vertex);
                    ctx->HSSetConstantBuffers(0, SlotCount, buffers + Hull);
                    ctx->DSSetConstantBuffers(0, SlotCount, buffers + Domain);
                    ctx->GSSetConstantBuffers(0, SlotCount, buffers + Geometry);
                    ctx->PSSetConstantBuffers(0, SlotCount, buffers + Pixel);
                    ctx->CSSetConstantBuffers(0, SlotCount, buffers + Compute);
                    state->context.Dispose();
                }
                else
                {
                    var first = state->firstConstants;
                    var counts = state->constantCounts;
                    ranges->VSSetConstantBuffers1(0, SlotCount, buffers + Vertex, first + Vertex, counts + Vertex);
                    ranges->HSSetConstantBuffers1(0, SlotCount, buffers + Hull, first + Hull, counts + Hull);
                    ranges->DSSetConstantBuffers1(0, SlotCount, buffers + Domain, first + Domain, counts + Domain);
                    ranges->GSSetConstantBuffers1(0, SlotCount, buffers + Geometry, first + Geometry, counts + Geometry);
                    ranges->PSSetConstantBuffers1(0, SlotCount, buffers + Pixel, first + Pixel, counts + Pixel);
                    ranges->CSSetConstantBuffers1(0, SlotCount, buffers + Compute, first + Compute, counts + Compute);
                    state->rangeContext.Dispose();
                }

                foreach (ref var buffer in new Span<ComPtr<ID3D11Buffer>>(buffers, Total))
                    buffer.Dispose();
            }
        }
    }

    /// <summary>
    /// Captures Vertex Shader states of a <see cref="ID3D11DeviceContext"/>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct VertexShaderState : IDisposable
    {
        private const int SamplerCount = TerraFX.Interop.DirectX.D3D11.D3D11_COMMONSHADER_SAMPLER_SLOT_COUNT;
        private const int ResourceCount = TerraFX.Interop.DirectX.D3D11.D3D11_COMMONSHADER_INPUT_RESOURCE_SLOT_COUNT;
        private const int ClassInstanceCount = 256; // According to msdn

        private ComPtr<ID3D11DeviceContext> context;
        private ComPtr<ID3D11VertexShader> shader;
        private fixed ulong insts[ClassInstanceCount];
        private fixed ulong samplers[SamplerCount];
        private fixed ulong resources[ResourceCount];
        private uint instCount;

        /// <summary>
        /// Creates a new instance of <see cref="VertexShaderState"/> from <paramref name="ctx"/>.
        /// </summary>
        /// <param name="ctx">The device context.</param>
        /// <returns>The captured state.</returns>
        public static VertexShaderState From(ID3D11DeviceContext* ctx)
        {
            var state = default(VertexShaderState);
            state.context.Attach(ctx);
            ctx->AddRef();
            state.instCount = ClassInstanceCount;
            ctx->VSGetShader(state.shader.GetAddressOf(), (ID3D11ClassInstance**)state.insts, &state.instCount);
            ctx->VSGetSamplers(0, SamplerCount, (ID3D11SamplerState**)state.samplers);
            ctx->VSGetShaderResources(0, ResourceCount, (ID3D11ShaderResourceView**)state.resources);
            return state;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            var ctx = this.context.Get();
            if (ctx is null)
                return;

            fixed (VertexShaderState* pThis = &this)
            {
                ctx->VSSetShader(pThis->shader, (ID3D11ClassInstance**)pThis->insts, pThis->instCount);
                ctx->VSSetSamplers(0, SamplerCount, (ID3D11SamplerState**)pThis->samplers);
                ctx->VSSetShaderResources(0, ResourceCount, (ID3D11ShaderResourceView**)pThis->resources);

                foreach (ref var b in new Span<ComPtr<ID3D11SamplerState>>(pThis->samplers, SamplerCount))
                    b.Dispose();
                foreach (ref var b in new Span<ComPtr<ID3D11ShaderResourceView>>(pThis->resources, ResourceCount))
                    b.Dispose();
                foreach (ref var b in new Span<ComPtr<ID3D11ClassInstance>>(pThis->insts, (int)pThis->instCount))
                    b.Dispose();
                pThis->context.Dispose();
                pThis->shader.Dispose();
            }
        }
    }

    /// <summary>
    /// Captures Hull Shader states of a <see cref="ID3D11DeviceContext"/>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct HullShaderState : IDisposable
    {
        private const int SamplerCount = TerraFX.Interop.DirectX.D3D11.D3D11_COMMONSHADER_SAMPLER_SLOT_COUNT;
        private const int ResourceCount = TerraFX.Interop.DirectX.D3D11.D3D11_COMMONSHADER_INPUT_RESOURCE_SLOT_COUNT;
        private const int ClassInstanceCount = 256; // According to msdn

        private ComPtr<ID3D11DeviceContext> context;
        private ComPtr<ID3D11HullShader> shader;
        private fixed ulong insts[ClassInstanceCount];
        private fixed ulong samplers[SamplerCount];
        private fixed ulong resources[ResourceCount];
        private uint instCount;

        /// <summary>
        /// Creates a new instance of <see cref="HullShaderState"/> from <paramref name="ctx"/>.
        /// </summary>
        /// <param name="ctx">The device context.</param>
        /// <returns>The captured state.</returns>
        public static HullShaderState From(ID3D11DeviceContext* ctx)
        {
            var state = default(HullShaderState);
            state.context.Attach(ctx);
            ctx->AddRef();
            state.instCount = ClassInstanceCount;
            ctx->HSGetShader(state.shader.GetAddressOf(), (ID3D11ClassInstance**)state.insts, &state.instCount);
            ctx->HSGetSamplers(0, SamplerCount, (ID3D11SamplerState**)state.samplers);
            ctx->HSGetShaderResources(0, ResourceCount, (ID3D11ShaderResourceView**)state.resources);
            return state;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            var ctx = this.context.Get();
            if (ctx is null)
                return;

            fixed (HullShaderState* pThis = &this)
            {
                ctx->HSSetShader(pThis->shader, (ID3D11ClassInstance**)pThis->insts, pThis->instCount);
                ctx->HSSetSamplers(0, SamplerCount, (ID3D11SamplerState**)pThis->samplers);
                ctx->HSSetShaderResources(0, ResourceCount, (ID3D11ShaderResourceView**)pThis->resources);

                foreach (ref var b in new Span<ComPtr<ID3D11SamplerState>>(pThis->samplers, SamplerCount))
                    b.Dispose();
                foreach (ref var b in new Span<ComPtr<ID3D11ShaderResourceView>>(pThis->resources, ResourceCount))
                    b.Dispose();
                foreach (ref var b in new Span<ComPtr<ID3D11ClassInstance>>(pThis->insts, (int)pThis->instCount))
                    b.Dispose();
                pThis->context.Dispose();
                pThis->shader.Dispose();
            }
        }
    }

    /// <summary>
    /// Captures Domain Shader states of a <see cref="ID3D11DeviceContext"/>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct DomainShaderState : IDisposable
    {
        private const int SamplerCount = TerraFX.Interop.DirectX.D3D11.D3D11_COMMONSHADER_SAMPLER_SLOT_COUNT;
        private const int ResourceCount = TerraFX.Interop.DirectX.D3D11.D3D11_COMMONSHADER_INPUT_RESOURCE_SLOT_COUNT;
        private const int ClassInstanceCount = 256; // According to msdn

        private ComPtr<ID3D11DeviceContext> context;
        private ComPtr<ID3D11DomainShader> shader;
        private fixed ulong insts[ClassInstanceCount];
        private fixed ulong samplers[SamplerCount];
        private fixed ulong resources[ResourceCount];
        private uint instCount;

        /// <summary>
        /// Creates a new instance of <see cref="DomainShaderState"/> from <paramref name="ctx"/>.
        /// </summary>
        /// <param name="ctx">The device context.</param>
        /// <returns>The captured state.</returns>
        public static DomainShaderState From(ID3D11DeviceContext* ctx)
        {
            var state = default(DomainShaderState);
            state.context.Attach(ctx);
            ctx->AddRef();
            state.instCount = ClassInstanceCount;
            ctx->DSGetShader(state.shader.GetAddressOf(), (ID3D11ClassInstance**)state.insts, &state.instCount);
            ctx->DSGetSamplers(0, SamplerCount, (ID3D11SamplerState**)state.samplers);
            ctx->DSGetShaderResources(0, ResourceCount, (ID3D11ShaderResourceView**)state.resources);
            return state;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            var ctx = this.context.Get();
            if (ctx is null)
                return;

            fixed (DomainShaderState* pThis = &this)
            {
                ctx->DSSetShader(pThis->shader, (ID3D11ClassInstance**)pThis->insts, pThis->instCount);
                ctx->DSSetSamplers(0, SamplerCount, (ID3D11SamplerState**)pThis->samplers);
                ctx->DSSetShaderResources(0, ResourceCount, (ID3D11ShaderResourceView**)pThis->resources);

                foreach (ref var b in new Span<ComPtr<ID3D11SamplerState>>(pThis->samplers, SamplerCount))
                    b.Dispose();
                foreach (ref var b in new Span<ComPtr<ID3D11ShaderResourceView>>(pThis->resources, ResourceCount))
                    b.Dispose();
                foreach (ref var b in new Span<ComPtr<ID3D11ClassInstance>>(pThis->insts, (int)pThis->instCount))
                    b.Dispose();
                pThis->context.Dispose();
                pThis->shader.Dispose();
            }
        }
    }

    /// <summary>
    /// Captures Geometry Shader states of a <see cref="ID3D11DeviceContext"/>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct GeometryShaderState : IDisposable
    {
        private const int SamplerCount = TerraFX.Interop.DirectX.D3D11.D3D11_COMMONSHADER_SAMPLER_SLOT_COUNT;
        private const int ResourceCount = TerraFX.Interop.DirectX.D3D11.D3D11_COMMONSHADER_INPUT_RESOURCE_SLOT_COUNT;
        private const int ClassInstanceCount = 256; // According to msdn

        private ComPtr<ID3D11DeviceContext> context;
        private ComPtr<ID3D11GeometryShader> shader;
        private fixed ulong insts[ClassInstanceCount];
        private fixed ulong samplers[SamplerCount];
        private fixed ulong resources[ResourceCount];
        private uint instCount;

        /// <summary>
        /// Creates a new instance of <see cref="GeometryShaderState"/> from <paramref name="ctx"/>.
        /// </summary>
        /// <param name="ctx">The device context.</param>
        /// <returns>The captured state.</returns>
        public static GeometryShaderState From(ID3D11DeviceContext* ctx)
        {
            var state = default(GeometryShaderState);
            state.context.Attach(ctx);
            ctx->AddRef();
            state.instCount = ClassInstanceCount;
            ctx->GSGetShader(state.shader.GetAddressOf(), (ID3D11ClassInstance**)state.insts, &state.instCount);
            ctx->GSGetSamplers(0, SamplerCount, (ID3D11SamplerState**)state.samplers);
            ctx->GSGetShaderResources(0, ResourceCount, (ID3D11ShaderResourceView**)state.resources);
            return state;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            var ctx = this.context.Get();
            if (ctx is null)
                return;

            fixed (GeometryShaderState* pThis = &this)
            {
                ctx->GSSetShader(pThis->shader, (ID3D11ClassInstance**)pThis->insts, pThis->instCount);
                ctx->GSSetSamplers(0, SamplerCount, (ID3D11SamplerState**)pThis->samplers);
                ctx->GSSetShaderResources(0, ResourceCount, (ID3D11ShaderResourceView**)pThis->resources);

                foreach (ref var b in new Span<ComPtr<ID3D11SamplerState>>(pThis->samplers, SamplerCount))
                    b.Dispose();
                foreach (ref var b in new Span<ComPtr<ID3D11ShaderResourceView>>(pThis->resources, ResourceCount))
                    b.Dispose();
                foreach (ref var b in new Span<ComPtr<ID3D11ClassInstance>>(pThis->insts, (int)pThis->instCount))
                    b.Dispose();
                pThis->context.Dispose();
                pThis->shader.Dispose();
            }
        }
    }

    /// <summary>
    /// Captures Pixel Shader states of a <see cref="ID3D11DeviceContext"/>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PixelShaderState : IDisposable
    {
        private const int SamplerCount = TerraFX.Interop.DirectX.D3D11.D3D11_COMMONSHADER_SAMPLER_SLOT_COUNT;
        private const int ResourceCount = TerraFX.Interop.DirectX.D3D11.D3D11_COMMONSHADER_INPUT_RESOURCE_SLOT_COUNT;
        private const int ClassInstanceCount = 256; // According to msdn

        private ComPtr<ID3D11DeviceContext> context;
        private ComPtr<ID3D11PixelShader> shader;
        private fixed ulong insts[ClassInstanceCount];
        private fixed ulong samplers[SamplerCount];
        private fixed ulong resources[ResourceCount];
        private uint instCount;

        /// <summary>
        /// Creates a new instance of <see cref="PixelShaderState"/> from <paramref name="ctx"/>.
        /// </summary>
        /// <param name="ctx">The device context.</param>
        /// <returns>The captured state.</returns>
        public static PixelShaderState From(ID3D11DeviceContext* ctx)
        {
            var state = default(PixelShaderState);
            state.context.Attach(ctx);
            ctx->AddRef();
            state.instCount = ClassInstanceCount;
            ctx->PSGetShader(state.shader.GetAddressOf(), (ID3D11ClassInstance**)state.insts, &state.instCount);
            ctx->PSGetSamplers(0, SamplerCount, (ID3D11SamplerState**)state.samplers);
            ctx->PSGetShaderResources(0, ResourceCount, (ID3D11ShaderResourceView**)state.resources);
            return state;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            var ctx = this.context.Get();
            if (ctx is null)
                return;

            fixed (PixelShaderState* pThis = &this)
            {
                ctx->PSSetShader(pThis->shader, (ID3D11ClassInstance**)pThis->insts, pThis->instCount);
                ctx->PSSetSamplers(0, SamplerCount, (ID3D11SamplerState**)pThis->samplers);
                ctx->PSSetShaderResources(0, ResourceCount, (ID3D11ShaderResourceView**)pThis->resources);

                foreach (ref var b in new Span<ComPtr<ID3D11SamplerState>>(pThis->samplers, SamplerCount))
                    b.Dispose();
                foreach (ref var b in new Span<ComPtr<ID3D11ShaderResourceView>>(pThis->resources, ResourceCount))
                    b.Dispose();
                foreach (ref var b in new Span<ComPtr<ID3D11ClassInstance>>(pThis->insts, (int)pThis->instCount))
                    b.Dispose();
                pThis->context.Dispose();
                pThis->shader.Dispose();
            }
        }
    }

    /// <summary>
    /// Captures Compute Shader states of a <see cref="ID3D11DeviceContext"/>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ComputeShaderState : IDisposable
    {
        private const int SamplerCount = TerraFX.Interop.DirectX.D3D11.D3D11_COMMONSHADER_SAMPLER_SLOT_COUNT;
        private const int ResourceCount = TerraFX.Interop.DirectX.D3D11.D3D11_COMMONSHADER_INPUT_RESOURCE_SLOT_COUNT;
        private const int InstanceCount = 256; // According to msdn
        private const int UavCountMax = TerraFX.Interop.DirectX.D3D11.D3D11_1_UAV_SLOT_COUNT;

        private ComPtr<ID3D11DeviceContext> context;
        private ComPtr<ID3D11ComputeShader> shader;
        private fixed ulong insts[InstanceCount];     // ID3D11ClassInstance*[InstanceCount]
        private fixed ulong samplers[SamplerCount];   // ID3D11SamplerState*[SamplerCount]
        private fixed ulong resources[ResourceCount]; // ID3D11ShaderResourceView*[ResourceCount]
        private fixed ulong uavs[UavCountMax];        // ID3D11UnorderedAccessView*[UavCountMax]
        private uint instCount;
        private int uavCount;

        /// <summary>
        /// Creates a new instance of <see cref="ComputeShaderState"/> from <paramref name="ctx"/>.
        /// </summary>
        /// <param name="featureLevel">The feature level.</param>
        /// <param name="ctx">The device context.</param>
        /// <returns>The captured state.</returns>
        public static ComputeShaderState From(D3D_FEATURE_LEVEL featureLevel, ID3D11DeviceContext* ctx)
        {
            var state = default(ComputeShaderState);
            state.uavCount = GetUavCount(featureLevel);
            state.context.Attach(ctx);
            ctx->AddRef();
            state.instCount = InstanceCount;
            ctx->CSGetShader(state.shader.GetAddressOf(), (ID3D11ClassInstance**)state.insts, &state.instCount);
            ctx->CSGetSamplers(0, SamplerCount, (ID3D11SamplerState**)state.samplers);
            ctx->CSGetShaderResources(0, ResourceCount, (ID3D11ShaderResourceView**)state.resources);
            ctx->CSGetUnorderedAccessViews(0, (uint)state.uavCount, (ID3D11UnorderedAccessView**)state.uavs);
            // Setting our render target replaces OM outputs. Compute UAVs survive that call
            // and can prevent any command in this pass from sampling its texture.
            if (new ReadOnlySpan<ulong>(state.uavs, state.uavCount).ContainsAnyExcept(0UL))
                UnbindOutputs(featureLevel, ctx);
            return state;
        }

        /// <summary>Removes writable compute bindings before a pass or a requested reset.</summary>
        /// <param name="featureLevel">The device feature level.</param>
        /// <param name="ctx">The immediate context.</param>
        public static void UnbindOutputs(D3D_FEATURE_LEVEL featureLevel, ID3D11DeviceContext* ctx)
        {
            var count = GetUavCount(featureLevel);
            var empty = stackalloc nint[UavCountMax];
            new Span<nint>(empty, count).Clear();
            ctx->CSSetUnorderedAccessViews(0, (uint)count, (ID3D11UnorderedAccessView**)empty, null);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            var ctx = this.context.Get();
            if (ctx is null)
                return;

            fixed (ComputeShaderState* pThis = &this)
            {
                var preserveCounters = stackalloc uint[UavCountMax];
                new Span<uint>(preserveCounters, this.uavCount).Fill(uint.MaxValue);
                ctx->CSSetUnorderedAccessViews(0, (uint)this.uavCount, (ID3D11UnorderedAccessView**)pThis->uavs, preserveCounters);
                ctx->CSSetShader(pThis->shader, (ID3D11ClassInstance**)pThis->insts, pThis->instCount);
                ctx->CSSetSamplers(0, SamplerCount, (ID3D11SamplerState**)pThis->samplers);
                ctx->CSSetShaderResources(0, ResourceCount, (ID3D11ShaderResourceView**)pThis->resources);

                foreach (ref var b in new Span<ComPtr<ID3D11SamplerState>>(pThis->samplers, SamplerCount))
                    b.Dispose();
                foreach (ref var b in new Span<ComPtr<ID3D11ShaderResourceView>>(pThis->resources, ResourceCount))
                    b.Dispose();
                foreach (ref var b in new Span<ComPtr<ID3D11ClassInstance>>(pThis->insts, (int)pThis->instCount))
                    b.Dispose();
                foreach (ref var b in new Span<ComPtr<ID3D11UnorderedAccessView>>(pThis->uavs, this.uavCount))
                    b.Dispose();
                pThis->context.Dispose();
                pThis->shader.Dispose();
            }
        }

        private static int GetUavCount(D3D_FEATURE_LEVEL featureLevel) =>
            featureLevel >= D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_1
                ? UavCountMax
                : TerraFX.Interop.DirectX.D3D11.D3D11_PS_CS_UAV_REGISTER_COUNT;
    }
}
