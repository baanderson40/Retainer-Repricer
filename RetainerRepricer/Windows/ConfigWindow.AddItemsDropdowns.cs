using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using RetainerRepricer.Services;
using RetainerRepricer.Ui;

namespace RetainerRepricer.Windows;

public sealed partial class ConfigWindow
{
    private int _blocklistSavedPage;
    private int _vendorSavedPage;
    private string _vendorPendingAllowAllListId = string.Empty;
    private ulong[] _vendorPendingAllowAllKeys = Array.Empty<ulong>();

    /// <summary>Read-only item / quality / character count pills shown under a selected list.</summary>
    private void DrawListCountPills(int items, int qualities, int characters)
    {
        var theme = RrTheme.Current;
        RrUi.Pill($"{items:N0} item{(items == 1 ? string.Empty : "s")}", theme.Gold);
        ImGui.SameLine();
        RrUi.Pill($"{qualities:N0} NQ/HQ", theme.Dim, "Item count with NQ and HQ counted separately.", _config);
        ImGui.SameLine();
        RrUi.Pill($"used by {characters:N0} character{(characters == 1 ? string.Empty : "s")}",
            characters > 0 ? theme.Jade : theme.Dim);
    }

    /// <summary>Distinct items in a set of sell keys (NQ and HQ of one item count once).</summary>
    private static int CountItems(IEnumerable<ulong> keys) => keys.Select(key => (uint)(key >> 1)).Distinct().Count();

    private static bool BeginScreenFillingDropdown(string popupId, string label, bool preferBelow = false)
    {
        var viewport = ImGui.GetMainViewport();
        var scale = ImGuiHelpers.GlobalScale;
        var workTop = viewport.WorkPos.Y;
        var workBottom = workTop + viewport.WorkSize.Y;
        var workRight = viewport.WorkPos.X + viewport.WorkSize.X;
        var buttonPosition = ImGui.GetCursorScreenPos();
        var width = Math.Max(120f * scale, Math.Min(ImGui.GetContentRegionAvail().X, workRight - buttonPosition.X));
        var buttonHeight = ImGui.GetFrameHeight();
        if (ImGui.Button($"{label}  ▼##{popupId}", new System.Numerics.Vector2(width, buttonHeight)))
            ImGui.OpenPopup(popupId);

        return BeginScreenFillingDropdownPopup(popupId, buttonPosition, width, buttonHeight, preferBelow);
    }

    private static bool BeginScreenFillingDropdownPopup(
        string popupId,
        System.Numerics.Vector2 buttonPosition,
        float width,
        float buttonHeight,
        bool preferBelow = false,
        bool fitContentHeight = false)
    {
        if (!ImGui.IsPopupOpen(popupId)) return false;

        var viewport = ImGui.GetMainViewport();
        var scale = ImGuiHelpers.GlobalScale;
        var workTop = viewport.WorkPos.Y;
        var workBottom = workTop + viewport.WorkSize.Y;
        var workRight = viewport.WorkPos.X + viewport.WorkSize.X;
        const float edgePadding = 8f;
        var below = workBottom - (buttonPosition.Y + buttonHeight) - edgePadding * scale;
        var above = buttonPosition.Y - workTop - edgePadding * scale;
        var openBelow = (preferBelow && below > 0) || below >= above;
        var availableHeight = openBelow ? below : above;
        var height = fitContentHeight
            ? Math.Max(1f, availableHeight)
            : preferBelow && openBelow
                ? Math.Max(1f, availableHeight)
                : Math.Max(80f * scale, availableHeight);
        var x = Math.Clamp(buttonPosition.X, viewport.WorkPos.X, Math.Max(viewport.WorkPos.X, workRight - width));
        var y = openBelow ? buttonPosition.Y + buttonHeight : fitContentHeight ? workTop : buttonPosition.Y - height;
        ImGui.SetNextWindowPos(new System.Numerics.Vector2(x, y), ImGuiCond.Always);
        if (fitContentHeight)
        {
            ImGui.SetNextWindowSizeConstraints(
                new System.Numerics.Vector2(width, 0f),
                new System.Numerics.Vector2(width, height));
        }
        else
        {
            var size = new System.Numerics.Vector2(width, height);
            ImGui.SetNextWindowSizeConstraints(size, size);
            ImGui.SetNextWindowSize(size, ImGuiCond.Always);
        }
        return ImGui.BeginPopup(popupId,
            ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove |
            ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoCollapse |
            (fitContentHeight
                ? ImGuiWindowFlags.AlwaysAutoResize
                : preferBelow ? ImGuiWindowFlags.AlwaysVerticalScrollbar : ImGuiWindowFlags.None));
    }

    private enum ListNameMode { None, New, Rename }

    private ListNameMode _blocklistNameMode;
    private bool _blocklistNameFocus;
    private string _blocklistSavedSearch = string.Empty;
    private string _vendorSavedSearch = string.Empty;

    /// <summary>
    /// Inline name editor for + New / Rename. Returns the trimmed name when the user confirms (button or Enter),
    /// or null. Cancel resets <paramref name="mode"/>.
    /// </summary>
    private static string? DrawInlineListNameEditor(
        string id,
        ref ListNameMode mode,
        ref string name,
        ref bool focus,
        string hint,
        string confirmLabel,
        bool allowCancel = true)
    {
        var style = ImGui.GetStyle();
        var buttons = RrUi.ButtonWidth(confirmLabel) + (allowCancel ? style.ItemSpacing.X + RrUi.ButtonWidth("Cancel") : 0f);
        ImGui.SetNextItemWidth(Math.Max(120f * ImGuiHelpers.GlobalScale, RrUi.AvailableWidth() - buttons - style.ItemSpacing.X));
        if (focus)
        {
            ImGui.SetKeyboardFocusHere();
            focus = false;
        }
        var entered = ImGui.InputTextWithHint($"##{id}_name", hint, ref name, 100, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        var confirmed = ImGui.Button($"{confirmLabel}##{id}_confirm") || entered;
        if (allowCancel)
        {
            ImGui.SameLine();
            if (ImGui.Button($"Cancel##{id}_cancel"))
            {
                mode = ListNameMode.None;
                name = string.Empty;
            }
        }
        return confirmed ? name.Trim() : null;
    }

    private static readonly (string Label, FontAwesomeIcon Icon)[] ListRowButtons =
    [
        ("+ New", FontAwesomeIcon.Plus),
        ("Rename", FontAwesomeIcon.Pen),
        ("Duplicate", FontAwesomeIcon.Copy),
        ("Delete", FontAwesomeIcon.Trash),
    ];

    /// <summary>
    /// Layout for the list row: the dropdown fills what the four buttons leave. When that would drop below a
    /// readable width (large UI scale), the buttons switch to icons so the row never wraps.
    /// </summary>
    private (float ComboWidth, bool Icons) GetListRowLayout()
    {
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var available = RrUi.AvailableWidth();
        var minimumCombo = 140f * ImGuiHelpers.GlobalScale;
        var textButtons = ListRowButtons.Sum(button => RrUi.ButtonWidth(button.Label) + spacing);
        var textCombo = MathF.Floor(available - textButtons) - 1f;
        if (textCombo >= minimumCombo)
            return (textCombo, false);

        ImGui.PushFont(UiBuilder.IconFont);
        var iconButtons = ListRowButtons.Sum(button =>
            ImGui.CalcTextSize(button.Icon.ToIconString()).X + ImGui.GetStyle().FramePadding.X * 2f + spacing);
        ImGui.PopFont();
        return (Math.Max(1f, MathF.Floor(available - iconButtons) - 1f), true);
    }

    /// <summary>One list-row button on the current line, as text or icon (with a name tooltip in icon mode).</summary>
    private bool ListRowButton(string id, int index, bool icons)
    {
        var (label, icon) = ListRowButtons[index];
        var danger = icon == FontAwesomeIcon.Trash;
        ImGui.SameLine();
        if (!icons)
            return danger ? RrUi.DangerButton($"{label}##{id}") : ImGui.Button($"{label}##{id}");

        ImGui.PushFont(UiBuilder.IconFont);
        var text = $"{icon.ToIconString()}##{id}";
        var clicked = danger ? RrUi.DangerButton(text) : ImGui.Button(text);
        ImGui.PopFont();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            TooltipHelper.Show(_config, label.TrimStart('+', ' '));
        return clicked;
    }

    /// <summary>Half-width Add Items / Saved Items buttons; both popups open at the row's full width.</summary>
    private (float RowLeft, float RowWidth, float ButtonWidth) GetListDropdownRow()
    {
        var rowLeft = ImGui.GetCursorScreenPos().X;
        var rowWidth = RrUi.AvailableWidth();
        var buttonWidth = Math.Max(1f, (rowWidth - ImGui.GetStyle().ItemSpacing.X) * 0.5f);
        return (rowLeft, rowWidth, buttonWidth);
    }

    private static bool BeginListDropdown(
        string popupId,
        string label,
        float buttonWidth,
        float popupLeft,
        float popupWidth,
        string? pill = null,
        System.Numerics.Vector4? pillColor = null,
        bool preferBelow = false)
    {
        var position = ImGui.GetCursorScreenPos();
        var height = ImGui.GetFrameHeight();
        if (RrUi.DropdownButton($"##{popupId}_button", label, new System.Numerics.Vector2(buttonWidth, height),
                ImGui.IsPopupOpen(popupId), pill, pillColor))
            ImGui.OpenPopup(popupId);

        var viewport = ImGui.GetMainViewport();
        var workRight = viewport.WorkPos.X + viewport.WorkSize.X;
        var width = Math.Max(120f * ImGuiHelpers.GlobalScale, Math.Min(popupWidth, workRight - popupLeft));
        return BeginScreenFillingDropdownPopup(popupId, new System.Numerics.Vector2(popupLeft, position.Y), width, height, preferBelow);
    }

    /// <summary>Active filter count for the Filters button pill.</summary>
    private static int CountActiveFilters(int selectedCategories, int totalCategories, int itemType, int rarities, int minLevel, int maxLevel)
        => (selectedCategories != totalCategories ? 1 : 0) + (itemType != 0 ? 1 : 0) + (rarities > 0 ? 1 : 0) +
           (minLevel != 0 || maxLevel != 999 ? 1 : 0);

    /// <summary>
    /// "[min] – [max] iLvl" range editor. The two inputs and dash together span <paramref name="totalWidth"/>,
    /// so the label lines up with the combo labels above it.
    /// </summary>
    private static void DrawItemLevelRange(string id, ref int min, ref int max, float totalWidth)
    {
        var style = ImGui.GetStyle();
        var dashWidth = ImGui.CalcTextSize("–").X;
        var inputWidth = Math.Max(40f * ImGuiHelpers.GlobalScale,
            (totalWidth - dashWidth - style.ItemSpacing.X * 2f) * 0.5f);
        ImGui.SetNextItemWidth(inputWidth);
        var minValue = min;
        if (ImGui.InputInt($"##{id}_min", ref minValue)) min = Math.Clamp(minValue, 0, 999);
        ImGui.SameLine();
        ImGui.TextUnformatted("–");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(inputWidth);
        var maxValue = max;
        if (ImGui.InputInt($"##{id}_max", ref maxValue)) max = Math.Clamp(maxValue, 0, 999);
        ImGui.SameLine(0f, style.ItemInnerSpacing.X);
        ImGui.TextUnformatted("iLvl");
    }

    /// <summary>Trash-icon remove button, matching the Sell List.</summary>
    private static bool TrashButton(string id)
    {
        ImGui.PushFont(UiBuilder.IconFont);
        var clicked = ImGui.Button($"{FontAwesomeIcon.Trash.ToIconString()}##{id}");
        ImGui.PopFont();
        return clicked;
    }

    private static float TrashButtonWidth()
    {
        ImGui.PushFont(UiBuilder.IconFont);
        var width = ImGui.CalcTextSize(FontAwesomeIcon.Trash.ToIconString()).X + ImGui.GetStyle().FramePadding.X * 2f;
        ImGui.PopFont();
        return MathF.Ceiling(width);
    }

    private static bool MatchesSavedSearch(ItemBlocklistCatalog.Entry item, string search)
    {
        var trimmed = search.Trim();
        if (trimmed.Length == 0) return true;
        return uint.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? item.Id == id
            : item.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase);
    }

    private void DrawBlocklistEditor()
    {
        var lists = _config.AutoListBlocklists.OrderBy(pair => pair.Value.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var canEdit = _plugin.CanEditAutoListBlocklists;
        RrUi.BeginCard("blocklist_lists", FontAwesomeIcon.ListUl, "Lists");

        if (lists.Count == 0)
        {
            ImGui.TextDisabled("No item blocklists yet. Create one to start.");
            var noneMode = ListNameMode.New;
            var created = DrawInlineListNameEditor("blocklist_new", ref noneMode, ref _newBlocklistName, ref _blocklistNameFocus,
                "New list name", "Create", allowCancel: false);
            if (created is not null && canEdit) TryCreateBlocklist(created);
            RrUi.EndCard();
            return;
        }

        if (string.IsNullOrEmpty(_selectedBlocklistId) || !_config.AutoListBlocklists.ContainsKey(_selectedBlocklistId))
            _selectedBlocklistId = lists[0].Key;
        var selected = _config.AutoListBlocklists[_selectedBlocklistId];

        var rowLayout = GetListRowLayout();
        ImGui.SetNextItemWidth(rowLayout.ComboWidth);
        if (ImGui.BeginCombo("##blocklist_list", selected.Name))
        {
            foreach (var pair in lists)
                if (ImGui.Selectable($"{pair.Value.Name} ({pair.Value.ItemKeys.Count})##{pair.Key}", pair.Key == _selectedBlocklistId))
                {
                    _selectedBlocklistId = pair.Key;
                    if (_blocklistNameMode == ListNameMode.Rename) _blocklistNameMode = ListNameMode.None;
                }
            ImGui.EndCombo();
        }
        ImGui.BeginDisabled(!canEdit);
        if (ListRowButton("blocklist_new_button", 0, rowLayout.Icons))
        {
            _blocklistNameMode = ListNameMode.New;
            _newBlocklistName = string.Empty;
            _blocklistNameFocus = true;
        }
        if (ListRowButton("blocklist_rename_button", 1, rowLayout.Icons))
        {
            _blocklistNameMode = ListNameMode.Rename;
            _renameBlocklistId = _selectedBlocklistId;
            _renameBlocklistName = selected.Name;
            _blocklistNameFocus = true;
        }
        ImGui.EndDisabled();
        if (ListRowButton("blocklist_duplicate_button", 2, rowLayout.Icons))
        {
            var id = Guid.NewGuid().ToString("N");
            if (_config.TryCreateAutoListBlocklist(id, GetUniqueBlocklistName($"{selected.Name} (copy)"), selected.ItemKeys))
            {
                _selectedBlocklistId = id;
                SaveConfig();
            }
        }
        ImGui.BeginDisabled(!canEdit);
        if (ListRowButton("blocklist_delete_button", 3, rowLayout.Icons)) ImGui.OpenPopup("Delete item blocklist?");
        ImGui.EndDisabled();
        if (ImGui.BeginPopupModal("Delete item blocklist?", ImGuiWindowFlags.AlwaysAutoResize))
        {
            var consumers = GetCharactersAssignedTo(_selectedBlocklistId).Count();
            ImGui.TextWrapped($"Delete '{selected.Name}' ({CountItems(selected.ItemKeys):N0} items)? It is assigned to {consumers} character(s); their affected items may become eligible for auto-listing.");
            if (!_plugin.CanEditAutoListBlocklists) ImGui.TextColored(RrTheme.Current.Bad, "Stop automation before deleting a list.");
            if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();
            ImGui.SameLine();
            ImGui.BeginDisabled(!_plugin.CanEditAutoListBlocklists);
            if (RrUi.DangerButton("Delete list"))
            {
                _config.AutoListBlocklists.Remove(_selectedBlocklistId);
                foreach (var settings in _config.Characters.Values) settings?.AutoListBlocklistIds?.Remove(_selectedBlocklistId);
                _selectedBlocklistId = string.Empty;
                _blocklistNameMode = ListNameMode.None;
                SaveConfig();
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndDisabled();
            ImGui.EndPopup();
        }

        if (_blocklistNameMode == ListNameMode.New)
        {
            var name = DrawInlineListNameEditor("blocklist_new", ref _blocklistNameMode, ref _newBlocklistName, ref _blocklistNameFocus,
                "New list name", "Create");
            if (name is not null && canEdit && TryCreateBlocklist(name))
                _blocklistNameMode = ListNameMode.None;
        }
        else if (_blocklistNameMode == ListNameMode.Rename)
        {
            var name = DrawInlineListNameEditor("blocklist_rename", ref _blocklistNameMode, ref _renameBlocklistName, ref _blocklistNameFocus,
                selected.Name, "Apply");
            if (name is not null && canEdit)
            {
                if (_config.TryRenameAutoListBlocklist(_selectedBlocklistId, name))
                {
                    SaveConfig();
                    _renameBlocklistName = string.Empty;
                    _blocklistNameMode = ListNameMode.None;
                }
                else Plugin.Log.Warning("[RR][Blocklists] List name is empty or already used.");
            }
        }

        var itemCount = selected.ItemKeys.Select(key => (uint)(key >> 1)).Distinct().Count();
        DrawListCountPills(itemCount, selected.ItemKeys.Count, GetCharactersAssignedTo(_selectedBlocklistId).Count());

        var (rowLeft, rowWidth, buttonWidth) = GetListDropdownRow();
        DrawBlocklistAddItems(selected, buttonWidth, rowLeft, rowWidth);
        ImGui.SameLine();
        DrawBlocklistSavedItems(selected, buttonWidth, rowLeft, rowWidth);
        RrUi.EndCard();
    }

    private bool TryCreateBlocklist(string name)
    {
        var id = Guid.NewGuid().ToString("N");
        if (!_config.TryCreateAutoListBlocklist(id, name))
        {
            Plugin.Log.Warning("[RR][Blocklists] List name is empty or already used.");
            return false;
        }

        _selectedBlocklistId = id;
        _newBlocklistName = string.Empty;
        SaveConfig();
        return true;
    }

    private void DrawBlocklistAddItems(Configuration.AutoListBlocklist list, float buttonWidth, float popupLeft, float popupWidth)
    {
        var categories = _blocklistCatalog!.Categories;
        if (!_blocklistCategoriesInitialized)
        {
            _blocklistCategories.UnionWith(categories);
            _blocklistCategoriesInitialized = true;
        }
        if (!BeginListDropdown("##blocklist_add_items", "+ Add Items", buttonWidth, popupLeft, popupWidth)) return;

        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        ImGui.InputTextWithHint("##blocklist_search", "Search item name or ID", ref _blocklistSearch, 100);
        var activeFilters = CountActiveFilters(_blocklistCategories.Count, categories.Count, _blocklistItemType,
            _blocklistRarities.Count, _blocklistMinItemLevel, _blocklistMaxItemLevel);
        if (RrUi.ButtonWithPill("##blocklist_filters_toggle", _blocklistFiltersOpen ? "Filters ▲" : "Filters ▼",
                activeFilters > 0 ? $"{activeFilters} active" : null))
            _blocklistFiltersOpen = !_blocklistFiltersOpen;
        ImGui.SameLine();
        RrUi.Toggle("Show blocked only##blocklist_only", ref _blocklistOnly);
        if (_blocklistFiltersOpen)
        {
            RrUi.BeginCard("blocklist_add_filters");
            ImGui.SetNextItemWidth(BlocklistInputWidth);
            if (ImGui.BeginCombo("Categories##blocklist_categories", _blocklistCategories.Count == categories.Count ? "All categories" : $"{_blocklistCategories.Count} categories"))
            {
                if (ImGui.SmallButton("All")) { _blocklistCategories.Clear(); _blocklistCategories.UnionWith(categories); }
                ImGui.SameLine();
                if (ImGui.SmallButton("None")) _blocklistCategories.Clear();
                foreach (var category in categories)
                {
                    var included = _blocklistCategories.Contains(category);
                    if (ImGui.Checkbox(category, ref included))
                    {
                        if (included) _blocklistCategories.Add(category); else _blocklistCategories.Remove(category);
                    }
                }
                ImGui.EndCombo();
            }
            var itemType = _blocklistItemType switch { 1 => "Gear", 2 => "Non-gear", _ => "All types" };
            ImGui.SetNextItemWidth(BlocklistInputWidth);
            if (ImGui.BeginCombo("Item type", itemType))
            {
                if (ImGui.Selectable("All types", _blocklistItemType == 0)) _blocklistItemType = 0;
                if (ImGui.Selectable("Gear", _blocklistItemType == 1)) _blocklistItemType = 1;
                if (ImGui.Selectable("Non-gear", _blocklistItemType == 2)) _blocklistItemType = 2;
                ImGui.EndCombo();
            }
            ImGui.SetNextItemWidth(BlocklistInputWidth);
            if (ImGui.BeginCombo("Rarity", _blocklistRarities.Count == 0 ? "Any" : $"{_blocklistRarities.Count} selected"))
            {
                if (ImGui.SmallButton("Any")) _blocklistRarities.Clear();
                for (byte rarity = 1; rarity <= 5; rarity++)
                {
                    var chosen = _blocklistRarities.Contains(rarity);
                    var label = rarity switch { 1 => "White", 2 => "Green", 3 => "Blue", 4 => "Purple", _ => "Orange" };
                    if (ImGui.Checkbox($"{label} ({rarity})", ref chosen))
                    {
                        if (chosen) _blocklistRarities.Add(rarity); else _blocklistRarities.Remove(rarity);
                    }
                }
                ImGui.EndCombo();
            }
            DrawItemLevelRange("blocklist_ilvl", ref _blocklistMinItemLevel, ref _blocklistMaxItemLevel, BlocklistInputWidth);
            if (ImGui.Button("Reset filters##blocklist"))
            {
                _blocklistCategories.Clear(); _blocklistCategories.UnionWith(categories);
                _blocklistItemType = 0; _blocklistRarities.Clear();
                _blocklistMinItemLevel = 0; _blocklistMaxItemLevel = 999;
            }
            RrUi.EndCard();
        }

        var items = GetFilteredBlocklistItems(list).ToList();
        var filterSnapshot = string.Join("|", _selectedBlocklistId, _blocklistSearch, _blocklistItemType, _blocklistHqOnly, _blocklistNqOnly,
            _blocklistOnly, _blocklistMinItemLevel, _blocklistMaxItemLevel,
            string.Join(",", _blocklistCategories.OrderBy(value => value, StringComparer.OrdinalIgnoreCase)),
            string.Join(",", _blocklistRarities.OrderBy(value => value)));
        if (!string.Equals(filterSnapshot, _blocklistFilterSnapshot, StringComparison.Ordinal))
        {
            _blocklistFilterSnapshot = filterSnapshot;
            _blocklistPage = 0;
        }
        var targets = GetBlocklistTargets(items.Select(item => item.Id), _blocklistHqOnly, _blocklistNqOnly).ToList();
        var toBlock = targets.Where(target => !list.ItemKeys.Contains(Configuration.MakeSellKey(target.ItemId, target.Hq))).ToList();
        var toUnblock = targets.Where(target => list.ItemKeys.Contains(Configuration.MakeSellKey(target.ItemId, target.Hq))).ToList();
        var theme = RrTheme.Current;
        RrUi.Pill($"{items.Count:N0} matching", theme.Dim);
        ImGui.SameLine();
        RrUi.Pill($"{toUnblock.Select(target => target.ItemId).Distinct().Count():N0} blocked", theme.Warn);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Block quality:"); ImGui.SameLine();
        DrawQualitySegment("blocklist_quality", ref _blocklistHqOnly, ref _blocklistNqOnly);
        var affected = GetCharactersAssignedTo(_selectedBlocklistId).ToArray();
        var blockLabel = $"Block filtered ({toBlock.Count})";
        RrUi.SameLineIfFits(RrUi.ButtonWidth(blockLabel));
        ImGui.BeginDisabled(!_plugin.CanEditAutoListBlocklists || toBlock.Count == 0);
        if (RrUi.TintButton(blockLabel, theme.Warn)) RequestBlocklistMutation(toBlock, true, affected);
        ImGui.EndDisabled();
        var unblockLabel = $"Unblock filtered ({toUnblock.Count})";
        RrUi.SameLineIfFits(RrUi.ButtonWidth(unblockLabel));
        ImGui.BeginDisabled(!_plugin.CanEditAutoListBlocklists || toUnblock.Count == 0);
        if (ImGui.Button(unblockLabel)) RequestBlocklistMutation(toUnblock, false, affected);
        ImGui.EndDisabled();
        var pageCount = Math.Max(1, (items.Count + BlocklistPageSize - 1) / BlocklistPageSize);
        RrUi.Pager("blocklist_add_pager", ref _blocklistPage, pageCount);

        var height = Math.Max(160f, ImGui.GetContentRegionAvail().Y - 12f * ImGuiHelpers.GlobalScale);
        if (ImGui.BeginTable("##blocklist_add_table", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable, new System.Numerics.Vector2(0, height)))
        {
            ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthFixed, 78f * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Category", ImGuiTableColumnFlags.WidthFixed, 125f * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupColumn("In list", ImGuiTableColumnFlags.WidthFixed, 80f * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupScrollFreeze(0, 1); RrUi.HeadersRow();
            foreach (var item in items.Skip(_blocklistPage * BlocklistPageSize).Take(BlocklistPageSize))
            {
                var itemTargets = GetBlocklistTargets(item, _blocklistHqOnly, _blocklistNqOnly).ToList();
                var blocked = itemTargets.Count(target => list.ItemKeys.Contains(Configuration.MakeSellKey(target.ItemId, target.Hq)));
                var allBlocked = itemTargets.Count > 0 && blocked == itemTargets.Count;
                var mixed = blocked > 0 && blocked < itemTargets.Count;
                ImGui.TableNextRow(); ImGui.PushID((int)item.Id);
                ImGui.TableSetColumnIndex(0);
                var action = mixed ? "Mixed" : allBlocked ? "Unblock" : "Block";
                var actionColor = mixed || allBlocked ? theme.Dim : theme.Warn;
                if (RrUi.TintButton($"{action}##block_add", actionColor,
                        new System.Numerics.Vector2(ImGui.GetContentRegionAvail().X, 0f), mixed ? theme.Gold : null))
                {
                    var add = mixed || !allBlocked;
                    var mutation = itemTargets.Where(target => list.ItemKeys.Contains(Configuration.MakeSellKey(target.ItemId, target.Hq)) != add).ToList();
                    RequestBlocklistMutation(mutation, add, affected);
                }
                if (ImGui.IsItemHovered()) TooltipHelper.Show(_config, mixed ? "Mixed NQ/HQ state; click to block missing qualities." : $"Click to {(allBlocked ? "unblock" : "block")} selected qualities.");
                ImGui.TableSetColumnIndex(1);
                ImGui.AlignTextToFramePadding();
                if (ImGui.Selectable($"{item.Name}##item", false, ImGuiSelectableFlags.DontClosePopups))
                {
                    var add = mixed || !allBlocked;
                    var mutation = itemTargets.Where(target => list.ItemKeys.Contains(Configuration.MakeSellKey(target.ItemId, target.Hq)) != add).ToList();
                    RequestBlocklistMutation(mutation, add, affected);
                }
                if (ImGui.IsItemHovered()) RrUi.InfoTooltip($"{item.Name} (#{item.Id})");
                ImGui.TableSetColumnIndex(2); ImGui.AlignTextToFramePadding(); ImGui.TextUnformatted(item.Category);
                ImGui.TableSetColumnIndex(3);
                RrUi.QualityPills(list.ItemKeys.Contains(Configuration.MakeSellKey(item.Id, false)),
                    list.ItemKeys.Contains(Configuration.MakeSellKey(item.Id, true)), theme.Warn);
                ImGui.PopID();
            }
            ImGui.EndTable();
        }
        ImGui.EndPopup();
    }

    private void DrawBlocklistSavedItems(Configuration.AutoListBlocklist list, float buttonWidth, float popupLeft, float popupWidth)
    {
        var catalog = _blocklistCatalog!.Items.ToDictionary(item => item.Id);
        var allSaved = list.ItemKeys.Select(key => (Key: key, ItemId: (uint)(key >> 1)))
            .Where(entry => catalog.ContainsKey(entry.ItemId)).Select(entry => entry.ItemId).Distinct()
            .Select(id => catalog[id]).OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id).ToList();
        if (!BeginListDropdown("##blocklist_saved_items_combo", "Saved Items", buttonWidth, popupLeft, popupWidth,
                $"{allSaved.Count:N0}", RrTheme.Current.Gold)) return;
        var theme = RrTheme.Current;
        var searchBefore = _blocklistSavedSearch;
        ImGui.SetNextItemWidth(BlocklistInputWidth);
        ImGui.InputTextWithHint("##blocklist_saved_search", "Search saved items", ref _blocklistSavedSearch, 100);
        if (!string.Equals(searchBefore, _blocklistSavedSearch, StringComparison.Ordinal)) _blocklistSavedPage = 0;
        var saved = allSaved.Where(item => MatchesSavedSearch(item, _blocklistSavedSearch)).ToList();
        var pageCount = Math.Max(1, (saved.Count + BlocklistPageSize - 1) / BlocklistPageSize);
        RrUi.Pager("blocklist_saved_pager", ref _blocklistSavedPage, pageCount);
        var height = Math.Max(120f, ImGui.GetContentRegionAvail().Y - 12f * ImGuiHelpers.GlobalScale);
        if (ImGui.BeginTable("##blocklist_saved_items", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable, new System.Numerics.Vector2(0, height)))
        {
            ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Category", ImGuiTableColumnFlags.WidthFixed, 140f * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupColumn("Quality", ImGuiTableColumnFlags.WidthFixed, 80f * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupColumn("##remove", ImGuiTableColumnFlags.WidthFixed, TrashButtonWidth());
            ImGui.TableSetupScrollFreeze(0, 1); RrUi.HeadersRow();
            foreach (var item in saved.Skip(_blocklistSavedPage * BlocklistPageSize).Take(BlocklistPageSize))
            {
                ImGui.TableNextRow(); ImGui.PushID($"saved-{item.Id}");
                ImGui.TableSetColumnIndex(0); ImGui.AlignTextToFramePadding(); ImGui.TextUnformatted(item.Name);
                ImGui.TableSetColumnIndex(1); ImGui.AlignTextToFramePadding(); ImGui.TextUnformatted(item.Category);
                ImGui.TableSetColumnIndex(2);
                RrUi.QualityPills(list.ItemKeys.Contains(Configuration.MakeSellKey(item.Id, false)),
                    list.ItemKeys.Contains(Configuration.MakeSellKey(item.Id, true)), theme.Warn);
                ImGui.TableSetColumnIndex(3);
                ImGui.BeginDisabled(!_plugin.CanEditAutoListBlocklists);
                if (TrashButton("remove_saved"))
                {
                    list.ItemKeys.Remove(Configuration.MakeSellKey(item.Id, false));
                    list.ItemKeys.Remove(Configuration.MakeSellKey(item.Id, true));
                    SaveConfig();
                }
                ImGui.EndDisabled(); ImGui.PopID();
            }
            ImGui.EndTable();
        }
        var knownIds = catalog.Keys.ToHashSet();
        var unresolved = list.ItemKeys.Where(key => !knownIds.Contains((uint)(key >> 1))).ToList();
        if (unresolved.Count > 0)
            DrawUnresolvedEntriesCard("blocklist_unresolved", unresolved, !_plugin.CanEditAutoListBlocklists,
                key => { list.ItemKeys.Remove(key); SaveConfig(); });
        ImGui.EndPopup();
    }

    /// <summary>Warning-coloured card listing saved entries whose item no longer resolves.</summary>
    private static void DrawUnresolvedEntriesCard(string id, IReadOnlyList<ulong> keys, bool locked, Action<ulong> remove)
    {
        RrUi.BeginCard(id);
        ImGui.PushStyleColor(ImGuiCol.Text, RrTheme.Current.Warn);
        var open = ImGui.CollapsingHeader($"Unresolved saved entries ({keys.Count})##{id}");
        ImGui.PopStyleColor();
        if (open)
        {
            ulong? removeKey = null;
            foreach (var key in keys)
            {
                ImGui.PushID($"{id}-{key}");
                ImGui.AlignTextToFramePadding();
                ImGui.BulletText($"Unknown item #{(uint)(key >> 1)} ({((key & 1UL) != 0 ? "HQ" : "NQ")})");
                ImGui.SameLine(); ImGui.BeginDisabled(locked);
                if (TrashButton("remove_unresolved")) removeKey = key;
                ImGui.EndDisabled(); ImGui.PopID();
            }
            if (removeKey is { } chosen) remove(chosen);
        }
        RrUi.EndCard();
    }

    private void DrawVendorItemEditor(Configuration.VendorAllowlist list)
    {
        var (rowLeft, rowWidth, buttonWidth) = GetListDropdownRow();
        if (BeginListDropdown("##vendor_add_items", "+ Add Items", buttonWidth, rowLeft, rowWidth, preferBelow: true))
        {
            DrawVendorAddItemsPopup(list);
            ImGui.EndPopup();
        }
        ImGui.SameLine();
        DrawVendorSavedItems(list, buttonWidth, rowLeft, rowWidth);
    }

    private void DrawVendorAddItemsPopup(Configuration.VendorAllowlist list)
    {
        var categories = _vendorCatalog!.Categories;
        if (!_vendorCategoriesInitialized)
        {
            _vendorCategories.UnionWith(categories);
            _vendorCategoriesInitialized = true;
        }
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        ImGui.InputTextWithHint("##vendor_search", "Search item name or ID", ref _vendorSearch, 100);
        var activeFilters = CountActiveFilters(_vendorCategories.Count, categories.Count, _vendorItemType,
            _vendorRarities.Count, _vendorMinItemLevel, _vendorMaxItemLevel);
        if (RrUi.ButtonWithPill("##vendor_filters_toggle", _vendorFiltersOpen ? "Filters ▲" : "Filters ▼",
                activeFilters > 0 ? $"{activeFilters} active" : null))
            _vendorFiltersOpen = !_vendorFiltersOpen;
        ImGui.SameLine();
        RrUi.Toggle("Show allowed only##vendor_allowed_only", ref _vendorAllowedOnly);
        if (_vendorFiltersOpen)
        {
            RrUi.BeginCard("vendor_add_filters");
            ImGui.SetNextItemWidth(VendorInputWidth);
            if (ImGui.BeginCombo("Categories##vendor_categories", _vendorCategories.Count == categories.Count ? "All categories" : $"{_vendorCategories.Count} categories"))
            {
                if (ImGui.SmallButton("All")) { _vendorCategories.Clear(); _vendorCategories.UnionWith(categories); }
                ImGui.SameLine(); if (ImGui.SmallButton("None")) _vendorCategories.Clear();
                foreach (var category in categories)
                {
                    var included = _vendorCategories.Contains(category);
                    if (ImGui.Checkbox(category, ref included))
                    {
                        if (included) _vendorCategories.Add(category); else _vendorCategories.Remove(category);
                    }
                }
                ImGui.EndCombo();
            }
            var itemType = _vendorItemType switch { 1 => "Gear", 2 => "Non-gear", _ => "All types" };
            ImGui.SetNextItemWidth(VendorInputWidth);
            if (ImGui.BeginCombo("Item type", itemType))
            {
                if (ImGui.Selectable("All types", _vendorItemType == 0)) _vendorItemType = 0;
                if (ImGui.Selectable("Gear", _vendorItemType == 1)) _vendorItemType = 1;
                if (ImGui.Selectable("Non-gear", _vendorItemType == 2)) _vendorItemType = 2;
                ImGui.EndCombo();
            }
            ImGui.SetNextItemWidth(VendorInputWidth);
            if (ImGui.BeginCombo("Rarity", _vendorRarities.Count == 0 ? "Any" : $"{_vendorRarities.Count} selected"))
            {
                if (ImGui.SmallButton("Any")) _vendorRarities.Clear();
                for (byte rarity = 1; rarity <= 5; rarity++)
                {
                    var chosen = _vendorRarities.Contains(rarity);
                    var label = rarity switch { 1 => "White", 2 => "Green", 3 => "Blue", 4 => "Purple", _ => "Orange" };
                    if (ImGui.Checkbox($"{label} ({rarity})", ref chosen))
                    {
                        if (chosen) _vendorRarities.Add(rarity); else _vendorRarities.Remove(rarity);
                    }
                }
                ImGui.EndCombo();
            }
            DrawItemLevelRange("vendor_ilvl", ref _vendorMinItemLevel, ref _vendorMaxItemLevel, VendorInputWidth);
            if (ImGui.Button("Reset filters##vendor"))
            {
                _vendorCategories.Clear(); _vendorCategories.UnionWith(categories);
                _vendorItemType = 0; _vendorRarities.Clear();
                _vendorMinItemLevel = 0; _vendorMaxItemLevel = 999;
            }
            RrUi.EndCard();
        }

        var items = GetFilteredVendorItems(list).ToList();
        var snapshot = string.Join("|", _vendorSelectedListId, _vendorSearch, _vendorItemType, _vendorHqOnly, _vendorNqOnly,
            _vendorAllowedOnly, _vendorMinItemLevel, _vendorMaxItemLevel,
            string.Join(",", _vendorCategories.OrderBy(value => value, StringComparer.OrdinalIgnoreCase)),
            string.Join(",", _vendorRarities.OrderBy(value => value)));
        if (!string.Equals(snapshot, _vendorFilterSnapshot, StringComparison.Ordinal))
        {
            _vendorFilterSnapshot = snapshot;
            _vendorPage = 0;
        }
        var targets = GetVendorTargets(items.Select(item => item.Id)).ToList();
        var toAllow = targets.Where(target => !list.ItemKeys.Contains(Configuration.MakeSellKey(target.ItemId, target.Hq))).ToList();
        var toRemove = targets.Where(target => list.ItemKeys.Contains(Configuration.MakeSellKey(target.ItemId, target.Hq))).ToList();
        var theme = RrTheme.Current;
        RrUi.Pill($"{items.Count:N0} matching eligible", theme.Dim);
        ImGui.SameLine();
        RrUi.Pill($"{toRemove.Select(target => target.ItemId).Distinct().Count():N0} allowed", theme.Jade);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Allow quality:"); ImGui.SameLine();
        DrawQualitySegment("vendor_quality", ref _vendorHqOnly, ref _vendorNqOnly);
        var allowLabel = $"Allow filtered ({toAllow.Count})";
        RrUi.SameLineIfFits(RrUi.ButtonWidth(allowLabel));
        if (RrUi.TintButton(allowLabel, theme.Jade))
        {
            _config.SetVendorAllowlistKeys(_vendorSelectedListId, toAllow.Select(target => Configuration.MakeSellKey(target.ItemId, target.Hq)), true);
            _config.Save();
        }
        var removeLabel = $"Remove filtered ({toRemove.Count})";
        RrUi.SameLineIfFits(RrUi.ButtonWidth(removeLabel));
        if (ImGui.Button(removeLabel))
        {
            _config.SetVendorAllowlistKeys(_vendorSelectedListId, toRemove.Select(target => Configuration.MakeSellKey(target.ItemId, target.Hq)), false);
            _config.Save();
        }
        RrUi.SameLineIfFits(RrUi.ButtonWidth("Allow all eligible"));
        if (ImGui.Button("Allow all eligible"))
        {
            _vendorPendingAllowAllListId = _vendorSelectedListId;
            _vendorPendingAllowAllKeys = _vendorCatalog!.Items.Where(item => item.NpcSalePrice > 0)
                .SelectMany(item => item.CanBeHq
                    ? new[] { Configuration.MakeSellKey(item.Id, false), Configuration.MakeSellKey(item.Id, true) }
                    : new[] { Configuration.MakeSellKey(item.Id, false) })
                .Distinct().ToArray();
            ImGui.OpenPopup("Confirm broad vendor allowlist");
        }
        if (ImGui.BeginPopupModal("Confirm broad vendor allowlist", ImGuiWindowFlags.AlwaysAutoResize))
        {
            var additionKeys = _vendorPendingAllowAllKeys.Where(key => _config.VendorAllowlists.TryGetValue(_vendorPendingAllowAllListId, out var target) && !target.ItemKeys.Contains(key)).ToList();
            ImGui.TextWrapped($"Add {CountItems(additionKeys):N0} items ({additionKeys.Count:N0} NQ/HQ) to '{_config.VendorAllowlists.GetValueOrDefault(_vendorPendingAllowAllListId)?.Name}' from the current eligible catalog? New items are not auto-allowed. RR protections and threshold still apply; preview does not sell.");
            if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();
            ImGui.SameLine();
            if (RrUi.TintButton("Add items", RrTheme.Current.Warn))
            {
                if (_config.VendorAllowlists.TryGetValue(_vendorPendingAllowAllListId, out var target))
                {
                    _config.SetVendorAllowlistKeys(_vendorPendingAllowAllListId, _vendorPendingAllowAllKeys, true);
                    _config.Save();
                }
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }
        var pageCount = Math.Max(1, (items.Count + VendorPageSize - 1) / VendorPageSize);
        RrUi.Pager("vendor_add_pager", ref _vendorPage, pageCount);
        var tableHeight = Math.Max(150f, ImGui.GetContentRegionAvail().Y - 12f * ImGuiHelpers.GlobalScale);
        if (ImGui.BeginTable("##vendor_add_table", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable, new System.Numerics.Vector2(0, tableHeight)))
        {
            ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthFixed, 78f * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Category", ImGuiTableColumnFlags.WidthFixed, 125f * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupColumn("In list", ImGuiTableColumnFlags.WidthFixed, 80f * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupScrollFreeze(0, 1); RrUi.HeadersRow();
            foreach (var item in items.Skip(_vendorPage * VendorPageSize).Take(VendorPageSize))
            {
                var itemTargets = GetVendorTargets(item).ToList();
                var membershipCount = itemTargets.Count(target => list.ItemKeys.Contains(Configuration.MakeSellKey(target.ItemId, target.Hq)));
                var all = itemTargets.Count > 0 && membershipCount == itemTargets.Count;
                var mixed = membershipCount > 0 && membershipCount < itemTargets.Count;
                ImGui.TableNextRow(); ImGui.PushID((int)item.Id);
                ImGui.TableSetColumnIndex(0);
                var action = mixed ? "Mixed" : all ? "Remove" : "Add";
                var actionColor = mixed || all ? theme.Dim : theme.Jade;
                if (RrUi.TintButton($"{action}##vendor_add", actionColor,
                        new System.Numerics.Vector2(ImGui.GetContentRegionAvail().X, 0f), mixed ? theme.Gold : null))
                {
                    var allow = mixed || !all;
                    foreach (var target in itemTargets)
                    {
                        var key = Configuration.MakeSellKey(target.ItemId, target.Hq);
                        if (allow) list.ItemKeys.Add(key); else list.ItemKeys.Remove(key);
                    }
                    _config.Save();
                }
                if (ImGui.IsItemHovered() && mixed) TooltipHelper.Show(_config, "Mixed NQ/HQ state; click to allow the missing selected quality.");
                ImGui.TableSetColumnIndex(1);
                ImGui.AlignTextToFramePadding();
                if (ImGui.Selectable($"{item.Name}##vendor_item", false, ImGuiSelectableFlags.DontClosePopups))
                {
                    var allow = mixed || !all;
                    foreach (var target in itemTargets)
                    {
                        var key = Configuration.MakeSellKey(target.ItemId, target.Hq);
                        if (allow) list.ItemKeys.Add(key); else list.ItemKeys.Remove(key);
                    }
                    _config.Save();
                }
                if (ImGui.IsItemHovered()) RrUi.InfoTooltip($"{item.Name} (#{item.Id}) • NPC sale {item.NpcSalePrice:N0} gil");
                ImGui.TableSetColumnIndex(2); ImGui.AlignTextToFramePadding(); ImGui.TextUnformatted(item.Category);
                ImGui.TableSetColumnIndex(3);
                RrUi.QualityPills(list.ItemKeys.Contains(Configuration.MakeSellKey(item.Id, false)),
                    item.CanBeHq && list.ItemKeys.Contains(Configuration.MakeSellKey(item.Id, true)), theme.Jade);
                ImGui.PopID();
            }
            ImGui.EndTable();
        }
    }

    private void DrawVendorSavedItems(Configuration.VendorAllowlist list, float buttonWidth, float popupLeft, float popupWidth)
    {
        var catalog = _vendorCatalog!.Items.Where(item => item.NpcSalePrice > 0).ToDictionary(item => item.Id);
        var allSaved = list.ItemKeys.Select(key => (uint)(key >> 1)).Where(catalog.ContainsKey).Distinct()
            .Select(id => catalog[id]).OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id).ToList();
        if (!BeginListDropdown("##vendor_saved_items_combo", "Saved Items", buttonWidth, popupLeft, popupWidth,
                $"{allSaved.Count:N0}", RrTheme.Current.Gold, preferBelow: true)) return;
        var theme = RrTheme.Current;
        var searchBefore = _vendorSavedSearch;
        ImGui.SetNextItemWidth(VendorInputWidth);
        ImGui.InputTextWithHint("##vendor_saved_search", "Search saved items", ref _vendorSavedSearch, 100);
        if (!string.Equals(searchBefore, _vendorSavedSearch, StringComparison.Ordinal)) _vendorSavedPage = 0;
        var saved = allSaved.Where(item => MatchesSavedSearch(item, _vendorSavedSearch)).ToList();
        var pageCount = Math.Max(1, (saved.Count + VendorPageSize - 1) / VendorPageSize);
        RrUi.Pager("vendor_saved_pager", ref _vendorSavedPage, pageCount);
        var height = Math.Max(120f, ImGui.GetContentRegionAvail().Y - 12f * ImGuiHelpers.GlobalScale);
        if (ImGui.BeginTable("##vendor_saved_table", 5, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable, new System.Numerics.Vector2(0, height)))
        {
            ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Category", ImGuiTableColumnFlags.WidthFixed, 120f * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupColumn("Quality", ImGuiTableColumnFlags.WidthFixed, 80f * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupColumn("NPC value", ImGuiTableColumnFlags.WidthFixed, 75f * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupColumn("##remove", ImGuiTableColumnFlags.WidthFixed, TrashButtonWidth());
            ImGui.TableSetupScrollFreeze(0, 1); RrUi.HeadersRow();
            foreach (var item in saved.Skip(_vendorSavedPage * VendorPageSize).Take(VendorPageSize))
            {
                ImGui.TableNextRow(); ImGui.PushID($"vendor-saved-{item.Id}");
                ImGui.TableSetColumnIndex(0); ImGui.AlignTextToFramePadding(); ImGui.TextUnformatted(item.Name);
                ImGui.TableSetColumnIndex(1); ImGui.AlignTextToFramePadding(); ImGui.TextUnformatted(item.Category);
                ImGui.TableSetColumnIndex(2);
                RrUi.QualityPills(list.ItemKeys.Contains(Configuration.MakeSellKey(item.Id, false)),
                    item.CanBeHq && list.ItemKeys.Contains(Configuration.MakeSellKey(item.Id, true)), theme.Jade);
                ImGui.TableSetColumnIndex(3); ImGui.AlignTextToFramePadding(); ImGui.TextUnformatted(item.NpcSalePrice.ToString("N0"));
                ImGui.TableSetColumnIndex(4);
                if (TrashButton("remove_vendor_saved"))
                {
                    list.ItemKeys.Remove(Configuration.MakeSellKey(item.Id, false));
                    list.ItemKeys.Remove(Configuration.MakeSellKey(item.Id, true));
                    _config.Save();
                }
                ImGui.PopID();
            }
            ImGui.EndTable();
        }
        var known = catalog.Keys.ToHashSet();
        var unresolved = list.ItemKeys.Where(key => !known.Contains((uint)(key >> 1))).ToList();
        if (unresolved.Count > 0)
            DrawUnresolvedEntriesCard("vendor_unresolved", unresolved, locked: false,
                key => { list.ItemKeys.Remove(key); _config.Save(); });
        ImGui.EndPopup();
    }
}
