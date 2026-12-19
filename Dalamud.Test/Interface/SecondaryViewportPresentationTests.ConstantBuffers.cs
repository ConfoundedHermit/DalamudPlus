using System;
using System.Runtime.InteropServices;

using Dalamud.Bindings.ImGui;

using TerraFX.Interop.DirectX;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateConstantBuffer(nint self, ref D3D11_BUFFER_DESC desc, nint initial, out nint buffer);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void SetConstantBuffer(nint self, uint start, uint count, in nint buffer);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void SetConstantBufferRange(nint self, uint start, uint count, in nint buffer, in uint first, in uint length);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GetConstantBufferRange(nint self, uint start, uint count, out nint buffer, out uint first, out uint length);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SmoothMotionRestoresConstantBufferBindingsAcrossCaptureAndReplay(bool useRanges)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            SetField(backend, "forceGameThreadCallbackCapture", true);
            var renderer = backend.Renderer;
            var device = ReadComPointer(renderer, "device");
            var context = ReadComPointer(renderer, "context");
            var ranges = ReadComPointer(renderer, "constantBufferContext");
            Assert.NotEqual(nint.Zero, ranges);
            var writeRanges = PointerWriter(renderer.GetType(), "constantBufferContext");

            // VS, HS, DS, GS, PS and CS. On ID3D11DeviceContext1 the range setters and getters
            // are consecutive in this order, unlike the original whole-buffer setters.
            int[] setters = [7, 62, 66, 22, 16, 71];
            const uint last = D3D11.D3D11_COMMONSHADER_CONSTANT_BUFFER_API_SLOT_COUNT - 1;
            var desc = new D3D11_BUFFER_DESC { ByteWidth = 4096, BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER };
            Marshal.ThrowExceptionForHR(ComMethod<CreateConstantBuffer>(device, 3)(device, ref desc, 0, out var buffer));
            try
            {
                // Force the legacy fallback on the same WARP device. Keep the original interface for verification.
                if (!useRanges)
                    writeRanges(renderer, 0);

                for (var i = 0; i < setters.Length; i++)
                {
                    ComMethod<SetConstantBuffer>(context, setters[i])(context, 1, 1, buffer);
                    if (useRanges)
                    {
                        var set = ComMethod<SetConstantBufferRange>(ranges, 119 + i);
                        set(ranges, 0, 1, buffer, (uint)(i + 1) * 16, (uint)(6 - i) * 16);
                        set(ranges, last, 1, buffer, 0, 32);
                    }
                }

                var whole = ReadBinding(0, 1);
                Assert.Equal(buffer, whole.Buffer);
                AssertBindings();

                var calls = 0;
                DrawCallback draw = (_, _) =>
                {
                    calls++;
                    foreach (var slot in setters)
                    {
                        var set = ComMethod<SetConstantBuffer>(context, slot);
                        set(context, 0, 1, buffer);
                        set(context, 1, 1, 0);
                        set(context, last, 1, 0);
                    }
                };
                backend.BuildUi += () => AddCallback(
                    NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport())),
                    Marshal.GetFunctionPointerForDelegate(draw),
                    1);
                backend.Step();
                Assert.Equal(1, calls);
                AssertBindings();
                backend.Render();
                Assert.Equal(1, calls);
                AssertBindings();
                GC.KeepAlive(draw);

                void AssertBindings()
                {
                    for (var i = 0; i < setters.Length; i++)
                    {
                        Assert.Equal(whole, ReadBinding(i, 1));
                        if (useRanges)
                        {
                            Assert.Equal((buffer, (uint)(i + 1) * 16, (uint)(6 - i) * 16), ReadBinding(i, 0));
                            Assert.Equal((buffer, 0u, 32u), ReadBinding(i, last));
                        }
                        else
                        {
                            Assert.Equal(nint.Zero, ReadBinding(i, 0).Buffer);
                        }
                    }
                }

                (nint Buffer, uint First, uint Length) ReadBinding(int shader, uint slot)
                {
                    ComMethod<GetConstantBufferRange>(ranges, 125 + shader)(ranges, slot, 1, out var bound, out var first, out var length);
                    if (bound != 0)
                        Marshal.Release(bound);
                    return (bound, first, length);
                }
            }
            finally
            {
                writeRanges(renderer, ranges);
                Marshal.Release(buffer);
            }
        });
    }
}
