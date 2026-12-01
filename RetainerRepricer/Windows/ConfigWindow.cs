using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using ECommons.DalamudServices;
using FFXIVClientStructs.FFXIV.Common.Lua;
using AutoRetainerAPI.Configuration;
using ItemSheet = Lumina.Excel.Sheets.Item;
using WorldSheet = Lumina.Excel.Sheets.World;

using RetainerRepricer.Ui;

namespace RetainerRepricer.Windows;

/// <summary>
/// Presents configuration controls for enabled retainers, market settings, and sell list management.
/// </summary>
public sealed partial class ConfigWindow : Window, IDisposable
{
    #region Fields (plugin + config)

    private readonly Plugin _plugin;
    private readonly Configuration _config;
    private readonly DisplayNameAliases _displayNameAliases = new();
    private readonly Dictionary<string, uint> _worldIdsByName = new(StringComparer.OrdinalIgnoreCase);
    private bool _displayNameAliasesPrimed;

    #endregion

    #region UI-only state (not saved)

    private bool _confirmClearSellList;
    private string _sellListSearch = string.Empty;
    private bool _showAdvancedResetConfirmation;
    private DateTime _advancedResetConfirmationUtc;
    private static readonly Configuration DefaultConfig = new();
    private static readonly ContextMenuQuickAddModifier[] QuickAddModifierOptions =
        Enum.GetValues<ContextMenuQuickAddModifier>();
    private static readonly ContextMenuQuickListModifier[] QuickListModifierOptions =
        Enum.GetValues<ContextMenuQuickListModifier>();
    private bool _sellListTabWasOpenLastFrame;
    private bool _forceCollapseSellListRows;
    private bool _perRetainerCapsLastEnabled;
    private ConfigTabFocus? _pendingTabFocus;

    private enum ConfigTabFocus
    {
        SellList,
        Retainers,
        Settings,
        Advanced,
        ItemBlocklists,
        BlocklistAssignments,
    }

    #endregion

    #region Lifecycle

    public ConfigWindow(Plugin plugin)
        : base("Retainer Repricer##Config")
    {
        _plugin = plugin;
        _config = plugin.Configuration;
        _perRetainerCapsLastEnabled = _config.EnablePerRetainerCaps;

        Flags = ImGuiWindowFlags.None;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new(520, 420),
            MaximumSize = new(float.MaxValue, float.MaxValue),
        };
        Size = new(900, 680);
        SizeCondition = ImGuiCond.FirstUseEver;
        TitleBarButtons =
        [
            new TitleBarButton
            {
                Icon = FontAwesomeIcon.Bug,
                ShowTooltip = () => ImGui.SetTooltip("Open Retainer Repricer diagnostics"),
                Click = _ => _plugin.OpenDebugWindow(),
            },
        ];
    }

    public void Dispose()
    {
        // Nothing to dispose.
    }

    public void OpenSellListTab()
    {
        _pendingTabFocus = ConfigTabFocus.SellList;
        SelectSellListCharacter(_plugin.CurrentCharacterId);
        _forceCollapseSellListRows = true;
        IsOpen = true;
    }

    public void OpenSettingsTab()
    {
        _pendingTabFocus = ConfigTabFocus.Settings;
        IsOpen = true;
    }

    #endregion

    #region Draw

    public override void Draw()
    {
        _plugin.TrySyncRetainersThrottled();

        if (_perRetainerCapsLastEnabled != _config.EnablePerRetainerCaps)
        {
            if (_config.EnablePerRetainerCaps)
                _forceCollapseSellListRows = true;
            _perRetainerCapsLastEnabled = _config.EnablePerRetainerCaps;
        }

        if (!ImGui.BeginTabBar("##rr_cfg_tabs", ImGuiTabBarFlags.FittingPolicyScroll))
            return;

        // Order: Sell List, Characters, Settings, Advanced (optional).
        var sellTabFlags = ConsumeTabFocus(ConfigTabFocus.SellList);
        var sellTabOpen = ImGui.BeginTabItem("MB Sell List", sellTabFlags);
        if (sellTabOpen)
        {
            if (!_sellListTabWasOpenLastFrame)
                _forceCollapseSellListRows = true;
            DrawSellListTab();
            ImGui.EndTabItem();
        }
        _sellListTabWasOpenLastFrame = sellTabOpen;

        if (BeginFocusedTab("Characters", ConfigTabFocus.Retainers))
        {
            DrawRetainersTab();
            ImGui.EndTabItem();
        }

        if (BeginFocusedTab("Item Blocklists", ConfigTabFocus.ItemBlocklists))
        {
            DrawItemBlocklistsTab();
            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("Vendor Item List"))
        {
            DrawVendorPreviewTab();
            ImGui.EndTabItem();
        }

        if (BeginFocusedTab("Settings", ConfigTabFocus.Settings))
        {
            DrawSettingsTab();
            ImGui.EndTabItem();
        }

        if (_config.ShowAdvancedSettingsTab && BeginFocusedTab("Advanced", ConfigTabFocus.Advanced))
        {
            DrawAdvancedTab();
            ImGui.EndTabItem();
        }

        ImGui.EndTabBar();
    }

    #endregion

    #region Tabs

    private void DrawSellListTab()
    {
        if (!DrawSellListCharacterSelector()) return;
        var currentCid = _sellListEditingCharacter;
        // Isolate active input and popup IDs when switching the editing target.
        ImGui.PushID($"sell_character_{currentCid}");
        DrawSellListAddItems(currentCid);
        DrawSellListSearch();

        var listCount = _config.GetSellListOrdered(currentCid).Count();

        DrawSellListActionRow(listCount, currentCid);

        if (listCount == 0)
        {
            ImGui.TextDisabled("No items in sell list.");
            _confirmClearSellList = false;
            ImGui.PopID();
            return;
        }

        ImGui.Separator();
        ImGui.Spacing();

        var rows = BuildFilteredSellListRows(currentCid);
        var retainerNames = GetSellListRetainerNames(currentCid);
        ImGui.TextDisabled($"{rows.Count} item(s) for selected character");

        DrawSellListTable(rows, listCount, retainerNames, currentCid, _config.EnablePerRetainerCaps, _forceCollapseSellListRows);
        _forceCollapseSellListRows = false;
        ImGui.PopID();
    }

    private void DrawSellListActionRow(int totalItemCount, ulong cid)
    {
        ImGui.Spacing();

        var startPos = ImGui.GetCursorPos();
        DrawSellListClearButtonInline(totalItemCount > 0, cid);
        var afterClearY = ImGui.GetCursorPosY();

        var buttonWidth = 90f;
        var rightEdge = ImGui.GetWindowContentRegionMax().X;
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var totalButtonsWidth = (buttonWidth * 2f) + spacing;
        var buttonX = Math.Max(ImGui.GetCursorPosX(), rightEdge - totalButtonsWidth);

        ImGui.SetCursorPos(new System.Numerics.Vector2(buttonX, startPos.Y));
        var statusBottom = DrawSellListUtilityButtons(buttonWidth, cid);

        ImGui.SetCursorPosY(Math.Max(afterClearY, statusBottom));
    }

    private void DrawRetainersTab()
    {
        DrawRetainerEnableList();
    }

    private void DrawSettingsTab()
    {
        ImGui.TextUnformatted("GENERAL & OVERLAY");
        DrawPluginSettings();
        ImGui.Separator();
        ImGui.TextUnformatted("INVENTORY & LISTING");
        DrawPerRetainerToggle();
        DrawAutoPruneSettings();
        ImGui.Separator();
        ImGui.TextUnformatted("PRICING");
        DrawPricingGateSettings();
        ImGui.Separator();
        ImGui.TextUnformatted("AUTORETAINER");
        DrawAutoRetainerSettings();
        ImGui.Separator();
        ImGui.TextUnformatted("DIAGNOSTICS");
        DrawAdvancedTabToggle();
        DrawOpenLogsButton();
    }

    private void DrawAdvancedTab()
    {
        DrawAdvancedOverlaySection();
        ImGui.Spacing();
        DrawAdvancedPricingSection();
        ImGui.Spacing();
        DrawAdvancedAutomationSection();
        ImGui.Spacing();
        DrawAdvancedMarketTimingSection();
        ImGui.Spacing();
        DrawAdvancedHqTimingSection();
        ImGui.Spacing();
        DrawAdvancedSmartSortSection();
        ImGui.Spacing();
        DrawAdvancedResetControls();
    }

    #endregion

    #region Sell list tab

    private void DrawSellListSearch()
    {
        ImGui.Spacing();
        ImGui.TextUnformatted("Search");
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##sell_search", "Filter by item name...", ref _sellListSearch, 128);
        ImGui.Spacing();
    }

    private void DrawSellListClearButtonInline(bool hasItems, ulong cid)
    {
        if (!hasItems)
        {
            ImGui.BeginDisabled();
            ImGui.Button("Clear list");
            ImGui.EndDisabled();
            return;
        }

        // Two-step confirm to avoid fat-finger clears.
        if (!_confirmClearSellList)
        {
            if (ImGui.Button("Clear list"))
                _confirmClearSellList = true;
            return;
        }

        ImGui.TextWrapped($"Clear sell items for {GetCharacterDisplayName(cid, _config.Characters.GetValueOrDefault(cid))}?");
        if (_config.GetSellListOrdered(cid).Any(entry => entry.CharacterIds is null))
            ImGui.TextWrapped("Legacy global entries will also be removed for all characters.");
        if (ImGui.Button("Confirm clear"))
        {
            _config.ClearSellList(cid);
            SaveConfig();
            _confirmClearSellList = false;
            return;
        }

        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
            _confirmClearSellList = false;
    }

    private float DrawSellListUtilityButtons(float buttonWidth, ulong cid)
    {
        var remote = cid == 0 || cid != _plugin.CurrentCharacterId;
        ImGui.BeginDisabled(remote);
        var pruneBottom = DrawPruneNowButton(buttonWidth);
        ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
        var sortBottom = DrawSmartSortButton(buttonWidth);
        ImGui.EndDisabled();
        return Math.Max(pruneBottom, sortBottom);
    }

    private float DrawPruneNowButton(float buttonWidth)
    {
        if (ImGui.Button("Prune", new System.Numerics.Vector2(buttonWidth, 0f)))
            _ = _plugin.RunInventoryPruneManual("manual_sell_list_button");

        if (ImGui.IsItemHovered())
        {
            TooltipHelper.Show(
                _config,
                "Removes current-character sell assignments that are nowhere in your bags. Preserved entries are skipped.");
        }

        return ImGui.GetCursorPosY();
    }

    private float DrawSmartSortButton(float buttonWidth)
    {
        if (!_config.UseUniversalisApi)
        {
            ImGui.BeginDisabled();
            ImGui.Button("Smart Sort", new System.Numerics.Vector2(buttonWidth, 0f));
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                TooltipHelper.Show(_config, "Enable Universalis averages in Settings to unlock smart sorting.");
            ImGui.EndDisabled();
            return ImGui.GetCursorPosY();
        }

        var enabled = _plugin.SmartSortEnabled;
        var sorting = _plugin.SmartSortIsSorting;

        ImGui.BeginDisabled(!enabled || sorting);
        if (ImGui.Button("Smart Sort", new System.Numerics.Vector2(buttonWidth, 0f)))
            _ = _plugin.RequestSmartSortAsync("manual_button", force: true);
        ImGui.EndDisabled();

        if (!enabled)
        {
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                TooltipHelper.Show(_config, "Enable smart sort in Settings to use this feature.");
        }
        else if (sorting)
        {
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                TooltipHelper.Show(_config, "Smart sort is running...");
        }

        return ImGui.GetCursorPosY();
    }

    private System.Collections.Generic.List<Configuration.SellListEntry> BuildFilteredSellListRows(ulong cid)
    {
        var ordered = _config.GetSellListOrdered(cid);

        var filter = (_sellListSearch ?? string.Empty).Trim();
        var filterLower = filter.ToLowerInvariant();
        var hasFilter = filterLower.Length > 0;

        static bool LooksLikeId(string s) => uint.TryParse(s, out _);

        uint idFilter = 0;
        var filterIsId = hasFilter && LooksLikeId(filterLower);
        if (filterIsId) uint.TryParse(filterLower, out idFilter);

        return ordered
            .Where(e =>
            {
                if (!hasFilter) return true;

                if (filterIsId)
                    return e.ItemId == idFilter;

                var name = e.Name ?? string.Empty;
                return name.ToLowerInvariant().Contains(filterLower);
            })
            .ToList();
    }

    private void DrawSellListTable(
        System.Collections.Generic.IReadOnlyList<Configuration.SellListEntry> rows,
        int totalItemCount,
        System.Collections.Generic.IReadOnlyList<string> retainerNames,
        ulong currentCid,
        bool perRetainerEnabled,
        bool forceCollapseRows)
    {
        var smartSortActive = _plugin.SmartSortEnabled;
        var tableHeight = Math.Max(180f, ImGui.GetContentRegionAvail().Y - ImGui.GetFrameHeightWithSpacing());
        if (!ImGui.BeginTable(
                "##sell_list_table",
                5,
                ImGuiTableFlags.RowBg |
                ImGuiTableFlags.BordersInnerH |
                ImGuiTableFlags.BordersV |
                ImGuiTableFlags.SizingStretchProp |
                ImGuiTableFlags.ScrollY,
                new System.Numerics.Vector2(0, tableHeight)))
            return;

        ImGui.TableSetupColumn("Priority", ImGuiTableColumnFlags.WidthFixed, 60f);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Min Inv", ImGuiTableColumnFlags.WidthFixed, 60f);
        ImGui.TableSetupColumn("Keep", ImGuiTableColumnFlags.WidthFixed, 50f);
        ImGui.TableSetupColumn("##remove", ImGuiTableColumnFlags.WidthFixed, 30f);
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
        ImGui.TableSetColumnIndex(0);
        DrawHeaderLabel("Priority", center: true);
        ImGui.TableSetColumnIndex(1);
        DrawHeaderLabel("Item", center: false);
        ImGui.TableSetColumnIndex(2);
        DrawHeaderLabel("Min Inv", center: true);
        ImGui.TableSetColumnIndex(3);
        DrawHeaderLabel("Keep", center: true);
        ImGui.TableSetColumnIndex(4);
        DrawHeaderLabel(string.Empty, center: true);

        (uint itemId, bool isHq)? removeKey = null;
        var priorityChanges = new System.Collections.Generic.List<(uint itemId, bool isHq, int newOrder)>();
        var rowIndex = 0;

        foreach (var e in rows)
        {
            ImGui.TableNextRow();

            // Use a stable ID scope per row so InputInt doesn’t collide.
            ImGui.PushID($"{e.ItemId}:{(e.IsHq ? 1 : 0)}");

            // Column 0: Priority input
            ImGui.TableSetColumnIndex(0);
            var priorityValue = e.SortOrder > 0 ? e.SortOrder : (rowIndex + 1);
            var priorityColumnWidth = ImGui.GetColumnWidth();
            var priorityInputWidth = Math.Clamp(priorityColumnWidth - 8f, 30f, 70f);
            BeginCenteredElement(priorityInputWidth);
            ImGui.SetNextItemWidth(priorityInputWidth);
            var priorityTooltip = smartSortActive
                ? "Priority is managed by smart sorting. Current order shown for reference."
                : "Lower numbers run first. Higher numbers push items later in the queue.";

            if (smartSortActive)
                ImGui.BeginDisabled();

            ImGui.InputInt(
                $"##priority_{e.ItemId}_{(e.IsHq ? 1 : 0)}",
                ref priorityValue,
                0,
                0);

            if (smartSortActive)
            {
                ImGui.EndDisabled();
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    TooltipHelper.Show(_config, priorityTooltip);
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                var clamped = Math.Clamp(priorityValue, 1, Math.Max(1, totalItemCount));
                if (!smartSortActive && clamped != e.SortOrder)
                    priorityChanges.Add((e.ItemId, e.IsHq, clamped));
            }

            if (!smartSortActive && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                TooltipHelper.Show(_config, priorityTooltip);

            // Column 1: Item dropdown; keep the editor out of the table row layout.
            ImGui.TableSetColumnIndex(1);
            var displayName = string.IsNullOrWhiteSpace(e.Name) ? $"(Unknown) [{e.ItemId}]" : e.Name;
            var dropdownPosition = ImGui.GetCursorScreenPos();
            var dropdownHeight = ImGui.GetFrameHeight();
            var dropdownWidth = Math.Max(1f, ImGui.GetContentRegionAvail().X);
            ImGui.BeginDisabled(!perRetainerEnabled);
            if (ImGui.Button("##caps_button", new Vector2(dropdownWidth, dropdownHeight)))
                ImGui.OpenPopup("##sell_item_caps");
            var buttonMin = ImGui.GetItemRectMin();
            var buttonMax = ImGui.GetItemRectMax();
            var buttonStyle = ImGui.GetStyle();
            var textColor = ImGui.GetColorU32(ImGuiCol.Text);
            var arrow = "▼";
            var arrowSize = ImGui.CalcTextSize(arrow);
            var textSize = ImGui.CalcTextSize(displayName);
            var arrowX = buttonMax.X - buttonStyle.FramePadding.X - arrowSize.X;
            var textMin = new Vector2(buttonMin.X + buttonStyle.FramePadding.X, buttonMin.Y);
            var textMax = new Vector2(
                Math.Max(textMin.X, arrowX - buttonStyle.ItemInnerSpacing.X),
                buttonMax.Y);
            var drawList = ImGui.GetWindowDrawList();
            drawList.PushClipRect(textMin, textMax, true);
            drawList.AddText(
                new Vector2(textMin.X, buttonMin.Y + (dropdownHeight - textSize.Y) * 0.5f),
                textColor,
                displayName);
            drawList.PopClipRect();
            drawList.AddText(
                new Vector2(arrowX, buttonMin.Y + (dropdownHeight - arrowSize.Y) * 0.5f),
                textColor,
                arrow);
            var buttonHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
            ImGui.EndDisabled();
            if (buttonHovered)
                TooltipHelper.Show(_config, perRetainerEnabled
                    ? $"{displayName}\nOpen per-retainer sell limits and stack sizes."
                    : $"{displayName}\nEnable per-retainer sell limits in Settings to edit this.");

            var popupWidth = Math.Min(Math.Max(dropdownWidth, 420f * ImGuiHelpers.GlobalScale),
                ImGui.GetMainViewport().WorkSize.X);
            if (BeginScreenFillingDropdownPopup("##sell_item_caps", dropdownPosition, popupWidth, dropdownHeight,
                    preferBelow: true, fitContentHeight: true))
            {
                if (forceCollapseRows || !perRetainerEnabled)
                    ImGui.CloseCurrentPopup();
                else
                {
                    ImGui.TextWrapped(displayName);
                    ImGui.Separator();
                    DrawRetainerCapEditor(e, retainerNames, currentCid);
                }
                ImGui.EndPopup();
            }

            // Column 1: Min inventory editor
            ImGui.TableSetColumnIndex(2);

            var s = e.MinCountToSell.ToString();
            var minColumnWidth = ImGui.GetColumnWidth();
            var minInputWidth = Math.Clamp(minColumnWidth - 8f, 30f, 70f);
            var hasRetainers = retainerNames.Count > 0;
            var anyStacksCustom = perRetainerEnabled && hasRetainers && AnyRetainerUsesCustomStack(e, retainerNames, currentCid);

            if (anyStacksCustom)
            {
                BeginCenteredElement(minInputWidth);
                ImGui.TextDisabled("—");
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    TooltipHelper.Show(_config, "Per-retainer stack sizes are active. Set all stacks to 0 to edit the minimum inventory threshold.");
            }
            else
            {
                BeginCenteredElement(minInputWidth);
                ImGui.SetNextItemWidth(minInputWidth);

                if (ImGui.InputText($"##minsell_{e.ItemId}_{(e.IsHq ? 1 : 0)}", ref s, 8, ImGuiInputTextFlags.CharsDecimal))
                {
                    if (int.TryParse(s, out var parsed))
                    {
                        if (parsed < 1) parsed = 1;
                        if (parsed > 999) parsed = 999;

                        if (parsed != e.MinCountToSell)
                        {
                            e.MinCountToSell = parsed;
                            SaveConfig();
                        }
                    }
                }

                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    TooltipHelper.Show(_config, "Item will be listed when you have at least this many in inventory.");
            }

            // Column 3: Preserve toggle
            ImGui.TableSetColumnIndex(3);
            var preserveValue = e.PreserveFromAutoPrune;
            BeginCenteredElement(30f);
            if (ImGui.Checkbox("##preserve", ref preserveValue))
            {
                e.PreserveFromAutoPrune = preserveValue;
                Plugin.Log.Information("[RR][Config] Sell item preserve flag updated itemId={ItemId} HQ={IsHq} preserve={Preserve}", e.ItemId, e.IsHq, preserveValue);
                SaveConfig();
            }

            if (ImGui.IsItemHovered())
                TooltipHelper.Show(_config, "Keep this entry even when auto prune runs.");

            // Column 4: Remove button
            ImGui.TableSetColumnIndex(4);
            var trashIcon = FontAwesomeIcon.Trash.ToIconString();
            ImGui.PushFont(UiBuilder.IconFont);
            var removeWidth = ImGui.CalcTextSize(trashIcon).X + (ImGui.GetStyle().FramePadding.X * 2f);
            BeginCenteredElement(removeWidth);
            if (ImGui.Button($"{trashIcon}##sell_{e.ItemId}_{(e.IsHq ? 1 : 0)}", new System.Numerics.Vector2(removeWidth, 0f)))
                removeKey = (e.ItemId, e.IsHq);
            ImGui.PopFont();

            if (ImGui.IsItemHovered())
                TooltipHelper.Show(_config, e.CharacterIds is null
                    ? "Remove this legacy global entry from all characters' sell lists."
                    : "Remove from the selected character's sell list");

            ImGui.PopID();
            rowIndex++;
        }

        ImGui.EndTable();

        if (priorityChanges.Count > 0)
        {
            var changed = false;
            foreach (var change in priorityChanges)
                changed |= _config.TrySetSellItemOrder(change.itemId, change.isHq, change.newOrder);

            if (changed)
            {
                Plugin.Log.Information("[RR][Config] Sell List priority changed.");
                SaveConfig();
            }
        }

        if (removeKey.HasValue)
        {
            _config.RemoveSellItem(removeKey.Value.itemId, removeKey.Value.isHq, currentCid);
            Plugin.Log.Information(
                "[RR][Config] Removed item {ItemId} (HQ={IsHq}) from Sell List for cid={Cid}",
                removeKey.Value.itemId,
                removeKey.Value.isHq,
                currentCid);
            SaveConfig();
        }
    }

    private void DrawRetainerCapEditor(Configuration.SellListEntry entry, System.Collections.Generic.IReadOnlyList<string> retainerNames, ulong currentCid)
    {
        ImGui.PushID($"retainer_caps_{entry.ItemId}_{(entry.IsHq ? 1 : 0)}");
        ImGui.Spacing();

        if (retainerNames.Count == 0)
        {
            ImGui.TextDisabled("Open the Retainer List to capture names.");
            ImGui.PopID();
            return;
        }

        var stackCap = _plugin.GetStackSizeCap(entry.ItemId);

        if (ImGui.BeginTable(
                "##retainer_caps_table",
                3,
                ImGuiTableFlags.RowBg |
                ImGuiTableFlags.BordersInnerH |
                ImGuiTableFlags.BordersOuter |
                ImGuiTableFlags.SizingStretchSame))
        {
            ImGui.TableSetupColumn("Retainer", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Sell limit", ImGuiTableColumnFlags.WidthFixed, 75f);
            ImGui.TableSetupColumn("Stack size", ImGuiTableColumnFlags.WidthFixed, 75f);
            ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
            ImGui.TableSetColumnIndex(0);
            ImGui.TextUnformatted("Retainer");
            ImGui.TableSetColumnIndex(1);
            DrawHeaderLabel("Sell limit", center: true);
            ImGui.TableSetColumnIndex(2);
            DrawHeaderLabel("Stack size", center: true);

            for (var i = 0; i < retainerNames.Count; i++)
            {
                var name = retainerNames[i];
                var label = string.IsNullOrWhiteSpace(name)
                    ? "(Unknown retainer)"
                    : GetRetainerDisplayName(currentCid, name);
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                ImGui.TextUnformatted(label);

                ImGui.TableSetColumnIndex(1);
                var capValue = entry.GetRetainerCapOrDefault(currentCid, name);
                var editorValue = capValue;
                ImGui.PushID(i);
                BeginCenteredElement(60f);
                ImGui.SetNextItemWidth(60f);
                if (ImGui.InputInt("##cap", ref editorValue))
                {
                    var clamped = Math.Clamp(editorValue, 0, Configuration.RetainerCapMax);
                    if (clamped != capValue)
                    {
                        entry.SetRetainerCap(currentCid, name, clamped);
                        capValue = clamped;
                        Plugin.Log.Information("[RR][Config] Retainer cap updated itemId={ItemId} HQ={IsHq} retainer={Retainer} cap={Cap}",
                            entry.ItemId, entry.IsHq, GetRetainerLabelForLog(i), clamped);
                        SaveConfig();
                    }
                }
                if (ImGui.IsItemHovered())
                    TooltipHelper.Show(_config, "0 - don't list\n1 - default listing\nN - post N listings");

                ImGui.TableSetColumnIndex(2);
                var stackValue = entry.GetRetainerStackSize(currentCid, name);
                var stackEditorValue = stackValue;
                var stackDisabled = capValue <= 0;
                if (stackDisabled)
                    ImGui.BeginDisabled();

                BeginCenteredElement(60f);
                ImGui.SetNextItemWidth(60f);
                if (ImGui.InputInt("##stack", ref stackEditorValue))
                {
                    var clampedStack = Math.Clamp(stackEditorValue, 0, stackCap);
                    if (clampedStack != stackValue)
                    {
                        entry.SetRetainerStackSize(currentCid, name, clampedStack, stackCap);
                        Plugin.Log.Information("[RR][Config] Retainer stack size updated itemId={ItemId} HQ={IsHq} retainer={Retainer} stack={Stack}",
                            entry.ItemId, entry.IsHq, GetRetainerLabelForLog(i), clampedStack);
                        SaveConfig();
                    }
                }

                if (stackDisabled)
                {
                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                        TooltipHelper.Show(_config, "Set the sell limit above 0 to edit stack sizes.");
                    ImGui.EndDisabled();
                }
                else if (ImGui.IsItemHovered())
                {
                    TooltipHelper.Show(_config, stackCap >= 1000
                        ? "0 = any amount; max = 9999."
                        : "0 = any amount; max = 99.");
                }

                ImGui.PopID();
            }

            ImGui.EndTable();
        }

        ImGui.PopID();
    }

    private static bool AnyRetainerUsesCustomStack(Configuration.SellListEntry entry, System.Collections.Generic.IReadOnlyList<string> retainerNames, ulong currentCid)
    {
        foreach (var name in retainerNames)
        {
            if (entry.GetRetainerStackSize(currentCid, name) > 0)
                return true;
        }

        return false;
    }

    #endregion

    #region Retainers tab

    private void DrawRetainerEnableList()
    {
        var knownCharacters = _plugin.GetAutoRetainerCharacters()
            .Where(data => data.CID != 0)
            .DistinctBy(data => data.CID)
            .ToList();
        if (_config.NormalizeCharacterDisplayOrder(knownCharacters.Select(data => data.CID)))
            SaveConfig();

        var positions = _config.CharacterDisplayOrder
            .Select((cid, index) => (cid, index))
            .ToDictionary(entry => entry.cid, entry => entry.index);
        var characters = knownCharacters
            .Where(data => !_config.IsCharacterBlacklisted(data.CID))
            .OrderBy(data => positions[data.CID])
            .ToList();
        (ulong cid, int direction)? pendingMove = null;
        (ulong cid, bool blacklist)? pendingRemoval = null;
        if (characters.Count == 0)
        {
            ImGui.TextDisabled("No AutoRetainer characters are available.");
        }
        else
        {
            var characterRows = characters.Select(data =>
            {
                var character = _config.GetCharacterSettings(data.CID, data.Name, data.World);
                var names = data.RetainerData.Select(x => x.Name)
                    .Concat(_config.GetAllRetainerNames(data.CID))
                    .Where(x => !string.IsNullOrWhiteSpace(x) && !_config.IsRetainerBlacklisted(data.CID, x))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                return (Data: data, Settings: character, RetainerNames: names);
            }).ToList();
            var dropdownAnchors = new Dictionary<ulong, (string Id, Vector2 Position, float Width, float Height)>();
            ulong? requestedDropdownCid = null;

            var style = ImGui.GetStyle();
            var arrowWidth = ImGui.GetFrameHeight();
            ImGui.PushFont(UiBuilder.IconFont);
            var removeWidth = ImGui.CalcTextSize(FontAwesomeIcon.Trash.ToIconString()).X + style.FramePadding.X * 2;
            ImGui.PopFont();
            ImGui.PushStyleVar(ImGuiStyleVar.CellPadding,
                new Vector2(style.CellPadding.X, 2f * ImGuiHelpers.GlobalScale));
            if (ImGui.BeginTable("##character_headers", 3, ImGuiTableFlags.NoSavedSettings))
            {
                ImGui.TableSetupColumn("##move", ImGuiTableColumnFlags.WidthFixed, arrowWidth * 2 + style.ItemSpacing.X);
                ImGui.TableSetupColumn("##name", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("##remove", ImGuiTableColumnFlags.WidthFixed, removeWidth);
                for (var index = 0; index < characterRows.Count; index++)
                {
                    var row = characterRows[index];
                    var data = row.Data;
                    ImGui.TableNextRow();
                    ImGui.PushID(data.CID.ToString(CultureInfo.InvariantCulture));

                    ImGui.TableSetColumnIndex(0);
                    ImGui.BeginDisabled(index == 0);
                    if (ImGui.ArrowButton("##up", ImGuiDir.Up))
                        pendingMove = (data.CID, -1);
                    ImGui.EndDisabled();
                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                        TooltipHelper.Show(_config, "Move character up (display order only).");
                    ImGui.SameLine();
                    ImGui.BeginDisabled(index == characterRows.Count - 1);
                    if (ImGui.ArrowButton("##down", ImGuiDir.Down))
                        pendingMove = (data.CID, 1);
                    ImGui.EndDisabled();
                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                        TooltipHelper.Show(_config, "Move character down (display order only).");

                    ImGui.TableSetColumnIndex(1);
                    var label = GetCharacterDisplayName(data.CID, row.Settings, data.Name, data.World);
                    var dropdownId = $"##character_settings_{data.CID}";
                    var dropdownPosition = ImGui.GetCursorScreenPos();
                    var viewport = ImGui.GetMainViewport();
                    var workRight = viewport.WorkPos.X + viewport.WorkSize.X;
                    var dropdownWidth = Math.Max(120f * ImGuiHelpers.GlobalScale,
                        Math.Min(ImGui.GetContentRegionAvail().X, workRight - dropdownPosition.X));
                    var dropdownHeight = ImGui.GetFrameHeight();
                    if (ImGui.Button("##character_dropdown_button", new Vector2(dropdownWidth, dropdownHeight)))
                        requestedDropdownCid = data.CID;
                    var buttonMin = ImGui.GetItemRectMin();
                    var buttonMax = ImGui.GetItemRectMax();
                    var buttonStyle = ImGui.GetStyle();
                    var textColor = ImGui.GetColorU32(ImGuiCol.Text);
                    var arrow = "▼";
                    var arrowSize = ImGui.CalcTextSize(arrow);
                    var textSize = ImGui.CalcTextSize(label);
                    var arrowX = buttonMax.X - buttonStyle.FramePadding.X - arrowSize.X;
                    var textMin = new Vector2(buttonMin.X + buttonStyle.FramePadding.X, buttonMin.Y);
                    var textMax = new Vector2(
                        Math.Max(textMin.X, arrowX - buttonStyle.ItemInnerSpacing.X),
                        buttonMax.Y);
                    var drawList = ImGui.GetWindowDrawList();
                    drawList.PushClipRect(textMin, textMax, true);
                    drawList.AddText(
                        new Vector2(textMin.X, buttonMin.Y + (dropdownHeight - textSize.Y) * 0.5f),
                        textColor,
                        label);
                    drawList.PopClipRect();
                    drawList.AddText(
                        new Vector2(arrowX, buttonMin.Y + (dropdownHeight - arrowSize.Y) * 0.5f),
                        textColor,
                        arrow);
                    if (ImGui.IsItemHovered())
                        TooltipHelper.Show(_config, label);
                    dropdownAnchors[data.CID] = (dropdownId, dropdownPosition, dropdownWidth, dropdownHeight);

                    ImGui.TableSetColumnIndex(2);
                    DrawRemoveButton("character", data.CID, string.Empty,
                        () => pendingRemoval = (data.CID, false),
                        () => pendingRemoval = (data.CID, true), _plugin.IsRunning);
                    ImGui.PopID();
                }
                ImGui.EndTable();
            }
            ImGui.PopStyleVar();

            if (requestedDropdownCid is { } requestedCid &&
                dropdownAnchors.TryGetValue(requestedCid, out var requestedAnchor))
            {
                ImGui.PushID(requestedCid.ToString(CultureInfo.InvariantCulture));
                ImGui.OpenPopup(requestedAnchor.Id);
                ImGui.PopID();
            }

            foreach (var row in characterRows)
            {
                var cid = row.Data.CID;
                if (!dropdownAnchors.TryGetValue(cid, out var anchor))
                    continue;
                ImGui.PushID(cid.ToString(CultureInfo.InvariantCulture));
                if (BeginScreenFillingDropdownPopup(
                        anchor.Id, anchor.Position, anchor.Width, anchor.Height,
                        preferBelow: true, fitContentHeight: true))
                {
                    DrawCharacterSettingsPopup(cid, row.Settings, row.RetainerNames);
                    ImGui.EndPopup();
                }
                ImGui.PopID();
            }
        }

        // Apply header actions after rendering: don't reorder or delete rows mid-loop.
        if (pendingRemoval is { } removal)
        {
            if (removal.blacklist)
                _config.SetCharacterBlacklisted(removal.cid, true);
            else
                _config.RemoveCharacterConfiguration(removal.cid);
            SaveConfig();
        }
        if (pendingMove is { } move && _config.TryMoveCharacterDisplay(
                move.cid, move.direction, characters.Select(data => data.CID).ToList()))
        {
            SaveConfig();
        }

        DrawBlacklistSection();
    }

    private void DrawCharacterSettingsPopup(
        ulong cid,
        Configuration.CharacterSettings character,
        List<string> names)
    {
        ImGui.TextUnformatted("AUTOMATION");
        var processAfterAutoRetainer = character.ProcessAfterAutoRetainer;
        if (!_plugin.AutoRetainerAvailable)
            ImGui.BeginDisabled();
        if (ImGui.Checkbox("Process after AutoRetainer", ref processAfterAutoRetainer))
        {
            character.ProcessAfterAutoRetainer = processAfterAutoRetainer;
            SaveConfig();
        }
        if (!_plugin.AutoRetainerAvailable)
        {
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                TooltipHelper.Show(_config, "AutoRetainer is required for automatic post-processing.");
            ImGui.EndDisabled();
        }
        else if (ImGui.IsItemHovered())
        {
            TooltipHelper.Show(
                _config,
                "Run Retainer Repricer after AutoRetainer finishes its available retainers. " +
                "Near-due ventures can be grouped with this run using the AutoRetainer wait setting.");
        }

        DrawAutoListSettings(character);
        var returnLowValueListings = character.ReturnLowValueListingsToInventory;
        if (ImGui.Checkbox($"Return low-value listings to inventory##low-value-{cid}", ref returnLowValueListings))
        {
            character.ReturnLowValueListingsToInventory = returnLowValueListings;
            SaveConfig();
        }
        if (ImGui.IsItemHovered())
            TooltipHelper.Show(_config,
                "During repricing, return a listing to player inventory when its proposed stack value falls below this threshold.");

        if (returnLowValueListings)
        {
            var minimumListedStackValue = character.MinimumListedStackValueToKeep;
            ImGui.SetNextItemWidth(130f);
            if (ImGui.InputInt($"Minimum value##low-value-threshold-{cid}", ref minimumListedStackValue))
            {
                character.MinimumListedStackValueToKeep = Math.Clamp(minimumListedStackValue, 1, 999_999_999);
                SaveConfig();
            }
            if (ImGui.IsItemHovered())
                TooltipHelper.Show(_config,
                    "A listing is returned only when final proposed unit price × listed quantity is below this value.");
        }
        ImGui.Separator();
        ImGui.TextUnformatted("ITEM RULES");
        var assignedBlocklists = character.AutoListBlocklistIds?.Count ?? 0;
        var effectiveBlocks = _config.GetEffectiveAutoListBlocklist(cid).Count;
        ImGui.TextWrapped($"Blocklists: {assignedBlocklists} assigned · {effectiveBlocks} effective items");
        if (ImGui.Button($"Manage##blocklists-{cid}", new Vector2(-1f, 0f)))
            OpenBlocklistsForCharacter(cid);

        ImGui.Separator();
        ImGui.TextUnformatted("RETAINERS");
        if (names.Count == 0)
            ImGui.TextDisabled("No retainers are known for this character.");
        else
        {
            DrawRetainerBulkButtons(names, cid);
            ImGui.Spacing();
            DrawRetainerTable(names, cid);
        }
    }

    private void DrawAutoListSettings(Configuration.CharacterSettings character)
    {
        var enabled = character.AutoListInventoryItems;
        if (ImGui.Checkbox("Automatically list eligible items", ref enabled))
        {
            character.AutoListInventoryItems = enabled;
            SaveConfig();
        }

        if (enabled)
        {
            var minimum = character.AutoListMinimumStackValue;
            ImGui.SetNextItemWidth(130f);
            if (ImGui.InputInt("Minimum value##auto-list-threshold", ref minimum))
            {
                character.AutoListMinimumStackValue = Math.Clamp(minimum, 1, 999_999_999);
                SaveConfig();
            }
            if (ImGui.IsItemHovered())
                TooltipHelper.Show(_config,
                    "Universalis performs an early estimate; final value uses the live market price multiplied by the full selected stack quantity.");
        }

    }

    private void DrawRetainerBulkButtons(System.Collections.Generic.IReadOnlyList<string> names, ulong cid)
    {
        if (ImGui.Button("Enable all"))
        {
            var changed = false;
            foreach (var n in names)
            {
                if (!_config.IsRetainerEnabled(cid, n))
                {
                    _config.SetRetainerEnabled(cid, n, true);
                    changed = true;
                }
            }

            if (changed)
            {
                Plugin.Log.Information("[RR][Config] Enabled all {Count} retainers.", names.Count);
                SaveConfig();
            }
        }

        ImGui.SameLine();

        if (ImGui.Button("Disable all"))
        {
            var changed = false;
            foreach (var n in names)
            {
                if (_config.IsRetainerEnabled(cid, n))
                {
                    _config.SetRetainerEnabled(cid, n, false);
                    changed = true;
                }
            }

            if (changed)
            {
                Plugin.Log.Information("[RR][Config] Disabled all {Count} retainers.", names.Count);
                SaveConfig();
            }
        }
    }

    private void DrawRetainerTable(System.Collections.Generic.IReadOnlyList<string> names, ulong cid)
    {
        if (!ImGui.BeginTable(
                "##rr_retainers_table",
                5,
                ImGuiTableFlags.RowBg |
                ImGuiTableFlags.BordersInnerH |
                ImGuiTableFlags.BordersOuter |
                ImGuiTableFlags.SizingStretchSame))
            return;

        ImGui.TableSetupColumn("Enable", ImGuiTableColumnFlags.WidthFixed, 45f);
        ImGui.TableSetupColumn("Retainer", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Reprice", ImGuiTableColumnFlags.WidthFixed, 45f);
        ImGui.TableSetupColumn("Sell", ImGuiTableColumnFlags.WidthFixed, 45f);
        ImGui.TableSetupColumn("##remove", ImGuiTableColumnFlags.WidthFixed, 30f);

        ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
        ImGui.TableSetColumnIndex(0);
        DrawHeaderLabel("Enable", center: true);
        ImGui.TableSetColumnIndex(1);
        DrawHeaderLabel("Retainer", center: false);
        ImGui.TableSetColumnIndex(2);
        DrawHeaderLabel("Reprice", center: true);
        ImGui.TableSetColumnIndex(3);
        DrawHeaderLabel("Sell", center: true);
        ImGui.TableSetColumnIndex(4);
        DrawHeaderLabel(string.Empty, center: true);

        for (var row = 0; row < names.Count; row++)
        {
            var name = names[row];
            var behavior = _config.GetRetainerBehavior(cid, name);
            ImGui.TableNextRow();
            ImGui.PushID(name);

            ImGui.TableSetColumnIndex(0);
            var enabled = behavior.Enabled;
            if (DrawCenteredCheckbox("##retainer_enable", ref enabled))
            {
                _config.SetRetainerEnabled(cid, name, enabled);
                Plugin.Log.Information("[RR][Config] Retainer {Retainer} enabled={Enabled}", GetRetainerLabelForLog(row), enabled);
                SaveConfig();
            }

            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            {
                TooltipHelper.Show(_config, "Master toggle for this retainer. Disabling skips both repricing and selling.");
            }

            var disableScoped = !enabled;
            if (disableScoped)
                ImGui.BeginDisabled();

            ImGui.TableSetColumnIndex(1);
            if (string.IsNullOrWhiteSpace(name))
                ImGui.TextDisabled("(Unknown retainer)");
            else
                ImGui.TextUnformatted(GetRetainerDisplayName(cid, name));

            ImGui.TableSetColumnIndex(2);
            var allowReprice = behavior.AllowReprice;
            if (DrawCenteredCheckbox("##retainer_reprice", ref allowReprice))
            {
                _config.SetRetainerRepriceEnabled(cid, name, allowReprice);
                Plugin.Log.Information("[RR][Config] Retainer {Retainer} reprice={Reprice}", GetRetainerLabelForLog(row), allowReprice);
                SaveConfig();
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                TooltipHelper.Show(_config, "Allows repricing existing listings for this retainer.");

            ImGui.TableSetColumnIndex(3);
            var allowSell = behavior.AllowSell;
            if (DrawCenteredCheckbox("##retainer_sell", ref allowSell))
            {
                _config.SetRetainerSellEnabled(cid, name, allowSell);
                Plugin.Log.Information("[RR][Config] Retainer {Retainer} sell={Sell}", GetRetainerLabelForLog(row), allowSell);
                SaveConfig();
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                TooltipHelper.Show(_config, "Allows creating new listings for this retainer.");

            if (disableScoped)
                ImGui.EndDisabled();

            ImGui.TableSetColumnIndex(4);
            DrawRemoveButton("retainer", cid, name, () =>
            {
                _config.RemoveRetainerConfiguration(cid, name);
                SaveConfig();
            }, () =>
            {
                _config.SetRetainerBlacklisted(cid, name, true);
                SaveConfig();
            }, _plugin.IsRunning);

            ImGui.PopID();
        }

        ImGui.EndTable();
    }

    private void DrawRemoveButton(
        string kind,
        ulong cid,
        string name,
        Action remove,
        Action blacklist,
        bool isRunActive)
    {
        var trashIcon = FontAwesomeIcon.Trash.ToIconString();
        var ctrlHeld = ImGui.GetIO().KeyCtrl;
        ImGui.BeginDisabled(!ctrlHeld || isRunActive);
        ImGui.PushFont(UiBuilder.IconFont);
        if (ImGui.Button($"{trashIcon}##{kind}_{cid}_{name}"))
            remove();
        var rightClicked = ImGui.IsItemClicked(ImGuiMouseButton.Right);
        ImGui.PopFont();
        ImGui.EndDisabled();

        if (rightClicked)
            blacklist();

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            TooltipHelper.Show(_config, isRunActive
                ? "Stop the active run before removing or blacklisting."
                : ctrlHeld
                    ? "Left-click to remove. Right-click to blacklist."
                    : "Hold Ctrl, then left-click to remove or right-click to blacklist.");
    }

    private void DrawBlacklistSection()
    {
        ImGui.Spacing();
        if (!ImGui.CollapsingHeader("Blacklisted"))
            return;

        var hasEntries = false;
        if (_config.BlacklistedCharacters is { Count: > 0 })
        {
            ImGui.TextUnformatted("Characters");
            foreach (var cid in _config.BlacklistedCharacters.OrderBy(x => x))
            {
                hasEntries = true;
                var settings = _config.GetCharacterSettings(cid);
                ImGui.BulletText(GetCharacterDisplayName(cid, settings));
                ImGui.SameLine();
                DrawUnblacklistButton($"character_{cid}", () =>
                {
                    _config.SetCharacterBlacklisted(cid, false);
                    SaveConfig();
                });
            }
        }

        if (_config.BlacklistedRetainers is { Count: > 0 })
        {
            ImGui.TextUnformatted("Retainers");
            foreach (var key in _config.BlacklistedRetainers.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                hasEntries = true;
                var split = key.IndexOf(':');
                if (split <= 0) continue;
                if (!ulong.TryParse(key[..split], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var cid)) continue;
                var settings = _config.GetCharacterSettings(cid);
                var retainerName = key[(split + 1)..];
                var label = $"{GetCharacterDisplayName(cid, settings)} / {GetRetainerDisplayName(cid, retainerName)}";
                ImGui.BulletText(label);
                ImGui.SameLine();
                DrawUnblacklistButton($"retainer_{key}", () =>
                {
                    _config.SetRetainerBlacklisted(cid, key[(split + 1)..], false);
                    SaveConfig();
                });
            }
        }

        if (!hasEntries)
            ImGui.TextDisabled("No blacklisted characters or retainers.");
    }

    private string GetCharacterDisplayName(
        ulong cid,
        Configuration.CharacterSettings? settings,
        string? fallbackName = null,
        string? fallbackWorld = null)
    {
        var originalName = !string.IsNullOrWhiteSpace(settings?.Name)
            ? settings.Name
            : !string.IsNullOrWhiteSpace(fallbackName) ? fallbackName : cid.ToString("X16");
        var originalWorld = !string.IsNullOrWhiteSpace(settings?.World)
            ? settings.World
            : fallbackWorld;
        if (!_config.RandomizeDisplayNames)
            return string.IsNullOrWhiteSpace(originalWorld) ? originalName : $"{originalName}@{originalWorld}";

        PrimeDisplayNameAliases();
        var alias = _displayNameAliases.GetCharacterAlias(cid, originalName);
        return string.IsNullOrWhiteSpace(originalWorld)
            ? alias
            : $"{alias}@{_displayNameAliases.GetWorldAlias(originalWorld, GetWorldRowId(originalWorld))}";
    }

    private string GetRetainerDisplayName(ulong cid, string originalName)
    {
        if (string.IsNullOrWhiteSpace(originalName) || !_config.RandomizeDisplayNames)
            return originalName;

        PrimeDisplayNameAliases();
        return _displayNameAliases.GetRetainerAlias(cid, originalName);
    }

    private void PrimeDisplayNameAliases()
    {
        if (_displayNameAliasesPrimed)
            return;

        foreach (var data in _plugin.GetAutoRetainerCharacters())
        {
            _displayNameAliases.RegisterRealName(data.Name);
            _displayNameAliases.RegisterRealName(data.World);
            foreach (var retainer in data.RetainerData)
                _displayNameAliases.RegisterRealName(retainer?.Name);
        }

        foreach (var (cid, settings) in _config.Characters)
        {
            if (settings is null)
                continue;

            _displayNameAliases.RegisterRealName(settings.Name);
            _displayNameAliases.RegisterRealName(settings.World);
            foreach (var retainerName in _config.GetAllRetainerNames(cid))
                _displayNameAliases.RegisterRealName(retainerName);
        }

        _displayNameAliasesPrimed = true;
    }

    private uint GetWorldRowId(string worldName)
    {
        if (_worldIdsByName.TryGetValue(worldName, out var cachedId))
            return cachedId;

        var worldId = 0u;
        var worldSheet = Svc.Data.GetExcelSheet<WorldSheet>();
        if (worldSheet is not null)
        {
            foreach (var row in worldSheet)
            {
                if (!string.Equals(row.Name.ToString().Trim(), worldName.Trim(), StringComparison.OrdinalIgnoreCase))
                    continue;
                worldId = row.RowId;
                break;
            }
        }

        _worldIdsByName[worldName] = worldId;
        return worldId;
    }

    private void DrawUnblacklistButton(string id, Action restore, string label = "Unblacklist")
    {
        var ctrlHeld = ImGui.GetIO().KeyCtrl;
        ImGui.BeginDisabled(!ctrlHeld);
        if (ImGui.SmallButton($"{label}##{id}"))
            restore();
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            TooltipHelper.Show(_config, ctrlHeld ? "Restore this entry." : "Hold Ctrl to unblacklist this entry.");
    }

    private static bool DrawCenteredCheckbox(string id, ref bool value)
    {
        var columnWidth = ImGui.GetColumnWidth();
        var frameHeight = ImGui.GetFrameHeight();
        var startPos = ImGui.GetCursorPos();
        var desiredX = startPos.X + Math.Max(0f, (columnWidth - frameHeight) * 0.5f);
        ImGui.SetCursorPosX(desiredX);
        return ImGui.Checkbox(id, ref value);
    }

    private static void DrawHeaderLabel(string label, bool center)
    {
        if (!center)
        {
            ImGui.TextUnformatted(label);
            return;
        }

        var columnWidth = ImGui.GetColumnWidth();
        var textWidth = ImGui.CalcTextSize(label).X;
        var startPos = ImGui.GetCursorPos();
        var desiredX = startPos.X + Math.Max(0f, (columnWidth - textWidth) * 0.5f);
        ImGui.SetCursorPosX(desiredX);
        ImGui.TextUnformatted(label);
    }

    private static void BeginCenteredElement(float elementWidth)
    {
        var columnWidth = ImGui.GetColumnWidth();
        var startPos = ImGui.GetCursorPos();
        var desiredX = startPos.X + Math.Max(0f, (columnWidth - elementWidth) * 0.5f);
        ImGui.SetCursorPosX(desiredX);
    }

    private ImGuiTabItemFlags ConsumeTabFocus(ConfigTabFocus tab)
    {
        if (_pendingTabFocus == tab)
        {
            _pendingTabFocus = null;
            return ImGuiTabItemFlags.SetSelected;
        }

        return ImGuiTabItemFlags.None;
    }

    private bool BeginFocusedTab(string label, ConfigTabFocus tab)
    {
        var flags = ConsumeTabFocus(tab);
        return ImGui.BeginTabItem(label, flags);
    }

    #endregion

    #region Plugin settings tab

    private void DrawPluginSettings()
    {
        var enabled = _config.PluginEnabled;
        if (ImGui.Checkbox("Enable plugin functionality", ref enabled))
        {
            _config.PluginEnabled = enabled;

            // If we disable the plugin, kill any active run immediately.
            if (!enabled && _plugin.IsRunning)
                _plugin.StopRun();

            Plugin.Log.Information("[RR][Config] Plugin enabled={Enabled}", enabled);
            SaveConfig();
        }

        if (ImGui.IsItemHovered())
        {
            TooltipHelper.Show(_config,
                "Master switch for the plugin.\n" +
                "Disabling stops any active run and turns off automation, overlay, and context menu."
            );
        }

        // Overlay toggle is separate from PluginEnabled, but PluginEnabled still gates display.
        var overlayEnabled = _config.OverlayEnabled;
        if (ImGui.Checkbox("Enable overlay window", ref overlayEnabled))
        {
            _config.OverlayEnabled = overlayEnabled;
            Plugin.Log.Information("[RR][Config] Overlay enabled={Enabled}", overlayEnabled);
            SaveConfig();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TooltipHelper.Show(_config,
                "Shows an overlay on the retainer list."
            );
        }

        var randomizeDisplayNames = _config.RandomizeDisplayNames;
        if (ImGui.Checkbox("Randomize character, retainer, and world names", ref randomizeDisplayNames))
        {
            _config.RandomizeDisplayNames = randomizeDisplayNames;
            SaveConfig();
        }
        if (ImGui.IsItemHovered())
            TooltipHelper.Show(_config,
                "Use session-only aliases in Retainer Repricer UI. Logs, diagnostics, saved names, and game UI are unchanged. Aliases refresh when the plugin reloads.");

        var showContextPopup = _config.EnableContextMenuPopup;
        if (ImGui.Checkbox("Show context menu add popup", ref showContextPopup))
        {
            _config.EnableContextMenuPopup = showContextPopup;
            Plugin.Log.Information("[RR][Config] Context popup enabled={Enabled}", showContextPopup);
            SaveConfig();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TooltipHelper.Show(_config,
                "Uncheck to add context-menu items instantly with minimum inventory 1."
            );
        }

        DrawContextMenuQuickAddModifierSetting();
        DrawContextMenuQuickListModifierSetting();

        var showTooltips = _config.ShowTooltips;
        if (ImGui.Checkbox("Show UI tooltips", ref showTooltips))
        {
            _config.ShowTooltips = showTooltips;
            SaveConfig();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TooltipHelper.Show(_config, "Turns off all tooltip popups.");
        }

        var closeRetainerList = _config.CloseRetainerListAddon;
        if (ImGui.Checkbox("Close Retainer List when finished", ref closeRetainerList))
        {
            _config.CloseRetainerListAddon = closeRetainerList;
            SaveConfig();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TooltipHelper.Show(_config,
                "Closes the retainer list when finished running.\n" +
                "Leave unchecked to keep it open."
            );
        }

    }

    private void DrawContextMenuQuickAddModifierSetting()
    {
        var modifier = SanitizeContextMenuQuickAddModifier(_config.ContextMenuQuickAddModifier);
        if (modifier != _config.ContextMenuQuickAddModifier)
        {
            _config.ContextMenuQuickAddModifier = modifier;
            SaveConfig();
        }

        var preview = GetContextMenuQuickAddModifierLabel(modifier);
        ImGui.SetNextItemWidth(190f);
        if (ImGui.BeginCombo("Quick add modifier key", preview))
        {
            foreach (var option in QuickAddModifierOptions)
            {
                var isSelected = modifier == option;
                if (ImGui.Selectable(GetContextMenuQuickAddModifierLabel(option), isSelected))
                {
                    _config.ContextMenuQuickAddModifier = option;
                    Plugin.Log.Information("[RR][Config] Context quick add modifier={Modifier}", option);
                    SaveConfig();
                    modifier = option;
                }

                if (isSelected)
                    ImGui.SetItemDefaultFocus();
            }

            ImGui.EndCombo();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TooltipHelper.Show(_config,
                "Hold this modifier while right-clicking an inventory item to add it directly to the sell list."
            );
        }
    }

    private void DrawContextMenuQuickListModifierSetting()
    {
        var modifier = SanitizeContextMenuQuickListModifier(_config.ContextMenuQuickListModifier);
        if (modifier != _config.ContextMenuQuickListModifier)
        {
            _config.ContextMenuQuickListModifier = modifier;
            SaveConfig();
        }

        var preview = GetContextMenuQuickListModifierLabel(modifier);
        ImGui.SetNextItemWidth(190f);
        if (ImGui.BeginCombo("Quick list modifier key", preview))
        {
            foreach (var option in QuickListModifierOptions)
            {
                var isSelected = modifier == option;
                if (ImGui.Selectable(GetContextMenuQuickListModifierLabel(option), isSelected))
                {
                    _config.ContextMenuQuickListModifier = option;
                    Plugin.Log.Information("[RR][Config] Context quick list modifier={Modifier}", option);
                    SaveConfig();
                    modifier = option;
                }

                if (isSelected)
                    ImGui.SetItemDefaultFocus();
            }

            ImGui.EndCombo();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TooltipHelper.Show(_config,
                "Hold this modifier while right-clicking an inventory item to list its full stack immediately."
            );
        }
    }

    private void DrawPerRetainerToggle()
    {
        var enabled = _config.EnablePerRetainerCaps;
        if (ImGui.Checkbox("Enable per-retainer sell limits", ref enabled))
        {
            _config.EnablePerRetainerCaps = enabled;
            Plugin.Log.Information("[RR][Config] Per-retainer sell limits enabled={Enabled}", enabled);
            SaveConfig();
            if (enabled)
                _forceCollapseSellListRows = true;
            _perRetainerCapsLastEnabled = enabled;
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TooltipHelper.Show(_config, "Expand each Sell List row to set per-retainer limits.");
        }

    }

    private void DrawOverlayOffsetSettings()
    {
        ImGui.PushItemWidth(200f);

        var ox = _config.OverlayOffsetX;
        if (ImGui.SliderFloat("Offset X", ref ox, -1000f, 1000f, "%.0f"))
        {
            _config.OverlayOffsetX = ox;
            if (ImGui.IsItemDeactivatedAfterEdit())
                SaveConfig();
        }

        var oy = _config.OverlayOffsetY;
        if (ImGui.SliderFloat("Offset Y", ref oy, -1000f, 1000f, "%.0f"))
        {
            _config.OverlayOffsetY = oy;
            if (ImGui.IsItemDeactivatedAfterEdit())
                SaveConfig();
        }

        ImGui.PopItemWidth();
    }

    private void DrawPricingGateSettings()
    {
        ImGui.TextUnformatted("Universalis smart pricing");
        if (ImGui.IsItemHovered())
            TooltipHelper.Show(_config, "Requires Universalis data to guard repricing and handle empty boards.");

        var useUniversalis = _config.UseUniversalisApi;
        if (ImGui.Checkbox("Fetch Universalis averages", ref useUniversalis))
        {
            _config.UseUniversalisApi = useUniversalis;
            SaveConfig();
            _plugin.NotifySmartSortSettingChanged();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TooltipHelper.Show(_config, 
                "Master switch for Universalis pricing protection and empty board handling."
            );
        }

        if (!useUniversalis)
        {
            ImGui.TextDisabled("Enable Universalis averages to configure smart pricing options.");
            return;
        }

        var gateEnabled = _config.EnableUndercutPreventionGate;
        if (ImGui.Checkbox("Enable Universalis-backed price gate", ref gateEnabled))
        {
            _config.EnableUndercutPreventionGate = gateEnabled;
            SaveConfig();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TooltipHelper.Show(_config, 
                "Compares in-game prices against Universalis averages to enforce a minimum price floor."
            );
        }

        var fallbackEnabled = _config.UseUniversalisForEmptyMarket;
        if (ImGui.Checkbox("Use Universalis fallback for empty boards", ref fallbackEnabled))
        {
            _config.UseUniversalisForEmptyMarket = fallbackEnabled;
            SaveConfig();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TooltipHelper.Show(_config, 
                "Uses Universalis averages for empty in-game listings instead of skipping."
            );
        }

        DrawSmartSortSettings();
    }

    private void DrawAutoPruneSettings()
    {
        var autoPrune = _config.AutoPruneMissingInventory;
        if (ImGui.Checkbox("Auto prune sell list before sorting/selling", ref autoPrune))
        {
            _config.AutoPruneMissingInventory = autoPrune;
            SaveConfig();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TooltipHelper.Show(_config, "When enabled, the sell list is trimmed before smart sort or a run begins.");
        }

    }

    private void DrawAutoRetainerSettings()
    {
        ImGui.TextUnformatted("AutoRetainer");

        var nearVentureWaitMinutes = Math.Clamp(_config.AutoRetainerNearVentureWaitMinutes, 0, 30);
        ImGui.PushItemWidth(200f);
        if (ImGui.SliderInt(
                "Wait for near-due AutoRetainer ventures##ar_near_venture_wait",
                ref nearVentureWaitMinutes,
                0,
                30,
                nearVentureWaitMinutes == 0 ? "No waiting" : "%d min"))
        {
            _config.AutoRetainerNearVentureWaitMinutes = nearVentureWaitMinutes;
            SaveConfig();
        }
        ImGui.PopItemWidth();

        if (ImGui.IsItemHovered())
        {
            TooltipHelper.Show(
                _config,
                "Wait for another enabled retainer that is already complete or finishes within this window, " +
                "then run one combined repricing pass. Retainers outside this window run in a later pass.");
        }

    }

    private void DrawAdvancedTabToggle()
    {
        var showAdvanced = _config.ShowAdvancedSettingsTab;
        if (ImGui.Checkbox("Show advanced settings tab (expert)", ref showAdvanced))
        {
            _config.ShowAdvancedSettingsTab = showAdvanced;
            SaveConfig();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TooltipHelper.Show(_config, "Reveals advanced controls that could break automation if misconfigured.");
        }
    }

    private void DrawAdvancedOverlaySection()
    {
        ImGui.Separator();
        ImGui.TextUnformatted("Overlay positioning");
        ImGui.Spacing();
        DrawOverlayOffsetSettings();
    }

    private void DrawAdvancedPricingSection()
    {
        ImGui.Separator();
        ImGui.TextUnformatted("Pricing aggression");
        ImGui.Spacing();

        var undercut = _config.UndercutAmount;
        ImGui.PushItemWidth(200f);
        if (ImGui.SliderInt("Undercut amount", ref undercut, 0, 10))
        {
            undercut = Math.Clamp(undercut, 0, 10);
            if (undercut != _config.UndercutAmount)
            {
                _config.UndercutAmount = undercut;
                SaveConfig();
            }
        }

        if (ImGui.IsItemHovered())
        {
            TooltipHelper.Show(_config, "Gil subtracted from the lowest competing listing (except your own).");
        }

        var validation = _config.MarketValidationThreshold;
        if (ImGui.SliderFloat("Market validation threshold", ref validation, 1.1f, 5f, "%.1f"))
        {
            validation = Math.Clamp(validation, 1.1f, 5f);
            if (Math.Abs(validation - _config.MarketValidationThreshold) > 0.0001f)
            {
                _config.MarketValidationThreshold = validation;
                SaveConfig();
            }
        }

        if (ImGui.IsItemHovered())
        {
            TooltipHelper.Show(_config, "When Universalis averages exceed live market prices by more than this multiplier, the plugin trusts the market instead.");
        }

        if (!_config.UseUniversalisApi)
        {
            ImGui.PopItemWidth();
            ImGui.TextDisabled("Enable Universalis averages in Settings to adjust the floor.");
            return;
        }

        if (!_config.EnableUndercutPreventionGate)
        {
            ImGui.PopItemWidth();
            ImGui.TextDisabled("Enable the Universalis price gate in Settings to adjust the floor.");
            return;
        }

        var percent = _config.UndercutPreventionPercent * 100f;
        if (ImGui.SliderFloat("Universalis Avg Floor %", ref percent, 10f, 90f, "%.0f"))
        {
            var normalized = Math.Clamp(percent / 100f, 0.1f, 0.9f);
            if (Math.Abs(normalized - _config.UndercutPreventionPercent) > 0.0001f)
            {
                _config.UndercutPreventionPercent = normalized;
                SaveConfig();
            }
        }

        ImGui.PopItemWidth();

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TooltipHelper.Show(_config, "Listings below this percent of the Universalis average will be ignored.");
        }
    }

    private void DrawAdvancedSmartSortSection()
    {
        ImGui.Separator();
        ImGui.TextUnformatted("Smart sort tuning");
        ImGui.Spacing();

        if (!_config.EnableUniversalisSmartSort)
        {
            ImGui.TextDisabled("Enable smart sell sorting in Settings to adjust these sliders.");
            return;
        }

        ImGui.PushItemWidth(200f);

        DrawFloatSlider(
            "Velocity cap##adv_ss_velocity_cap",
            () => _config.SmartSortVelocityCap,
            v => _config.SmartSortVelocityCap = v,
            10f,
            500f,
            "%.0f",
            "Daily sale velocity is clamped to this value before normalization.");

        DrawFloatSlider(
            "Velocity log base##adv_ss_velocity_log",
            () => _config.SmartSortVelocityLogBase,
            v => _config.SmartSortVelocityLogBase = v,
            2f,
            500f,
            "%.0f",
            "Log base controlling how aggressive velocity scores ramp.");

        var velocityWeight = _config.SmartSortVelocityWeight;
        if (ImGui.SliderFloat("Velocity weight", ref velocityWeight, 0.2f, 0.9f, "%.2f"))
        {
            velocityWeight = Math.Clamp(velocityWeight, 0.2f, 0.9f);
            _config.SmartSortVelocityWeight = velocityWeight;
            _config.SmartSortPriceWeight = 1f - velocityWeight;
            SaveConfig();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TooltipHelper.Show(_config, "Higher values favor fast-selling items; lower balances toward expensive items.");
        }

        DrawFloatSlider(
            "Price log base##adv_ss_price_log",
            () => _config.SmartSortPriceLogBase,
            v => _config.SmartSortPriceLogBase = v,
            100f,
            200000f,
            "%.0f",
            "Log base controlling how much price influences the score.");

        var priceWeight = _config.SmartSortPriceWeight;
        if (ImGui.SliderFloat("Price weight", ref priceWeight, 0.1f, 0.8f, "%.2f"))
        {
            priceWeight = Math.Clamp(priceWeight, 0.1f, 0.8f);
            _config.SmartSortPriceWeight = priceWeight;
            _config.SmartSortVelocityWeight = Math.Clamp(1f - priceWeight, 0.2f, 0.9f);
            SaveConfig();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TooltipHelper.Show(_config, "Higher values favor expensive items; lower balances toward fast sellers.");
        }

        var refreshMinutes = _config.SmartSortRefreshMinutes;
        if (ImGui.SliderInt("Auto refresh", ref refreshMinutes, 5, 180))
        {
            refreshMinutes = Math.Clamp(refreshMinutes, 5, 180);
            _config.SmartSortRefreshMinutes = refreshMinutes;
            SaveConfig();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TooltipHelper.Show(
                _config,
                "Refreshes Smart Sort data in the background while Retainer Repricer is idle. " +
                "Runs use the most recently refreshed order and do not wait for a new refresh. " +
                "After a failed refresh, the next attempt waits for this configured interval.");
        }

        ImGui.PopItemWidth();

        var lastRun = _config.GetSmartSortLastRunUtc();
        var lastRunText = lastRun <= DateTime.MinValue ? "Never" : lastRun.ToLocalTime().ToString("g");
        ImGui.TextDisabled($"Last smart sort: {lastRunText}");

        ImGui.TextDisabled("Smart sort formula");
        if (ImGui.IsItemHovered())
        {
            TooltipHelper.Show(_config, 
                "composite = (velocityScore × velocityWeight) + (priceScore × priceWeight)\n" +
                "velocityScore = log10(min(cap, velocity)+1) / log10(base)\n" +
                "priceScore = log10(price+1) / log10(base)\n" +
                "Example: an item with 0.5 avg velocity and ~100k avg price will have an ~0.5 composite score with default values."
            );
        }
    }

    private void DrawAdvancedAutomationSection()
    {
        ImGui.Separator();
        ImGui.TextUnformatted("Automation pacing");
        ImGui.Spacing();

        DrawSecondsSlider(
            "Framework tick interval##adv_framework_tick",
            () => _config.FrameworkTickIntervalSeconds,
            v => _config.FrameworkTickIntervalSeconds = v,
            0.02f,
            0.2f,
            "Outer guard on how frequently automation logic evaluates.");

        DrawSecondsSlider(
            "Action interval##adv_action_interval",
            () => _config.ActionIntervalSeconds,
            v => _config.ActionIntervalSeconds = v,
            0.05f,
            0.5f,
            "Delay between automation actions. Lower values are faster but risk UI instability.");

        DrawSecondsSlider(
            "Retainer sync interval##adv_retainer_sync",
            () => _config.RetainerSyncIntervalSeconds,
            v => _config.RetainerSyncIntervalSeconds = v,
            0.5f,
            10f,
            "How often enabled retainer names are refreshed.");

        DrawSecondsSlider(
            "AutoRetainer handoff timeout##adv_ar_handoff",
            () => _config.AutoRetainerHandoffTimeoutSeconds,
            v => _config.AutoRetainerHandoffTimeoutSeconds = v,
            3f,
            30f,
            "Overall time allowed to return to RetainerList before releasing AutoRetainer.");
    }

    private void DrawAdvancedMarketTimingSection()
    {
        ImGui.Separator();
        ImGui.TextUnformatted("Market board timing");
        ImGui.Spacing();

        DrawSecondsSlider(
            "MB base interval##adv_mb_base",
            () => _config.MbBaseIntervalSeconds,
            v => _config.MbBaseIntervalSeconds = v,
            0.5f,
            5f,
            "Target pacing between Compare Prices requests. This value adjusts up or down automatically based on recent market throttles.");

        DrawSecondsSlider(
            "MB min interval##adv_mb_min",
            () => _config.MbIntervalMinSeconds,
            v => _config.MbIntervalMinSeconds = v,
            0.3f,
            5f,
            "Lower bound for market pacing adjustments.");

        DrawSecondsSlider(
            "MB max interval##adv_mb_max",
            () => _config.MbIntervalMaxSeconds,
            v => _config.MbIntervalMaxSeconds = v,
            0.5f,
            6f,
            "Upper bound for market pacing adjustments.");

        DrawFloatSlider(
            "MB jitter##adv_mb_jitter",
            () => _config.MbJitterMaxSeconds,
            v => _config.MbJitterMaxSeconds = v,
            0f,
            1f,
            "%.2f s",
            "Random variance added to market pacing so requests don't occur on a strict cadence.");

        DrawSecondsSlider(
            "ISR throttle backoff##adv_isr_backoff",
            () => _config.ItemSearchResultThrottleBackoffSeconds,
            v => _config.ItemSearchResultThrottleBackoffSeconds = v,
            0.5f,
            5f,
            "Wait applied after the market board tells you to retry.");

        DrawSecondsSlider(
            "No items settle delay##adv_isr_settle",
            () => _config.IsrNoItemsSettleSeconds,
            v => _config.IsrNoItemsSettleSeconds = v,
            0.1f,
            2f,
            "Grace period before trusting an empty market board result.");

        NormalizeMarketIntervals();
    }

    private void DrawAdvancedHqTimingSection()
    {
        ImGui.Separator();
        ImGui.TextUnformatted("HQ filter timing");
        ImGui.Spacing();

        DrawSecondsSlider(
            "Initial HQ delay##adv_hq_initial",
            () => _config.IsrHqFilterInitialDelaySeconds,
            v => _config.IsrHqFilterInitialDelaySeconds = v,
            0.2f,
            3f,
            "Wait after ItemSearchResult opens before attempting the HQ filter fallback.");

        DrawSecondsSlider(
            "HQ UI debounce##adv_hq_debounce",
            () => _config.IsrHqFilterUiDebounceSeconds,
            v => _config.IsrHqFilterUiDebounceSeconds = v,
            0.05f,
            1f,
            "Time the HQ filter UI must remain visible before interacting.");

        DrawSecondsSlider(
            "HQ open retry##adv_hq_retry",
            () => _config.IsrHqFilterOpenRetrySeconds,
            v => _config.IsrHqFilterOpenRetrySeconds = v,
            0.05f,
            1f,
            "Delay between attempts to open the HQ filter window.");

        DrawSecondsSlider(
            "HQ post-open wait##adv_hq_post",
            () => _config.IsrHqFilterPostOpenSeconds,
            v => _config.IsrHqFilterPostOpenSeconds = v,
            0.05f,
            1f,
            "Wait after opening the filter window before issuing actions.");
    }

    private void DrawSecondsSlider(string label, Func<double> getter, Action<double> setter, float min, float max, string tooltip, string format = "%.2f s")
    {
        var existing = getter();
        var value = (float)existing;
        ImGui.PushItemWidth(200f);
        if (ImGui.SliderFloat(label, ref value, min, max, format))
        {
            var clamped = Math.Clamp(value, min, max);
            var newValue = Math.Round(clamped, 4);
            if (Math.Abs(newValue - existing) > 0.0001d)
            {
                setter(newValue);
                SaveConfig();
            }
        }
        ImGui.PopItemWidth();

        if (ImGui.IsItemHovered())
        {
            TooltipHelper.Show(_config, tooltip);
        }
    }

    private void DrawFloatSlider(string label, Func<double> getter, Action<double> setter, float min, float max, string format, string tooltip)
    {
        var existing = getter();
        var value = (float)existing;
        ImGui.PushItemWidth(200f);
        if (ImGui.SliderFloat(label, ref value, min, max, format))
        {
            var clamped = Math.Clamp(value, min, max);
            var newValue = Math.Round(clamped, 4);
            if (Math.Abs(newValue - existing) > 0.0001d)
            {
                setter(newValue);
                SaveConfig();
            }
        }
        ImGui.PopItemWidth();

        if (ImGui.IsItemHovered())
        {
            TooltipHelper.Show(_config, tooltip);
        }
    }

    private void NormalizeMarketIntervals()
    {
        var min = _config.MbIntervalMinSeconds;
        var max = _config.MbIntervalMaxSeconds;
        var baseInterval = _config.MbBaseIntervalSeconds;

        var changed = false;

        if (min > max)
        {
            max = min;
            changed = true;
        }

        if (baseInterval < min)
        {
            baseInterval = min;
            changed = true;
        }
        else if (baseInterval > max)
        {
            baseInterval = max;
            changed = true;
        }

        if (changed)
        {
            _config.MbIntervalMinSeconds = min;
            _config.MbIntervalMaxSeconds = max;
            _config.MbBaseIntervalSeconds = baseInterval;
            SaveConfig();
        }
    }

    private void DrawAdvancedResetControls()
    {
        ImGui.Separator();
        ImGui.Spacing();

        if (ImGui.Button("Reset advanced settings to defaults"))
        {
            ResetAdvancedSettingsToDefaults();
            _showAdvancedResetConfirmation = true;
            _advancedResetConfirmationUtc = DateTime.UtcNow;
        }

        if (ImGui.IsItemHovered())
        {
            TooltipHelper.Show(_config, "Resets all advanced settings on this tab to defaults.");
        }

        if (_showAdvancedResetConfirmation)
        {
            if (DateTime.UtcNow - _advancedResetConfirmationUtc < TimeSpan.FromSeconds(3))
            {
                ImGui.SameLine();
                ImGui.TextColored(new System.Numerics.Vector4(0.6f, 0.9f, 0.6f, 1f), "Defaults restored.");
            }
            else
            {
                _showAdvancedResetConfirmation = false;
            }
        }
    }

    private void ResetAdvancedSettingsToDefaults()
    {
        var changed = false;
        var smartSortChanged = false;

        if (Math.Abs(_config.OverlayOffsetX - DefaultConfig.OverlayOffsetX) > 0.001f)
        {
            _config.OverlayOffsetX = DefaultConfig.OverlayOffsetX;
            changed = true;
        }

        if (Math.Abs(_config.OverlayOffsetY - DefaultConfig.OverlayOffsetY) > 0.001f)
        {
            _config.OverlayOffsetY = DefaultConfig.OverlayOffsetY;
            changed = true;
        }

        if (_config.ShowOverlayOffsetControls)
        {
            _config.ShowOverlayOffsetControls = false;
            changed = true;
        }

        if (Math.Abs(_config.UndercutPreventionPercent - DefaultConfig.UndercutPreventionPercent) > 0.0001f)
        {
            _config.UndercutPreventionPercent = DefaultConfig.UndercutPreventionPercent;
            changed = true;
        }

        if (_config.UndercutAmount != DefaultConfig.UndercutAmount)
        {
            _config.UndercutAmount = DefaultConfig.UndercutAmount;
            changed = true;
        }

        if (Math.Abs(_config.MarketValidationThreshold - DefaultConfig.MarketValidationThreshold) > 0.0001f)
        {
            _config.MarketValidationThreshold = DefaultConfig.MarketValidationThreshold;
            changed = true;
        }

        if (Math.Abs(_config.ActionIntervalSeconds - DefaultConfig.ActionIntervalSeconds) > 0.0001d)
        {
            _config.ActionIntervalSeconds = DefaultConfig.ActionIntervalSeconds;
            changed = true;
        }

        if (Math.Abs(_config.RetainerSyncIntervalSeconds - DefaultConfig.RetainerSyncIntervalSeconds) > 0.0001d)
        {
            _config.RetainerSyncIntervalSeconds = DefaultConfig.RetainerSyncIntervalSeconds;
            changed = true;
        }

        if (Math.Abs(_config.FrameworkTickIntervalSeconds - DefaultConfig.FrameworkTickIntervalSeconds) > 0.0001d)
        {
            _config.FrameworkTickIntervalSeconds = DefaultConfig.FrameworkTickIntervalSeconds;
            changed = true;
        }

        if (Math.Abs(_config.AutoRetainerHandoffTimeoutSeconds - DefaultConfig.AutoRetainerHandoffTimeoutSeconds) > 0.0001d)
        {
            _config.AutoRetainerHandoffTimeoutSeconds = DefaultConfig.AutoRetainerHandoffTimeoutSeconds;
            changed = true;
        }

        if (_config.AutoRetainerNearVentureWaitMinutes != DefaultConfig.AutoRetainerNearVentureWaitMinutes)
        {
            _config.AutoRetainerNearVentureWaitMinutes = DefaultConfig.AutoRetainerNearVentureWaitMinutes;
            changed = true;
        }

        if (Math.Abs(_config.ItemSearchResultThrottleBackoffSeconds - DefaultConfig.ItemSearchResultThrottleBackoffSeconds) > 0.0001d)
        {
            _config.ItemSearchResultThrottleBackoffSeconds = DefaultConfig.ItemSearchResultThrottleBackoffSeconds;
            changed = true;
        }

        if (Math.Abs(_config.MbBaseIntervalSeconds - DefaultConfig.MbBaseIntervalSeconds) > 0.0001d)
        {
            _config.MbBaseIntervalSeconds = DefaultConfig.MbBaseIntervalSeconds;
            changed = true;
        }

        if (Math.Abs(_config.MbIntervalMinSeconds - DefaultConfig.MbIntervalMinSeconds) > 0.0001d)
        {
            _config.MbIntervalMinSeconds = DefaultConfig.MbIntervalMinSeconds;
            changed = true;
        }

        if (Math.Abs(_config.MbIntervalMaxSeconds - DefaultConfig.MbIntervalMaxSeconds) > 0.0001d)
        {
            _config.MbIntervalMaxSeconds = DefaultConfig.MbIntervalMaxSeconds;
            changed = true;
        }

        if (Math.Abs(_config.MbJitterMaxSeconds - DefaultConfig.MbJitterMaxSeconds) > 0.0001d)
        {
            _config.MbJitterMaxSeconds = DefaultConfig.MbJitterMaxSeconds;
            changed = true;
        }

        if (Math.Abs(_config.IsrNoItemsSettleSeconds - DefaultConfig.IsrNoItemsSettleSeconds) > 0.0001d)
        {
            _config.IsrNoItemsSettleSeconds = DefaultConfig.IsrNoItemsSettleSeconds;
            changed = true;
        }

        if (Math.Abs(_config.IsrHqFilterInitialDelaySeconds - DefaultConfig.IsrHqFilterInitialDelaySeconds) > 0.0001d)
        {
            _config.IsrHqFilterInitialDelaySeconds = DefaultConfig.IsrHqFilterInitialDelaySeconds;
            changed = true;
        }

        if (Math.Abs(_config.IsrHqFilterUiDebounceSeconds - DefaultConfig.IsrHqFilterUiDebounceSeconds) > 0.0001d)
        {
            _config.IsrHqFilterUiDebounceSeconds = DefaultConfig.IsrHqFilterUiDebounceSeconds;
            changed = true;
        }

        if (Math.Abs(_config.IsrHqFilterOpenRetrySeconds - DefaultConfig.IsrHqFilterOpenRetrySeconds) > 0.0001d)
        {
            _config.IsrHqFilterOpenRetrySeconds = DefaultConfig.IsrHqFilterOpenRetrySeconds;
            changed = true;
        }

        if (Math.Abs(_config.IsrHqFilterPostOpenSeconds - DefaultConfig.IsrHqFilterPostOpenSeconds) > 0.0001d)
        {
            _config.IsrHqFilterPostOpenSeconds = DefaultConfig.IsrHqFilterPostOpenSeconds;
            changed = true;
        }

        if (Math.Abs(_config.SmartSortVelocityWeight - DefaultConfig.SmartSortVelocityWeight) > 0.0001f)
        {
            _config.SmartSortVelocityWeight = DefaultConfig.SmartSortVelocityWeight;
            _config.SmartSortPriceWeight = DefaultConfig.SmartSortPriceWeight;
            changed = true;
            smartSortChanged = true;
        }

        if (_config.SmartSortRefreshMinutes != DefaultConfig.SmartSortRefreshMinutes)
        {
            _config.SmartSortRefreshMinutes = DefaultConfig.SmartSortRefreshMinutes;
            changed = true;
            smartSortChanged = true;
        }

        if (Math.Abs(_config.SmartSortVelocityCap - DefaultConfig.SmartSortVelocityCap) > 0.0001d)
        {
            _config.SmartSortVelocityCap = DefaultConfig.SmartSortVelocityCap;
            changed = true;
            smartSortChanged = true;
        }

        if (Math.Abs(_config.SmartSortVelocityLogBase - DefaultConfig.SmartSortVelocityLogBase) > 0.0001d)
        {
            _config.SmartSortVelocityLogBase = DefaultConfig.SmartSortVelocityLogBase;
            changed = true;
            smartSortChanged = true;
        }

        if (Math.Abs(_config.SmartSortPriceLogBase - DefaultConfig.SmartSortPriceLogBase) > 0.0001d)
        {
            _config.SmartSortPriceLogBase = DefaultConfig.SmartSortPriceLogBase;
            changed = true;
            smartSortChanged = true;
        }

        if (changed)
        {
            SaveConfig();

            if (smartSortChanged)
                _plugin.NotifySmartSortSettingChanged();
        }
    }

    private void DrawSmartSortSettings()
    {
        var smartSortEnabled = _config.EnableUniversalisSmartSort;
        if (ImGui.Checkbox("Enable smart sell sorting", ref smartSortEnabled))
        {
            _config.EnableUniversalisSmartSort = smartSortEnabled;
            SaveConfig();
            _plugin.NotifySmartSortSettingChanged();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TooltipHelper.Show(_config, "Automatically reorder sell items using Universalis sale velocity and average price data.");
        }

        if (!smartSortEnabled)
            return;
    }

    private void DrawOpenLogsButton()
    {

        if (ImGui.Button("Open Logs"))
            _plugin.OpenLogWindow();

        ImGui.Spacing();
    }

    #endregion

    #region Save helpers

    private void SaveConfig() => _config.Save();

    private static ContextMenuQuickAddModifier SanitizeContextMenuQuickAddModifier(ContextMenuQuickAddModifier modifier)
        => Enum.IsDefined(modifier) ? modifier : ContextMenuQuickAddModifier.None;

    private static ContextMenuQuickListModifier SanitizeContextMenuQuickListModifier(ContextMenuQuickListModifier modifier)
        => Enum.IsDefined(modifier) ? modifier : ContextMenuQuickListModifier.None;

    private static string GetContextMenuQuickAddModifierLabel(ContextMenuQuickAddModifier modifier)
        => modifier switch
        {
            ContextMenuQuickAddModifier.None => "Disabled",
            ContextMenuQuickAddModifier.Shift => "Shift",
            ContextMenuQuickAddModifier.LeftShift => "Left Shift",
            ContextMenuQuickAddModifier.RightShift => "Right Shift",
            ContextMenuQuickAddModifier.Ctrl => "Ctrl",
            ContextMenuQuickAddModifier.LeftCtrl => "Left Ctrl",
            ContextMenuQuickAddModifier.RightCtrl => "Right Ctrl",
            ContextMenuQuickAddModifier.Alt => "Alt",
            ContextMenuQuickAddModifier.LeftAlt => "Left Alt",
            ContextMenuQuickAddModifier.RightAlt => "Right Alt",
            _ => "Disabled",
        };

    private static string GetContextMenuQuickListModifierLabel(ContextMenuQuickListModifier modifier)
        => modifier switch
        {
            ContextMenuQuickListModifier.None => "Disabled",
            ContextMenuQuickListModifier.Shift => "Shift",
            ContextMenuQuickListModifier.LeftShift => "Left Shift",
            ContextMenuQuickListModifier.RightShift => "Right Shift",
            ContextMenuQuickListModifier.Ctrl => "Ctrl",
            ContextMenuQuickListModifier.LeftCtrl => "Left Ctrl",
            ContextMenuQuickListModifier.RightCtrl => "Right Ctrl",
            ContextMenuQuickListModifier.Alt => "Alt",
            ContextMenuQuickListModifier.LeftAlt => "Left Alt",
            ContextMenuQuickListModifier.RightAlt => "Right Alt",
            _ => "Disabled",
        };

    private static string GetRetainerLabelForLog(int rowIndex)
        => rowIndex < 0
            ? "retainer?"
            : $"retainer{rowIndex + 1}";

    #endregion
}
