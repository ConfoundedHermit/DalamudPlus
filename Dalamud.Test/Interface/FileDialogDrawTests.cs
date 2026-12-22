using System;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Internal;
using Dalamud.Interface.ManagedFontAtlas.Internals;
using Dalamud.IoC.Internal;

using Xunit;

namespace Dalamud.Test.Interface;

/// <summary>Exercises the visible picker and its title bar close button with a stalled reader.</summary>
[Collection("Native framework render synchronization")]
public class FileDialogDrawTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public Task OnlyExplicitRetryRestartsTheScan(bool closeWhileLoading, bool failFirst)
        => Task.Factory.StartNew(
            () => DrawAndClose(closeWhileLoading, failFirst), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static void DrawAndClose(bool closeWhileLoading, bool failFirst)
    {
        using var fixture = new PresentationTestFixture();
        using var services = new SceneService<ServiceContainer>(new ServiceContainer());
        using var service = new SceneService<InterfaceManager>(fixture.Manager);
        // An unbuilt icon handle falls back to the native context's default font.
        using var fonts = new DelegateFontHandle.HandleManager("picker");
        using var icon = fonts.NewFontHandle(_ => { });
        typeof(InterfaceManager).GetProperty(nameof(InterfaceManager.IconFontHandle))!.SetValue(fixture.Manager, icon);

        var timeout = TimeSpan.FromSeconds(10);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var manager = new FileDialogManager
        {
            Reader = new FileDialog.DirectoryReader((_, _, _) =>
            {
                var read = Interlocked.Increment(ref calls);
                release.Task.WaitAsync(timeout).GetAwaiter().GetResult();
                if (failFirst && read == 1)
                    throw new UnauthorizedAccessException("Denied");

                return [];
            }),
        };

        var owner = Environment.CurrentManagedThreadId;
        var callbacks = 0;
        var callbackThread = 0;
        var accepted = false;
        var previous = ImGui.GetCurrentContext();
        var context = ImGui.CreateContext();
        ImGui.SetCurrentContext(context);
        try
        {
            var io = ImGui.GetIO();
            Marshal.WriteIntPtr(Unsafe.As<ImGuiIOPtr, nint>(ref io), (int)Marshal.OffsetOf<ImGuiIO>("IniFilename"), nint.Zero);
            io.DisplaySize = new Vector2(1024, 768);
            io.DeltaTime = 1f / 60;
            io.FontDefault = io.Fonts.AddFontDefault();
            io.Fonts.Build();

            var capacity = manager.Reader.Slots.CurrentCount;
            manager.OpenFolderDialog("Select", (ok, _) =>
            {
                callbackThread = Environment.CurrentManagedThreadId;
                callbacks++;
                accepted = ok;
            }, @"C:\");
            var dialog = manager.CurrentDialog!;
            Assert.False(Frame());
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref calls) > 0, timeout));
            for (var i = 0; i < 5; i++)
                Assert.False(Frame());
            Assert.Equal(FileDialog.ScanState.Loading, dialog.State);
            if (!closeWhileLoading)
            {
                release.SetResult();
                if (failFirst)
                {
                    Assert.True(SpinWait.SpinUntil(() => !Frame() && dialog.State == FileDialog.ScanState.Failed, timeout));
                    for (var i = 0; i < 5; i++)
                        Assert.False(Frame());
                    Assert.Equal(1, Volatile.Read(ref calls));

                    // Retry belongs to the list window, independent of the table's visible columns.
                    var list = context.Windows.ToArray().Single(w => !ImGuiP.TableFindByID(ImGuiP.GetID(w, "##FileTable")).IsNull);
                    ImGuiP.ActivateItem(ImGuiP.GetID(list, "Retry"));
                    Assert.False(Frame());
                    Assert.Equal(FileDialog.ScanState.Loading, dialog.State);
                }

                Assert.True(SpinWait.SpinUntil(() => !Frame() && dialog.State == FileDialog.ScanState.Ready, timeout));
                for (var i = 0; i < 5; i++)
                    Assert.False(Frame());
                Assert.Equal(FileDialog.ScanState.Ready, dialog.State);
            }

            var window = ImGuiP.FindWindowByName("Select###OpenFolderDialog");
            Assert.False(window.IsNull);
            var offset = ImGui.GetStyle().FramePadding + new Vector2(io.FontDefault.FontSize / 2);
            io.AddMousePosEvent(window.Pos.X + window.Size.X - offset.X, window.Pos.Y + offset.Y);
            Assert.False(Frame());
            io.AddMouseButtonEvent(0, true);
            Assert.False(Frame());
            io.AddMouseButtonEvent(0, false);
            Assert.True(Frame());
            Assert.False(accepted);
            Assert.Equal(owner, callbackThread);
            Assert.Null(manager.CurrentDialog);
            if (closeWhileLoading)
            {
                release.SetResult();
                Assert.True(SpinWait.SpinUntil(() => dialog.Reader.Slots.CurrentCount == capacity, timeout));
                Assert.False(dialog.Draw());
                Assert.Equal(FileDialog.ScanState.Idle, dialog.State);
            }

            manager.Draw();
            Assert.Equal(1, callbacks);
            Assert.Equal(failFirst ? 2 : 1, Volatile.Read(ref calls));
            manager.OpenFolderDialog("Next", (_, _) => { });
            Assert.Equal(closeWhileLoading ? "." : @"C:\", manager.CurrentDialog!.GetCurrentPath());
        }
        finally
        {
            release.TrySetResult();
            manager.Reset();
            ImGui.DestroyContext(context);
            ImGui.SetCurrentContext(previous);
        }

        bool Frame()
        {
            ImGui.NewFrame();
            manager.Draw();
            ImGui.Render();
            return callbacks != 0;
        }
    }
}
