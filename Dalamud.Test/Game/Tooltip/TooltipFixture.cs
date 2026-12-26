using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using Dalamud.Configuration.Internal;
using Dalamud.Game;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.IoC.Internal;
using Dalamud.Test.Interface;
using Dalamud.Utility;

using TooltipService = Dalamud.Game.Tooltip.Tooltip;

namespace Dalamud.Test.Game.Tooltip;

/// <summary>Run the real tooltip listeners on the test thread without installing game hooks.</summary>
internal sealed class TooltipFixture : IDisposable
{
    private readonly SceneService<ServiceContainer> container = new(new ServiceContainer());
    private readonly SceneService<Framework> framework;
    private readonly SceneService<AddonLifecycle> lifecycle;
    private readonly SceneService<DalamudConfiguration> settings;
    private readonly SceneService<TooltipService> tooltip;
    private readonly AddonLifecycle addons = (AddonLifecycle)RuntimeHelpers.GetUninitializedObject(typeof(AddonLifecycle));

    public TooltipFixture()
    {
        var owner = (Framework)RuntimeHelpers.GetUninitializedObject(typeof(Framework));
        SetField(owner, "frameworkThreadTaskScheduler", new ThreadBoundTaskScheduler(Thread.CurrentThread));
        SetField(this.addons, "framework", owner);
        SetField(this.addons, "<EventListeners>k__BackingField", new Dictionary<AddonEvent, Dictionary<string, HashSet<AddonLifecycleEventListener>>>());

        this.framework = new(owner);
        this.lifecycle = new(this.addons);
        this.settings = new(this.Config);
        this.Service = (TooltipService)Activator.CreateInstance(typeof(TooltipService), nonPublic: true)!;
        this.tooltip = new(this.Service);
    }

    public TooltipService Service { get; }

    public DalamudConfiguration Config { get; } = new();

    public void Dispatch(AddonEvent type, AddonArgs args)
        => this.addons.EventListeners[type]["ItemDetail"].Single().FunctionDelegate(type, args);

    public void Dispose()
    {
        try
        {
            ((IInternalAsyncDisposableService)this.Service).DisposeServiceAsync().GetAwaiter().GetResult();
        }
        finally
        {
            this.tooltip.Dispose();
            this.settings.Dispose();
            this.lifecycle.Dispose();
            this.framework.Dispose();
            this.container.Dispose();
        }
    }

    private static void SetField(object instance, string name, object value)
        => instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);
}
