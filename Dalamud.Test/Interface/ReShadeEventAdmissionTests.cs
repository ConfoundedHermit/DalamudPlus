using System;
using System.Threading;

using Dalamud.Interface.Internal.ReShadeHandling;

using Xunit;

using Failure = Dalamud.Interface.Internal.ReShadeHandling.ReShadeEventAdmission.Failure;
using Observation = Dalamud.Interface.Internal.ReShadeHandling.ReShadeEventAdmission.Observation;

namespace Dalamud.Test.Interface;

public class ReShadeEventAdmissionTests
{
    private const int Queue = 10;
    private const int Chain = 20;
    private const int Native = 30;
    private const int Runtime = 40;
    private const int Generation = 50;
    private const int Present = (int)ReShadeHandlingMode.ReShadeAddonPresent;
    private const int Overlay = (int)ReShadeHandlingMode.ReShadeAddonReShadeOverlay;
    private const int Late = (int)ReShadeHandlingMode.Default;

    [Theory]
    [InlineData(Late)]
    [InlineData(Present)]
    [InlineData(Overlay)]
    public void ActivationRequiresACompleteObservationOnTheSelectedChain(int mode)
    {
        var route = new ReShadeEventAdmission((ReShadeHandlingMode)mode);
        Assert.False(route.BeginFrame(Native, Generation));
        route.ExecuteCommandList(Queue); // Before native handoff.
        route.Publish();
        Assert.False(route.Present(Queue, Chain, Native, true));
        Assert.False(route.RuntimeEvent(Runtime, Queue, Native));
        route.ExecuteCommandList(Queue); // Too late for this call.
        route.EndFrame(true);
        Assert.Equal(Observation.NoCapability, route.Reason);

        Start(route, false);
        Assert.False(route.Present(Queue, Chain, Native, true));
        route.EndFrame(true);
        Assert.Equal(Observation.NoCapability, route.Reason);

        Start(route, false);
        route.ExecuteCommandList(Queue);
        Assert.False(route.Present(Queue, Chain + 1, Native + 1, true));
        Assert.False(route.Present(Queue, Chain, Native, true));
        route.EndFrame(true);
        Assert.Equal(Observation.NoCapability, route.Reason);

        Start(route, false);
        route.ExecuteCommandList(Queue + 1);
        route.ExecuteCommandList(Queue);
        Assert.False(route.Present(Queue, Chain, Native, true));
        route.EndFrame(true);
        Assert.Equal(Observation.Ambiguous, route.Reason);

        Start(route, false);
        if (mode == Present)
            Assert.False(route.Present(Queue, Chain, Native, true));
        else
            Assert.False(route.RuntimeEvent(Runtime, Queue, Native));
        Assert.False(Deliver(route, mode));
        route.EndFrame(true);
        Assert.Equal(Observation.Ambiguous, route.Reason);

        Start(route, false);
        route.ExecuteCommandList(Queue);
        route.ExecuteCommandList(Queue);
        Assert.False(route.Present(Queue, Chain, Native, true));
        Assert.False(route.RuntimeEvent(Runtime + 1, Queue, Native + 1));
        route.EndFrame(true);
        Assert.Equal(mode == Present ? Observation.Active : Observation.NoRuntime, route.Reason);
        if (mode != Present)
            Qualify(route, mode);

        Start(route, true);
        Assert.False(route.Present(Queue, Chain + 1, Native + 1, true));
        Assert.True(Deliver(route, mode));
        Assert.False(route.Present(Queue, Chain + 1, Native + 1, true));
        Assert.True(route.CanDraw(Generation));
        Assert.False(route.CanDraw(Generation));
        Assert.False(Deliver(route, mode, provenDuplicate: true));
        route.EndFrame(true);
        Assert.Equal(2, route.Deliveries);
        Assert.Equal(1, route.Duplicates);
        Assert.Equal(0, route.Strikes);
    }

    [Theory]
    [InlineData(Late)]
    [InlineData(Present)]
    [InlineData(Overlay)]
    public void EveryOrderedPairSharesOneRetryLimitAcrossCleanFrames(int mode)
    {
        Failure[] causes = [Failure.Missing, Failure.Contended, Failure.AmbiguousRepeat];
        foreach (var first in causes)
        {
            foreach (var second in causes)
            {
                var route = new ReShadeEventAdmission((ReShadeHandlingMode)mode);
                Qualify(route, mode);
                Fail(route, mode, first);
                Assert.Equal(1, route.Strikes);
                Assert.Equal(Observation.Strike, route.Reason);
                Qualify(route, mode);
                Start(route, true);
                Assert.True(Deliver(route, mode));
                Assert.True(route.CanDraw(Generation));
                route.EndFrame(true);
                Assert.Equal(1, route.Strikes);
                Fail(route, mode, second);
                Assert.Equal(2, route.Strikes);
                Assert.Equal(Observation.Disabled, route.Reason);

                Start(route, false);
                Assert.False(Deliver(route, mode));
                route.EndFrame(true);
                Assert.Equal(Observation.Disabled, route.Reason);
                Assert.Equal(2, route.Strikes);
                route.Invalidate(replaced: true);
                Assert.Equal(0, route.Strikes);
                Qualify(route, mode);
            }
        }
    }

    [Theory]
    [InlineData(Late)]
    [InlineData(Present)]
    [InlineData(Overlay)]
    public void OnlyIndependentRetryEvidenceExcludesAMissingDelivery(int mode)
    {
        var route = new ReShadeEventAdmission((ReShadeHandlingMode)mode);
        Start(route, false);
        Assert.False(Deliver(route, mode, provenDuplicate: true));
        route.EndFrame(true);
        Assert.False(route.IsActive);
        Assert.Equal(1, route.Duplicates);
        Qualify(route, mode);

        Start(route, true);
        route.EndFrame(true, provenRetry: true);
        Start(route, true);
        Assert.False(Deliver(route, mode, provenDuplicate: true));
        Assert.False(route.CanDraw(Generation));
        route.EndFrame(true);
        Assert.Equal(0, route.Strikes);

        // Without a native result, the same silence must count as a miss.
        Fail(route, mode, Failure.Missing);
        Assert.Equal(1, route.Strikes);
        Start(route, false);
        Assert.False(Deliver(route, mode));
        route.EndFrame(true, provenRetry: true);
        Assert.False(route.IsActive);
        Qualify(route, mode);
        Assert.Equal(1, route.Strikes);
    }

    [Theory]
    [InlineData(Late)]
    [InlineData(Present)]
    [InlineData(Overlay)]
    public void ContentionReservesTheOnlyAttemptAndRepeatsCountOnce(int mode)
    {
        var route = new ReShadeEventAdmission((ReShadeHandlingMode)mode);
        Start(route, false);
        Assert.False(Deliver(route, mode));
        Assert.False(Deliver(route, mode));
        route.EndFrame(true);
        Assert.Equal(0, route.Strikes);
        Assert.Equal(Observation.Ambiguous, route.Reason);
        Qualify(route, mode);
        Start(route, true);
        Assert.True(Deliver(route, mode));
        route.Contended();
        Assert.False(Deliver(route, mode));
        Assert.False(Deliver(route, mode));
        Assert.False(route.CanDraw(Generation));
        route.EndFrame(true);
        Assert.Equal(3, route.Deliveries);
        Assert.Equal(1, route.Strikes);
        Assert.Equal(Failure.Contended | Failure.AmbiguousRepeat, route.LastStrike);
    }

    [Fact]
    public void WrongThreadLateAndFailedCallsCannotConsumeOrStrike()
    {
        var route = new ReShadeEventAdmission(ReShadeHandlingMode.Default);
        Qualify(route, Late);
        Assert.True(route.BeginFrame(Native, Generation));
        Assert.False(route.CanObserve);
        route.EndFrame(true); // No publication.
        Start(route, true);
        route.EndFrame(false);
        Start(route, true);
        route.EndFrame(true, provenRetry: true);
        Start(route, true);
        var admitted = true;
        var thread = new Thread(() => admitted = route.CanObserve || Deliver(route, Late));
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
        Assert.False(admitted);
        Assert.True(Deliver(route, Late));
        Assert.False(route.CanDraw(Generation + 1));
        Assert.False(route.CanDraw(Generation));
        route.EndFrame(true);
        Assert.False(route.CanObserve);
        Assert.False(Deliver(route, Late));
        Assert.Equal(0, route.Strikes);
        Qualify(route, Late);
    }

    [Theory]
    [InlineData(Late)]
    [InlineData(Present)]
    [InlineData(Overlay)]
    public void CoverageAndIdentityChangesRevokeWithoutChargingStrikes(int mode)
    {
        var route = new ReShadeEventAdmission((ReShadeHandlingMode)mode);
        Qualify(route, mode);
        Start(route, true);
        route.ExecuteCommandList(Queue);
        Assert.False(route.Present(Queue, Chain, Native, false));
        Assert.False(route.RuntimeEvent(Runtime, Queue, Native));
        route.EndFrame(true);
        Assert.Equal(Observation.InsufficientCoverage, route.Reason);

        Qualify(route, mode);
        Start(route, true);
        route.ExecuteCommandList(Queue);
        Assert.False(route.Present(Queue, Chain + 1, Native, true));
        route.EndFrame(true);
        Assert.Equal(Observation.Ambiguous, route.Reason);
        if (mode != Present)
        {
            Qualify(route, mode);
            Start(route, true);
            route.ExecuteCommandList(Queue);
            Assert.False(route.Present(Queue, Chain, Native, true));
            Assert.False(route.RuntimeEvent(Runtime, Queue + 1, Native));
            route.EndFrame(true);
            Assert.Equal(Observation.Ambiguous, route.Reason);
            Qualify(route, mode);
            Start(route, true);
            route.ExecuteCommandList(Queue);
            Assert.False(route.Present(Queue, Chain, Native, true));
            Assert.False(route.RuntimeEvent(Runtime + 1, Queue, Native));
            route.EndFrame(true);
            Assert.Equal(Observation.Ambiguous, route.Reason);
        }

        Qualify(route, mode);
        Assert.False(route.BeginFrame(Native + 1, Generation));
        route.Publish();
        Assert.False(Deliver(route, mode));
        route.EndFrame(true);
        Assert.False(route.IsActive);
        Assert.Equal(0, route.Strikes);
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(false, false, false, true)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, true, true)]
    public void TwoStrikesSurviveResizeNotificationsAndUnprovenRestarts(
        bool resize, bool reuse, bool independentProof, bool reset)
    {
        var route = new ReShadeEventAdmission(ReShadeHandlingMode.Default);
        Qualify(route, Late);
        Fail(route, Late, Failure.Missing);
        Qualify(route, Late);
        Fail(route, Late, Failure.Missing);
        route.RuntimeInitialized(Runtime, Queue, Native);
        route.SwapChainLifecycle(Native + 1);
        route.RuntimeDestroyed(Runtime + 1);
        route.RuntimeInitialized(Runtime + 1, Queue, Native + 1);
        Assert.Equal(2, route.Strikes);

        route.RuntimeDestroyed(Runtime);
        if (resize)
        {
            route.SwapChainLifecycle(Native);
            route.SwapChainLifecycle(Native);
        }

        route.RuntimeInitialized(reuse ? Runtime : Runtime + 1, Queue, Native, independentProof);
        Assert.Equal(reset ? 0 : 2, route.Strikes);
        Assert.False(route.IsActive);
        if (reset)
            Qualify(route, Late);
        else
            Assert.Equal(Observation.Disabled, route.Reason);
    }

    [Fact]
    public void SecondaryLifecycleIsIgnoredAndMainTeardownRevokesTheReservation()
    {
        var route = new ReShadeEventAdmission(ReShadeHandlingMode.Default);
        Qualify(route, Late);
        Assert.True(route.BeginFrame(Native, Generation));
        route.SwapChainLifecycle(Native + 1);
        route.RuntimeDestroyed(Runtime + 1);
        route.RuntimeInitialized(Runtime + 1, Queue, Native + 1);
        route.Publish();
        Assert.True(Deliver(route, Late));
        var thread = new Thread(() => route.RuntimeDestroyed(Runtime));
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
        Assert.False(route.CanDraw(Generation));
        route.EndFrame(true);
        Assert.Equal(0, route.Strikes);
        Assert.False(route.IsActive);
    }

    [Fact]
    public void RepeatedDeliveryDoesNotAllocate()
    {
        var route = new ReShadeEventAdmission(ReShadeHandlingMode.Default);
        Qualify(route, Late);
        Run();
        var start = GC.GetAllocatedBytesForCurrentThread();
        var drawn = Run();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(1000, drawn);
        Assert.Equal(0, allocated);

        int Run()
        {
            var count = 0;
            for (var i = 0; i < 1000; i++)
            {
                route.BeginFrame(Native, Generation);
                route.Publish();
                if (Deliver(route, Late) && route.CanDraw(Generation))
                    count++;
                route.EndFrame(true);
            }

            return count;
        }
    }

    private static void Start(ReShadeEventAdmission route, bool active)
    {
        Assert.Equal(active, route.BeginFrame(Native, Generation));
        route.Publish();
    }

    private static void Qualify(ReShadeEventAdmission route, int mode)
    {
        Start(route, false);
        Assert.False(Deliver(route, mode));
        Assert.False(route.CanDraw(Generation));
        route.EndFrame(true);
        Assert.True(route.IsActive);
    }

    private static bool Deliver(ReShadeEventAdmission route, int mode, bool provenDuplicate = false)
    {
        route.ExecuteCommandList(Queue);
        var draw = route.Present(Queue, Chain, Native, true, provenDuplicate);
        return mode == Present ? draw : route.RuntimeEvent(Runtime, Queue, Native, provenDuplicate);
    }

    private static void Fail(ReShadeEventAdmission route, int mode, Failure cause)
    {
        Start(route, true);
        if (cause != Failure.Missing)
        {
            Assert.True(Deliver(route, mode));
            if (cause == Failure.Contended)
            {
                route.Contended();
            }
            else
            {
                Assert.True(route.CanDraw(Generation));
                Assert.False(Deliver(route, mode));
            }
        }

        route.EndFrame(true);
        Assert.Equal(cause, route.LastStrike);
        Assert.False(route.IsActive);
    }
}
