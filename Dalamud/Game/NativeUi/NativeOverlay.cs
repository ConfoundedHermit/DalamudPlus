using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.NativeWrapper;
using Dalamud.IoC;
using Dalamud.IoC.Internal;
using Dalamud.Logging.Internal;
using Dalamud.Plugin.Services;
using Dalamud.Utility;

using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Dalamud.Game.NativeUi;

/// <summary>
/// Service api implementation providing devs with access to managing native ui elements in overlay addons.
/// </summary>
[ServiceManager.EarlyLoadedService]
internal sealed unsafe class NativeOverlay : IInternalAsyncDisposableService, INativeOverlayProvider
{
    // Need to know this before the game creates RaptureAtkUnitManager, so hardcoded here.
    // TODO: Maybe CS could expose the length of fixed size arrays ahead of time
    private const int DepthLayerCount = 13;

    private static readonly ModuleLog Log = ModuleLog.Create<NativeOverlay>();

    [ServiceManager.ServiceDependency]
    private readonly AddonLifecycle addonLifecycle = Service<AddonLifecycle>.Get();

    [ServiceManager.ServiceDependency]
    private readonly Framework frameworkService = Service<Framework>.Get();

    [ServiceManager.ServiceDependency]
    private readonly ClientState.ClientState clientState = Service<ClientState.ClientState>.Get();

    private readonly Dictionary<int, OverlayAddon> overlayAddons = [];

    private readonly AddonLifecycleEventListener addonNameplateSetupListener;
    private readonly AddonLifecycleEventListener addonNameplateFinalizeListener;

    private IFramework.OnUpdateDelegate? pendingNameplateCheck;
    private bool disposed;

    [ServiceManager.ServiceConstructor]
    private NativeOverlay()
    {
        this.AllocateAddons();
        this.addonNameplateSetupListener = new AddonLifecycleEventListener(AddonEvent.PostSetup, "NamePlate", this.OnNameplateSetup);
        this.addonNameplateFinalizeListener = new AddonLifecycleEventListener(AddonEvent.PreFinalize, "NamePlate", this.OnNameplateFinalize);

        this.frameworkService.RunOnFrameworkThread(this.Initialize);
    }

    /// <inheritdoc/>
    Task IInternalAsyncDisposableService.DisposeServiceAsync()
    {
        return this.frameworkService.RunOnFrameworkThread(() =>
        {
            this.disposed = true;
            this.StopLateInjectionWatch();
            this.addonLifecycle.UnregisterListener(this.addonNameplateSetupListener);
            this.addonLifecycle.UnregisterListener(this.addonNameplateFinalizeListener);

            foreach (var addon in this.overlayAddons.Values)
                addon.Dispose();
        });
    }

    /// <inheritdoc/>
    public void AddNode(IOverlayNode node, int depthLayer)
        => this.AddNode(node, depthLayer, this);

    /// <inheritdoc/>
    public void RemoveNode(IOverlayNode node, int depthLayer)
        => this.RemoveNode(node, depthLayer, this);

    /// <summary>Reserves a node on one layer before invoking any attachment callbacks.</summary>
    /// <param name="node">Node to attach.</param>
    /// <param name="depthLayer">Target layer.</param>
    /// <param name="owner">Service that owns the registration.</param>
    internal void AddNode(IOverlayNode node, int depthLayer, INativeOverlayProvider owner)
    {
        AssertValidDepthLayer(depthLayer);
        ThreadSafety.AssertMainThread();
        ObjectDisposedException.ThrowIf(this.disposed, this);

        var address = node.NodePointer;
        if (address == 0) return;

        foreach (var addon in this.overlayAddons.Values)
        {
            if (addon.ContainsNode(node, address))
            {
                Log.Warning("Attempted to register an overlay node more than once: {Name}", node.GetType().Name);
                return;
            }
        }

        this.overlayAddons[depthLayer].AttachNode(node, address, owner);
    }

    /// <summary>Removes a registration belonging to the requesting service.</summary>
    /// <param name="node">Node to detach.</param>
    /// <param name="depthLayer">Registered layer.</param>
    /// <param name="owner">Service that owns the registration.</param>
    internal void RemoveNode(IOverlayNode node, int depthLayer, INativeOverlayProvider owner)
    {
        AssertValidDepthLayer(depthLayer);
        ThreadSafety.AssertMainThread();
        this.overlayAddons[depthLayer].DetachNode(node, owner);
    }

    /// <summary>Detaches all nodes owned by a plugin being unloaded.</summary>
    /// <param name="owner">Service being disposed.</param>
    internal void RemoveNodes(INativeOverlayProvider owner)
    {
        ThreadSafety.AssertMainThread();
        foreach (var addon in this.overlayAddons.Values)
            addon.DetachNodes(owner);
    }

    /// <summary>Recover setup and logout for a NamePlate that predates the lifecycle hook.</summary>
    /// <param name="findNameplate">Looks up the current addon on the framework thread.</param>
    internal void CheckExistingNameplate(Func<AtkUnitBasePtr> findNameplate)
    {
        var existing = findNameplate();
        if (existing.IsNull) return;

        this.clientState.Logout += this.OnLateInjectionLogout;
        if (existing.IsReady)
        {
            this.OpenAllOverlays();
            return;
        }

        // The unwrapped addon cannot send PostSetup. Never dereference a pointer from a previous tick.
        this.pendingNameplateCheck = _ =>
        {
            if (this.pendingNameplateCheck is null) return;

            var current = findNameplate();
            if (current != existing)
            {
                this.StopLateInjectionWatch();
            }
            else if (current.IsReady)
            {
                this.StopWaitingForNameplate();
                this.OpenAllOverlays();
            }
        };
        this.frameworkService.Update += this.pendingNameplateCheck;
    }

    /// <summary>
    /// Throws if the provided depth layer is invalid.
    /// </summary>
    /// <param name="depthLayer">The depth layer to check.</param>
    private static void AssertValidDepthLayer(int depthLayer)
    {
        if (depthLayer is < 0 or >= DepthLayerCount)
        {
            throw new ArgumentOutOfRangeException(nameof(depthLayer), "Attempted to use an invalid depth layer value for INativeOverlay Service.");
        }
    }

    private void Initialize()
    {
        if (this.disposed) return;

        this.addonLifecycle.RegisterListener(this.addonNameplateSetupListener);
        this.addonLifecycle.RegisterListener(this.addonNameplateFinalizeListener);

        this.CheckExistingNameplate(FindNameplate);

        static AtkUnitBasePtr FindNameplate()
        {
            var unitManager = RaptureAtkUnitManager.Instance();
            return unitManager is null ? default : unitManager->GetAddonByName("NamePlate"u8);
        }
    }

    private void StopWaitingForNameplate()
    {
        if (this.pendingNameplateCheck is null) return;
        this.frameworkService.Update -= this.pendingNameplateCheck;
        this.pendingNameplateCheck = null;
    }

    private void StopLateInjectionWatch()
    {
        this.StopWaitingForNameplate();
        this.clientState.Logout -= this.OnLateInjectionLogout;
    }

    private void OnLateInjectionLogout(int type, int code)
        => this.CloseAllOverlays();

    private void OnNameplateSetup(AddonEvent type, AddonArgs args)
    {
        this.StopLateInjectionWatch();
        this.OpenAllOverlays();
    }

    private void OnNameplateFinalize(AddonEvent type, AddonArgs args)
        => this.CloseAllOverlays();

    private void CloseAllOverlays()
    {
        this.StopLateInjectionWatch();
        foreach (var (_, addon) in this.overlayAddons)
        {
            addon.Close();
        }
    }

    // Allocate all addons upon service construction.
    private void AllocateAddons()
    {
        foreach (var index in Enumerable.Range(0, DepthLayerCount))
        {
            var newAddon = new OverlayAddon
            {
                InternalName = $"_DalamudOverlay_Layer{index}",
                Title = "Dalamud Overlay Addon",
                Subtitle = $"Layer {index}",
                DepthLayer = index + 1,
            };

            this.overlayAddons.Add(index, newAddon);
        }
    }

    private void OpenAllOverlays()
    {
        foreach (var (_, addon) in this.overlayAddons)
        {
            addon.Size = AtkStage.Instance()->ScreenSize;
            addon.Open();
        }
    }
}

/// <summary>
/// Plugin scoped version of NativeOverlay.
/// </summary>
[PluginInterface]
[ServiceManager.ScopedService]
#pragma warning disable SA1015
[ResolveVia<INativeOverlayProvider>]
#pragma warning restore SA1015
internal class NativeOverlayPluginScoped : IInternalAsyncDisposableService, INativeOverlayProvider
{
    [ServiceManager.ServiceDependency]
    private readonly NativeOverlay nativeOverlayService = Service<NativeOverlay>.Get();

    [ServiceManager.ServiceDependency]
    private readonly Framework frameworkService = Service<Framework>.Get();

    private bool disposed;

    /// <inheritdoc/>
    Task IInternalAsyncDisposableService.DisposeServiceAsync()
    {
        return this.frameworkService.RunOnFrameworkThread(() =>
        {
            this.disposed = true;
            this.nativeOverlayService.RemoveNodes(this);
        });
    }

    /// <inheritdoc/>
    public void AddNode(IOverlayNode node, int depthLayer)
    {
        ObjectDisposedException.ThrowIf(this.disposed, this);
        this.nativeOverlayService.AddNode(node, depthLayer, this);
    }

    /// <inheritdoc/>
    public void RemoveNode(IOverlayNode node, int depthLayer)
        => this.nativeOverlayService.RemoveNode(node, depthLayer, this);
}
