using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Interface;

[Collection("Native framework render synchronization")]
public sealed class FrameTimingWindowTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void OpeningTracksSuppressionAndTheFirstActualDraw(bool enabled, bool hasOwner, bool fail)
        => SecondaryViewportPresentationTests.RunOnOwner(() =>
        {
            var previous = ImGui.GetCurrentContext();
            var context = ImGui.CreateContext();
            ImGui.SetCurrentContext(context);
            try
            {
                var io = ImGui.GetIO();
                Marshal.WriteIntPtr(Unsafe.As<ImGuiIOPtr, nint>(ref io), (int)Marshal.OffsetOf<ImGuiIO>("IniFilename"), nint.Zero);
                io.DisplaySize = new Vector2(800, 600);
                io.Fonts.AddFontDefault();
                io.Fonts.Build();

                var clock = new Clock();
                var buffer = new DetailBuffer(enabled ? DetailGroup.Plugins : DetailGroup.Construction, 1, 1, clock, 8);
                var owner = new DetailOwner("Fixture", 42);
                var window = new TestWindow(fail) { IsOpen = true, Size = new(240, 160) };
                var host = new WindowHost(window);

                var attempt = Frame("Update", "Conditions");
                Frame("Update", "Conditions");
                window.Visible = true;
                window.Collapsed = true;
                var opened = Frame("Update", "Conditions", "OnOpen", "PreDraw", "PostDraw");
                window.Collapsed = false;
                var firstDraw = Frame("Update", "Conditions", "PreDraw", "Draw", "PostDraw");
                long reopened = 0;
                if (!fail)
                {
                    Frame("Update", "Conditions", "PreDraw", "Draw", "PostDraw");
                    window.IsOpen = false;
                    Frame();
                    window.IsOpen = true;
                    reopened = Frame("Update", "Conditions", "OnOpen", "PreDraw", "Draw", "PostDraw");
                }

                var callbacks = buffer.FreezeSlowCallbacks(1, clock.GetTimestamp());
                if (!enabled)
                {
                    Assert.Null(callbacks);
                    return;
                }

                var stages = callbacks!.Records.Where(row => row.ParentId != 0 && row.ParentId != reopened).OrderBy(row => row.StartTick).ToArray();
                Assert.Equal(
                    [CallbackPhase.WindowUpdate, CallbackPhase.WindowConditions, CallbackPhase.WindowOnOpen,
                     CallbackPhase.WindowPreDraw, CallbackPhase.WindowPostDraw, CallbackPhase.WindowFirstDraw],
                    stages.Select(row => row.Phase));
                Assert.Equal([attempt, attempt, opened, opened, opened, firstDraw], stages.Select(row => row.ParentId));
                Assert.Equal(DetailResult.Suppressed, stages[1].Result);
                Assert.Equal(fail ? DetailResult.Failed : DetailResult.Completed, stages[^1].Result);
                Assert.All(stages, row =>
                {
                    if (hasOwner)
                        Assert.Equal(owner, row.Owner);
                    else
                        Assert.True(row.Owner.Generation == 0 && string.IsNullOrEmpty(row.Owner.Label));

                    Assert.Equal(hasOwner ? 3 : -1, row.Ordinal);
                    Assert.Equal(row.ParentId, row.RootId);
                    Assert.Equal(1, row.EndTick - row.StartTick);
                });
                if (!fail)
                {
                    var repeat = callbacks.Records.Where(row => row.ParentId == reopened).OrderBy(row => row.StartTick).ToArray();
                    Assert.Equal(
                        [CallbackPhase.WindowUpdate, CallbackPhase.WindowConditions, CallbackPhase.WindowOnOpen,
                         CallbackPhase.WindowPreDraw, CallbackPhase.WindowFirstDraw, CallbackPhase.WindowPostDraw],
                        repeat.Select(row => row.Phase));
                    Assert.All(repeat, row => Assert.Equal(DetailResult.Completed, row.Result));
                }

                long Frame(params string[] expected)
                {
                    window.Calls.Clear();
                    ImGui.NewFrame();
                    using var handler = hasOwner
                                            ? buffer.Begin(DetailPhase.PluginDrawHandler, ordinal: 3, plugin: owner)
                                            : buffer.Begin(DetailPhase.Step);
                    var id = handler.Id;
                    var before = clock.Ticks;
                    host.DrawInternal(new() { Flags = WindowHost.WindowDrawFlags.IsReducedMotion }, null);
                    if (!enabled)
                        Assert.Equal(before, clock.Ticks);
                    handler.End();
                    ImGui.Render();
                    Assert.Equal(expected, window.Calls);
                    return id;
                }
            }
            finally
            {
                ImGui.DestroyContext(context);
                ImGui.SetCurrentContext(previous);
            }
        });

    private sealed class Clock : TimeProvider
    {
        public long Ticks { get; private set; }

        public override long GetTimestamp() => ++this.Ticks;
    }

    private sealed class TestWindow(bool fail) : Window("Private window title")
    {
        public List<string> Calls { get; } = [];

        public bool Visible { get; set; }

        public override void Update() => this.Calls.Add("Update");

        public override bool DrawConditions()
        {
            this.Calls.Add("Conditions");
            return this.Visible;
        }

        public override void OnOpen() => this.Calls.Add("OnOpen");

        public override void PreDraw() => this.Calls.Add("PreDraw");

        public override void PostDraw() => this.Calls.Add("PostDraw");

        public override void Draw()
        {
            this.Calls.Add("Draw");
            if (fail)
                throw new InvalidOperationException();
        }
    }
}
