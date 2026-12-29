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
    private static float VendorInputWidth => 220f * ImGuiHelpers.GlobalScale;
    private const int VendorPageSize = 200;
    private ItemBlocklistCatalog? _vendorCatalog;
    private Dictionary<uint, ItemBlocklistCatalog.Entry>? _vendorItemsById;
    private readonly HashSet<string> _vendorCategories = new(StringComparer.OrdinalIgnoreCase);
    private string _vendorListName = string.Empty;
    private string _vendorRenameName = string.Empty;
    private string _vendorRenameId = string.Empty;
    private string _vendorSelectedListId = string.Empty;
    private string _vendorSearch = string.Empty;
    private bool _vendorAssignmentsView;
    private bool _vendorCategoriesInitialized;
    private bool _vendorFiltersOpen;
    private bool _vendorAllowedOnly;
    private bool _vendorHqOnly;
    private bool _vendorNqOnly;
    private int _vendorItemType;
    private readonly HashSet<byte> _vendorRarities = new();
    private int _vendorMinItemLevel;
    private int _vendorMaxItemLevel = 999;
    private int _vendorPage;
    private string _vendorFilterSnapshot = string.Empty;
    private ulong _vendorSelectedCharacter;
    private bool _showVendorSkipped;

    private readonly record struct VendorTarget(uint ItemId, bool Hq);

    private void DrawVendorPreviewTab()
    {
        _vendorCatalog ??= new ItemBlocklistCatalog();
        _config.VendorAllowlists ??= new(StringComparer.OrdinalIgnoreCase);
        if (_vendorSelectedCharacter == 0) _vendorSelectedCharacter = _plugin.CurrentCharacterId;

        RrUi.BeginCard("vendor_top", FontAwesomeIcon.Store, "Quick Vendor");
        DrawTemporaryVendorQueue();
        ImGui.TextDisabled("Queued items sell on the next RR retainer run.");
        RrUi.EndCard();

        var view = _vendorAssignmentsView ? 1 : 0;
        if (RrUi.Segmented("vendor_view", ListViewLabels, ref view))
            _vendorAssignmentsView = view == 1;
        ImGui.Spacing();

        if (_vendorAssignmentsView) DrawVendorAssignments();
        else DrawVendorListEditor();
    }

    private ListNameMode _vendorNameMode;
    private bool _vendorNameFocus;

    private const string VendorAutoSellTooltip =
        "When enabled, applying a vendor item list to this\n" +
        "character while it is active refreshes its preview and\n" +
        "may start selling eligible whole stacks to the\n" +
        "currently open retainer.\n\n" +
        "Manually refreshing the preview never sells.\n\n" +
        "Sales are irreversible. Retainer Repricer protections\n" +
        "and fresh price checks apply; AutoRetainer's Protect\n" +
        "List is not honored.";

    internal void OpenVendorListsForCharacter(ulong cid)
    {
        _vendorSelectedCharacter = cid;
        _vendorAssignmentsView = true;
        _pendingTabFocus = ConfigTabFocus.VendorItemList;
        IsOpen = true;
    }

    private bool TryCreateVendorList(string name)
    {
        var id = Guid.NewGuid().ToString("N");
        if (!_config.TryCreateVendorAllowlist(id, name))
            return false;

        _vendorSelectedListId = id;
        _vendorListName = string.Empty;
        _config.Save();
        return true;
    }

    private void DrawVendorListEditor()
    {
        var lists = _config.VendorAllowlists.OrderBy(pair => pair.Value.Name, StringComparer.OrdinalIgnoreCase).ToList();
        RrUi.BeginCard("vendor_lists", FontAwesomeIcon.ListUl, "Lists");

        if (lists.Count == 0)
        {
            ImGui.TextDisabled("No vendor allowlists yet. Create one to start.");
            var noneMode = ListNameMode.New;
            var created = DrawInlineListNameEditor("vendor_new", ref noneMode, ref _vendorListName, ref _vendorNameFocus,
                "New list name", "Create", allowCancel: false);
            if (created is not null) TryCreateVendorList(created);
            RrUi.EndCard();
            DrawVendorPreviewControls();
            return;
        }

        if (string.IsNullOrEmpty(_vendorSelectedListId) || !_config.VendorAllowlists.ContainsKey(_vendorSelectedListId))
            _vendorSelectedListId = lists[0].Key;
        var selected = _config.VendorAllowlists[_vendorSelectedListId];
        var rowLayout = GetListRowLayout();
        ImGui.SetNextItemWidth(rowLayout.ComboWidth);
        if (ImGui.BeginCombo("##vendor_list", selected.Name))
        {
            foreach (var pair in lists)
                if (ImGui.Selectable($"{pair.Value.Name} ({pair.Value.ItemKeys.Count})##{pair.Key}", pair.Key == _vendorSelectedListId))
                {
                    _vendorSelectedListId = pair.Key;
                    if (_vendorNameMode == ListNameMode.Rename) _vendorNameMode = ListNameMode.None;
                }
            ImGui.EndCombo();
        }
        if (ListRowButton("vendor_new_button", 0, rowLayout.Icons))
        {
            _vendorNameMode = ListNameMode.New;
            _vendorListName = string.Empty;
            _vendorNameFocus = true;
        }
        if (ListRowButton("vendor_rename_button", 1, rowLayout.Icons))
        {
            _vendorNameMode = ListNameMode.Rename;
            _vendorRenameId = _vendorSelectedListId;
            _vendorRenameName = selected.Name;
            _vendorNameFocus = true;
        }
        if (ListRowButton("vendor_duplicate_button", 2, rowLayout.Icons))
        {
            var name = GetUniqueVendorListName($"{selected.Name} (copy)");
            var id = Guid.NewGuid().ToString("N");
            if (_config.TryCreateVendorAllowlist(id, name, selected.ItemKeys))
            {
                _vendorSelectedListId = id;
                _config.Save();
            }
        }
        if (ListRowButton("vendor_delete_button", 3, rowLayout.Icons)) ImGui.OpenPopup("Delete vendor allowlist?");
        if (ImGui.BeginPopupModal("Delete vendor allowlist?", ImGuiWindowFlags.AlwaysAutoResize))
        {
            var consumers = GetCharactersAssignedToVendorList(_vendorSelectedListId).Count();
            ImGui.TextWrapped($"Delete '{selected.Name}' ({CountItems(selected.ItemKeys):N0} items)? It is assigned to {consumers} character(s).");
            if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();
            ImGui.SameLine();
            if (RrUi.DangerButton("Delete list"))
            {
                _config.VendorAllowlists.Remove(_vendorSelectedListId);
                foreach (var settings in _config.Characters.Values) settings?.VendorAllowlistIds?.Remove(_vendorSelectedListId);
                _vendorSelectedListId = string.Empty;
                _vendorNameMode = ListNameMode.None;
                _config.Save();
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }

        if (_vendorNameMode == ListNameMode.New)
        {
            var name = DrawInlineListNameEditor("vendor_new", ref _vendorNameMode, ref _vendorListName, ref _vendorNameFocus,
                "New list name", "Create");
            if (name is not null && TryCreateVendorList(name))
                _vendorNameMode = ListNameMode.None;
        }
        else if (_vendorNameMode == ListNameMode.Rename)
        {
            var name = DrawInlineListNameEditor("vendor_rename", ref _vendorNameMode, ref _vendorRenameName, ref _vendorNameFocus,
                selected.Name, "Apply");
            if (name is not null && _config.TryRenameVendorAllowlist(_vendorSelectedListId, name))
            {
                _config.Save();
                _vendorRenameName = string.Empty;
                _vendorNameMode = ListNameMode.None;
            }
        }

        // The saved limit is never lowered here: each character is capped at run time, so a temporarily
        // lower maximum (e.g. a low-minimum character assigned for a moment) doesn't lose the typed value.
        var cap = GetVendorListThresholdCap(_vendorSelectedListId);
        var maximumAllowed = cap?.Value ?? 999_999_999;
        // Pill for the limit line, worked out first so the field can leave room for it.
        (string Text, System.Numerics.Vector4 Color, string Tooltip)? limitPill = null;
        if (selected.MaximumStackMarketValue <= 0)
            limitPill = ("Vending off", RrTheme.Current.Warn, "A limit of 0 disables vending from this list.");
        else if (cap is { } limit)
        {
            var setBy = limit.SetBy.Count == 1 ? limit.SetBy[0] : $"{limit.SetBy[0]} +{limit.SetBy.Count - 1} more";
            var why =
                $"the lowest Auto-List minimum among characters this list is assigned to with Auto-List on (set by {setBy}). " +
                "Stacks worth at least that are listed on the market board, so vendoring stops below it to avoid overlap.\n\n" +
                "This limit is shared by every assigned character; use Duplicate to give characters different limits. " +
                "Characters without Auto-List don't limit it.";
            limitPill = selected.MaximumStackMarketValue > limit.Value
                ? ($"capped at {limit.Value:N0}", RrTheme.Current.Warn,
                    $"Capped at {limit.Value:N0}: {why}\n\nYour saved limit of {selected.MaximumStackMarketValue:N0} applies again " +
                    "once no assigned character's Auto-List minimum is below it.")
                : ($"max {limit.Value:N0}", RrTheme.Current.Dim, $"Max {limit.Value:N0}: {why}");
        }

        // Match the list dropdown's right edge, but never squeeze out the label or the pill.
        const string limitLabel = "Vendor value limit (gil)";
        var style = ImGui.GetStyle();
        var reserved = style.ItemInnerSpacing.X + ImGui.CalcTextSize(limitLabel).X +
            (limitPill is { } reservedPill ? style.ItemSpacing.X + RrUi.PillSize(reservedPill.Text).X : 0f);
        var limitWidth = Math.Max(80f * ImGuiHelpers.GlobalScale, Math.Min(rowLayout.ComboWidth, RrUi.AvailableWidth() - reserved));
        var listThreshold = selected.MaximumStackMarketValue;
        ImGui.SetNextItemWidth(limitWidth);
        if (RrUi.InputNumber(limitLabel, ref listThreshold, 0, Math.Max(maximumAllowed, selected.MaximumStackMarketValue)))
        {
            selected.MaximumStackMarketValue = listThreshold;
            _config.Save();
        }
        if (ImGui.IsItemHovered())
            TooltipHelper.Show(_config,
                "Limits vending by total stack market value (unit market price × stack quantity). " +
                "0 disables vending from this list. If an item appears in multiple assigned lists, " +
                "the lowest applicable limit is used.");
        if (limitPill is { } pill)
            RrUi.RightAlignedPill(pill.Text, pill.Color, frameAligned: true, pill.Tooltip, _config);

        DrawListCountPills(
            selected.ItemKeys.Select(key => (uint)(key >> 1)).Distinct().Count(),
            selected.ItemKeys.Count,
            GetCharactersAssignedToVendorList(_vendorSelectedListId).Count());
        DrawVendorItemEditor(selected);
        RrUi.EndCard();
        DrawVendorPreviewControls(_vendorSelectedListId);
    }

    private IEnumerable<ItemBlocklistCatalog.Entry> GetFilteredVendorItems(Configuration.VendorAllowlist list)
    {
        var search = _vendorSearch.Trim();
        var numeric = uint.TryParse(search, NumberStyles.None, CultureInfo.InvariantCulture, out var id);
        return _vendorCatalog!.Items.Where(item => item.NpcSalePrice > 0 && _vendorCategories.Contains(item.Category) &&
            (_vendorItemType == 0 || (_vendorItemType == 1 ? item.IsGear : !item.IsGear)) &&
            _vendorMinItemLevel <= _vendorMaxItemLevel &&
            item.ItemLevel >= _vendorMinItemLevel && item.ItemLevel <= _vendorMaxItemLevel &&
            (_vendorRarities.Count == 0 || _vendorRarities.Contains(item.Rarity)) &&
            (search.Length == 0 || (numeric ? item.Id == id : item.Name.Contains(search, StringComparison.OrdinalIgnoreCase))) &&
            (!_vendorHqOnly || item.CanBeHq) &&
            (!_vendorAllowedOnly || (_vendorHqOnly
                ? item.CanBeHq && list.ItemKeys.Contains(Configuration.MakeSellKey(item.Id, true))
                : _vendorNqOnly ? list.ItemKeys.Contains(Configuration.MakeSellKey(item.Id, false))
                : list.ItemKeys.Contains(Configuration.MakeSellKey(item.Id, false)) || (item.CanBeHq && list.ItemKeys.Contains(Configuration.MakeSellKey(item.Id, true))))));
    }

    private IEnumerable<VendorTarget> GetVendorTargets(IEnumerable<uint> ids)
    {
        var itemsById = _vendorItemsById ??= _vendorCatalog!.Items.ToDictionary(item => item.Id);
        foreach (var id in ids)
        {
            if (itemsById.TryGetValue(id, out var item))
                foreach (var target in GetVendorTargets(item))
                    yield return target;
        }
    }

    private IEnumerable<VendorTarget> GetVendorTargets(ItemBlocklistCatalog.Entry item)
    {
        if (item.NpcSalePrice <= 0) yield break;
        if (!_vendorHqOnly) yield return new VendorTarget(item.Id, false);
        if (!_vendorNqOnly && item.CanBeHq) yield return new VendorTarget(item.Id, true);
    }

    private void DrawVendorAssignments()
    {
        var lists = _config.VendorAllowlists.OrderBy(pair => pair.Value.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var characters = _plugin.GetAutoRetainerCharacters()
            .Where(data => data.CID != 0)
            .DistinctBy(data => data.CID)
            .ToList();
        if (_config.NormalizeCharacterDisplayOrder(characters.Select(data => data.CID))) _config.Save();
        var positions = _config.CharacterDisplayOrder
            .Select((cid, index) => (cid, index))
            .ToDictionary(entry => entry.cid, entry => entry.index);
        characters = characters
            .Where(data => !_config.IsCharacterBlacklisted(data.CID))
            .OrderBy(data => positions[data.CID])
            .ToList();
        if (lists.Count == 0) { ImGui.TextDisabled("Create an allowlist first."); return; }
        RrUi.BeginCard("vendor_assign", FontAwesomeIcon.UserCheck, "Character assignments");
        if (characters.Count == 0) { ImGui.TextDisabled("No available characters. Blacklisted characters are hidden."); RrUi.EndCard(); return; }
        if (_vendorSelectedCharacter == 0 || characters.All(data => data.CID != _vendorSelectedCharacter)) _vendorSelectedCharacter = characters.FirstOrDefault()?.CID ?? 0;
        var characterName = GetCharacterDisplayName(_vendorSelectedCharacter, _config.Characters.GetValueOrDefault(_vendorSelectedCharacter));
        ImGui.SetNextItemWidth(VendorInputWidth);
        if (ImGui.BeginCombo("Character", characterName))
        {
            foreach (var data in characters)
            {
                var label = GetCharacterDisplayName(data.CID, _config.GetCharacterSettings(data.CID, data.Name, data.World));
                if (ImGui.Selectable($"{label}##{data.CID}", data.CID == _vendorSelectedCharacter)) _vendorSelectedCharacter = data.CID;
            }
            ImGui.EndCombo();
        }
        if (_vendorSelectedCharacter == 0) { RrUi.EndCard(); return; }
        var settings = _config.GetCharacterSettings(_vendorSelectedCharacter);
        // One switch per list with a right-pinned entry-count pill, matching the character dropdown.
        foreach (var pair in lists)
        {
            var assigned = settings.VendorAllowlistIds.Contains(pair.Key);
            if (RrUi.Toggle($"{pair.Value.Name}##vendor_assign-{pair.Key}", ref assigned))
            {
                if (assigned) settings.VendorAllowlistIds.Add(pair.Key); else settings.VendorAllowlistIds.Remove(pair.Key);
                _config.Save();
                if (assigned) _plugin.StartVendorPreviewForAppliedList(_vendorSelectedCharacter);
            }
            RrUi.RightAlignedPill($"{CountItems(pair.Value.ItemKeys):N0} items",
                assigned ? RrTheme.Current.Jade : RrTheme.Current.Dim, frameAligned: true);
        }
        ImGui.TextDisabled($"Effective permission: {CountItems(_config.GetEffectiveVendorAllowlist(_vendorSelectedCharacter)):N0} items.");
        RrUi.EndCard();
        DrawVendorPreviewControls();
    }

    private bool _vendorPreviewExpanded;

    /// <summary>Title-line status for the collapsed Preview card: the most urgent state wins.</summary>
    private (string Text, System.Numerics.Vector4 Color, string Tooltip)? GetVendorPreviewStatusPill()
    {
        var theme = RrTheme.Current;
        if (_plugin.VendorSaleRunning) return ("Selling…", theme.Bad, "A vendor sale is in progress.");
        if (_plugin.VendorPreviewRunning) return ("Refreshing…", theme.Dim, "The preview is refreshing.");
        if (_plugin.VendorPreviewCapturedUtc == default) return ("No preview", theme.Dim, "Refresh the preview to see candidates.");
        if (_plugin.VendorPreviewStale) return ("Stale", theme.Warn, "Refresh before relying on these results.");
        var candidates = _plugin.VendorPreviewResults.Count(result => result.IsCandidate);
        return ($"{candidates:N0} candidate{(candidates == 1 ? string.Empty : "s")}",
            candidates > 0 ? theme.Jade : theme.Dim, "Stacks eligible for NPC sale in the current preview.");
    }

    private void DrawVendorPreviewControls(string? selectedListId = null)
    {
        RrUi.BeginCard("vendor_preview");
        var status = GetVendorPreviewStatusPill();
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var autoSellOn = _config.IsVendorAutoSellEnabled(_plugin.CurrentCharacterId);
        const string autoSellText = "Auto-sell on";
        var statusWidth = status is { } pill ? RrUi.PillSize(pill.Text).X : 0f;
        var autoSellWidth = autoSellOn ? RrUi.PillSize(autoSellText).X : 0f;
        var pillsWidth = statusWidth + autoSellWidth + (statusWidth > 0f && autoSellWidth > 0f ? spacing : 0f);
        RrUi.CardToggleHeader("##vendor_preview_toggle", "Preview & vending", ref _vendorPreviewExpanded,
            pillsWidth > 0f ? pillsWidth + spacing : 0f);
        if (pillsWidth > 0f)
        {
            ImGui.SameLine();
            var x = RrUi.ContentRight() - pillsWidth;
            if (x > ImGui.GetCursorPosX()) ImGui.SetCursorPosX(x);
            if (autoSellOn)
            {
                RrUi.Pill(autoSellText, RrTheme.Current.Bad,
                    "Auto-sell is on for the current character: applying a vendor list may start an irreversible NPC sale.", _config);
                if (status is not null) ImGui.SameLine();
            }
            if (status is { } statusPill)
                RrUi.Pill(statusPill.Text, statusPill.Color, statusPill.Tooltip, _config);
        }
        if (_vendorPreviewExpanded)
            DrawVendorPreviewBody(selectedListId);
        RrUi.EndCard();
    }

    private static string HumanizeVendorReason(VendorPreviewReason reason)
        => System.Text.RegularExpressions.Regex.Replace(reason.ToString(), "(?<=[a-z])(?=[A-Z])", " ");

    private void DrawVendorPreviewBody(string? selectedListId)
    {
        var theme = RrTheme.Current;
        var candidates = _plugin.VendorPreviewResults.Where(result => result.IsCandidate).ToList();

        // Action row: refresh controls, then the irreversible sale as a danger button.
        if (ImGui.Button(_plugin.VendorPreviewRunning ? "Refreshing…" : "Refresh preview") && !_plugin.VendorPreviewRunning)
            _plugin.StartVendorPreview(selectedListId);
        ImGui.SameLine();
        ImGui.BeginDisabled(!_plugin.VendorPreviewRunning);
        if (ImGui.Button("Cancel refresh")) _plugin.CancelVendorPreview();
        ImGui.EndDisabled();
        var sellLabel = _plugin.VendorSaleRunning ? "Selling…" : $"Sell preview candidates ({candidates.Count})";
        RrUi.SameLineIfFits(RrUi.ButtonWidth(sellLabel));
        ImGui.BeginDisabled(!_plugin.CanStartVendorSale);
        if (RrUi.DangerButton($"{sellLabel}##vendor_sell"))
            ImGui.OpenPopup("Confirm vendor sale batch");
        ImGui.EndDisabled();
        if (_plugin.VendorSaleRunning)
        {
            RrUi.SameLineIfFits(RrUi.ButtonWidth("Stop selling"));
            if (ImGui.Button("Stop selling")) _plugin.StopVendorSale();
        }
        if (ImGui.BeginPopupModal("Confirm vendor sale batch", ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.TextWrapped($"Sell {candidates.Count} whole stack(s) ({candidates.Sum(result => result.Stack.Quantity)} items) to the currently open retainer? Estimated NPC proceeds: {candidates.Sum(result => result.EstimatedNpcProceeds ?? 0):N0} gil.");
            ImGui.TextWrapped("Each stack sells immediately without an in-game confirmation and cannot be recovered. Keep this character and retainer open. RR/AutoRetainer automation must be stopped. AR Protect List is not honored; RR allowlists, blocklists, Sell List protections, and fresh market checks are applied.");
            if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();
            ImGui.SameLine();
            if (RrUi.DangerButton("Sell whole stacks"))
            {
                _plugin.StartVendorSale();
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }

        if (!string.IsNullOrWhiteSpace(_plugin.VendorPreviewStatus))
            RrUi.TruncatedText(_plugin.VendorPreviewStatus);
        if (_plugin.VendorPreviewListId is { } previewListId && _config.VendorAllowlists.TryGetValue(previewListId, out var previewList))
        {
            var assignedToCurrentCharacter = _config.GetCharacterSettings(_plugin.CurrentCharacterId).VendorAllowlistIds.Contains(previewListId);
            var assignmentStatus = assignedToCurrentCharacter ? " (assigned)" : " (not assigned; preview only; apply it to enable selling)";
            RrUi.TruncatedTextDisabled($"Preview scope: list '{previewList.Name}'{assignmentStatus}.");
        }

        // Snapshot and candidate summary as pills.
        if (_plugin.VendorPreviewStale)
        {
            RrUi.Pill("Stale snapshot: refresh first", theme.Warn);
            ImGui.SameLine();
        }
        if (_plugin.VendorPreviewCapturedUtc != default)
        {
            RrUi.Pill($"Snapshot {_plugin.VendorPreviewCapturedUtc.ToLocalTime():g}", theme.Dim);
            RrUi.SameLineIfFits(RrUi.PillSize("inventory incomplete").X);
            RrUi.Pill(_plugin.VendorPreviewInventoryComplete ? "inventory complete" : "inventory incomplete",
                _plugin.VendorPreviewInventoryComplete ? theme.Jade : theme.Warn);
            var stacksText = $"{_plugin.VendorPreviewResults.Count:N0} stacks";
            RrUi.SameLineIfFits(RrUi.PillSize(stacksText).X);
            RrUi.Pill(stacksText, theme.Dim);
        }
        var candidateText = $"{candidates.Count:N0} candidate stack{(candidates.Count == 1 ? string.Empty : "s")}";
        RrUi.Pill(candidateText, candidates.Count > 0 ? theme.Jade : theme.Dim);
        var itemsText = $"{candidates.Sum(result => result.Stack.Quantity):N0} items";
        RrUi.SameLineIfFits(RrUi.PillSize(itemsText).X);
        RrUi.Pill(itemsText, theme.Dim);
        var gilText = $"~{candidates.Sum(result => result.EstimatedNpcProceeds ?? 0):N0} gil";
        RrUi.SameLineIfFits(RrUi.PillSize(gilText).X);
        RrUi.Pill(gilText, theme.Gold, "Estimated NPC proceeds for the candidate stacks.", _config);

        if (!_plugin.CanStartVendorSale && !_plugin.VendorSaleRunning)
            RrUi.TruncatedTextDisabled(_plugin.VendorPreviewListId != null
                ? "Selling this list preview requires that list to be assigned to the active character, plus a fresh complete preview, open retainer, and stopped RR/AutoRetainer automation."
                : "Selling requires a fresh complete preview, a logged-in character with an open retainer, and stopped RR/AutoRetainer automation.");
        if (!string.IsNullOrWhiteSpace(_plugin.VendorSaleStatus))
            RrUi.TruncatedText(_plugin.VendorSaleStatus);
        RrUi.Toggle("Show skipped items", ref _showVendorSkipped);
        if (ImGui.BeginTable("##vendor_results", 7, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable | ImGuiTableFlags.SizingStretchProp,
                new System.Numerics.Vector2(RrUi.AvailableWidth(), 230f * ImGuiHelpers.GlobalScale)))
        {
            foreach (var title in new[] { "Result", "Item", "Quality", "Qty", "Market unit", "Market stack", "NPC proceeds" }) ImGui.TableSetupColumn(title);
            ImGui.TableSetupScrollFreeze(0, 1); RrUi.HeadersRow();
            var row = 0;
            foreach (var result in _plugin.VendorPreviewResults.Where(result => _showVendorSkipped || result.IsCandidate))
            {
                ImGui.TableNextRow();
                ImGui.PushID(row++);
                ImGui.TableNextColumn();
                RrUi.Pill(result.IsCandidate ? "Candidate" : "Skipped", result.IsCandidate ? theme.Jade : theme.Dim,
                    HumanizeVendorReason(result.Reason), _config);
                ImGui.TableNextColumn(); ImGui.AlignTextToFramePadding(); ImGui.TextUnformatted(result.Stack.Name);
                ImGui.TableNextColumn(); RrUi.Pill(result.Stack.IsHq ? "HQ" : "NQ", theme.Dim);
                ImGui.TableNextColumn(); ImGui.AlignTextToFramePadding(); RrUi.RightAlignedCellText(result.Stack.Quantity.ToString("N0"));
                ImGui.TableNextColumn(); ImGui.AlignTextToFramePadding(); RrUi.RightAlignedCellText(result.UnitMarketValue?.ToString("N2") ?? "—");
                ImGui.TableNextColumn(); ImGui.AlignTextToFramePadding(); RrUi.RightAlignedCellText(result.StackMarketValue?.ToString("N2") ?? "—");
                ImGui.TableNextColumn(); ImGui.AlignTextToFramePadding(); RrUi.RightAlignedCellText(result.EstimatedNpcProceeds?.ToString("N0") ?? "—");
                ImGui.PopID();
            }
            ImGui.EndTable();
        }
    }

    private IEnumerable<ulong> GetCharactersAssignedToVendorList(string listId)
        => _config.Characters.Where(pair => pair.Value?.VendorAllowlistIds?.Contains(listId) == true).Select(pair => pair.Key);

    private string GetUniqueVendorListName(string baseName)
    {
        var name = baseName;
        var suffix = 2;
        while (_config.VendorAllowlists.Values.Any(list => string.Equals(list.Name, name, StringComparison.OrdinalIgnoreCase)))
            name = $"{baseName} {suffix++}";
        return name;
    }

    /// <summary>
    /// Lowest Auto-List minimum among assigned characters with Auto-List on, and who sets it; null when none apply.
    /// </summary>
    private (int Value, List<string> SetBy)? GetVendorListThresholdCap(string listId)
    {
        var caps = GetCharactersAssignedToVendorList(listId)
            .Select(cid => (Cid: cid, Settings: _config.Characters.GetValueOrDefault(cid)))
            .Select(entry => (entry.Cid, entry.Settings, Cap: Configuration.GetAutoListVendorCap(entry.Settings)))
            .Where(entry => entry.Cap is not null)
            .ToList();
        if (caps.Count == 0) return null;
        var lowest = caps.Min(entry => entry.Cap!.Value);
        var setBy = caps.Where(entry => entry.Cap == lowest)
            .Select(entry => GetCharacterDisplayName(entry.Cid, entry.Settings))
            .ToList();
        return (lowest, setBy);
    }
}
