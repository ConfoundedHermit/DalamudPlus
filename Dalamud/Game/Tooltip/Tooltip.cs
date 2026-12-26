using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Configuration.Internal;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Tooltip.Classes;
using Dalamud.Game.Tooltip.Nodes;
using Dalamud.Game.Tooltip.TooltipArgTypes;
using Dalamud.IoC;
using Dalamud.IoC.Internal;
using Dalamud.Logging.Internal;
using Dalamud.NativeUi.Enums;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Services;

using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Dalamud.Game.Tooltip;

/// <summary>
/// Coordinates plugin changes to in-game tooltips.
/// </summary>
[ServiceManager.EarlyLoadedService]
internal class Tooltip : IInternalAsyncDisposableService
{
    private const string ItemDetailAddonName = "ItemDetail";

    // TODO Move to CS
    private const int HintOffsetField = 0x390;

    private static readonly ModuleLog Log = ModuleLog.Create<Tooltip>();

    [ServiceManager.ServiceDependency]
    private readonly Framework framework = Service<Framework>.Get();

    [ServiceManager.ServiceDependency]
    private readonly AddonLifecycle addonLifecycle = Service<AddonLifecycle>.Get();

    [ServiceManager.ServiceDependency]
    private readonly DalamudConfiguration dalamudConfiguration = Service<DalamudConfiguration>.Get();

    private readonly AddonLifecycleEventListener preRequestedUpdateListener;
    private readonly AddonLifecycleEventListener postRequestedUpdateListener;
    private readonly AddonLifecycleEventListener preFinalizeListener;

    // Keep ownership from construction through attachment so an interrupted update can release every node.
    private readonly List<PluginTooltipInfo> itemNodes = [];
    private readonly Lock listenerLock = new();
    private volatile ImmutableList<TooltipEventListener> eventListeners = [];
    private bool itemNodesPending;
    private nint itemAddon;
    private short originalHintOffset;
    private short appliedHintOffset;

    [ServiceManager.ServiceConstructor]
    private Tooltip()
    {
        this.preRequestedUpdateListener = new AddonLifecycleEventListener(AddonEvent.PreRequestedUpdate, ItemDetailAddonName, this.OnItemDetailPreRequestedUpdate);
        this.postRequestedUpdateListener = new AddonLifecycleEventListener(AddonEvent.PostRequestedUpdate, ItemDetailAddonName, this.OnItemDetailPostRequestedUpdate);
        this.preFinalizeListener = new AddonLifecycleEventListener(AddonEvent.PreFinalize, ItemDetailAddonName, this.OnItemDetailPreFinalize);

        this.addonLifecycle.RegisterListener(this.preFinalizeListener);
        this.addonLifecycle.RegisterListener(this.preRequestedUpdateListener);
        this.addonLifecycle.RegisterListener(this.postRequestedUpdateListener);
    }

    /// <summary>
    /// Gets a snapshot of all active tooltip listeners.
    /// </summary>
    internal ImmutableList<TooltipEventListener> EventListeners => this.eventListeners;

    /// <inheritdoc/>
    Task IInternalAsyncDisposableService.DisposeServiceAsync()
        => this.framework.RunOnFrameworkThread(this.UnregisterAddonListeners);

    /// <summary>
    /// Registers a tooltip listener. Can be called from any thread.
    /// </summary>
    /// <param name="listener">The listener to register.</param>
    internal void RegisterListener(TooltipEventListener listener)
    {
        using var scope = this.listenerLock.EnterScope();

        this.eventListeners = this.eventListeners.Add(listener);
    }

    /// <summary>
    /// Unregisters a tooltip listener. Can be called from any thread and from within a listener.
    /// </summary>
    /// <param name="listener">The listener to unregister.</param>
    internal void UnregisterListener(TooltipEventListener listener)
    {
        listener.IsRequestedToClear = true;

        using var scope = this.listenerLock.EnterScope();

        this.eventListeners = this.eventListeners.Remove(listener);
    }

    /// <summary>
    /// Checks the number array data provided by RequestedUpdateArgs to determine if this event is part of a rebuild.
    /// </summary>
    /// <param name="requestedUpdateArgs">Arg data.</param>
    /// <returns>True if the addon is requesting a layout rebuild.</returns>
    private static unsafe bool ShouldSkipUpdate(AddonRequestedUpdateArgs requestedUpdateArgs)
    {
        var numberArrays = (NumberArrayData**)requestedUpdateArgs.NumberArrayData;
        if (numberArrays == null)
        {
            return true;
        }

        var itemDetailNumberArray = numberArrays[(int)NumberArrayType.ItemDetail];
        if (itemDetailNumberArray == null)
        {
            return true;
        }

        if (itemDetailNumberArray->IntArray[0] is 0)
        {
            return true; // An item has not been populated, so the addon is setting up for the first time.
        }

        // IntArray index 3 represents a dirty or is rebuilding flag that the game checks
        // before calling 'GenerateTooltip', this prevents processing tooltip twice in a row for the same tooltip.
        var isRebuilding = itemDetailNumberArray->IntArray[3];

        return isRebuilding is 0;
    }

    private unsafe void UnregisterAddonListeners()
    {
        this.addonLifecycle.UnregisterListener(this.preRequestedUpdateListener);
        this.addonLifecycle.UnregisterListener(this.postRequestedUpdateListener);
        this.addonLifecycle.UnregisterListener(this.preFinalizeListener);
        if (this.itemNodes.Count == 0)
            return;

        var manager = RaptureAtkUnitManager.Instance();
        this.RemoveItemNodes(manager is null ? 0 : (nint)manager->GetAddonByName(ItemDetailAddonName));
    }

    private void OnItemDetailPreFinalize(AddonEvent type, AddonArgs args)
    {
        if (args.Addon.Address == this.itemAddon)
            this.RemoveItemNodes(args.Addon.Address);
    }

    private void RemoveItemNodes(nint addon)
    {
        this.itemNodesPending = false;
        // Only undo our own adjustment on the live addon. Another listener may have replaced it.
        if (this.itemAddon != 0 && this.itemAddon == addon && Marshal.ReadInt16(addon, HintOffsetField) == this.appliedHintOffset)
            Marshal.WriteInt16(addon, HintOffsetField, this.originalHintOffset);
        this.itemAddon = 0;

        foreach (var entry in this.itemNodes)
        {
            entry.TooltipNode.Dispose();
        }

        this.itemNodes.Clear();
    }

    private unsafe void OnItemDetailPreRequestedUpdate(AddonEvent type, AddonArgs args)
    {
        if (args is not AddonRequestedUpdateArgs requestedUpdateArgs)
        {
            return; // Shouldn't be possible.
        }

        if (args.PreventOriginalRequested || ShouldSkipUpdate(requestedUpdateArgs))
        {
            return; // This update isn't part of a tooltip rebuild, we should ignore it.
        }

        // This also releases an earlier batch if its post-update never ran.
        this.RemoveItemNodes(args.Addon.Address);
        var listeners = this.EventListeners;
        if (listeners.IsEmpty)
            return;

        var heightChange = 0;

        foreach (var listener in listeners)
        {
            if (listener.TooltipType is not TooltipType.Item || listener.IsRequestedToClear)
            {
                continue;
            }

            // If ignored don't allow any modifications from this plugin.
            if (this.dalamudConfiguration.IsTooltipHidden(listener.SourceInternalName))
            {
                continue;
            }

            this.dalamudConfiguration.EnsureTooltipOrder(listener.SourceInternalName);

            // Generate a new tooltip entry for each listener, they will edit it, and may set custom ui elements.
            var newTooltipData = new ItemTooltipArgs
            {
                AddonPointer = args.Addon,
                NumberArrayDataPointer = (NumberArrayData**)requestedUpdateArgs.NumberArrayData,
                StringArrayDataRoot = (StringArrayData**)requestedUpdateArgs.StringArrayData,
                SourcePluginName = listener.SourcePluginName,
            };

            CustomTooltipNode? builtNode = null;

            try
            {
                listener.ListenerDelegate(TooltipType.Item, newTooltipData);
                builtNode = newTooltipData.BuildTooltipNode();
            }
            catch (Exception e)
            {
                Log.Error(e, "Exception during ITooltip Listener Invoke.");
            }
            finally
            {
                newTooltipData.DisposePendingTextures();
            }

            if (builtNode is not null)
            {
                // Due to game limitation, the backing panel for the tooltip is limited to a min height of 96px.
                // If plugins want smaller tooltips, they should edit the native tooltip itself instead.
                builtNode.Height = MathF.Max(builtNode.Height, 96.0f);

                var tooltipNodeInfo = new PluginTooltipInfo
                {
                    SourcePluginName = listener.SourcePluginName,
                    SourceInternalName = listener.SourceInternalName,
                    TooltipNode = builtNode,
                };

                heightChange += (ushort)(tooltipNodeInfo.TooltipNode.Height - 4);

                this.itemNodes.Add(tooltipNodeInfo);
            }
        }

        if (this.itemNodes.Count != 0)
            this.ReserveItemSpace(args.Addon.Address, heightChange);
    }

    private void ReserveItemSpace(nint addon, int heightChange)
    {
        // Make room for our panels below the item details while preserving the current hint position.
        this.itemAddon = addon;
        this.originalHintOffset = Marshal.ReadInt16(addon, HintOffsetField);
        this.appliedHintOffset = (short)(this.originalHintOffset + heightChange);
        Marshal.WriteInt16(addon, HintOffsetField, this.appliedHintOffset);
        this.itemNodesPending = true;
    }

    // We have to do this stuff after the game has processed RequestedUpdate, because by now the game has resized
    // and repositioned everything that we care about, in the Pre-RequestedUpdate nothing was sized or positioned yet.
    private unsafe void OnItemDetailPostRequestedUpdate(AddonEvent type, AddonArgs args)
    {
        if (!this.itemNodesPending || args.Addon.Address != this.itemAddon)
        {
            return;
        }

        this.itemNodesPending = false;
        try
        {
            var addonPointer = (AtkUnitBase*)args.Addon.Address;
            if (args.PreventOriginalRequested || args is not AddonRequestedUpdateArgs requestedUpdateArgs ||
                ShouldSkipUpdate(requestedUpdateArgs) || addonPointer->WindowNode is null)
            {
                this.RemoveItemNodes(args.Addon.Address);
                return;
            }

            var yPosition = 0.0f;
            if (this.itemNodes.Count == 1)
            {
                Attach(this.itemNodes[0].TooltipNode);
                return;
            }

            var order = this.dalamudConfiguration.EffectiveTooltipOrder;
            var ranks = new Dictionary<string, int>(order.Count);
            for (var i = 0; i < order.Count; i++)
            {
                // Preserve the first position even if an old configuration has duplicate names.
                if (order[i] is { } name)
                    ranks.TryAdd(name, i);
            }

            foreach (var entry in this.itemNodes.OrderBy(entry => ranks.GetValueOrDefault(entry.SourceInternalName, int.MaxValue)))
            {
                Attach(entry.TooltipNode);
            }

            void Attach(CustomTooltipNode node)
            {
                node.Y = (addonPointer->WindowNode->Height + yPosition) - 4.0f;
                yPosition += node.Height - 4.0f;
                node.AttachNode(addonPointer->WindowNode, NodePosition.AfterTarget);
            }
        }
        catch
        {
            this.RemoveItemNodes(args.Addon.Address);
            throw;
        }
    }
}

/// <summary>
/// Plugin-scoped version of a Tooltip service.
/// </summary>
[PluginInterface]
[ServiceManager.ScopedService]
#pragma warning disable SA1015
[ResolveVia<ITooltip>]
#pragma warning restore SA1015
internal class TooltipPluginScoped : IInternalDisposableService, ITooltip
{
    /// <summary>
    /// Source name shown for listeners registered by Dalamud itself.
    /// </summary>
    internal const string InternalSourceName = "Dalamud";

    [ServiceManager.ServiceDependency]
    private readonly Tooltip tooltipService = Service<Tooltip>.Get();

    [ServiceManager.ServiceDependency]
    private readonly DalamudConfiguration configuration = Service<DalamudConfiguration>.Get();

    private readonly string sourceName;
    private readonly string sourceInternalName;
    private readonly List<TooltipEventListener> listeners = [];
    private readonly Lock listenerLock = new();
    private bool disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="TooltipPluginScoped"/> class.
    /// </summary>
    /// <param name="localPlugin">Plugin instance requesting this service, or null if used by Dalamud itself.</param>
    internal TooltipPluginScoped(LocalPlugin? localPlugin)
    {
        this.sourceName = localPlugin?.Name ?? InternalSourceName;
        this.sourceInternalName = localPlugin?.InternalName ?? InternalSourceName;
    }

    /// <inheritdoc/>
    public bool UserHidden
    {
        get => this.configuration.IsTooltipHidden(this.sourceInternalName);
        set => this.configuration.SetTooltipHidden(this.sourceInternalName, value, preview: false);
    }

    /// <inheritdoc/>
    public void DisposeService()
    {
        using var scope = this.listenerLock.EnterScope();
        this.disposed = true;
        foreach (var listener in this.listeners)
            this.tooltipService.UnregisterListener(listener);
        this.listeners.Clear();
    }

    /// <inheritdoc/>
    public void RegisterListener(TooltipType type, ITooltip.TooltipChanged tooltipChangedDelegate)
    {
        using var scope = this.listenerLock.EnterScope();
        ObjectDisposedException.ThrowIf(this.disposed, this);

        var newListener = new TooltipEventListener
        {
            SourcePluginName = this.sourceName,
            SourceInternalName = this.sourceInternalName,
            ListenerDelegate = tooltipChangedDelegate,
            TooltipType = type,
        };

        this.listeners.Add(newListener);
        this.tooltipService.RegisterListener(newListener);
    }

    /// <inheritdoc/>
    public void UnregisterListener(TooltipType type, ITooltip.TooltipChanged tooltipChangedDelegate)
        => this.RemoveListeners(listener => listener.TooltipType == type && listener.ListenerDelegate == tooltipChangedDelegate);

    /// <inheritdoc/>
    public void UnregisterListener(TooltipType type)
        => this.RemoveListeners(listener => listener.TooltipType == type);

    /// <inheritdoc/>
    public void UnregisterListener(ITooltip.TooltipChanged tooltipChangedDelegate)
        => this.RemoveListeners(listener => listener.ListenerDelegate == tooltipChangedDelegate);

    /// <inheritdoc/>
    public void UnregisterListener(params ITooltip.TooltipChanged[] delegates)
    {
        foreach (var listener in delegates)
        {
            this.UnregisterListener(listener);
        }
    }

    private void RemoveListeners(Predicate<TooltipEventListener> match)
    {
        using var scope = this.listenerLock.EnterScope();

        foreach (var listener in this.listeners.FindAll(match))
        {
            this.tooltipService.UnregisterListener(listener);
            this.listeners.Remove(listener);
        }
    }
}
