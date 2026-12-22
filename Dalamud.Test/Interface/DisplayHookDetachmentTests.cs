using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;

using Dalamud.Hooking;
using Dalamud.Interface.Internal;

using Xunit;

namespace Dalamud.Test.Interface;

[Collection("Native framework render synchronization")]
public class DisplayHookDetachmentTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisableRetriesOffThreadAndKeepsAnUndetachedTrampolineAlive(bool permanent)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        const string present = "dxgiSwapChainPresentHook";
        using var fixture = new InterfaceShutdownTests.ShutdownFixture();
        var trampolineCalls = 0;
        var restoredEntryCalls = 0;
        var placeholder = fixture.InstallHook(
            present, "dxgiSwapChainPresentFallback", () => trampolineCalls++, () => restoredEntryCalls++);
        var resize = fixture.InstallHook(
            "dxgiSwapChainResizeBuffersHook", "dxgiSwapChainResizeBuffersFallback", () => { }, () => { });
        var route = Assert.IsType<InterfaceManager.DisplayHooks>(fixture.GetField("displayHooks"));
        var field = route.GetType().GetField(present, flags)!;
        var original = field.FieldType.GetProperty("Original")!.GetValue(placeholder)!;
        var threads = new List<int>();
        var hook = (IDalamudHook)Activator.CreateInstance(
            typeof(FailingHook<>).MakeGenericType(original.GetType()), original, threads, permanent)!;
        field.SetValue(route, hook);
        var latePresent = fixture.CreateDetourInvoker("DxgiSwapChainPresentDetour");

        var stop = Task.Factory.StartNew(fixture.ClearHooks, TestContext.Current.CancellationToken,
                                         TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        await stop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(2, threads.Count);
        Assert.NotEqual(threads[0], threads[1]);
        Assert.False(route.IsReady);
        Assert.Null(route.GetType().GetField("manager", flags)!.GetValue(route));
        Assert.Equal(!permanent, hook.IsDisposed);
        Assert.True(resize.IsDisposed);
        Assert.Equal(1, resize.DisableCalls);

        // Reusing the patched entry after a permanent failure would call the detour recursively.
        latePresent(true);
        Assert.Equal(permanent ? 1 : 0, trampolineCalls);
        Assert.Equal(permanent ? 0 : 1, restoredEntryCalls);
    }

    private sealed class FailingHook<T>(T original, List<int> threads, bool permanent) : Hook<T>((nint)1)
        where T : Delegate
    {
        public override T Original => original;

        public override bool IsEnabled => permanent || threads.Count < 2;

        public override void Disable()
        {
            threads.Add(Environment.CurrentManagedThreadId);
            if (this.IsEnabled)
                throw new InvalidOperationException("Controlled display hook disable failure.");
        }
    }
}
