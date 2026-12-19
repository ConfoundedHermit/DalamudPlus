using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Utility;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Fact]
    public void SixthCallbackDrawsToPrivateBgraOutputOnceAndPreservesBothReplays()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            SetField(backend, "forceGameThreadCallbackCapture", true);
            using var pipeline = fixture.BindPipelineState();
            var device = ReadComPointer(backend.Renderer, "device");
            var context = ReadComPointer(backend.Renderer, "context");
            var owner = Environment.CurrentManagedThreadId;
            var white = backend.Renderer.CreateTexture2D([255, 255, 255, 255], RawImageSpecification.Rgba32(1, 1), false, false, false);
            var submitted = 0;
            var consumed = 0;
            nint output = 0;
            ExceptionDispatchInfo? failure = null;
            DrawCallback draw = (_, command) =>
            {
                try
                {
                    var packet = Marshal.ReadIntPtr(command, (int)Marshal.OffsetOf<ImDrawCmd>("UserCallbackData"));
                    Assert.Equal(owner, Environment.CurrentManagedThreadId);
                    consumed++;
                    Assert.Equal((nint)consumed, packet);
                    if (packet == 6)
                        output = DrawPrivatePulse(fixture, pipeline, device, context);
                }
                catch (Exception exception)
                {
                    // Rethrow on the managed side of the native callback.
                    failure ??= ExceptionDispatchInfo.Capture(exception);
                }
            };

            void QueuePacket()
            {
                var viewport = ImGui.GetMainViewport();
                var list = ImGui.GetBackgroundDrawList(viewport);
                AddCallback(NativeAddress(list), Marshal.GetFunctionPointerForDelegate(draw), ++submitted);
                // The callback borrows this first quad. Its normal draw must still hit the host layer.
                list.AddImage(white.Handle, viewport.Pos, viewport.Pos + viewport.Size);
            }

            void SampleOutput()
            {
                var viewport = ImGui.GetMainViewport();
                ImGui.GetBackgroundDrawList(viewport).AddImage(
                    new ImTextureID(output), viewport.Pos, viewport.Pos + viewport.Size, Vector2.Zero, viewport.Size / 256);
            }

            try
            {
                backend.BuildUi += QueuePacket;
                for (var frame = 1; frame <= 6; frame++)
                {
                    backend.Step();
                    failure?.Throw();
                    Assert.Equal(frame, consumed);
                    Assert.Equal(frame == 6, output != 0);
                    CheckReplays(0xffffffffu);
                }

                // A later ImGui frame stands in for an independent reader of the retained view.
                backend.BuildUi -= QueuePacket;
                backend.BuildUi += SampleOutput;
                backend.Step();
                CheckReplays(0xff0000ffu);
                backend.BuildUi -= SampleOutput;
                backend.Step();
                Assert.Equal(0u, fixture.RenderPixel(Vector4.Zero));
            }
            finally
            {
                if (output != 0)
                    Marshal.Release(output);
                ((IDeferredDisposable)white).RealDispose();
                GC.KeepAlive(draw);
            }

            void CheckReplays(uint pixel)
            {
                pipeline.AssertRestored();
                Assert.Equal(pixel, fixture.RenderPixel(Vector4.Zero));
                pipeline.AssertRestored();
                Assert.Equal(pixel, fixture.RenderPixel(new Vector4(0, 0, 1, 1)));
                pipeline.AssertRestored();
                failure?.Throw();
                Assert.Equal(submitted, consumed);
            }
        });
    }

    private static nint DrawPrivatePulse(BackendFixture fixture, PipelineState pipeline, nint device, nint context)
    {
        var references = new Stack<nint>();
        try
        {
            var source = CreateSurface();
            var output = CreateSurface();
            ComMethod<GetPulseTarget>(context, 89)(context, 1, out var layer, 0);
            Assert.NotEqual(nint.Zero, layer);
            references.Push(layer);
            Assert.NotEqual(layer, output.Target);
            ComMethod<GetPulseInput>(context, 73)(context, 0, 1, out var input);
            if (input != 0)
                references.Push(input);
            var setTarget = ComMethod<SetPulseTarget>(context, 33);
            var setInput = ComMethod<SetPulseInput>(context, 8);
            try
            {
                setTarget(context, 1, ref source.Target, 0);
                fixture.ClearBoundTarget(new Vector4(1, 0, 0, 1));
                setTarget(context, 1, ref output.Target, 0);
                fixture.ClearBoundTarget(Vector4.Zero);
                setInput(context, 0, 1, ref source.View);
                pipeline.SetScissorRects(new RECT(0, 0, 160, 100));
                ComMethod<DrawPulseQuad>(context, 12)(context, 6, 0, 0);
            }
            finally
            {
                setTarget(context, 1, ref layer, 0);
                setInput(context, 0, 1, ref input);
            }

            // Only this shader view survives the producer. It owns the texture through both replays.
            Marshal.AddRef(output.View);
            return output.View;
        }
        finally
        {
            while (references.TryPop(out var reference))
                Marshal.Release(reference);
        }

        (nint Target, nint View) CreateSurface()
        {
            // The 160 x 100 viewport fits one 256-pixel capacity increment on both axes.
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = 256,
                Height = 256,
                MipLevels = 1,
                ArraySize = 1,
                Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc = new(1, 0),
                BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET),
            };
            Marshal.ThrowExceptionForHR(ComMethod<PipelineState.CreateTextureCallback>(device, 5)(device, ref desc, 0, out var texture));
            references.Push(texture);
            ComMethod<GetPulseDescription>(texture, 10)(texture, out var actual);
            Assert.Equal(desc, actual);
            ComMethod<GetPulseDevice>(texture, 3)(texture, out var creator);
            references.Push(creator);
            var iid = typeof(IUnknown).GUID;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(creator, in iid, out var actualDevice));
            references.Push(actualDevice);
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(device, in iid, out var expectedDevice));
            references.Push(expectedDevice);
            Assert.Equal(expectedDevice, actualDevice);
            Marshal.ThrowExceptionForHR(ComMethod<PipelineState.CreateViewCallback>(device, 9)(device, texture, 0, out var target));
            references.Push(target);
            Marshal.ThrowExceptionForHR(ComMethod<PipelineState.CreateViewCallback>(device, 7)(device, texture, 0, out var view));
            references.Push(view);
            return (target, view);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GetPulseDescription(nint texture, out D3D11_TEXTURE2D_DESC description);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GetPulseDevice(nint texture, out nint device);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GetPulseTarget(nint context, uint count, out nint target, nint depth);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void SetPulseTarget(nint context, uint count, ref nint target, nint depth);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GetPulseInput(nint context, uint slot, uint count, out nint view);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void SetPulseInput(nint context, uint slot, uint count, ref nint view);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void DrawPulseQuad(nint context, uint count, uint start, int offset);
}
