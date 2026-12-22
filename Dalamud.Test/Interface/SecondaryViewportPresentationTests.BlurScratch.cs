using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiBackend.Helpers;
using Dalamud.Interface.ImGuiBackend.Renderers;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using Xunit;

using NativeComObject = Dalamud.Test.Interface.BackendConstructionTests.NativeComObject;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AlternatingBlurTargetsCaptureEachSceneAndReleaseStorageOnCloseOrSuspension(bool suspend)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture(secondarySize: new Vector2(121, 81));
            var backend = fixture.Backend;
            backend.Step();
            backend.Step();
            using var pipeline = fixture.BindPipelineState(1, 2);
            var blur = GC.AllocateArray<BlurCallbackData>(1, pinned: true);
            backend.BuildUi += () =>
            {
                for (var i = 0; i < 2; i++)
                {
                    var list = ImGui.GetForegroundDrawList(ImGui.GetPlatformIO().Viewports[i]);
                    AddCallback(NativeAddress(list), (nint)CustomImDrawCallbackEnum.Blur, Marshal.UnsafeAddrOfPinnedArrayElement(blur, 0));
                }
            };

            var current = typeof(Dx11Renderer).GetField("blurScratch", PrivateInstance)!;
            backend.Step();
            var secondary = current.GetValue(backend.Renderer);
            Assert.NotNull(secondary);
            Assert.Equal(0xff0000ffu, fixture.RenderPixel(new Vector4(1, 0, 0, 0)));
            var main = current.GetValue(backend.Renderer);
            Assert.NotNull(main);
            Assert.NotSame(secondary, main);
            pipeline.AssertRestored();

            backend.Step();
            Assert.Same(secondary, current.GetValue(backend.Renderer));
            Assert.Equal(0xffff0000u, fixture.RenderPixel(new Vector4(0, 0, 1, 0)));
            Assert.Same(main, current.GetValue(backend.Renderer));
            pipeline.AssertRestored();

            var spare = typeof(Dx11Renderer).GetField("spareBlurScratch", PrivateInstance)!;
            Assert.Same(secondary, spare.GetValue(backend.Renderer));
            if (suspend)
            {
                backend.BuildUi += () => throw new InvalidOperationException("Interrupted UI build");
                Assert.Throws<InvalidOperationException>(backend.Step);
                Assert.Same(secondary, spare.GetValue(backend.Renderer));
                Assert.Equal(FrameTimingOutcome.Suspended, backend.Step(default));
                Assert.False(backend.IsDeviceLost);
                Assert.Null(current.GetValue(backend.Renderer));
            }
            else
            {
                // Destruction may run during NewFrame, before Step excludes a concurrent resize.
                var viewport = ImGui.GetPlatformIO().Viewports[1];
                ViewportCallback<ImGuiViewportHelpers.DestroyWindowDelegate>("RendererDestroyWindow")(viewport);
                Assert.Same(secondary, spare.GetValue(backend.Renderer));
                backend.Step();
                Assert.Same(main, current.GetValue(backend.Renderer));
            }

            Assert.Null(spare.GetValue(backend.Renderer));
            GC.KeepAlive(blur);
        });
    }

    [Fact]
    public void BlurScratchReusesTwoCompleteSetsAndEvictsTheLeastRecentBeforeAllocation()
    {
        WithBlurAllocator((renderer, allocator, get) =>
        {
            const DXGI_FORMAT rgba = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM;
            var a = get(121, 81, rgba);
            Assert.Equal<(uint, uint)>([(121, 81), (60, 40), (30, 20), (15, 10)], allocator.Sizes);
            Assert.Equal(51804L, a.GetType().GetProperty("Bytes")!.GetValue(a));
            var b = get(1, 7, rgba);
            Assert.Equal<(uint, uint)>([(1, 7), (1, 3), (1, 1), (1, 1)], allocator.Sizes.GetRange(4, 4));
            Assert.Equal(48L, b.GetType().GetProperty("Bytes")!.GetValue(b));
            Assert.Same(a, get(121, 81, rgba));
            Assert.Same(b, get(1, 7, rgba));
            Assert.Equal(22, allocator.Calls);
            Assert.Equal(22, allocator.Live);

            get(1, 7, DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM);
            Assert.Equal(11, allocator.LiveBeforeCapture);
            Assert.Same(b, get(1, 7, rgba));
            Assert.Equal(33, allocator.Calls);
            get(121, 81, rgba);
            Assert.Equal(44, allocator.Calls);
            Assert.Equal(22, allocator.Live);

            renderer.OnPreResize();
            Assert.Equal(0, allocator.Live);
            get(121, 81, rgba);
            get(1, 7, rgba);
            Assert.Equal(66, allocator.Calls);
        });
    }

    [Fact]
    public void BlurScratchLimitsCombinedBytesButStillReusesOneOversizedOrUnknownSet()
    {
        WithBlurAllocator((_, allocator, get) =>
        {
            const DXGI_FORMAT rgba = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM;
            const DXGI_FORMAT hdr = DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT;
            get(3840, 2160, rgba);
            get(2560, 1440, rgba);
            Assert.Equal(22, allocator.Live);

            // Two 4K sets or a 4K set and a 1440p half-float set exceed 64 MiB.
            get(3840, 2160, rgba);
            get(3840, 2160, DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM);
            Assert.Equal(0, allocator.LiveBeforeCapture);
            get(2560, 1440, hdr);
            Assert.Equal(0, allocator.LiveBeforeCapture);

            foreach (var format in new[] { hdr, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN })
            {
                get(1, 1, rgba);
                var large = get(3840, 2160, format);
                Assert.Equal(0, allocator.LiveBeforeCapture);
                Assert.Equal(11, allocator.Live);
                var calls = allocator.Calls;
                Assert.Same(large, get(3840, 2160, format));
                Assert.Equal(calls, allocator.Calls);
                get(1, 1, rgba);
                Assert.Equal(0, allocator.LiveBeforeCapture);
            }
        });
    }

    [Fact]
    public void BlurScratchDropsOptionalStorageUnderMemoryPressureUntilResize()
    {
        WithBlurAllocator((renderer, allocator, get) =>
        {
            const DXGI_FORMAT rgba = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM;
            get(160, 100, rgba);
            allocator.FailAt = allocator.Calls + 10;
            allocator.Failure = E.E_OUTOFMEMORY;
            get(121, 81, rgba);
            Assert.Equal(0, allocator.LiveBeforeCapture);
            Assert.Equal(11, allocator.Live);
            get(160, 100, rgba);
            Assert.Equal(0, allocator.LiveBeforeCapture);
            Assert.Equal(11, allocator.Live);

            renderer.OnPreResize();
            get(160, 100, rgba);
            get(121, 81, rgba);
            Assert.Equal(22, allocator.Live);
        });
    }

    [Fact]
    public void BlurScratchReleasesEveryPartialCandidateAndRetriesTheSameKey()
    {
        WithBlurAllocator((renderer, allocator, get) =>
        {
            const DXGI_FORMAT rgba = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM;
            for (var failure = 1; failure <= 11; failure++)
            {
                var previous = get(160, 100, rgba);
                allocator.FailAt = allocator.Calls + failure;
                Assert.Throws<COMException>(() => get(121, 81, rgba));
                Assert.Equal(11, allocator.Live);
                Assert.Same(previous, get(160, 100, rgba));
                var calls = allocator.Calls;
                var retry = get(121, 81, rgba);
                Assert.Same(retry, get(121, 81, rgba));
                Assert.Equal(calls + 11, allocator.Calls);
                Assert.Equal(22, allocator.Live);
                renderer.OnPreResize();
                Assert.Equal(0, allocator.Live);
            }
        });
    }

    private static void WithBlurAllocator(Action<IImGuiRenderer, BlurAllocator, Func<int, int, DXGI_FORMAT, object>> test)
    {
        RunOnOwner(() =>
        {
            using var allocator = new BlurAllocator();
            using (var fixture = new BackendFixture())
            {
                var renderer = fixture.Backend.Renderer;
                var original = ReadComPointer(renderer, "device");
                var write = PointerWriter(typeof(Dx11Renderer), "device");
                var get = typeof(Dx11Renderer).GetMethod("GetBlurScratch", PrivateInstance)!
                    .CreateDelegate<Func<int, int, DXGI_FORMAT, object>>(renderer);
                try
                {
                    write(renderer, allocator.Device.Address);
                    test(renderer, allocator, get);
                }
                finally
                {
                    write(renderer, original);
                }
            }

            Assert.Equal(0, allocator.Live);
        });
    }

    private sealed class BlurAllocator : IDisposable
    {
        private readonly NativeComObject resource = new(3);

        public BlurAllocator()
        {
            this.Device.SetCallback(5, new PipelineState.CreateTextureCallback((nint _, ref D3D11_TEXTURE2D_DESC desc, nint _, out nint texture) =>
            {
                if (desc.BindFlags == (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE)
                    this.LiveBeforeCapture = this.Live;
                this.Sizes.Add((desc.Width, desc.Height));
                return this.Allocate(out texture);
            }));
            PipelineState.CreateViewCallback view = (nint _, nint _, nint _, out nint result) => this.Allocate(out result);
            this.Device.SetCallback(7, view);
            this.Device.SetCallback(9, view);
        }

        public NativeComObject Device { get; } = new(10);

        public List<(uint Width, uint Height)> Sizes { get; } = [];

        public int Calls { get; private set; }

        public int FailAt { get; set; }

        public int Failure { get; set; } = DXGI.DXGI_ERROR_DEVICE_REMOVED;

        public int Live => this.resource.ReferenceCount - 1;

        public int LiveBeforeCapture { get; private set; }

        public void Dispose()
        {
            this.Device.Dispose();
            this.resource.Dispose();
        }

        private int Allocate(out nint result)
        {
            result = ++this.Calls == this.FailAt ? 0 : this.resource.Acquire();
            return result == 0 ? this.Failure : 0;
        }
    }
}
