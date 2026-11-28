using Dalamud.Bindings.ImGui;

namespace RetainerRepricer.Windows;

public sealed partial class ConfigWindow
{
    private void DrawTemporaryVendorQueue(ulong cid)
    {
        var entries = _plugin.GetTemporaryVendorEntries(cid);
        if (!ImGui.CollapsingHeader($"Temporary vendor queue ({entries.Count})###temporary_vendor_queue")) return;
        ImGui.TextWrapped("Session only. On the next sell-enabled RR run, sell all eligible matching stacks to an NPC, with no price limit or market check. NQ and HQ are separate. Add from the inventory context menu.");
        ImGui.TextDisabled("Reloading RR or exiting the game clears this queue. QuickList and price-only runs do not process it.");
        foreach (var entry in entries)
        {
            ImGui.PushID($"temp_vendor_{entry.ItemId}_{entry.IsHq}");
            if (ImGui.SmallButton("Remove"))
                _plugin.RemoveTemporaryVendor(cid, entry.ItemId, entry.IsHq);
            ImGui.SameLine();
            ImGui.TextUnformatted($"{entry.Name} ({(entry.IsHq ? "HQ" : "NQ")})");
            ImGui.PopID();
        }
    }
}
