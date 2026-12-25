using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading.Tasks;

using Dalamud.Plugin.Ipc.Exceptions;
using Dalamud.Plugin.Ipc.Internal;

using Newtonsoft.Json.Linq;

using Xunit;

namespace Dalamud.Test.Plugin;

public class CallGateChannelTests
{
    [Fact]
    public void ParameterlessCallsRequireRegistrationAndAcceptNullOrEmptyArguments()
    {
        var channel = new CallGateChannel("empty");
        Assert.Throws<IpcNotReadyError>(() => channel.InvokeAction(null));
        Assert.Throws<IpcNotReadyError>(() => channel.InvokeFunc<int>([]));

        var calls = 0;
        channel.Action = () => { calls++; };
        channel.Func = () => calls;
        channel.InvokeAction(null);
        channel.InvokeAction([]);
        Assert.Equal(2, channel.InvokeFunc<int>(null));
        Assert.Throws<IpcLengthMismatchError>(() => channel.InvokeFunc<int>([1]));
    }

    [Fact]
    public void ArgumentCountAndNullChecksUseTheOrderedParameterTypes()
    {
        var channel = new CallGateChannel("values");
        channel.Func = (string? text, int? optional, int required) => (text?.Length ?? 0) + (optional ?? 0) + required;
        Assert.Throws<IpcLengthMismatchError>(() => channel.InvokeFunc<int>(null));
        Assert.Throws<IpcLengthMismatchError>(() => channel.InvokeFunc<int>([1, 2]));
        var error = Assert.Throws<IpcValueNullError>(() => channel.InvokeFunc<int>([null, null, null]));
        Assert.Contains("index 2", error.Message);
        Assert.Equal(7, channel.InvokeFunc<int>([null, null, 7]));
        Assert.Equal(9, channel.InvokeFunc<int>(["abc", 4, 2]));
    }

    [Fact]
    public void MethodReturnTypeAndBaseClassesPreserveIdentityButObjectRequiresConversion()
    {
        var channel = new CallGateChannel("types");
        var source = new Derived();
        Func<object> covariant = GetSource;
        channel.Func = covariant;
        Assert.Same(source, channel.InvokeFunc<Derived>(null));

        object? received = null;
        channel.Action = (Base value) => { received = value; };
        channel.InvokeAction([source]);
        Assert.Same(source, received);
        channel.Action = (object value) => { received = value; };
        channel.InvokeAction([source]);
        Assert.IsType<JObject>(received);

        Derived GetSource() => source;
    }

    [Fact]
    public void InterfaceFallbackChoosesACompatibleTypeForEachValue()
    {
        var channel = new CallGateChannel("fallback");
        IPayload? received = null;
        channel.Action = (IPayload payload) => { received = payload; };
        var original = new Number(12);
        channel.InvokeAction([original]);
        Assert.NotSame(original, received);
        Assert.Equal(original, Assert.IsType<Number>(received));

        var error = Assert.Throws<IpcTypeMismatchError>(() => channel.InvokeAction([new { Other = 1 }]));
        Assert.NotNull(error.InnerException);
        channel.InvokeAction([new { Text = "next" }]);
        Assert.Equal("next", Assert.IsType<Message>(received).Text);
    }

    [Fact]
    public void BroadcastKeepsItsSnapshotAndPassesConvertedArgumentsToTheNextSubscriber()
    {
        var channel = new CallGateChannel("nested");
        var events = new List<string>();
        Action<string> last = text => events.Add($"string {text}");
        channel.Subscribe((int value) =>
        {
            events.Add($"int {value}");
            if (value == 1)
            {
                channel.Unsubscribe(last);
                channel.SendMessage(["002"]);
            }
        });
        channel.Subscribe(last);

        object?[] args = ["001"];
        channel.SendMessage(args);
        Assert.Equal(["int 1", "int 2", "string 1"], events);
        Assert.Equal("1", args[0]);
    }

    [Fact]
    public void ReplacementDuringArgumentConversionOnlyAffectsLaterInvocations()
    {
        var channel = new CallGateChannel("replace");
        var received = 0;
        channel.Action = (Number value) => { received = value.Value; };
        channel.InvokeAction([new ReplaceOnRead(() => channel.Action = null)]);
        Assert.Equal(42, received);
        Assert.Throws<IpcNotReadyError>(() => channel.InvokeAction(null));

        channel.Func = (Number value) => value.Value;
        var input = new ReplaceOnRead(() => channel.Func = (string text) => text);
        Assert.Equal("42", channel.InvokeFunc<string>([input]));
        Assert.Equal(17, channel.InvokeFunc<int>(["17"]));
        Assert.Throws<IpcTypeMismatchError>(() => channel.InvokeFunc<int>(["invalid"]));
        Assert.Equal(23, channel.InvokeFunc<int>(["23"]));
    }

    [Fact]
    public void TypedCallsRunInlineAndClearContextEvenWhenTheHandlerThrows()
    {
        // Bind a private channel without starting the global call gate service.
        var gate = (CallGatePubSub<int>)RuntimeHelpers.GetUninitializedObject(typeof(CallGatePubSub<int>));
        typeof(CallGatePubSubBase).GetProperty("Channel", BindingFlags.Instance | BindingFlags.NonPublic)!
                                   .SetValue(gate, new CallGateChannel("context"));
        var caller = Environment.CurrentManagedThreadId;
        var failure = new InvalidOperationException();
        gate.RegisterAction(() =>
        {
            Assert.NotNull(gate.GetContext());
            Assert.Equal(caller, Environment.CurrentManagedThreadId);
        });
        gate.RegisterFunc(() =>
        {
            Assert.NotNull(gate.GetContext());
            Assert.Equal(caller, Environment.CurrentManagedThreadId);
            throw failure;
        });

        gate.InvokeAction();
        Assert.Null(gate.GetContext());
        var error = Assert.Throws<TargetInvocationException>(() => gate.InvokeFunc());
        Assert.Same(failure, error.InnerException);
        Assert.Null(gate.GetContext());
    }

    [Fact]
    public void RepeatedCallsReuseSignaturesByDelegateIdentity()
    {
        var builds = 0;
        var calls = 0;
        var channel = new CallGateChannel("count") { SignatureCreated = () => builds++ };
        var action = new Action<int>(Add);
        var equal = new Action<int>(Add);
        channel.Action = action;
        channel.Func = () => calls;
        channel.Subscribe(action);
        channel.Subscribe(equal);
        channel.Subscribe((int _) => { calls++; });

        for (var i = 1; i <= 32; i++)
        {
            channel.InvokeAction([1]);
            channel.SendMessage([1]);
            Assert.Equal(3 * i, channel.InvokeFunc<int>(null));
        }

        Assert.Equal(3, builds);

        // An equal delegate removes the subscription but has its own signature when registered directly.
        var previousCalls = calls;
        channel.Unsubscribe(equal);
        Assert.Single(channel.Subscriptions);
        channel.Subscribe(action);
        channel.Action = equal;
        channel.Func = (int delta) => calls + delta;
        channel.InvokeAction([1]);
        channel.SendMessage([1]);
        Assert.Equal(previousCalls + 4, channel.InvokeFunc<int>([1]));
        Assert.Equal(5, builds);

        void Add(int value) => calls += value;
    }

    [Fact]
    public void WarmActionCallsWithExactArgumentTypesDoNotAllocate()
    {
        var channel = new CallGateChannel("warm") { Action = (int _, string _) => { } };
        object?[] args = [42, "text"];
        for (var i = 0; i < 32; i++)
            channel.InvokeAction(args);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1024; i++)
            channel.InvokeAction(args);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public async Task RemovingRegistrationsReleasesCollectiblePluginWhileChannelIsAlive()
    {
        var builds = 0;
        var channel = new CallGateChannel("unload") { SignatureCreated = () => builds++ };
        var context = CallAndUnloadPlugin(channel);
        Assert.Equal(2, builds);
        Assert.True(channel.IsEmpty);

        // Unloading is cooperative. Give runtime workers time to release transient references between collections.
        var elapsed = Stopwatch.StartNew();
        while (context.IsAlive)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (!context.IsAlive || elapsed.Elapsed >= TimeSpan.FromSeconds(5))
                break;

            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        Assert.False(context.IsAlive);
        GC.KeepAlive(channel);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CallAndUnloadPlugin(CallGateChannel channel)
    {
        var context = new AssemblyLoadContext("ipc", isCollectible: true);
        var assembly = context.LoadFromAssemblyPath(typeof(CollectiblePlugin).Assembly.Location);
        var type = assembly.GetType(typeof(CollectiblePlugin).FullName!)!;
        var register = type.GetMethod(nameof(CollectiblePlugin.Register))!.CreateDelegate<Func<CallGateChannel, object>>();
        var plugin = register(channel);
        channel.InvokeAction([plugin]);
        channel.SendMessage([plugin]);
        Assert.Equal(2, channel.InvokeFunc<int>([plugin]));

        channel.Unsubscribe(channel.Action!);
        channel.Action = null;
        channel.Func = null;
        context.Unload();
        return new WeakReference(context, trackResurrection: true);
    }

    private sealed class CollectiblePlugin
    {
        private int calls;

        public static object Register(CallGateChannel channel)
        {
            var plugin = new CollectiblePlugin();
            Action<CollectiblePlugin> receive = source => source.calls++;
            channel.Action = receive;
            channel.Subscribe(receive);
            channel.Func = (CollectiblePlugin source) => source.calls;
            return plugin;
        }
    }

    private interface IPayload;

    private sealed record Number(int Value) : IPayload;

    private sealed record Message(string Text) : IPayload;

    private class Base;

    private sealed class Derived : Base;

    private sealed class ReplaceOnRead(Action replace)
    {
        public int Value
        {
            get
            {
                replace();
                return 42;
            }
        }
    }
}
