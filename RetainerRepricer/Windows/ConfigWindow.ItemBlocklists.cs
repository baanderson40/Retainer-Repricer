using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using ECommons.DalamudServices;
using RetainerRepricer.Services;
using ItemSheet = Lumina.Excel.Sheets.Item;

namespace RetainerRepricer.Windows;

public sealed partial class ConfigWindow
{
    private static float BlocklistInputWidth => 220f * ImGuiHelpers.GlobalScale;

    private ItemBlocklistCatalog? _blocklistCatalog;
    private readonly HashSet<string> _blocklistCategories = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<byte> _blocklistRarities = new();
    private string _blocklistSearch = string.Empty;
    private string _newBlocklistName = string.Empty;
    private string _renameBlocklistName = string.Empty;
    private string _renameBlocklistId = string.Empty;
    private string _selectedBlocklistId = string.Empty;
    private ulong _selectedBlocklistCharacter;
    private bool _blocklistHqOnly;
    private bool _blocklistNqOnly;
    private bool _blocklistOnly;
    private int _blocklistItemType;
    private bool _blocklistAssignmentsView;
    private bool _blocklistCategoriesInitialized;
    private bool _blocklistFiltersOpen;
    private int _blocklistPage;
    private string _blocklistFilterSnapshot = string.Empty;
    private const int BlocklistPageSize = 200;
    private int _blocklistMinItemLevel;
    private int _blocklistMaxItemLevel = 999;
    private bool _blocklistConfirmOpen;
    private bool _blocklistConfirmNeedsOpen;
    private string _blocklistConfirmId = string.Empty;
    private ulong[] _blocklistConfirmKeys = Array.Empty<ulong>();
    private ulong[] _blocklistConfirmCharacters = Array.Empty<ulong>();
    private bool _blocklistConfirmAdd;

    private readonly record struct BlocklistTarget(uint ItemId, bool Hq);

    private static readonly string[] ListViewLabels = ["Manage lists", "Character assignments"];
    private static readonly string[] QualityLabels = ["Both", "NQ", "HQ"];

    /// <summary>Segmented Both/NQ/HQ selector backed by the existing pair of HQ-only/NQ-only flags.</summary>
    private static void DrawQualitySegment(string id, ref bool hqOnly, ref bool nqOnly)
    {
        var quality = hqOnly ? 2 : nqOnly ? 1 : 0;
        if (!RrUi.Segmented(id, QualityLabels, ref quality))
            return;
        hqOnly = quality == 2;
        nqOnly = quality == 1;
    }

    private void DrawItemBlocklistsTab()
    {
        _blocklistCatalog ??= new ItemBlocklistCatalog();
        _config.AutoListBlocklists ??= new(StringComparer.OrdinalIgnoreCase);
        if (_selectedBlocklistCharacter == 0)
            _selectedBlocklistCharacter = _plugin.CurrentCharacterId;

        var view = _blocklistAssignmentsView ? 1 : 0;
        if (RrUi.Segmented("blocklist_view", ListViewLabels, ref view))
            _blocklistAssignmentsView = view == 1;
        ImGui.Spacing();

        if (_blocklistAssignmentsView)
            DrawBlocklistAssignments();
        else
            DrawBlocklistEditor();

        DrawBlocklistConfirmation();
    }

    private IEnumerable<ItemBlocklistCatalog.Entry> GetFilteredBlocklistItems(Configuration.AutoListBlocklist list)
    {
        var search = _blocklistSearch.Trim();
        var numeric = uint.TryParse(search, NumberStyles.None, CultureInfo.InvariantCulture, out var itemId);
        return _blocklistCatalog!.Items.Where(item => _blocklistCategories.Contains(item.Category) &&
            (_blocklistItemType == 0 || (_blocklistItemType == 1 ? item.IsGear : !item.IsGear)) &&
            _blocklistMinItemLevel <= _blocklistMaxItemLevel &&
            item.ItemLevel >= _blocklistMinItemLevel && item.ItemLevel <= _blocklistMaxItemLevel &&
            (_blocklistRarities.Count == 0 || _blocklistRarities.Contains(item.Rarity)) &&
            (search.Length == 0 || (numeric ? item.Id == itemId : item.Name.Contains(search, StringComparison.OrdinalIgnoreCase))) &&
            (!_blocklistHqOnly || item.CanBeHq) &&
            (!_blocklistOnly || (_blocklistHqOnly
                ? item.CanBeHq && list.ItemKeys.Contains(Configuration.MakeSellKey(item.Id, true))
                : _blocklistNqOnly
                    ? list.ItemKeys.Contains(Configuration.MakeSellKey(item.Id, false))
                    : list.ItemKeys.Contains(Configuration.MakeSellKey(item.Id, false)) || (item.CanBeHq && list.ItemKeys.Contains(Configuration.MakeSellKey(item.Id, true))))));
    }

    private IEnumerable<BlocklistTarget> GetBlocklistTargets(IEnumerable<uint> ids, bool hqOnly, bool nqOnly)
    {
        var byId = _blocklistCatalog!.Items.ToDictionary(item => item.Id);
        foreach (var id in ids)
        {
            if (!byId.TryGetValue(id, out var item)) continue;
            foreach (var target in GetBlocklistTargets(item, hqOnly, nqOnly))
                yield return target;
        }
    }

    private static IEnumerable<BlocklistTarget> GetBlocklistTargets(ItemBlocklistCatalog.Entry item, bool hqOnly, bool nqOnly)
    {
        if (!hqOnly) yield return new BlocklistTarget(item.Id, false);
        if (!nqOnly && item.CanBeHq) yield return new BlocklistTarget(item.Id, true);
    }

    private void RequestBlocklistMutation(List<BlocklistTarget> targets, bool add, ulong[] characters)
    {
        var keys = targets.Select(target => Configuration.MakeSellKey(target.ItemId, target.Hq)).Distinct().ToArray();
        if (keys.Length == 0) return;
        if (keys.Length > 1 || characters.Length > 1)
        {
            _blocklistConfirmId = _selectedBlocklistId;
            _blocklistConfirmKeys = keys;
            _blocklistConfirmCharacters = characters;
            _blocklistConfirmAdd = add;
            _blocklistConfirmOpen = true;
            _blocklistConfirmNeedsOpen = true;
            return;
        }
        ApplyBlocklistMutation(_selectedBlocklistId, keys, add);
    }

    private void DrawBlocklistConfirmation()
    {
        if (!_blocklistConfirmOpen) return;
        if (_blocklistConfirmNeedsOpen)
        {
            ImGui.OpenPopup("Confirm blocklist change");
            _blocklistConfirmNeedsOpen = false;
        }
        if (!ImGui.BeginPopupModal("Confirm blocklist change", ImGuiWindowFlags.AlwaysAutoResize)) return;
        ImGui.TextWrapped($"{(_blocklistConfirmAdd ? "Block" : "Unblock")} {CountItems(_blocklistConfirmKeys):N0} items ({_blocklistConfirmKeys.Length:N0} NQ/HQ) in '{_config.AutoListBlocklists.GetValueOrDefault(_blocklistConfirmId)?.Name}'. Affects {_blocklistConfirmCharacters.Length} assigned character(s). Category selection expands to current items only.");
        if (!_plugin.CanEditAutoListBlocklists) ImGui.TextColored(RrTheme.Current.Bad, "Automation is active; operation cancelled.");
        if (ImGui.Button("Cancel") || !_plugin.CanEditAutoListBlocklists)
        {
            _blocklistConfirmOpen = false; ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        ImGui.BeginDisabled(!_plugin.CanEditAutoListBlocklists);
        if (_blocklistConfirmAdd
                ? RrUi.TintButton("Block items", RrTheme.Current.Warn)
                : ImGui.Button("Unblock items"))
        {
            if (_config.AutoListBlocklists.ContainsKey(_blocklistConfirmId)) ApplyBlocklistMutation(_blocklistConfirmId, _blocklistConfirmKeys, _blocklistConfirmAdd);
            _blocklistConfirmOpen = false; ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled(); ImGui.EndPopup();
    }

    private void ApplyBlocklistMutation(string listId, IEnumerable<ulong> keys, bool add)
    {
        if (!_plugin.CanEditAutoListBlocklists) return;
        var changed = _config.SetBlocklistKeys(listId, keys, add);
        if (changed > 0) SaveConfig();
        Plugin.Log.Information("[RR][Blocklists] {Action} {Count} item-quality entries in list {ListId}.", add ? "Blocked" : "Unblocked", changed, listId);
    }

    private void DrawBlocklistAssignments()
    {
        var lists = _config.AutoListBlocklists.OrderBy(pair => pair.Value.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var characters = _plugin.GetAutoRetainerCharacters()
            .Where(data => data.CID != 0)
            .DistinctBy(data => data.CID)
            .ToList();
        if (_config.NormalizeCharacterDisplayOrder(characters.Select(data => data.CID))) SaveConfig();
        var positions = _config.CharacterDisplayOrder
            .Select((cid, index) => (cid, index))
            .ToDictionary(entry => entry.cid, entry => entry.index);
        characters = characters
            .Where(data => !_config.IsCharacterBlacklisted(data.CID))
            .OrderBy(data => positions[data.CID])
            .ToList();
        if (lists.Count == 0) { ImGui.TextDisabled("Create a blocklist first."); return; }
        if (characters.Count == 0) { ImGui.TextDisabled("No available characters. Blacklisted characters are hidden."); return; }
        RrUi.BeginCard("blocklist_assign", FontAwesomeIcon.UserCheck, "Character assignments");
        if (_selectedBlocklistCharacter == 0 || characters.All(data => data.CID != _selectedBlocklistCharacter)) _selectedBlocklistCharacter = characters.FirstOrDefault()?.CID ?? 0;
        var currentName = GetCharacterDisplayName(_selectedBlocklistCharacter, _config.Characters.GetValueOrDefault(_selectedBlocklistCharacter));
        ImGui.SetNextItemWidth(BlocklistInputWidth);
        if (ImGui.BeginCombo("Character", currentName))
        {
            foreach (var data in characters)
            {
                var label = GetCharacterDisplayName(data.CID, _config.GetCharacterSettings(data.CID, data.Name, data.World));
                if (ImGui.Selectable($"{label}##{data.CID}", data.CID == _selectedBlocklistCharacter)) _selectedBlocklistCharacter = data.CID;
            }
            ImGui.EndCombo();
        }
        if (_selectedBlocklistCharacter == 0) { RrUi.EndCard(); return; }
        var settings = _config.GetCharacterSettings(_selectedBlocklistCharacter);
        // One switch per list with a right-pinned entry-count pill, matching the character dropdown.
        foreach (var pair in lists)
        {
            var assigned = settings.AutoListBlocklistIds.Contains(pair.Key);
            ImGui.BeginDisabled(!_plugin.CanEditAutoListBlocklists);
            if (RrUi.Toggle($"{pair.Value.Name}##assign-{pair.Key}", ref assigned))
            {
                if (assigned) settings.AutoListBlocklistIds.Add(pair.Key); else settings.AutoListBlocklistIds.Remove(pair.Key);
                SaveConfig();
            }
            RrUi.RightAlignedPill($"{CountItems(pair.Value.ItemKeys):N0} items",
                assigned ? RrTheme.Current.Warn : RrTheme.Current.Dim, frameAligned: true);
            ImGui.EndDisabled();
        }
        var effective = _config.GetEffectiveAutoListBlocklist(_selectedBlocklistCharacter);
        ImGui.TextDisabled($"Effective blocklist: {CountItems(effective):N0} items.");
        if (ImGui.Button("View effective blocked items"))
        {
            _blocklistAssignmentsView = false;
            _selectedBlocklistId = lists.FirstOrDefault(pair => settings.AutoListBlocklistIds.Contains(pair.Key)).Key ?? string.Empty;
            _blocklistOnly = true;
        }
        RrUi.EndCard();
    }

    private IEnumerable<ulong> GetCharactersAssignedTo(string listId)
        => _config.Characters.Where(pair => pair.Value?.AutoListBlocklistIds?.Contains(listId) == true).Select(pair => pair.Key);

    private string GetUniqueBlocklistName(string baseName)
    {
        var name = baseName;
        var suffix = 2;
        while (_config.AutoListBlocklists.Values.Any(list => string.Equals(list.Name, name, StringComparison.OrdinalIgnoreCase)))
            name = $"{baseName} {suffix++}";
        return name;
    }

    internal void OpenBlocklistsForCharacter(ulong cid)
    {
        _selectedBlocklistCharacter = cid;
        _blocklistAssignmentsView = true;
        _pendingTabFocus = ConfigTabFocus.ItemBlocklists;
        IsOpen = true;
    }

    internal void OpenBlocklistsForItem(ulong cid, string listId, uint itemId)
    {
        _selectedBlocklistCharacter = cid;
        _selectedBlocklistId = listId;
        _blocklistAssignmentsView = false;
        _blocklistOnly = true;
        _blocklistSearch = itemId.ToString(CultureInfo.InvariantCulture);
        _pendingTabFocus = ConfigTabFocus.ItemBlocklists;
        IsOpen = true;
    }
}
