using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Interface.ImGuiBackend.Renderers;

/// <summary>Provides optional timestamp queries on the renderer's immediate context.</summary>
internal unsafe partial class Dx11Renderer
{
    /// <summary>
    /// Borrows the renderer's immediate context under existing device ownership. The pool retires
    /// incomplete sets before reusing a slot and releases all queries before renderer teardown.
    /// </summary>
    internal sealed class GpuQueries(ID3D11Device* device, ID3D11DeviceContext* context) : IFrameTimingGpuQueries
    {
        private readonly QuerySet[] queries = new QuerySet[FrameTimingGpuPool.Capacity];

        /// <inheritdoc/>
        public FrameTimingGpuStatus Begin(int slot)
        {
            ref var set = ref this.queries[slot];
            if (set.Disjoint.Get() is null)
            {
                var hr = Create(device, D3D11_QUERY.D3D11_QUERY_TIMESTAMP_DISJOINT, ref set.Disjoint);
                if (hr == S.S_OK)
                    hr = Create(device, D3D11_QUERY.D3D11_QUERY_TIMESTAMP, ref set.Start);
                if (hr == S.S_OK)
                    hr = Create(device, D3D11_QUERY.D3D11_QUERY_TIMESTAMP, ref set.End);
                if (hr != S.S_OK)
                {
                    this.Release(slot);
                    return Failure(hr);
                }
            }

            context->Begin((ID3D11Asynchronous*)set.Disjoint.Get());
            context->End((ID3D11Asynchronous*)set.Start.Get());
            return FrameTimingGpuStatus.Pending;
        }

        /// <inheritdoc/>
        public void End(int slot)
        {
            ref var set = ref this.queries[slot];
            context->End((ID3D11Asynchronous*)set.End.Get());
            context->End((ID3D11Asynchronous*)set.Disjoint.Get());
        }

        /// <inheritdoc/>
        public FrameTimingGpuStatus Poll(int slot, out ulong start, out ulong end, out ulong frequency)
        {
            start = end = frequency = 0;
            ref var set = ref this.queries[slot];
            // Check the last command first. S_FALSE means defer to another opportunity even if
            // the other queries succeeded. Never force progress on the application's context.
            D3D11_QUERY_DATA_TIMESTAMP_DISJOINT interval = default;
            ulong first = 0, last = 0;
            var hr = this.Read(set.Disjoint.Get(), &interval);
            if (hr == S.S_OK)
                hr = this.Read(set.Start.Get(), &first);
            if (hr == S.S_OK)
                hr = this.Read(set.End.Get(), &last);
            if (hr != S.S_OK)
                return hr == S.S_FALSE ? FrameTimingGpuStatus.Pending : Failure(hr);
            if (interval.Disjoint || interval.Frequency == 0 || last <= first)
                return FrameTimingGpuStatus.Disjoint;

            start = first;
            end = last;
            frequency = interval.Frequency;
            return FrameTimingGpuStatus.Completed;
        }

        /// <inheritdoc/>
        public void Release(int slot)
        {
            ref var set = ref this.queries[slot];
            set.End.Reset();
            set.Start.Reset();
            set.Disjoint.Reset();
        }

        /// <summary>Checks results reported by either query operations or presentation.</summary>
        /// <param name="hr">The original HRESULT.</param>
        /// <returns>Whether the device can no longer be used.</returns>
        internal static bool IsDeviceLost(int hr) =>
            hr is DXGI.DXGI_ERROR_DEVICE_REMOVED or DXGI.DXGI_ERROR_DEVICE_HUNG or
                DXGI.DXGI_ERROR_DEVICE_RESET or DXGI.DXGI_ERROR_DRIVER_INTERNAL_ERROR;

        /// <summary>Checks the renderer's removal reason. An invalid call alone is ambiguous on other operations.</summary>
        /// <param name="reason">The result of GetDeviceRemovedReason.</param>
        /// <returns>Whether the device reported a recognized removal reason.</returns>
        internal static bool IsRemovalReason(int reason) => IsDeviceLost(reason) || reason == DXGI.DXGI_ERROR_INVALID_CALL;

        private static FrameTimingGpuStatus Failure(int hr) =>
            IsDeviceLost(hr) ? FrameTimingGpuStatus.DeviceLost :
            hr is DXGI.DXGI_ERROR_UNSUPPORTED or E.E_NOTIMPL or E.E_INVALIDARG ? FrameTimingGpuStatus.Unsupported :
            FrameTimingGpuStatus.Failed;

        private static int Create(ID3D11Device* device, D3D11_QUERY type, ref ComPtr<ID3D11Query> query)
        {
            var desc = new D3D11_QUERY_DESC { Query = type };
            fixed (ID3D11Query** output = &query.GetPinnableReference())
                return device->CreateQuery(&desc, output);
        }

        private int Read<T>(ID3D11Query* query, T* value)
            where T : unmanaged =>
            context->GetData((ID3D11Asynchronous*)query, value, (uint)sizeof(T), (uint)D3D11_ASYNC_GETDATA_FLAG.D3D11_ASYNC_GETDATA_DONOTFLUSH);

        private struct QuerySet
        {
            public ComPtr<ID3D11Query> Disjoint;
            public ComPtr<ID3D11Query> Start;
            public ComPtr<ID3D11Query> End;
        }
    }
}
