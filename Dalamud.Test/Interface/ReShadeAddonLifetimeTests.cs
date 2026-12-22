using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Support;

using TerraFX.Interop.Windows;

using Xunit;

using static Dalamud.Interface.Internal.ReShadeHandling.ReShadeAddonInterface;

namespace Dalamud.Test.Interface;

[Collection("Native framework render synchronization")]
public class ReShadeAddonLifetimeTests
{
    private const int Module = 42;
    private static readonly TimeSpan WorkerTimeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData("ReShadePresent", false)]
    [InlineData("ReShadePresent", true)]
    [InlineData("InitEffectRuntime", false)]
    [InlineData("InitEffectRuntime", true)]
    [InlineData("DestroyEffectRuntime", false)]
    [InlineData("DestroyEffectRuntime", true)]
    [InlineData("ExecuteCommandList", false)]
    [InlineData("ExecuteCommandList", true)]
    [InlineData("Present", false)]
    [InlineData("Present", true)]
    [InlineData("ReShadeOverlay", false)]
    [InlineData("ReShadeOverlay", true)]
    [InlineData("InitSwapChain", false)]
    [InlineData("InitSwapChain", true)]
    [InlineData("DestroySwapChain", false)]
    [InlineData("DestroySwapChain", true)]
    public async Task DisposeDuringNativeDispatchRetainsCallbacksAndDetachesSubscriber(
        string eventName,
        bool pauseAfterDalamud)
    {
        var registration = CreateRegistration(eventName);
        using var addon = Attach(registration);
        var calls = new ConcurrentQueue<int>();
        Subscribe(addon, eventName, new Subscriber(() => calls.Enqueue(2)));
        var paused = new ManualResetEventSlim();
        var resume = new ManualResetEventSlim();
        var timedOut = false;

        void ForeignCallback(int position, bool pause)
        {
            calls.Enqueue(position);
            if (pause)
            {
                paused.Set();
                if (!resume.Wait(WorkerTimeout))
                    timedOut = true;
            }
        }

        ObjectCallback before = (ref ReShadeAddonInterface.ApiObject _) => ForeignCallback(1, !pauseAfterDalamud);
        ObjectCallback after = (ref ReShadeAddonInterface.ApiObject _) => ForeignCallback(3, pauseAfterDalamud);
        using var dispatcher = new NativeDispatcher(
            Marshal.GetFunctionPointerForDelegate(before),
            registration.Events[Enum.Parse<AddonEvent>(eventName)],
            Marshal.GetFunctionPointerForDelegate(after));
        var originalCallbacks = dispatcher.ReadCallbacks();
        // The simulated native dispatcher blocks until released. Use a dedicated worker so ThreadPool
        // contention cannot prevent it from reaching the paused callback before the timeout.
        var worker = Task.Factory.StartNew(() =>
        {
            try
            {
                dispatcher.Invoke();
            }
            finally
            {
                // A failed join must not drop delegates while the native worker still owns their pointers.
                GC.KeepAlive(registration);
                GC.KeepAlive(before);
                GC.KeepAlive(after);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var joined = false;
        try
        {
            try
            {
                Assert.True(paused.Wait(WorkerTimeout, TestContext.Current.CancellationToken), "Native dispatch did not reach the foreign callback.");

                // With native traversal paused outside Dalamud, disposal must preserve the cached callback vector.
                addon.Dispose();
                CollectGarbage();
                Assert.Equal(originalCallbacks, dispatcher.ReadCallbacks());
            }
            finally
            {
                resume.Set();
                await worker.WaitAsync(WorkerTimeout, TestContext.Current.CancellationToken);
                joined = true;
            }

            Assert.False(timedOut, "The paused foreign callback timed out before it was released.");
            Assert.Equal(pauseAfterDalamud ? new[] { 1, 2, 3 } : new[] { 1, 3 }, calls.ToArray());

            // Native ReShade can start additional dispatches after managed cleanup has finished.
            calls.Clear();
            CollectGarbage();
            dispatcher.Invoke();
            Assert.Equal(new[] { 1, 3 }, calls.ToArray());
            Assert.Equal(originalCallbacks, dispatcher.ReadCallbacks());
        }
        finally
        {
            // Keep events usable after a failed join so a late callback cannot throw across the native boundary.
            if (joined)
            {
                paused.Dispose();
                resume.Dispose();
            }

            GC.KeepAlive(registration);
            GC.KeepAlive(before);
            GC.KeepAlive(after);
        }
    }

    [Theory]
    [InlineData("ReShadePresent")]
    [InlineData("InitEffectRuntime")]
    [InlineData("DestroyEffectRuntime")]
    [InlineData("ExecuteCommandList")]
    [InlineData("Present")]
    [InlineData("ReShadeOverlay")]
    [InlineData("InitSwapChain")]
    [InlineData("DestroySwapChain")]
    public void RepeatedDisposalCannotDetachReplacementAttachment(string eventName)
    {
        var registration = CreateRegistration(eventName);
        using var first = Attach(registration);
        Assert.False(registration.TryAttach(out _));
        first.Dispose();

        using var replacement = Attach(registration);
        var calls = 0;
        Subscribe(replacement, eventName, new Subscriber(() => calls++));
        first.Dispose();

        using var dispatcher = new NativeDispatcher(registration.Events[Enum.Parse<AddonEvent>(eventName)]);
        dispatcher.Invoke();
        Assert.Equal(1, calls);

        replacement.Dispose();
        dispatcher.Invoke();
        Assert.Equal(1, calls);
        GC.KeepAlive(registration);
    }

    [Fact]
    public void DisposedAttachmentReleasesEverySubscriberWhileAttachmentRemainsAlive()
    {
        var registration = CreateRegistration("Present");
        var (addon, subscriber) = CreateDisposedAttachment(registration);
        CollectGarbage();

        Assert.False(subscriber.IsAlive, "A disposed attachment still owns its event subscribers.");
        GC.KeepAlive(addon);
        GC.KeepAlive(registration);
    }

    [Theory]
    [InlineData(18)]
    [InlineData(20)]
    [InlineData(21)]
    public void RegistrationFreezesApiAndSelectedEventsOnly(int apiVersion)
    {
        foreach (var mode in Enum.GetValues<ReShadeHandlingMode>())
        {
            var fixture = new RegistrationFixture { Mode = mode, ApiVersion = (uint)apiVersion };
            var expected = new uint[] { 6, 8, 9, 10, 72, 74 };
            switch (mode)
            {
                case ReShadeHandlingMode.Default:
                    expected = [.. expected, 75];
                    break;
                case ReShadeHandlingMode.ReShadeAddonReShadeOverlay:
                    expected = [.. expected, 81];
                    break;
                case ReShadeHandlingMode.ReShadeAddonPresent:
                    break;
                default:
                    Assert.False(fixture.Register());
                    Assert.Equal(0, fixture.Opens);
                    continue;
            }

            Assert.True(fixture.Register());
            Assert.False(fixture.Register());
            Assert.Equal(1, fixture.Opens);
            Assert.Equal(expected, fixture.Events.Keys.Select(id => (uint)id));
            Assert.False(fixture.Registration.TryAttach(Module + 1, fixture.ApiVersion, mode, out _));
            Assert.False(fixture.Registration.TryAttach(Module, 999, mode, out _));
            foreach (var other in Enum.GetValues<ReShadeHandlingMode>().Where(other => other != mode))
                Assert.False(fixture.Registration.TryAttach(Module, fixture.ApiVersion, other, out _));

            using var original = Attach(fixture);
            original.Dispose();
            using var replacement = Attach(fixture);
            Assert.Equal(1, fixture.Opens);
            Assert.Equal(1, fixture.NativeRegistrations);
        }
    }

    [Theory]
    [InlineData(0, 75)]
    [InlineData(2, 0)]
    [InlineData(3, 81)]
    public void AdoptMatchingBootRegistrationWithoutChangingLiveDispatcher(int selection, int runtimeEvent)
    {
        var fixture = new RegistrationFixture { Mode = (ReShadeHandlingMode)selection, PreRegistered = true };
        var registration = fixture.Registration;
        var mode = fixture.Mode;
        Assert.False(registration.TryAdopt(Module + 1, 21, mode, () => fixture));
        Assert.False(registration.TryAdopt(Module, 18, mode, () => fixture));
        Assert.False(registration.TryAdopt(Module, 21, ReShadeHandlingMode.None, () => fixture));
        Assert.Empty(fixture.Events);
        Assert.True(registration.TryAdopt(Module, 21, mode, () => fixture));
        Assert.False(registration.TryAdopt(Module, 21, mode, () => fixture));
        uint[] expected = [6, 8, 9, 10, 72, 74];
        if (runtimeEvent != 0)
            expected = [.. expected, (uint)runtimeEvent];
        Assert.Equal(expected, fixture.Events.Keys.Select(id => (uint)id));
        using (Attach(fixture))
        {
            Assert.False(fixture.TryAttach(out _));
        }

        using var replacement = Attach(fixture);
        Assert.Equal(0, fixture.NativeRegistrations);
    }

    [Fact]
    public void FrameworkDiscoveryCanAdoptACompleteRegistrationAfterAnEarlyMiss()
    {
        var fixture = new RegistrationFixture { PreRegistered = true };
        var registration = fixture.Registration;
        Assert.False(registration.TryAdopt(Module, 21, fixture.Mode, () => null));
        Assert.True(registration.TryAttachVerified(Module, 21, fixture.Mode, () => fixture, out var addon, out var reason));
        Assert.Equal(RouteReason.Ready, reason);
        var callbacks = fixture.Events.Count;
        Assert.Equal(7, callbacks);
        addon.Dispose();
        Assert.True(registration.TryAttachVerified(Module, 21, fixture.Mode, () => fixture, out var next, out reason));
        next.Dispose();
        Assert.Equal(callbacks, fixture.Events.Count);
        Assert.Equal(0, fixture.NativeRegistrations);
        Assert.Equal(0, fixture.Releases);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyAnExplicitBootRefusalReportsUnsafeRegistration(bool refused)
    {
        var fixture = new RegistrationFixture { UnsafeStartup = refused };
        Assert.False(fixture.Registration.TryAttachVerified(Module, 21, fixture.Mode, () => fixture, out var addon, out var reason));
        Assert.Null(addon);
        Assert.Equal(refused ? RouteReason.UnsafeRegistration : RouteReason.NoRegistration, reason);
        Assert.Equal(1, fixture.Releases);
        Assert.Empty(fixture.Events);
        Assert.Equal(0, fixture.NativeRegistrations);
    }

    [Fact]
    public void IncompleteBootBindingCannotAttachOrRetry()
    {
        var fixture = new RegistrationFixture { PreRegistered = true, BindingFailure = AddonEvent.Present };
        var registration = fixture.Registration;
        Assert.False(registration.TryAdopt(Module, 21, fixture.Mode, () => fixture));
        Assert.False(fixture.TryAttach(out _));
        fixture.BindingFailure = null;
        Assert.False(registration.TryAdopt(Module, 21, fixture.Mode, () => fixture));
        Assert.False(registration.TryAttachVerified(Module, 21, fixture.Mode, () => fixture, out _, out var reason));
        Assert.Equal(RouteReason.NoRegistration, reason);
        Assert.Equal(0, fixture.Releases);
        Assert.False(fixture.Register());
        Assert.Equal(0, fixture.NativeRegistrations);
        using var dispatcher = new NativeDispatcher(fixture.Events[AddonEvent.InitEffectRuntime]);
        CollectGarbage();
        dispatcher.Invoke();
        GC.KeepAlive(fixture);
    }

    [Fact]
    public void EarlyMissUnknownAbiAndUnsafeWindowNeverTouchNativeRegistration()
    {
        var fixture = new RegistrationFixture();
        var registration = fixture.Registration;
        Assert.False(registration.TryRegister(0, 21, fixture.Mode, fixture, fixture.Open));
        foreach (var api in new uint[] { 0, 1, 19, 22 })
            Assert.False(registration.TryRegister(Module, api, fixture.Mode, fixture, fixture.Open));

        Assert.False(registration.TryRegister(Module, 21, fixture.Mode, null, fixture.Open));
        Assert.False(fixture.TryAttach(out _));
        Assert.Equal(0, fixture.Opens);
        Assert.Empty(fixture.Events);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ARegistryOrListenerReaderPreventsRegistration(bool registry, bool listeners)
    {
        var fixture = new RegistrationFixture();
        using var paused = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var worker = Task.Factory.StartNew(() =>
        {
            if (registry)
                Monitor.Enter(fixture.Registry);
            if (listeners)
                Monitor.Enter(fixture.Listeners);
            try
            {
                paused.Set();
                return resume.Wait(WorkerTimeout);
            }
            finally
            {
                if (listeners)
                    Monitor.Exit(fixture.Listeners);
                if (registry)
                    Monitor.Exit(fixture.Registry);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            Assert.True(paused.Wait(WorkerTimeout, TestContext.Current.CancellationToken));
            Assert.False(fixture.Register());
            Assert.False(fixture.TryAttach(out _));
            Assert.Equal(0, fixture.Opens);
        }
        finally
        {
            resume.Set();
            Assert.True(await worker.WaitAsync(WorkerTimeout, TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public void PartialRegistrationRemainsRootedAndInertWithoutRetry()
    {
        var fixture = new RegistrationFixture { FailAt = AddonEvent.Present };
        Assert.False(fixture.Register());
        Assert.False(fixture.TryAttach(out _));
        fixture.FailAt = null;
        Assert.False(fixture.Register());
        Assert.Equal(1, fixture.NativeRegistrations);
        Assert.False(Monitor.IsEntered(fixture.Registry));
        Assert.False(Monitor.IsEntered(fixture.Listeners));
        using var dispatcher = new NativeDispatcher(fixture.Events[AddonEvent.InitEffectRuntime]);
        CollectGarbage();
        dispatcher.Invoke();
        GC.KeepAlive(fixture);
    }

    [Fact]
    public void UnattributedCallbackPreventsAnyReShadeMutation()
    {
        var fixture = new RegistrationFixture { BindingFailure = AddonEvent.ReShadePresent };
        Assert.False(fixture.Register());
        Assert.Equal(0, fixture.NativeRegistrations);
        Assert.Empty(fixture.Events);
        Assert.False(fixture.Register());
        Assert.Equal(1, fixture.Opens);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(256, false)]
    public void BothLifecycleEventsReadOnlyTheLowByte(int argument, bool resize)
    {
        var fixture = CreateRegistration("InitSwapChain");
        using var addon = Attach(fixture);
        var values = new List<bool>();
        addon.InitSwapChain += (ref ApiObject chain, bool value) => values.Add(value);
        addon.DestroySwapChain += (ref ApiObject chain, bool value) => values.Add(value);
        foreach (var id in new[] { AddonEvent.InitSwapChain, AddonEvent.DestroySwapChain })
        {
            using var dispatcher = new NativeDispatcher(fixture.Events[id]);
            dispatcher.Invoke(second: argument);
        }

        Assert.Equal(new[] { resize, resize }, values);
    }

    [Fact]
    public void BootPresentBridgePreservesQueueChainAndRectanglesAndRejectsMalformedCalls()
    {
        var fixture = CreateRegistration("Present");
        using var addon = Attach(fixture);

        // Each Boot module binds a callback once. Keep the test independent of process-wide bindings.
        var path = Path.Combine(Path.GetTempPath(), $"Dalamud-ReShade-{Guid.NewGuid():N}.dll");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Dalamud.Boot.dll"), path);
        nint boot = 0;
        try
        {
            boot = NativeLibrary.Load(path, typeof(ReShadeAddonLifetimeTests).Assembly, DllImportSearchPath.System32);
            var bind = Marshal.GetDelegateForFunctionPointer<BindEvent>(NativeLibrary.GetExport(boot, "BootReShadeBindEvent"));
            var callback = fixture.Events[AddonEvent.Present];
            var entry = bind(74, callback);
            using var owner = ModuleReference.FromAddress(entry);
            Assert.NotNull(owner);
            Assert.Equal(boot, owner.DangerousGetHandle());
            Assert.Equal(0, bind(74, callback));
            var present = Marshal.GetDelegateForFunctionPointer<NativePresent>(entry);

            var objects = GC.AllocateArray<ApiObject>(2, pinned: true);
            var queue = Marshal.UnsafeAddrOfPinnedArrayElement(objects, 0);
            var chain = Marshal.UnsafeAddrOfPinnedArrayElement(objects, 1);
            Assert.Equal(16, Unsafe.SizeOf<RECT>());
            var regions = GC.AllocateArray<RECT>(4, pinned: true);
            for (var i = 0; i < regions.Length; ++i)
                regions[i] = new RECT(i, 2 + i, 30 + i, 40 + i);

            var calls = 0;
            addon.Present += (ref ApiObject q, ref ApiObject c, ReadOnlySpan<RECT> source, ReadOnlySpan<RECT> dest, ReadOnlySpan<RECT> dirty) =>
            {
                Assert.True(Unsafe.AreSame(ref objects[0], ref q));
                Assert.True(Unsafe.AreSame(ref objects[1], ref c));
                if (++calls == 1)
                {
                    Assert.Equal(2, dirty.Length);
                    Assert.Equal(regions[..1], source.ToArray());
                    Assert.Equal(regions[1..2], dest.ToArray());
                    Assert.Equal(regions[2..], dirty.ToArray());
                }
                else
                {
                    Assert.True(source.IsEmpty && dest.IsEmpty && dirty.IsEmpty);
                }
            };

            present(queue, chain, Region(0), Region(1), 2, Region(2));
            Assert.Null(addon.CallbackError);
            Assert.Equal(1, calls);
            present(queue, chain, 0, 0, 1, 0);
            present(queue, chain, 0, 0, uint.MaxValue, Region(2));
            present(queue, 0, 0, 0, 0, 0);
            present(0, chain, 0, 0, 0, 0);
            Assert.Equal(1, calls);
            present(queue, chain, 0, 0, 0, 0);
            Assert.Null(addon.CallbackError);
            Assert.Equal(2, calls);

            nint Region(int index) => Marshal.UnsafeAddrOfPinnedArrayElement(regions, index);
        }
        finally
        {
            if (boot != 0)
                NativeLibrary.Free(boot);
            GC.KeepAlive(fixture);
            File.Delete(path);
        }
    }

    [Fact]
    public void RuntimeOnlyReadsItsOwnNativeAndQueueSlotsAndSuppressesUnresolvedNesting()
    {
        var fixture = CreateRegistration("ReShadePresent");
        using var addon = Attach(fixture);
        using var dispatcher = new NativeDispatcher(fixture.Events[AddonEvent.ReShadePresent]);
        var calls = 0;
        var table = Marshal.AllocHGlobal(nint.Size * 9);
        nint native = 0, queue = 0, runtime1 = 0, runtime2 = 0;
        ObjectMethod getNative = runtime => { runtime1 = runtime; return 0x11; };
        ObjectMethod getQueue = runtime => { runtime2 = runtime; return 0x22; };
        try
        {
            for (var i = 0; i < 9; i++)
                Marshal.WriteIntPtr(table, i * nint.Size, 0);
            Marshal.WriteIntPtr(table, Marshal.GetFunctionPointerForDelegate(getNative));
            Marshal.WriteIntPtr(table, 8 * nint.Size, Marshal.GetFunctionPointerForDelegate(getQueue));
            addon.ReShadePresent += (ref EffectRuntime runtime) =>
            {
                native = runtime.GetNative();
                queue = runtime.GetCommandQueue();
                if (++calls == 1)
                    dispatcher.Invoke(table);
            };
            dispatcher.Invoke(table);
            Assert.Equal(1, calls);
            Assert.Equal(0x11, native);
            Assert.Equal(0x22, queue);
            Assert.NotEqual(0, runtime1);
            Assert.Equal(runtime1, runtime2);

            Marshal.WriteIntPtr(table, 8 * nint.Size, 0);
            dispatcher.Invoke(table);
            Assert.Equal(2, calls);
            Assert.Equal(0, queue);
            Assert.Null(addon.CallbackError);
        }
        finally
        {
            GC.KeepAlive(getNative);
            GC.KeepAlive(getQueue);
            Marshal.FreeHGlobal(table);
        }
    }

    [Fact]
    public void CallbackErrorsReturnToNativeCodeAndReleaseRecursionGuard()
    {
        var fixture = CreateRegistration("ReShadePresent");
        using var addon = Attach(fixture);
        using var dispatcher = new NativeDispatcher(fixture.Events[AddonEvent.ReShadePresent]);
        var calls = 0;
        var failure = new InvalidOperationException();
        addon.ReShadePresent += (ref EffectRuntime runtime) =>
        {
            if (++calls == 1)
                throw failure;
        };
        dispatcher.Invoke();
        Assert.Same(failure, addon.CallbackError);
        dispatcher.Invoke();
        Assert.Equal(2, calls);
    }

    [Fact]
    public void SteadyStateDispatcherAllocatesNothingAndNeverReopensTheBinding()
    {
        var fixture = CreateRegistration("ReShadePresent");
        using var addon = Attach(fixture);
        var calls = 0;
        var subscriber = new Subscriber(() => ++calls);
        foreach (var id in fixture.Events.Keys)
            Subscribe(addon, id.ToString(), subscriber);
        using var dispatcher = new NativeDispatcher(fixture.Events.Values.ToArray());

        dispatcher.Invoke();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 256; ++i)
            dispatcher.Invoke();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.Equal(257 * fixture.Events.Count, calls);
        Assert.Equal(1, fixture.Opens);
        Assert.Null(addon.CallbackError);
    }

    [Fact]
    public async Task DisposalDrainsEnteredReceiverBeforeReplacement()
    {
        var fixture = CreateRegistration("ReShadePresent");
        using var addon = Attach(fixture);
        using var dispatcher = new NativeDispatcher(fixture.Events[AddonEvent.ReShadePresent]);
        using var paused = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var stopping = new ManualResetEventSlim();
        addon.ReShadePresent += (ref EffectRuntime runtime) =>
        {
            paused.Set();
            if (!resume.Wait(WorkerTimeout))
                throw new TimeoutException();
        };

        var worker = Task.Factory.StartNew(() => dispatcher.Invoke(), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(paused.Wait(WorkerTimeout, TestContext.Current.CancellationToken));
        var dispose = Task.Factory.StartNew(() =>
        {
            stopping.Set();
            addon.Dispose();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            Assert.True(stopping.Wait(WorkerTimeout, TestContext.Current.CancellationToken));
            Assert.False(fixture.TryAttach(out _));
            Assert.False(dispose.IsCompleted);
        }
        finally
        {
            resume.Set();
            await Task.WhenAll(worker, dispose).WaitAsync(WorkerTimeout, TestContext.Current.CancellationToken);
        }

        Assert.Null(addon.CallbackError);
        using var replacement = Attach(fixture);
    }

    private static RegistrationFixture CreateRegistration(string eventName)
    {
        var fixture = new RegistrationFixture
        {
            Mode = eventName == nameof(AddonEvent.ReShadeOverlay)
                ? ReShadeHandlingMode.ReShadeAddonReShadeOverlay
                : ReShadeHandlingMode.Default,
        };
        Assert.True(fixture.Register());
        return fixture;
    }

    private static ReShadeAddonInterface Attach(RegistrationFixture registration)
    {
        Assert.True(registration.TryAttach(out var addon));
        return Assert.IsType<ReShadeAddonInterface>(addon);
    }

    private static void Subscribe(ReShadeAddonInterface addon, string eventName, Subscriber subscriber)
    {
        var eventInfo = typeof(ReShadeAddonInterface).GetEvent(eventName)!;
        var handler = eventName switch
        {
            "Present" => nameof(Subscriber.OnPresent),
            "InitSwapChain" or "DestroySwapChain" => nameof(Subscriber.OnSwapChain),
            "ExecuteCommandList" => nameof(Subscriber.OnExecute),
            _ => nameof(Subscriber.OnRuntime),
        };
        var method = typeof(Subscriber).GetMethod(handler)!;
        eventInfo.AddEventHandler(addon, method.CreateDelegate(eventInfo.EventHandlerType!, subscriber));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (ReShadeAddonInterface Addon, WeakReference Subscriber) CreateDisposedAttachment(RegistrationFixture registration)
    {
        var addon = Attach(registration);
        var subscriber = new Subscriber(() => { });
        foreach (var eventName in new[] { "Present", "ReShadePresent", "ReShadeOverlay", "InitSwapChain", "DestroySwapChain", "InitEffectRuntime", "DestroyEffectRuntime", "ExecuteCommandList" })
            Subscribe(addon, eventName, subscriber);

        var reference = new WeakReference(subscriber);
        addon.Dispose();
        return (addon, reference);
    }

    private static void CollectGarbage()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private delegate nint ObjectMethod(nint instance);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint BindEvent(uint id, nint callback);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativePresent(nint queue, nint chain, nint source, nint dest, uint count, nint dirty);

    private delegate void ObjectCallback(ref ReShadeAddonInterface.ApiObject value);

    private delegate void DispatchCallback(ref DispatchState state);

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatchState
    {
        public nint Callbacks;
        public nuint Count;
        public nint FirstVTable;
        public nint SecondArgument;
    }

    // The native dispatcher below calls managed thunks directly. It deliberately supplies no
    // registration resolver or module-based recursion suppression.
    internal sealed class RegistrationFixture : IRegistrationApi, IRegistrationWindow
    {
        public readonly NativeRegistration Registration = new();
        public readonly Dictionary<AddonEvent, nint> Events = new();
        public readonly object Registry = new();
        public readonly object Listeners = new();

        public ReShadeHandlingMode Mode;
        public uint ApiVersion = 21;
        public AddonEvent? FailAt;
        public AddonEvent? BindingFailure;
        public int Opens;
        public int NativeRegistrations;
        public bool PreRegistered;
        public bool UnsafeStartup;
        public int Releases;

        public nint AddonModule => 0x111;

        public bool Register() => this.Registration.TryRegister(Module, this.ApiVersion, this.Mode, this, this.Open);

        public bool TryAttach(out ReShadeAddonInterface? addon)
            => this.Registration.TryAttach(Module, this.ApiVersion, this.Mode, out addon);

        // Enter the registered callback with a stable object address, including across separate notifications.
        public void DispatchLifecycle(AddonEvent id, nint instance, bool resize = false)
        {
            var chain = id switch
            {
                AddonEvent.InitSwapChain or AddonEvent.DestroySwapChain => true,
                AddonEvent.InitEffectRuntime or AddonEvent.DestroyEffectRuntime => false,
                _ => throw new ArgumentOutOfRangeException(nameof(id)),
            };
            var method = new DynamicMethod("DispatchLifecycle", typeof(void), [typeof(nint), typeof(nint), typeof(byte)]);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_1);
            if (chain)
                il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldarg_0);
            il.EmitCalli(OpCodes.Calli, CallingConvention.Cdecl, typeof(void), chain ? [typeof(nint), typeof(byte)] : [typeof(nint)]);
            il.Emit(OpCodes.Ret);
            method.CreateDelegate<Action<nint, nint, byte>>()(this.Events[id], instance, resize ? (byte)1 : (byte)0);
            GC.KeepAlive(this);
        }

        public IDisposable? TryEnter(nint module, uint apiVersion)
        {
            if (module != Module || apiVersion != this.ApiVersion || !Monitor.TryEnter(this.Registry))
                return null;
            if (Monitor.TryEnter(this.Listeners))
            {
                return Disposable.Create(() =>
                {
                    Monitor.Exit(this.Listeners);
                    Monitor.Exit(this.Registry);
                });
            }

            Monitor.Exit(this.Registry);
            return null;
        }

        public IRegistrationApi Open()
        {
            this.Opens++;
            this.AssertExclusive();
            return this;
        }

        public RouteReason CheckRegistration(nint module, uint apiVersion, ReShadeHandlingMode mode)
        {
            if (this.UnsafeStartup)
                return RouteReason.UnsafeRegistration;
            return this.PreRegistered && module == Module && apiVersion == this.ApiVersion && mode == this.Mode
                       ? RouteReason.Ready
                       : RouteReason.NoRegistration;
        }

        public nint Bind(AddonEvent id, nint callback)
        {
            if (this.PreRegistered)
                this.Events.Add(id, callback);
            else
                this.AssertExclusive();
            Assert.NotEqual(0, callback);
            return id == this.BindingFailure ? 0 : callback;
        }

        public bool RegisterAddon(nint addon, uint apiVersion)
        {
            this.AssertExclusive();
            Assert.Equal(this.AddonModule, addon);
            Assert.Equal(this.ApiVersion, apiVersion);
            this.NativeRegistrations++;
            return true;
        }

        public void RegisterEvent(nint addon, AddonEvent id, nint callback)
        {
            this.AssertExclusive();
            Assert.Equal(this.AddonModule, addon);
            if (id == this.FailAt)
                throw new InvalidOperationException();

            this.Events.Add(id, callback);
        }

        public void Dispose() => this.Releases++;

        private void AssertExclusive()
        {
            Assert.True(Monitor.IsEntered(this.Registry));
            Assert.True(Monitor.IsEntered(this.Listeners));
        }
    }

    private sealed class Subscriber(Action callback)
    {
        public void OnSwapChain(ref ApiObject value, bool resize) => callback();

        public void OnRuntime(ref EffectRuntime value) => callback();

        public void OnExecute(ref ApiObject queue, ref ApiObject list) => callback();

        public void OnPresent(
            ref ReShadeAddonInterface.ApiObject queue,
            ref ReShadeAddonInterface.ApiObject swapChain,
            ReadOnlySpan<RECT> source,
            ReadOnlySpan<RECT> destination,
            ReadOnlySpan<RECT> dirtyRects) => callback();
    }

    /// <summary>Replays native callback-vector traversal on Windows x64.</summary>
    private sealed class NativeDispatcher : IDisposable
    {
        private readonly nint code;
        private readonly nint callbacks;
        private readonly int callbackCount;
        private readonly DispatchCallback dispatch;
        private readonly object lifetimeLock = new();
        private int activeInvocations;
        private bool disposeRequested;

        public NativeDispatcher(params nint[] callbacks)
        {
            this.callbackCount = callbacks.Length;
            this.callbacks = Marshal.AllocHGlobal(callbacks.Length * nint.Size);
            Marshal.Copy(callbacks, 0, this.callbacks, callbacks.Length);
            this.code = VirtualAlloc(nint.Zero, 4096, 0x3000, 0x40);
            if (this.code == nint.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            // Cache vector storage/count before traversal, as ReShade does. Present's extra arguments
            // are ignored by the one-argument object callbacks.
            byte[] instructions =
            [
                0x53,                               // push rbx
                0x56,                               // push rsi
                0x57,                               // push rdi
                0x41, 0x54,                         // push r12
                0x48, 0x83, 0xEC, 0x38,             // sub rsp, 56 (shadow space, args 5/6, alignment)
                0x48, 0x89, 0xCB,                   // mov rbx, rcx
                0x48, 0x8B, 0x33,                   // mov rsi, [rbx]
                0x48, 0x8B, 0x7B, 0x08,             // mov rdi, [rbx+8]
                0x45, 0x31, 0xE4,                   // xor r12d, r12d
                0x49, 0x39, 0xFC,                   // loop: cmp r12, rdi
                0x73, 0x29,                         // jae end
                0x48, 0x8D, 0x4B, 0x10,             // lea rcx, [rbx+16]
                0x48, 0x8B, 0x53, 0x18,             // mov rdx, [rbx+24]
                0x45, 0x31, 0xC0,                   // xor r8d, r8d
                0x45, 0x31, 0xC9,                   // xor r9d, r9d
                0x48, 0xC7, 0x44, 0x24, 0x20, 0, 0, 0, 0, // mov qword [rsp+32], 0
                0x48, 0xC7, 0x44, 0x24, 0x28, 0, 0, 0, 0, // mov qword [rsp+40], 0
                0x42, 0xFF, 0x14, 0xE6,             // call qword [rsi+r12*8]
                0x49, 0xFF, 0xC4,                   // inc r12
                0xEB, 0xD2,                         // jmp loop
                0x48, 0x83, 0xC4, 0x38,             // end: add rsp, 56
                0x41, 0x5C,                         // pop r12
                0x5F,                               // pop rdi
                0x5E,                               // pop rsi
                0x5B,                               // pop rbx
                0xC3,                               // ret
            ];
            Marshal.Copy(instructions, 0, this.code, instructions.Length);
            if (!FlushInstructionCache(new nint(-1), this.code, (nuint)instructions.Length))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            this.dispatch = Marshal.GetDelegateForFunctionPointer<DispatchCallback>(this.code);
        }

        public void Invoke(nint firstVTable = 0, nint? second = null)
        {
            lock (this.lifetimeLock)
            {
                ObjectDisposedException.ThrowIf(this.disposeRequested, this);
                this.activeInvocations++;
            }

            try
            {
                var state = new DispatchState
                {
                    Callbacks = this.callbacks,
                    Count = (nuint)this.callbackCount,
                    FirstVTable = firstVTable,
                    SecondArgument = second ?? this.callbacks,
                };
                this.dispatch(ref state);
            }
            finally
            {
                lock (this.lifetimeLock)
                {
                    if (--this.activeInvocations == 0 && this.disposeRequested)
                        this.ReleaseNativeMemory();
                }
            }
        }

        public nint[] ReadCallbacks()
        {
            lock (this.lifetimeLock)
            {
                ObjectDisposedException.ThrowIf(this.disposeRequested, this);
                var result = new nint[this.callbackCount];
                Marshal.Copy(this.callbacks, result, 0, result.Length);
                return result;
            }
        }

        public void Dispose()
        {
            lock (this.lifetimeLock)
            {
                if (this.disposeRequested)
                    return;

                this.disposeRequested = true;
                if (this.activeInvocations == 0)
                    this.ReleaseNativeMemory();
            }
        }

        private void ReleaseNativeMemory()
        {
            Marshal.FreeHGlobal(this.callbacks);
            if (!VirtualFree(this.code, 0, 0x8000))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint VirtualAlloc(nint address, nuint size, uint allocationType, uint protection);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool VirtualFree(nint address, nuint size, uint freeType);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FlushInstructionCache(nint process, nint address, nuint size);
    }
}
