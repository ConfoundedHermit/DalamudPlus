using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Interface.Textures;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetProtection(nint gate, int enabled);

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
#if DEBUG
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
#endif
    public void FirstOffscreenOperationReassertsRequestedProtectionAfterExternalRestore(bool clear, bool request, bool bypass)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            var backend = target.Backend;
            using var offscreen = new OffscreenFixture(backend);
            backend.Step();
#if DEBUG
            SetField(backend, "bypassMultithreadProtection", bypass);
#endif
            var gate = ReadComPointer(backend, "deviceMultithread");
            var set = ComMethod<SetProtection>(gate, 5);
            set(gate, 1);
            backend.SetMultithreadProtectionRequest(request);
            set(gate, 0);
            Assert.False(backend.MultithreadProtected);

            // Observe protection from inside the draw's own device check, before any context use.
            using var device = new BackendConstructionTests.NativeComObject(40);
            var writeBackend = PointerWriter(backend.GetType(), "device");
            var writeGraphics = PointerWriter(offscreen.Graphics.GetType(), "device");
            var writeRenderer = PointerWriter(offscreen.Renderer.GetType(), "device");
            bool? observed = null;
            device.SetCallback(39, new GetDeviceRemovedReasonCallback(_ =>
            {
                observed = backend.MultithreadProtected;
                writeRenderer(offscreen.Renderer, target.Device);
                return 0;
            }));
            try
            {
                writeBackend(backend, device.Address);
                writeGraphics(offscreen.Graphics, device.Address);
                writeRenderer(offscreen.Renderer, device.Address);
                if (clear)
                    offscreen.Texture.Draw(default(ImDrawData));
                else
                    offscreen.Draw();
            }
            finally
            {
                writeBackend(backend, target.Device);
                writeGraphics(offscreen.Graphics, target.Device);
                writeRenderer(offscreen.Renderer, target.Device);
            }

            var expected = request && !bypass;
            Assert.Equal(expected, observed);
            Assert.Equal(expected, backend.MultithreadProtected);
            Assert.Equal(expected, backend.GetType().GetField("restoreMultithreadProtection", PrivateInstance)!.GetValue(backend));
            Assert.Equal(clear ? 0x8000ff00u : 0xc00055aau, offscreen.ReadPixel(20, 20));
        });
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
#if DEBUG
    [InlineData(true, true)]
#endif
    public void ConversionAndReadbackEachReassertRequestedProtectionAfterExternalRestore(bool request, bool bypass)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            var backend = target.Backend;
            var manager = CreateReadbackManager(out var renderLock, out var queue);
            SetField(manager, "backend", backend);
            using var textures = new ViewportTextureFixture(target.Device, manager);
#if DEBUG
            SetField(backend, "bypassMultithreadProtection", bypass);
#endif
            backend.SetMultithreadProtectionRequest(request);
            var gate = ReadComPointer(backend, "deviceMultithread");
            var set = ComMethod<SetProtection>(gate, 5);
            var read = textures.Textures.GetRawImageAsync(textures.CreateSource(), new() { MakeOpaque = true }, leaveWrapOpen: true);

            // Conversion and staging are separate queue entries. Simulate middleware restoring
            // protection before each, without a main draw that could mask a missing reassertion.
            for (var pass = 0; pass < 2; pass++)
            {
                Assert.True(SpinWait.SpinUntil(() => !queue.IsEmpty || read.IsCompleted, Limit));
                Assert.True(queue.TryDequeue(out var execute));
                set(gate, 0);
                Assert.False(backend.MultithreadProtected);
                using (renderLock.EnterScope())
                    execute();
                Assert.Equal(request && !bypass, backend.MultithreadProtected);
            }

            Assert.False(read.IsCompleted);
            set(gate, 0);
            DrainReadbackPolls(manager, renderLock, read);
            Assert.Equal(request && !bypass, backend.MultithreadProtected);
            var result = read.WaitAsync(Limit).GetAwaiter().GetResult();
            Assert.Equal(0xff634221u, BitConverter.ToUInt32(result.RawData));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeReadbackOnlyReassertsProtectionForTheProxyBackendsGuard(bool foreign)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture(protection: true);
            using var other = foreign ? new GameTargetFixture(createBackend: false) : null;
            using var proxy = new BackendConstructionTests.NativeComObject(40);
            var backend = target.Backend;
            var manager = CreateReadbackManager(out var renderLock, out _);
            SetField(manager, "backend", backend);
            using var textures = new ViewportTextureFixture(other?.Device ?? target.Device, manager);
            var source = textures.CreateSource();
            var gate = ReadComPointer(backend, "deviceMultithread");
            var writeDevice = PointerWriter(backend.GetType(), "device");
            try
            {
                writeDevice(backend, proxy.Address);
                ComMethod<SetProtection>(gate, 5)(gate, 0);
                using (renderLock.EnterScope())
                    Assert.Equal(0x80634221u, textures.ReadPixel(source));
                Assert.Equal(!foreign, backend.MultithreadProtected);
            }
            finally
            {
                writeDevice(backend, target.Device);
            }
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ReplacementBeforeRouteRefreshUsesUnknownParticipation(bool resize, bool replaceInsideResize)
    {
        RunOnOwner(() =>
        {
            using var proxy = new BackendConstructionTests.NativeComObject(18);
            using var target = new GameTargetFixture(createBackend: false);
            var describe = ComMethod<ReadChainDescription>(target.SwapChain, 12);
            proxy.SetCallback(12, new ReadChainDescription((nint _, out DXGI_SWAP_CHAIN_DESC desc) => describe(target.SwapChain, out desc)));
            target.ActiveChain = proxy.Address;
            target.CreateBackend(protection: true);
            using var route = new GameRouteFixture(target);
            SetField(route.Manager, "routeChain", proxy.Address);
            route.Manager.SetNvPresentParticipation(NvPresentDetector.DetectionResult.Detected);
            var backend = target.Backend;
            var gate = ReadComPointer(backend, "deviceMultithread");
            var set = ComMethod<SetProtection>(gate, 5);
            void Replace()
            {
                target.ActiveChain = target.SwapChain;
                set(gate, 0); // Middleware restored the old off state.
            }

            if (replaceInsideResize)
                route.NativeResize += Replace;
            else
                Replace();

            var expected = InterfaceManager.ShouldRequestMultithreadProtection(NvPresentDetector.DetectionResult.Unknown);
            if (resize)
            {
                Assert.Equal(1, route.Resize());
                Assert.Equal(expected, backend.MultithreadProtected);
            }

            route.Present();
            Assert.Equal(1, route.Manager.CumulativePresentCalls);
            Assert.Equal(target.SwapChain, ReadComPointer(backend, "swapChain"));
            Assert.Equal(expected, backend.MultithreadProtected);
        });
    }

#if DEBUG
    [Fact]
    public void ProtectionSamplesPrecedeStepEvenAfterObservedDisplayPresent()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture(protection: true);
            using var route = new GameRouteFixture(target);
            var backend = target.Backend;
            var present = route.InstallDisplayPresent();
            var gate = ReadComPointer(backend, "deviceMultithread");
            var set = ComMethod<SetProtection>(gate, 5);
            route.BeforeNative += () =>
            {
                // Simulate middleware enabling protection around Present and restoring a prior off state.
                set(gate, 1);
                Assert.Equal(0, present(target.SwapChain, 0, 0));
                set(gate, 0);
            };
            route.Present();
            Assert.False(backend.MultithreadProtected);
            route.Present();
            Assert.Equal(2, backend.GetType().GetField("protectionSamples", PrivateInstance)!.GetValue(backend));
            Assert.Equal(1, backend.GetType().GetField("protectedSamples", PrivateInstance)!.GetValue(backend));
        });
    }
#endif

    [Fact]
    public void GameDeviceGuardsDoNotAllocate()
    {
        var output = TestContext.Current.TestOutputHelper;
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture(protection: true);
            var backend = target.Backend;
            using var offscreen = new OffscreenFixture(backend);
            var effective = backend.MultithreadProtected;
            Assert.NotNull(effective);
            Assert.Equal(FrameTimingOutcome.MissingSnapshot, backend.Render(default));
            MeasureGuards(false);
            MeasureGuards(true);

            // Optional CPU comparison in fresh test hosts. This does not measure displayed frames.
            if (Environment.GetEnvironmentVariable("DALAMUD_FRAME_TIMING_COST") != "1")
                return;

            using var route = new GameRouteFixture(target);
            using var textures = new ViewportTextureFixture(target.Device, route.Manager);
            var source = textures.CreateSource();
            var args = new TextureModificationArgs { Uv1 = new Vector2(0.5f, 1), MakeOpaque = true };
            MeasureFrames("ordinary", route.Present);
            backend.BuildUi += offscreen.PrintWindow;
            MeasureFrames("offscreen window", route.Present);
            backend.BuildUi -= offscreen.PrintWindow;
            MeasureFrames("queued conversion and readback", () =>
            {
                var queued = route.Manager.RunBeforeImGuiRender(() => textures.Textures.GetRawImageAsync(source, args, leaveWrapOpen: true));
                route.Present();
                if (!queued.IsCompletedSuccessfully || !queued.Result.IsCompletedSuccessfully)
                    throw new InvalidOperationException("The queued read did not finish in this frame.");
            });

            void MeasureGuards(bool nested)
            {
                // Exercise the real admission path up to its missing-snapshot return, without GPU work.
                const int Batch = 1024;
                var samples = new double[31];
                Run();
                var before = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < samples.Length; i++)
                    samples[i] = Run();

                var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Array.Sort(samples);
                output?.WriteLine($"WARP protection {effective}, nested {nested}, median {samples[15]:F1} ns per guarded attempt, {allocated} bytes.");
                Assert.Equal(0, allocated);
                Assert.Equal(effective, backend.MultithreadProtected);

                double Run()
                {
                    using var outer = nested ? offscreen.Graphics.Lock() : default;
                    var start = Stopwatch.GetTimestamp();
                    for (var j = 0; j < Batch; j++)
                        backend.Render(default);
                    return Stopwatch.GetElapsedTime(start).TotalNanoseconds / Batch;
                }
            }

            void MeasureFrames(string name, Action frame)
            {
                for (var i = 0; i < 128; i++)
                    frame();

                var samples = new double[1024];
                var calls = route.Manager.CumulativePresentCalls;
                var before = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < samples.Length; i++)
                {
                    var start = Stopwatch.GetTimestamp();
                    frame();
                    samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                }

                var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Array.Sort(samples);
                Assert.Equal(calls + samples.Length, route.Manager.CumulativePresentCalls);
                Assert.Equal(effective, backend.MultithreadProtected);
                output?.WriteLine($"WARP protection {effective}, {name}, median {samples[512]:F4} ms, P99 {samples[1013]:F4} ms, {allocated / samples.Length} bytes/frame.");
            }
        });
    }
}
