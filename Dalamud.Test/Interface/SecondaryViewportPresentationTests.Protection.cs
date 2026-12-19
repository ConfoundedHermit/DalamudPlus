using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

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
            Assert.True(backend.IsAttachedToPresentationTarget(target.SwapChain));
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
