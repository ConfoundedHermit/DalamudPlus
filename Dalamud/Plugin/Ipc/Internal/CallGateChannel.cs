using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using Dalamud.Plugin.Ipc.Exceptions;
using Dalamud.Plugin.Ipc.Internal.Converters;

using Newtonsoft.Json;

using Serilog;

namespace Dalamud.Plugin.Ipc.Internal;

/// <summary>
/// This class implements the channels and serialization needed for the typed gates to interact with each other.
/// </summary>
internal class CallGateChannel
{
    // Use delegate identity even though subscriptions compare by equality. A signature must not keep a plugin loaded.
    private static readonly ConditionalWeakTable<Delegate, Signature> Signatures = new();

    private readonly ThreadLocal<IpcContext> ipcExecutionContext = new();
    private readonly Lock subscriptionsLock = new();

    /// <summary>
    /// The actual storage.
    /// </summary>
    private readonly HashSet<Delegate> subscriptions = [];

    /// <summary>
    /// A copy of the actual storage, that will be cleared and populated depending on changes made to
    /// <see cref="subscriptions"/>.
    /// </summary>
    private volatile ImmutableList<Delegate>? subscriptionsCopy;

    /// <summary>
    /// Initializes a new instance of the <see cref="CallGateChannel"/> class.
    /// </summary>
    /// <param name="name">The name of this IPC registration.</param>
    public CallGateChannel(string name)
    {
        this.Name = name;
    }

    /// <summary>
    /// Gets the name of the IPC registration.
    /// </summary>
    public string Name { get; init; }

    /// <summary>
    /// Gets a list of delegate subscriptions for when SendMessage is called.
    /// </summary>
    public IReadOnlyList<Delegate> Subscriptions
    {
        get
        {
            var copy = this.subscriptionsCopy;
            if (copy is not null)
                return copy;
            using (this.subscriptionsLock.EnterScope())
                return this.subscriptionsCopy ??= this.subscriptions.ToImmutableList();
        }
    }

    /// <summary>
    /// Gets or sets an action for when InvokeAction is called.
    /// </summary>
    public Delegate? Action
    {
        get => Volatile.Read(ref field);
        set => Volatile.Write(ref field, value);
    }

    /// <summary>
    /// Gets or sets a func for when InvokeFunc is called.
    /// </summary>
    public Delegate? Func
    {
        get => Volatile.Read(ref field);
        set => Volatile.Write(ref field, value);
    }

    /// <summary>
    /// Gets a value indicating whether this <see cref="CallGateChannel"/> is not being used.
    /// </summary>
    public bool IsEmpty => this.Action is null && this.Func is null && this.Subscriptions.Count == 0;

    /// <summary>Gets an optional observer for signature construction on cache misses.</summary>
    internal Action? SignatureCreated { get; init; }

    /// <inheritdoc cref="CallGatePubSubBase.Subscribe"/>
    internal void Subscribe(Delegate action)
    {
        using (this.subscriptionsLock.EnterScope())
        {
            this.subscriptionsCopy = null;
            this.subscriptions.Add(action);
        }
    }

    /// <inheritdoc cref="CallGatePubSubBase.Unsubscribe"/>
    internal void Unsubscribe(Delegate action)
    {
        using (this.subscriptionsLock.EnterScope())
        {
            this.subscriptionsCopy = null;
            this.subscriptions.Remove(action);
        }
    }

    /// <summary>
    /// Invoke all actions that have subscribed to this IPC.
    /// </summary>
    /// <param name="args">Message arguments.</param>
    internal void SendMessage(object?[]? args)
    {
        foreach (var subscription in this.Subscriptions)
        {
            this.CheckAndConvertArgs(args, this.GetSignature(subscription).ParameterTypes);
            subscription.DynamicInvoke(args);
        }
    }

    /// <summary>
    /// Invoke an action registered for inter-plugin communication.
    /// </summary>
    /// <param name="args">Action arguments.</param>
    /// <exception cref="IpcNotReadyError">This is thrown when the IPC publisher has not registered a func for calling yet.</exception>
    internal void InvokeAction(object?[]? args)
    {
        var action = this.Action ?? throw new IpcNotReadyError(this.Name);
        this.CheckAndConvertArgs(args, this.GetSignature(action).ParameterTypes);
        action.DynamicInvoke(args);
    }

    /// <summary>
    /// Invoke a function registered for inter-plugin communication.
    /// </summary>
    /// <param name="args">Func arguments.</param>
    /// <returns>The return value.</returns>
    /// <typeparam name="TRet">The return type.</typeparam>
    /// <exception cref="IpcNotReadyError">This is thrown when the IPC publisher has not registered a func for calling yet.</exception>
    internal TRet InvokeFunc<TRet>(object?[]? args)
    {
        var func = this.Func ?? throw new IpcNotReadyError(this.Name);
        var signature = this.GetSignature(func);
        this.CheckAndConvertArgs(args, signature.ParameterTypes);

        var result = func.DynamicInvoke(args);

        if (typeof(TRet) != signature.ReturnType)
            result = this.ConvertObject(result, typeof(TRet));

        return (TRet)result;
    }

    /// <summary>
    /// Set the context for the invocations through this channel.
    /// </summary>
    /// <param name="ipcContext">The context to set.</param>
    internal void SetInvocationContext(IpcContext ipcContext)
    {
        this.ipcExecutionContext.Value = ipcContext;
    }

    /// <summary>
    /// Get the context for invocations through this channel.
    /// </summary>
    /// <returns>The context, if one was set.</returns>
    internal IpcContext? GetInvocationContext()
    {
        return this.ipcExecutionContext.IsValueCreated ? this.ipcExecutionContext.Value : null;
    }

    /// <summary>
    /// Clear the context for this channel.
    /// </summary>
    internal void ClearInvocationContext()
    {
        this.ipcExecutionContext.Value = null;
    }

    private Signature GetSignature(Delegate target)
        => Signatures.GetOrAdd(
            target,
            static (key, onCreated) =>
            {
                var signature = new Signature(key.GetMethodInfo());
                onCreated?.Invoke();
                return signature;
            },
            this.SignatureCreated);

    private void CheckAndConvertArgs(object?[]? args, ImmutableArray<Type> paramTypes)
    {
        if (args is null)
        {
            if (paramTypes.Length == 0)
                return;
            throw new IpcLengthMismatchError(this.Name, 0, paramTypes.Length);
        }

        if (args.Length != paramTypes.Length)
            throw new IpcLengthMismatchError(this.Name, args.Length, paramTypes.Length);

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            var paramType = paramTypes[i];

            if (arg == null)
            {
                if (paramType.IsValueType)
                {
                    if (paramType.IsGenericType && paramType.GetGenericTypeDefinition() == typeof(Nullable<>))
                        continue;

                    throw new IpcValueNullError(this.Name, paramType, i);
                }

                continue;
            }

            var argType = arg.GetType();
            if (argType != paramType)
            {
                // check the inheritance tree
                var baseTypes = this.GenerateTypes(argType.BaseType);
                if (baseTypes.Contains(paramType))
                {
                    // The source type inherits from the destination type
                    continue;
                }

                args[i] = this.ConvertObject(arg, paramType);
            }
        }
    }

    private IEnumerable<Type> GenerateTypes(Type? type)
    {
        while (type != null && type != typeof(object))
        {
            yield return type;
            type = type.BaseType;
        }
    }

    private object? ConvertObject(object? obj, Type type)
    {
        if (obj is null)
            return null;

        var settings = new JsonSerializerSettings();
        settings.Converters.Add(new GameObjectConverter());

        var json = JsonConvert.SerializeObject(obj, settings);

        try
        {
            return JsonConvert.DeserializeObject(json, type);
        }
        catch (Exception)
        {
            Log.Verbose($"Could not convert {obj.GetType().Name} to {type.Name}, will look for compatible type instead");
        }

        // If type -> type fails, try to find an object that matches.
        var sourceType = obj.GetType();
        var fieldNames = sourceType.GetFields(BindingFlags.Public | BindingFlags.Instance)
                                   .Select(f => f.Name);
        var propNames = sourceType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                                  .Select(p => p.Name);

        var assignableTypes = type.Assembly.GetTypes()
                                  .Where(t => type.IsAssignableFrom(t) && type != t)
                                  .ToArray();

        foreach (var assignableType in assignableTypes)
        {
            var matchesFields = assignableType.GetFields().All(f => fieldNames.Contains(f.Name));
            var matchesProps = assignableType.GetProperties().All(p => propNames.Contains(p.Name));
            if (matchesFields && matchesProps)
            {
                type = assignableType;
                break;
            }
        }

        try
        {
            return JsonConvert.DeserializeObject(json, type, settings);
        }
        catch (Exception ex)
        {
            throw new IpcTypeMismatchError(this.Name, obj.GetType(), type, ex);
        }
    }

    private sealed class Signature(MethodInfo method)
    {
        public ImmutableArray<Type> ParameterTypes { get; } =
            method.GetParameters().Select(static p => p.ParameterType).ToImmutableArray();

        public Type ReturnType { get; } = method.ReturnType;
    }
}
