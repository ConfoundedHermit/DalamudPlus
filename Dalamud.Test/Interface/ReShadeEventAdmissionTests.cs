using System.Threading;

using Dalamud.Interface.Internal.ReShadeHandling;

using Xunit;

namespace Dalamud.Test.Interface;

public class ReShadeEventAdmissionTests
{
    private const int Queue = 10;
    private const int Chain = 20;
    private const int Native = 30;
    private const int Runtime = 40;
    private const int Generation = 50;
    private readonly ReShadeEventAdmission admission = new();

    [Fact]
    public void WarmupRequiresOneOrderedDeliveryInsideThePublishedFrame()
    {
        Assert.False(this.admission.BeginFrame(Native, Generation));
        this.admission.ExecuteCommandList(Queue);
        this.admission.Publish();
        this.admission.Present(Queue, Chain, Native, true);
        Assert.False(this.admission.RuntimeEvent(Runtime, Queue, Native));
        this.admission.EndFrame();

        this.Start(false);
        this.admission.ExecuteCommandList(Queue);
        this.admission.Present(Queue, Chain + 1, Native + 1, true);
        this.admission.Present(Queue, Chain, Native, true);
        Assert.False(this.admission.RuntimeEvent(Runtime, Queue, Native));
        this.admission.EndFrame();

        this.Start(false);
        this.admission.ExecuteCommandList(Queue + 1);
        Assert.False(this.Deliver());
        this.admission.EndFrame();

        this.Start(false);
        Assert.False(this.admission.RuntimeEvent(Runtime, Queue, Native));
        Assert.False(this.Deliver());
        this.admission.EndFrame();

        this.Start(false);
        this.Present();
        Assert.False(this.Deliver());
        this.admission.EndFrame();

        this.Start(false);
        Assert.False(this.Deliver());
        Assert.False(this.admission.RuntimeEvent(Runtime, Queue, Native));
        this.admission.EndFrame();

        this.Start(false);
        this.Present();
        this.admission.EndFrame();
        Assert.False(this.admission.RuntimeEvent(Runtime, Queue, Native));
        this.WarmUp();
    }

    [Fact]
    public void OnlyThePublishingThreadCanReserveAndConsumeOnce()
    {
        this.WarmUp();
        Assert.True(this.admission.BeginFrame(Native, Generation));
        this.admission.EndFrame(); // No drawable publication.

        this.Start(true);
        this.admission.ExecuteCommandList(Queue); // A flush can repeat event 72.
        this.Present();
        var admitted = true;
        var worker = new Thread(() =>
            admitted = this.admission.CanObserve || this.admission.RuntimeEvent(Runtime, Queue, Native));
        worker.Start();
        Assert.True(worker.Join(10000));
        Assert.False(admitted);
        Assert.False(this.admission.RuntimeEvent(Runtime + 1, Queue, Native + 1));
        Assert.True(this.admission.RuntimeEvent(Runtime, Queue, Native));
        worker = new Thread(() => admitted = this.admission.TryConsume());
        worker.Start();
        Assert.True(worker.Join(10000));
        Assert.False(admitted);
        Assert.True(this.admission.TryConsume());
        Assert.False(this.admission.TryConsume());
        this.admission.EndFrame();
        Assert.False(this.admission.CanObserve);
        Assert.True(this.admission.IsActive);
    }

    [Theory]
    [InlineData(Queue, Chain, false, Runtime, Queue)]
    [InlineData(Queue + 1, Chain, true, Runtime, Queue + 1)]
    [InlineData(Queue, Chain + 1, true, Runtime, Queue)]
    [InlineData(Queue, Chain, true, Runtime + 1, Queue)]
    [InlineData(Queue, Chain, true, Runtime, Queue + 1)]
    public void ChangedIdentityOrPartialCoverageRevokesTheDraw(int queue, int chain, bool full, int runtime, int runtimeQueue)
    {
        this.WarmUp();
        this.Start(true);
        this.admission.ExecuteCommandList(queue);
        this.admission.Present(queue, chain, Native, full);
        Assert.False(this.admission.RuntimeEvent(runtime, runtimeQueue, Native));
        Assert.False(this.admission.TryConsume());
        this.admission.EndFrame();
        this.WarmUp();
    }

    [Fact]
    public void LifecycleCanRevokeAReservationFromAnotherThread()
    {
        this.WarmUp();
        this.Start(true);
        this.admission.SwapChainLifecycle(Native + 1);
        this.admission.RuntimeDestroyed(Runtime + 1);
        Assert.True(this.Deliver());
        var worker = new Thread(() => this.admission.RuntimeDestroyed(Runtime));
        worker.Start();
        Assert.True(worker.Join(10000));
        Assert.False(this.admission.TryConsume());
        this.admission.EndFrame();

        this.WarmUp();
        Assert.False(this.admission.BeginFrame(Native, Generation + 1));
        this.admission.Invalidate();
        this.admission.Publish();
        Assert.False(this.admission.CanObserve);
        this.admission.EndFrame();
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void MissedUnconsumedAndRepeatedDeliveriesShareTwoStrikes(bool delivered, bool consumed, bool repeated)
    {
        this.Miss();
        Assert.False(this.admission.IsDisabled);
        this.WarmUp();
        this.Start(true);
        Assert.True(this.Deliver());
        Assert.True(this.admission.TryConsume());
        this.admission.EndFrame();

        this.Start(true);
        if (delivered)
            Assert.True(this.Deliver());
        if (consumed)
            Assert.True(this.admission.TryConsume());
        if (repeated)
        {
            Assert.False(this.admission.RuntimeEvent(Runtime, Queue, Native));
            Assert.False(this.admission.TryConsume());
        }

        this.admission.EndFrame();
        Assert.True(this.admission.IsDisabled);
        this.admission.Invalidate();
        this.Start(false);
        Assert.False(this.Deliver());
        this.admission.EndFrame();
        Assert.True(this.admission.IsDisabled);
        this.admission.Invalidate(replaced: true);
        this.WarmUp();
    }

    [Fact]
    public void FailedLateDrawsCountOnceAndAllowRuntimeRecovery()
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            this.WarmUp();
            this.Start(true);
            Assert.True(this.Deliver());
            Assert.True(this.admission.TryConsume());
            this.admission.EndFrame(drawFailed: true);
            Assert.False(this.admission.CanObserve);
            this.admission.EndFrame(); // Native Present returned.
            Assert.False(this.admission.IsActive);
            Assert.Equal(attempt == 2, this.admission.IsDisabled);
        }

        this.Start(false);
        Assert.False(this.Deliver());
        this.admission.EndFrame();
        Assert.True(this.admission.IsDisabled);
        this.admission.RuntimeDestroyed(Runtime);
        this.admission.RuntimeInitialized(Runtime + 1, Queue, Native);
        this.WarmUp();
    }

    [Fact]
    public void RevokedLateDrawFailureDoesNotCountAsAMiss()
    {
        this.Miss();
        this.WarmUp();
        this.Start(true);
        Assert.True(this.Deliver());
        Assert.True(this.admission.TryConsume());
        this.admission.SwapChainLifecycle(Native);
        this.admission.EndFrame(drawFailed: true);
        this.admission.EndFrame();
        this.WarmUp();
    }

    [Theory]
    [InlineData(Runtime, Queue, false, false)]
    [InlineData(Runtime + 1, Queue + 1, false, false)]
    [InlineData(Runtime + 1, Queue, true, false)]
    [InlineData(Runtime + 1, Queue, false, true)]
    public void RestartRequiresDistinctRuntimeOnTheSameQueueWithoutResize(int runtime, int queue, bool resize, bool reset)
    {
        this.Miss();
        this.Miss();
        this.admission.RuntimeInitialized(Runtime + 1, Queue, Native);
        Assert.True(this.admission.IsDisabled);
        this.admission.RuntimeDestroyed(Runtime);
        this.admission.RuntimeInitialized(Runtime + 1, Queue, Native + 1);
        if (resize)
            this.admission.SwapChainLifecycle(Native);
        this.admission.RuntimeInitialized(runtime, queue, Native);
        Assert.Equal(!reset, this.admission.IsDisabled);
        Assert.False(this.admission.IsActive);
        if (reset)
            this.WarmUp();
    }

    private void Start(bool active)
    {
        Assert.Equal(active, this.admission.BeginFrame(Native, Generation));
        this.admission.Publish();
    }

    private void Present()
    {
        this.admission.ExecuteCommandList(Queue);
        this.admission.Present(Queue, Chain, Native, true);
    }

    private bool Deliver()
    {
        this.Present();
        return this.admission.RuntimeEvent(Runtime, Queue, Native);
    }

    private void WarmUp()
    {
        this.Start(false);
        Assert.False(this.Deliver());
        Assert.False(this.admission.TryConsume());
        this.admission.EndFrame();
        Assert.True(this.admission.IsActive);
    }

    private void Miss()
    {
        this.WarmUp();
        this.Start(true);
        this.Present();
        this.admission.EndFrame();
        Assert.False(this.admission.IsActive);
    }
}
