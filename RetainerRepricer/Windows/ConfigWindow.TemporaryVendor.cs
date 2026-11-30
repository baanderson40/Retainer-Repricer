using System;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

namespace RetainerRepricer.Windows;

public sealed partial class ConfigWindow
{
    private void DrawTemporaryVendorQueue()
    {
        var entries = _plugin.GetAllTemporaryVendorEntries();
        const string popupId = "##temporary_vendor_queue";
        var scale = ImGuiHelpers.GlobalScale;
        var buttonPosition = ImGui.GetCursorScreenPos();
        var buttonHeight = ImGui.GetFrameHeight();
        var buttonWidth = ImGui.GetContentRegionAvail().X;
        if (ImGui.Button($"Quick Vendor queue ({entries.Count})  ▼",
                new System.Numerics.Vector2(buttonWidth, buttonHeight)))
            ImGui.OpenPopup(popupId);
        if (!ImGui.IsPopupOpen(popupId))
            return;

        var viewport = ImGui.GetMainViewport();
        var workBottom = viewport.WorkPos.Y + viewport.WorkSize.Y;
        var workRight = viewport.WorkPos.X + viewport.WorkSize.X;
        var edgePadding = 8f * scale;
        var below = Math.Max(0f, workBottom - (buttonPosition.Y + buttonHeight) - edgePadding);
        var above = Math.Max(0f, buttonPosition.Y - viewport.WorkPos.Y - edgePadding);
        var popupWidth = Math.Max(1f,
            Math.Min(buttonWidth, viewport.WorkSize.X - edgePadding * 2f));
        var desiredHeight = Math.Min(320f * scale,
            2f * ImGui.GetStyle().WindowPadding.Y +
            (entries.Count == 0
                ? ImGui.GetTextLineHeightWithSpacing()
                : entries.Count * ImGui.GetFrameHeightWithSpacing()));
        var popupHeight = Math.Min(desiredHeight, Math.Max(below, above));
        var openBelow = below >= popupHeight || below >= above;
        var availableHeight = Math.Max(1f, openBelow ? below : above);
        popupHeight = Math.Max(1f, Math.Min(popupHeight, availableHeight));
        var popupX = Math.Clamp(buttonPosition.X, viewport.WorkPos.X,
            Math.Max(viewport.WorkPos.X, workRight - popupWidth));
        var popupY = openBelow
            ? buttonPosition.Y + buttonHeight
            : buttonPosition.Y - popupHeight;
        ImGui.SetNextWindowPos(new System.Numerics.Vector2(popupX, popupY), ImGuiCond.Always);
        ImGui.SetNextWindowSizeConstraints(
            new System.Numerics.Vector2(popupWidth, 0f),
            new System.Numerics.Vector2(popupWidth, availableHeight));
        if (!ImGui.BeginPopup(popupId,
                ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove |
                ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoCollapse |
                ImGuiWindowFlags.AlwaysAutoResize))
            return;

        if (entries.Count == 0)
        {
            ImGui.TextDisabled("Empty");
            ImGui.EndPopup();
            return;
        }

        foreach (var (cid, entry) in entries)
        {
            ImGui.PushID($"temp_vendor_{cid}_{entry.ItemId}_{entry.IsHq}");
            if (ImGui.SmallButton("Remove"))
                _plugin.RemoveTemporaryVendor(cid, entry.ItemId, entry.IsHq);
            ImGui.SameLine();
            var settings = _config.Characters.TryGetValue(cid, out var characterSettings)
                ? characterSettings
                : null;
            var characterName = GetCharacterDisplayName(cid, settings);
            ImGui.TextWrapped($"{characterName}: {entry.Name} ({(entry.IsHq ? "HQ" : "NQ")})");
            ImGui.PopID();
        }
        ImGui.EndPopup();
    }
}
