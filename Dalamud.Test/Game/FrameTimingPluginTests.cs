using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Configuration.Internal;
using Dalamud.Game;
using Dalamud.Interface;
using Dalamud.Plugin.Internal;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Internal.Types.Manifest;
using Dalamud.Plugin.Services;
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

            var evidence = Stop().Details!;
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

        var evidence = Stop().Details!;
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
        var evidence = Stop().Details!;
        Assert.Equal(2, evidence.Owners.Length);
        Assert.Equal(evidence.Owners[0].Label, evidence.Owners[1].Label);
        Assert.NotEqual(evidence.Owners[0].Generation, evidence.Owners[1].Generation);
        var draws = evidence.Records.Where(r => r.Phase == DetailPhase.PluginDraw).OrderBy(r => r.Id).ToArray();
        Assert.NotEqual(draws[0].Owner, draws[1].Owner);
        Assert.Equal(-3, draws[2].Owner);
        Assert.Equal(-2, draws[3].Owner);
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
            // Freeze has an exclusive cutoff. A return stamped on the stop tick would still appear open.
            var completed = Recorder.CaptureNow;
            Assert.True(SpinWait.SpinUntil(() => Recorder.CaptureNow > completed, Limit));
            var frozen = Stop();
            Assert.Null(Recorder.AutomaticExport?.Error);
            var saved = FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken).Capture.Details!;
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
        Assert.True(Recorder.StopCapture());
        Assert.True(SpinWait.SpinUntil(() => Recorder.CaptureStatus is null && !Recorder.IsExportingCapture, Limit));
        Assert.Null(Recorder.CaptureError);
        return Assert.IsType<FrameTimingFrozenCapture>(Recorder.FrozenCapture);
    }
}
