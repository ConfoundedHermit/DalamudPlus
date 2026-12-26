using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;

using CheapLoc;

using Dalamud.Bindings.ImGui;
using Dalamud.Configuration.Internal;
using Dalamud.Game.Tooltip;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;

namespace Dalamud.Interface.Internal.Windows.Settings.Tabs;

[SuppressMessage("StyleCop.CSharp.DocumentationRules", "SA1600:Elements should be documented", Justification = "Internals")]
internal class SettingsTabTooltips : SettingsTab
{
    public override SettingsEntry[] Entries { get; } = [];

    public override string Title => Loc.Localize("DalamudSettingsGameTooltips", "Game Tooltips");

    public override SettingsOpenKind Kind => SettingsOpenKind.Tooltips;

    public override void Draw()
    {
        ImGui.TextColoredWrapped(ImGuiColors.DalamudGrey, Loc.Localize("DalamudSettingGameTooltipsHint", "Plugins can put additional information into your in-game tooltips.\nYou can reorder and disable these here."));

        ImGuiHelpers.ScaledDummy(10);

        var configuration = Service<DalamudConfiguration>.Get();
        var tooltipService = Service<Tooltip>.Get();

        var activeListeners = tooltipService
                              .EventListeners
                              .DistinctBy(listener => listener.SourceInternalName)
                              .ToDictionary(listener => listener.SourceInternalName, listener => listener.SourcePluginName.ToString());

        var order = configuration.EffectiveTooltipOrder.Where(name => name != null && activeListeners.ContainsKey(name)).Union(activeListeners.Keys).ToList();

        if (order.Count is 0)
        {
            ImGui.TextColoredWrapped(ImGuiColors.DalamudGrey, Loc.Localize("DalamudSettingGameTooltipsNone", "You have no plugins that use this feature."));
        }

        Span<Vector2> upButtonCenters = stackalloc Vector2[order.Count];
        Span<Vector2> downButtonCenters = stackalloc Vector2[order.Count];
        scoped Span<Vector2> moveMouseTo = default;
        var moveMouseToIndex = -1;

        for (var i = 0; i < order.Count; i++)
        {
            var currentEntryName = order[i];

            using var id = ImRaii.PushId(currentEntryName);

            using (ImRaii.PushFont(UiBuilder.IconFontFixedWidth))
            using (ImRaii.Disabled(i is 0))
            {
                if (ImGui.Button(FontAwesomeIcon.ArrowUp.ToIconString()))
                {
                    configuration.PreviewTooltipSwap(order, i, i - 1);
                    moveMouseToIndex = i - 1;
                    moveMouseTo = upButtonCenters;
                }
            }

            upButtonCenters[i] = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) / 2;

            ImGui.SameLine();

            using (ImRaii.PushFont(UiBuilder.IconFontFixedWidth))
            using (ImRaii.Disabled(i == order.Count - 1))
            {
                if (ImGui.Button(FontAwesomeIcon.ArrowDown.ToIconString()))
                {
                    configuration.PreviewTooltipSwap(order, i, i + 1);
                    moveMouseToIndex = i + 1;
                    moveMouseTo = downButtonCenters;
                }
            }

            downButtonCenters[i] = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) / 2;

            ImGui.SameLine();

            var isShown = !configuration.IsTooltipHidden(currentEntryName);
            if (ImGui.Checkbox(activeListeners[currentEntryName], ref isShown))
                configuration.SetTooltipHidden(currentEntryName, !isShown, preview: true);
        }

        if (moveMouseToIndex >= 0 && moveMouseToIndex < moveMouseTo.Length)
        {
            ImGui.GetIO().WantSetMousePos = true;
            ImGui.GetIO().MousePos = moveMouseTo[moveMouseToIndex];
        }

        base.Draw();
    }

    public override void OnClose()
    {
        Service<DalamudConfiguration>.Get().FinishTooltipPreview(save: false);
        base.OnClose();
    }

    public override void Save()
    {
        Service<DalamudConfiguration>.Get().FinishTooltipPreview(save: true);
        base.Save();
    }
}
