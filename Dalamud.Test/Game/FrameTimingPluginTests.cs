using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Configuration.Internal;
using Dalamud.Game;
using Dalamud.Interface;
using Dalamud.Plugin.Internal;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Internal.Types.Manifest;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Game;

[Collection("Native framework render synchronization")]
public sealed class FrameTimingPluginTests : IDisposable
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private static readonly FrameTimingRecorder Recorder = FrameTimingRecorder.Instance;
    private readonly bool previousDrawStats = UiBuilder.DoStats;
    private readonly bool previousUpdateStats = Framework.StatsEnabled;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenHandlersKeepTheirSnapshotAndContinueAfterFailure(bool detail)
    {
        UiBuilder.DoStats = false;
        var (ui, draw) = CreateBuilder(new("Main"));
        var (other, _) = CreateBuilder(new("Config"));
        var calls = new List<string>();
        Action later = () => calls.Add("later");
        ui.Draw += ui.OpenMain;
        ui.OpenMainUi += () =>
        {
            calls.Add("first");
            ui.OpenMainUi -= later;
            other.OpenConfig();
            throw new InvalidOperationException("open");
        };
        ui.OpenMainUi += later;
        other.OpenConfigUi += () => calls.Add("config");
        if (detail)
            Start();

        draw();
        Assert.Equal(["first", "config", "later"], calls);
        if (!detail)
            return;

        var frozen = Stop();
        var dispatch = Assert.Single(frozen.Details!.Records, r => r.Phase == DetailPhase.PluginDraw);
        var handler = Assert.Single(frozen.Details.Records, r => r.Phase == DetailPhase.PluginDrawHandler);
        Assert.Equal(2, frozen.Details.Records.Length);
        Assert.Equal(DetailResult.Completed, handler.Result);
        var callbacks = frozen.SlowCallbacks!.Records;
        var main = callbacks.Where(r => r.Phase == CallbackPhase.OpenMain).OrderBy(r => r.Ordinal).ToArray();
        Assert.Equal([0, 1], main.Select(r => r.Ordinal));
        Assert.Equal([DetailResult.Failed, DetailResult.Completed], main.Select(r => r.Result));
        Assert.All(main, r =>
        {
            Assert.Equal(ui.TimingOwner.Identity, r.Owner);
            Assert.Equal(handler.Id, r.ParentId);
            Assert.Equal(dispatch.Id, r.RootId);
        });
        var config = Assert.Single(callbacks, r => r.Phase == CallbackPhase.OpenConfig);
        Assert.Equal(other.TimingOwner.Identity, config.Owner);
        Assert.Equal(main[0].Id, config.ParentId);
        Assert.Equal(0, config.Ordinal);
        Assert.Equal(DetailResult.Completed, config.Result);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void DrawUsesASingleSubscriptionSnapshotAndStopsAtTheFirstFailure(bool detail, bool stats)
    {
        var previous = ImGui.GetCurrentContext();
        var context = ImGui.CreateContext();
        ImGui.SetCurrentContext(context);
        try
        {
            UiBuilder.DoStats = stats;
            if (detail)
                Start();

            var (ui, draw) = CreateBuilder(new("Fixture"));
            ui.RecordSuppressedDraw();
            draw();
            var calls = new List<string>();
            var failure = new InvalidOperationException("draw");
            Action repeat = () => calls.Add("repeat");
            long start = 0, end = 0;
            Action late = () =>
            {
                calls.Add("late");
                start = Stopwatch.GetTimestamp();
                Thread.Sleep(5);
                end = Stopwatch.GetTimestamp();
            };
            ui.Draw += () =>
            {
                calls.Add("first");
                ui.Draw -= repeat;
                ui.Draw += late;
            };
            ui.Draw += repeat;
            ui.Draw += repeat;
            draw();
            ui.Draw += () => throw failure;
            ui.Draw += () => calls.Add("unreachable");
            draw();
            Assert.Equal(new[] { "first", "repeat", "repeat", "first", "repeat", "late" }, calls);
            Assert.Equal(3UL, ui.FrameCount);
            Assert.Same(failure, typeof(UiBuilder).GetField("lastError", PrivateInstance)!.GetValue(ui));
            Assert.Equal(stats, ui.PluginDrawStatistics.LastDrawTime >= 0);
            if (!detail)
                return;

            var frozen = Stop();
            var evidence = frozen.Details!;
            var owner = Assert.Single(evidence.Owners);
            Assert.Equal(ui.TimingOwner.Identity, owner);
            var dispatches = evidence.Records.Where(r => r.Phase == DetailPhase.PluginDraw).OrderBy(r => r.Id).ToArray();
            Assert.Equal(
                new[] { DetailResult.Suppressed, DetailResult.NoHandler, DetailResult.Completed, DetailResult.Failed },
                dispatches.Select(r => r.Result));
            var handlers = evidence.Records.Where(r => r.Phase == DetailPhase.PluginDrawHandler).OrderBy(r => r.Id).ToArray();
            Assert.Equal(new[] { 0, 1, 2, 0, 1, 2, 3 }, handlers.Select(r => r.Ordinal));
            Assert.Equal(7, handlers.Select(r => r.Id).Distinct().Count());
            Assert.All(handlers.Take(3), r => Assert.Equal(dispatches[2].Id, r.ParentId));
            Assert.All(handlers.Skip(3), r => Assert.Equal(dispatches[3].Id, r.ParentId));
            Assert.All(handlers, r => Assert.Equal(dispatches[2].Owner, r.Owner));
            Assert.InRange(start, handlers[^2].StartTick, handlers[^2].EndTick);
            Assert.InRange(end, start, handlers[^2].EndTick);
            Assert.Equal(DetailResult.Failed, handlers[^1].Result);
            var retained = frozen.SlowCallbacks!.Records;
            Assert.Equal(DetailResult.Failed, Assert.Single(retained, r => r.Id == dispatches[3].Id).Result);
            Assert.Equal(DetailResult.Failed, Assert.Single(retained, r => r.Id == handlers[^1].Id).Result);
            var lateCall = Assert.Single(retained, r => r.Id == handlers[^2].Id);
            Assert.Equal((handlers[^2].StartTick, handlers[^2].EndTick), (lateCall.StartTick, lateCall.EndTick));
        }
        finally
        {
            ImGui.DestroyContext(context);
            ImGui.SetCurrentContext(previous);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ScopedUpdatesExcludeTheForwarderAndContinueAfterAnException(bool detail, bool stats)
    {
        Framework.StatsEnabled = stats;
        UiBuilder.DoStats = false;
        var owner = new PluginTimingOwner("Fixture");
        var (framework, scoped) = CreateFramework(owner);
        var (ui, draw) = CreateBuilder(owner);
        var calls = new List<int>();
        long start = 0, end = 0;
        scoped.Update += current =>
        {
            if (current == scoped)
                calls.Add(1);
            start = Stopwatch.GetTimestamp();
            Thread.Sleep(5);
            end = Stopwatch.GetTimestamp();
        };
        scoped.Update += _ => throw new InvalidOperationException("update");
        scoped.Update += _ => calls.Add(2);
        var forward = typeof(FrameworkPluginScoped).GetMethod("OnUpdateForward", PrivateInstance)!
            .CreateDelegate<IFramework.OnUpdateDelegate>(scoped);
        forward += _ => calls.Add(3);

        if (detail)
            Start();

        framework.ProfileAndInvoke(forward, framework);
        draw();
        Assert.Equal(new[] { 1, 2, 3 }, calls);
        Assert.Equal(stats ? 4 : 0, Framework.StatsHistory.Where(p => IsFixtureKey(p.Key)).Sum(p => p.Value.Count));
        if (!detail)
            return;

        var frozen = Stop();
        var evidence = frozen.Details!;
        Assert.Equal(ui.TimingOwner.Identity, Assert.Single(evidence.Owners));
        var dispatch = Assert.Single(evidence.Records, r => r.Phase == DetailPhase.PluginDraw);
        var core = Assert.Single(evidence.Records, r => r.Phase == DetailPhase.FrameworkUpdateHandler);
        Assert.Equal(0, core.Owner);
        var updates = evidence.Records.Where(r => r.Phase == DetailPhase.PluginUpdateHandler).OrderBy(r => r.Id).ToArray();
        Assert.Equal(new[] { 0, 1, 2 }, updates.Select(r => r.Ordinal));
        Assert.Equal(new[] { DetailResult.Completed, DetailResult.Failed, DetailResult.Completed }, updates.Select(r => r.Result));
        Assert.All(updates, r => Assert.Equal(dispatch.Owner, r.Owner));
        Assert.InRange(start, updates[0].StartTick, updates[0].EndTick);
        Assert.InRange(end, start, updates[0].EndTick);
        var retained = frozen.SlowCallbacks!.Records.Where(r => r.Phase == CallbackPhase.PluginUpdateHandler).OrderBy(r => r.Id);
        Assert.Equal(updates.Select(r => (r.Id, r.Ordinal, r.Result)), retained.Select(r => (r.Id, r.Ordinal, r.Result)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TickSeparatesConfigurationAndSchedulerFromPluginUpdates(bool failConfiguration)
    {
        Framework.StatsEnabled = false;
        var (framework, scoped) = CreateFramework(new("Fixture"));
        var scheduler = new ThreadBoundTaskScheduler();
        Set(framework, "frameworkThreadTaskScheduler", scheduler);
        Set(framework, "updateStopwatch", new Stopwatch());
        Set(framework, "tickDelayedTaskCompletionSources", new ConcurrentDictionary<TaskCompletionSource, (ulong, CancellationToken)>());
        if (failConfiguration)
        {
            // There is no configuration path in this fixture. A queued save fails before starting I/O.
            var configuration = (DalamudConfiguration)typeof(Framework).GetField("configuration", PrivateInstance)!.GetValue(framework)!;
            configuration.QueueSave();
        }

        long scheduledAt = 0;
        var scheduled = new Task(() => scheduledAt = Stopwatch.GetTimestamp(), TestContext.Current.CancellationToken);
        scheduled.Start(scheduler);
        var ranBeforeUpdate = false;
        framework.DispatchUpdateEvents = true;
        framework.Update += typeof(FrameworkPluginScoped).GetMethod("OnUpdateForward", PrivateInstance)!
            .CreateDelegate<IFramework.OnUpdateDelegate>(scoped);
        scoped.Update += _ => ranBeforeUpdate = scheduled.IsCompletedSuccessfully;
        var tick = typeof(Framework).GetMethod("RunFrameworkTick", PrivateInstance)!.CreateDelegate<Action>(framework);
        Start();
        await Task.Factory.StartNew(() =>
        {
            var probe = Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _);
            using var update = new FrameTimingSpanScope(probe);
            using var managed = new FrameTimingSpanScope(probe.Begin(FrameTimingSpan.FrameworkManagedTick));
            tick();
            managed.End();
            update.End();
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default).WaitAsync(Limit, CancellationToken.None);

        Assert.True(ranBeforeUpdate);
        var frozen = Stop();
        var parent = Assert.Single(frozen.Details!.Records, r => r.Phase == DetailPhase.FrameworkManagedTick);
        var root = Assert.Single(frozen.Details.Records, r => r.Phase == DetailPhase.FrameworkUpdate);
        var callbacks = frozen.SlowCallbacks!.Records;
        var config = Assert.Single(callbacks, r => r.Phase == CallbackPhase.Configuration);
        var run = Assert.Single(callbacks, r => r.Phase == CallbackPhase.Scheduler);
        var handler = Assert.Single(callbacks, r => r.Phase == CallbackPhase.PluginUpdateHandler);
        Assert.Equal(failConfiguration ? DetailResult.Failed : DetailResult.Completed, config.Result);
        Assert.Equal(DetailResult.Completed, run.Result);
        Assert.InRange(scheduledAt, run.StartTick, run.EndTick);
        Assert.True(config.EndTick <= run.StartTick && run.EndTick <= handler.StartTick);
        Assert.All(callbacks, r =>
        {
            Assert.Equal(parent.Id, r.ParentId);
            Assert.Equal(root.Id, r.RootId);
            Assert.Equal(root.Link, r.OperationId);
        });
    }

    [Fact]
    public void StaleDispatchesCannotBeAssignedToTheNextLoadOfTheSamePlugin()
    {
        UiBuilder.DoStats = false;
        var owner = new PluginTimingOwner("Fixture");
        var (_, oldDraw) = CreateBuilder(owner);
        var (_, newDraw) = CreateBuilder(new("Fixture"));
        var (_, unmapped) = CreateBuilder(new(new string('x', DetailOwner.MaxLabelLength + 1)));
        Start();
        oldDraw();
        owner.Unload();
        newDraw();
        oldDraw();
        unmapped();
        var frozen = Stop();
        var evidence = frozen.Details!;
        Assert.Equal(2, evidence.Owners.Length);
        Assert.Equal(evidence.Owners[0].Label, evidence.Owners[1].Label);
        Assert.NotEqual(evidence.Owners[0].Generation, evidence.Owners[1].Generation);
        var draws = evidence.Records.Where(r => r.Phase == DetailPhase.PluginDraw).OrderBy(r => r.Id).ToArray();
        Assert.NotEqual(draws[0].Owner, draws[1].Owner);
        Assert.Equal(-3, draws[2].Owner);
        Assert.Equal(-2, draws[3].Owner);
        var retained = frozen.SlowCallbacks!.Records.OrderBy(r => r.Id).ToArray();
        Assert.Equal([evidence.Owners[0].Generation, evidence.Owners[1].Generation, -3, -2], retained.Select(r => r.Owner.Generation));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticExportPreservesANestedStallAndIndependentProgressBeforeRelease(bool blockUpdate)
    {
        UiBuilder.DoStats = Framework.StatsEnabled = false;
        var owner = new PluginTimingOwner("Stalled");
        var (framework, scoped) = CreateFramework(owner);
        var (ui, draw) = CreateBuilder(owner);
        var (_, progress) = CreateBuilder(new("Advancing"));
        var directory = Directory.CreateTempSubdirectory("plugin-timing-");
        var path = Path.Combine(directory.FullName, "timed.frametime");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var timedOut = false;
        void Block()
        {
            entered.Set();
            timedOut = !release.Wait(Limit + Limit);
        }

        ui.Draw += () =>
        {
            if (blockUpdate)
                framework.ProfileAndInvoke(_ => Block(), scoped);
            else
                Block();
        };
        var worker = new Thread(() => draw()) { IsBackground = true };
        try
        {
            Start(path);
            worker.Start();
            Assert.True(entered.Wait(Limit, TestContext.Current.CancellationToken));
            progress();
            var frozen = Stop();
            Assert.Null(Recorder.AutomaticExport?.Error);
            var imported = FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken).Capture;
            Assert.Null(imported.SlowCallbacks);
            Assert.Equal("Advancing", Assert.Single(frozen.SlowCallbacks!.Records).Owner.Label);
            var saved = imported.Details!;
            Assert.Equal<DetailRecord>(frozen.Details!.Records, saved.Records);
            var open = saved.Records.Where(r => r.EndTick == 0).OrderBy(r => r.Id).ToArray();
            Assert.Equal(blockUpdate ? 3 : 2, open.Length);
            Assert.Equal(DetailPhase.PluginDraw, open[0].Phase);
            Assert.Equal(DetailPhase.PluginDrawHandler, open[1].Phase);
            Assert.Equal(blockUpdate ? DetailPhase.PluginUpdateHandler : DetailPhase.PluginDrawHandler, open[^1].Phase);
            Assert.Equal(open[^2].Id, open[^1].ParentId);
            Assert.All(open, r =>
            {
                Assert.Equal(worker.ManagedThreadId, r.ThreadId);
                Assert.Equal(open[0].Id, r.RootId);
                Assert.Equal("Stalled", saved.Owners[r.Owner - 1].Label);
            });
            Assert.Contains(saved.Records, r => r.ThreadId == Environment.CurrentManagedThreadId &&
                                              r.EndTick > 0 && saved.Owners[r.Owner - 1].Label == "Advancing");
            Assert.True(worker.IsAlive);
        }
        finally
        {
            release.Set();
            if (worker.IsAlive)
                Assert.True(worker.Join(Limit));
            directory.Delete(recursive: true);
        }

        Assert.False(timedOut);
    }

    public void Dispose()
    {
        UiBuilder.DoStats = this.previousDrawStats;
        Framework.StatsEnabled = this.previousUpdateStats;
        foreach (var key in Framework.StatsHistory.Keys.Where(IsFixtureKey).ToArray())
            Framework.StatsHistory.Remove(key);
        Recorder.SetEnabled(false);
        Assert.True(SpinWait.SpinUntil(() => Recorder.CaptureStatus is null && !Recorder.IsExportingCapture, Limit));
    }

    private static bool IsFixtureKey(string key) => key.StartsWith(typeof(FrameTimingPluginTests).FullName!, StringComparison.Ordinal);

    private static (UiBuilder Ui, Action Draw) CreateBuilder(PluginTimingOwner owner)
    {
        var ui = (UiBuilder)RuntimeHelpers.GetUninitializedObject(typeof(UiBuilder));
        Set(ui, "namespaceName", "Fixture");
        Set(ui, "<TimingOwner>k__BackingField", owner);
        Set(ui, "<PluginDrawStatistics>k__BackingField", new PluginDrawStatistics());
        return (ui, typeof(UiBuilder).GetMethod("DrawFrame", PrivateInstance)!.CreateDelegate<Action>(ui));
    }

    private static (Framework Framework, FrameworkPluginScoped Scoped) CreateFramework(PluginTimingOwner owner)
    {
        var framework = (Framework)RuntimeHelpers.GetUninitializedObject(typeof(Framework));
        Set(framework, "configuration", new DalamudConfiguration { FrameworkUpdateHitch = double.MaxValue });
        Set(framework, "<NonUpdatedSubDelegates>k__BackingField", new List<string>());
        var plugin = (LocalPlugin)RuntimeHelpers.GetUninitializedObject(typeof(LocalPlugin));
        Set(plugin, "manifest", new LocalPluginManifest { InternalName = "Fixture" });
        var scoped = (FrameworkPluginScoped)RuntimeHelpers.GetUninitializedObject(typeof(FrameworkPluginScoped));
        Set(scoped, "frameworkService", framework);
        Set(scoped, "plugin", plugin);
        Set(scoped, "pluginErrorHandler", RuntimeHelpers.GetUninitializedObject(typeof(PluginErrorHandler)));
        Set(scoped, "<TimingOwner>k__BackingField", owner);
        return (framework, scoped);
    }

    private static void Set(object instance, string field, object value) =>
        instance.GetType().GetField(field, PrivateInstance)!.SetValue(instance, value);

    private static void Start(string? path = null)
    {
        var options = new FrameTimingCaptureOptions(
            TimeSpan.Zero, TimeSpan.FromSeconds(30), new(60, FrameTimingSource.DxgiPresent, UiBuilder.DoStats, Framework.StatsEnabled, "test", null, null),
            new("", "", false)) { Details = DetailGroup.Plugins };
        Assert.True(Recorder.SetEnabled(true));
        Assert.True(Recorder.TryStartCapture(options, out var error, automaticExportPath: path), error);
    }

    private static FrameTimingFrozenCapture Stop()
    {
        // Freeze has an exclusive cutoff. A return stamped on the stop tick would still appear open.
        var completed = Recorder.CaptureNow;
        Assert.True(SpinWait.SpinUntil(() => Recorder.CaptureNow > completed, Limit));
        Assert.True(Recorder.StopCapture());
        Assert.True(SpinWait.SpinUntil(() => Recorder.CaptureStatus is null && !Recorder.IsExportingCapture, Limit));
        Assert.Null(Recorder.CaptureError);
        return Assert.IsType<FrameTimingFrozenCapture>(Recorder.FrozenCapture);
    }
}
