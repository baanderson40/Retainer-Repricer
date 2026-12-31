using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using Dalamud.Game;
using Dalamud.Plugin.Services;

using ECommons.Automation;
using ECommons.DalamudServices;
using ECommons.UIHelpers.AddonMasterImplementations;
using RetainerRepricer.Services;

using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;

using Lumina.Excel.Sheets;

namespace RetainerRepricer.Ui;

/// <summary>
/// Thin helpers for reading Dalamud UI state without guessing at node timing.
/// </summary>
internal sealed unsafe class UiReader
{
    public readonly record struct HqIconState(bool Visible, NodeFlags Flags, uint DrawFlags, byte Alpha);
    public readonly record struct RetainerMarketListing(int Slot, uint ItemId, bool IsHq, int Quantity, int UnitPrice);

    #region Constants

    // Observed HQ marker glyph inside RetainerSell item-name payload.
    // This shows up alongside SeString/control payload bytes, so don't treat it as "last char".
    public const char RetainerSell_HqGlyphChar = '\uE03C';

    // Inventory containers we scan for SellList items (bags only).
    private static readonly InventoryType[] SellScanContainers =
    {
        InventoryType.Inventory1,
        InventoryType.Inventory2,
        InventoryType.Inventory3,
        InventoryType.Inventory4,
        InventoryType.Crystals,
    };

    private static readonly string[] InventoryGridAddonNames =
    {
        "InventoryGrid",
        "InventoryGrid0",
        "InventoryGrid1",
        "InventoryGrid0E",
        "InventoryGrid1E",
        "InventoryGrid2E",
        "InventoryGrid3E",
    };

    #endregion

    #region Types

    public enum ItemSearchResultStatus
    {
        None,
        NoItemsFound,
        PleaseWaitRetry,
        OtherMessage,
    }

    public enum InventoryLookupStatus
    {
        NotFound = 0,
        FoundOnlyUnsellable = 1,
        FoundSellable = 2,
    }

    public readonly struct InventoryLookupResult
    {
        public InventoryLookupResult(
            InventoryLookupStatus status,
            int container,
            int slot,
            int totalCount,
            uint firstUnsellableSpiritbondOrCollectability)
        {
            Status = status;
            Container = container;
            Slot = slot;
            TotalCount = totalCount;
            FirstUnsellableSpiritbondOrCollectability = firstUnsellableSpiritbondOrCollectability;
        }

        public InventoryLookupStatus Status { get; }

        public int Container { get; }

        public int Slot { get; }

        public int TotalCount { get; }

        public uint FirstUnsellableSpiritbondOrCollectability { get; }

        public bool FoundSellable => Status == InventoryLookupStatus.FoundSellable;
    }

    public readonly record struct AutoListInventoryCandidate(
        uint ItemId,
        bool IsHq,
        string Name,
        int TotalQuantity);

    public readonly record struct VendorInventorySnapshot(bool IsComplete, List<VendorInventoryStack> Stacks);

    #endregion

    #region Fields / lifecycle

    private static readonly Lazy<ItemSearchResultStatusStrings> ItemSearchResultStatusStringsLoader = new(LoadItemSearchResultStatusStrings);

    private static bool IsJapaneseClient
        => Svc.ClientState?.ClientLanguage == ClientLanguage.Japanese;

    private readonly IGameGui _gui;

    public UiReader(IGameGui gui)
        => _gui = gui;

    #endregion

    #region Core addon/unit helpers

    private AtkUnitBase* GetVisibleUnitBase(string addonName, int index = 1)
    {
        var addon = _gui.GetAddonByName(addonName, index);
        if (addon.IsNull) return null;

        var unit = (AtkUnitBase*)addon.Address;
        if (unit == null || !unit->IsVisible) return null;

        return unit;
    }

    private int FindVisibleAddonIndex(string addonName, int max = 5)
    {
        for (int i = 1; i <= max; i++)
        {
            var a = _gui.GetAddonByName(addonName, i);
            if (a.IsNull) continue;

            var u = (AtkUnitBase*)a.Address;
            if (u != null && u->IsVisible)
                return i;
        }

        return -1;
    }

    private static AtkResNode* FindNodeById(AtkUldManager* uld, int nodeId)
    {
        if (uld == null) return null;

        var nodes = uld->NodeList;
        var count = uld->NodeListCount;
        if (nodes == null || count <= 0) return null;

        for (int i = 0; i < count; i++)
        {
            var n = nodes[i];
            if (n == null) continue;
            if (n->NodeId == nodeId) return n;
        }

        return null;
    }

    private static AtkResNode* FindNodeById(AtkComponentBase* comp, ushort nodeId)
    {
        if (comp == null) return null;

        var uld = &comp->UldManager;
        var nodes = uld->NodeList;
        var count = uld->NodeListCount;
        if (nodes == null || count <= 0) return null;

        for (int i = 0; i < count; i++)
        {
            var n = nodes[i];
            if (n == null) continue;
            if (n->NodeId == nodeId) return n;
        }

        return null;
    }

    private static string? ReadTextNode(AtkResNode* node)
    {
        if (node == null) return null;
        if (node->Type != NodeType.Text) return null;

        return ((AtkTextNode*)node)->NodeText.ToString();
    }

    #endregion

    #region Generic node readers

    public AtkComponentBase* GetAddonComponent(string addonName, int componentNodeId)
    {
        var unit = GetVisibleUnitBase(addonName, 1);
        if (unit == null) return null;

        var n = FindNodeById(&unit->UldManager, componentNodeId);
        if (n == null) return null;

        var compNode = (AtkComponentNode*)n;
        return compNode->Component;
    }

    public string? ReadAddonTextNode(string addonName, int nodeId)
    {
        var unit = GetVisibleUnitBase(addonName, 1);
        if (unit == null) return null;

        var n = FindNodeById(&unit->UldManager, nodeId);
        return ReadTextNode(n);
    }

    public string? ReadComponentTextNode(AtkComponentBase* comp, ushort nodeId)
    {
        var n = FindNodeById(comp, nodeId);
        return ReadTextNode(n);
    }

    #endregion

    #region Renderer helpers (list item renderers)

    public string? ReadRendererText(AtkComponentListItemRenderer* renderer, ushort nodeId)
        => GetRendererTextByNodeId(renderer, nodeId);

    public string? GetRendererTextByNodeId(AtkComponentListItemRenderer* renderer, ushort nodeId)
    {
        if (renderer == null) return null;

        var uld = &renderer->UldManager;
        var nodes = uld->NodeList;
        var count = uld->NodeListCount;
        if (nodes == null || count <= 0) return null;

        for (int i = 0; i < count; i++)
        {
            var n = nodes[i];
            if (n == null) continue;
            if (n->NodeId != nodeId) continue;

            return ReadTextNode(n);
        }

        return null;
    }

    public AtkResNode* GetRendererNodeById(AtkComponentListItemRenderer* renderer, ushort nodeId)
    {
        if (renderer == null) return null;

        var uld = &renderer->UldManager;
        var nodes = uld->NodeList;
        var count = uld->NodeListCount;
        if (nodes == null || count <= 0) return null;

        for (int i = 0; i < count; i++)
        {
            var n = nodes[i];
            if (n == null) continue;
            if (n->NodeId == nodeId) return n;
        }

        return null;
    }

    #endregion

    #region Market board (ItemSearchResult)

    /// <summary>
    /// Returns the ItemSearchResult list component when it exists, even if the window is still animating in.
    /// </summary>
    public AtkComponentList* GetMarketList()
    {
        // Don't require visible here; the list can be valid while the window animates in.
        var addon = _gui.GetAddonByName("ItemSearchResult", 1);
        if (addon.IsNull) return null;

        var unit = (AtkUnitBase*)addon.Address;
        if (unit == null) return null;

        var n = FindNodeById(&unit->UldManager, NodePaths.ItemSearchResult_ListNodeId);
        if (n == null) return null;

        var compNode = (AtkComponentNode*)n;
        var comp = compNode->Component;
        return comp != null ? (AtkComponentList*)comp : null;
    }

    public enum MarketProxyState
    {
        Unavailable,
        Loading,
        Ready,
    }

    public readonly record struct MarketProxyListing(ulong ListingId, ulong RetainerId, int UnitPrice, bool IsHq);

    /// <summary>
    /// Reads loaded market listings (up to 100) from the client's ItemSearch info proxy, independent of rendered rows.
    /// Returns Ready only when the data is complete, matches the expected item and agrees with the unfiltered list's row count.
    /// </summary>
    public MarketProxyState TryReadMarketProxy(uint expectedItemId, out List<MarketProxyListing> listings, out string reason)
    {
        listings = new List<MarketProxyListing>();
        reason = string.Empty;
        if (expectedItemId == 0)
        {
            reason = "no expected item id";
            return MarketProxyState.Unavailable;
        }

        var addonRef = _gui.GetAddonByName("ItemSearchResult", 1);
        if (addonRef.IsNull || !addonRef.IsVisible)
        {
            reason = "ItemSearchResult missing or hidden";
            return MarketProxyState.Unavailable;
        }

        var addon = (AddonItemSearchResult*)addonRef.Address;
        if (addon == null || addon->Results == null)
        {
            reason = "addon or Results list null";
            return MarketProxyState.Unavailable;
        }

        var info = InfoModule.Instance();
        if (info == null)
        {
            reason = "InfoModule null";
            return MarketProxyState.Unavailable;
        }

        var search = (InfoProxyItemSearch*)info->GetInfoProxyById(InfoProxyId.ItemSearch);
        if (search == null)
        {
            reason = "ItemSearch proxy null";
            return MarketProxyState.Unavailable;
        }

        var agentModule = AgentModule.Instance();
        var searchAgent = agentModule == null ? null : (AgentItemSearch*)agentModule->GetAgentByInternalId(AgentId.ItemSearch);
        var agentItemId = searchAgent == null ? 0u : searchAgent->ResultItemId;
        var reported = (int)Math.Min(search->ListingCount, 100u);
        var logicalRows = addon->Results->GetItemCount();
        var state = $"expected={expectedItemId} proxyItem={search->SearchItemId} agentItem={agentItemId} " +
                    $"waiting={search->WaitingForListings} proxyCount={search->ListingCount} logicalRows={logicalRows}";

        // WaitingForListings stays set during Compare Prices in practice, so it is logged but not used as a gate.
        // Item identity, count agreement and full row validation below decide readiness.
        if (search->SearchItemId != expectedItemId)
        {
            reason = $"proxy item mismatch; {state}";
            return MarketProxyState.Loading;
        }

        // Second, independent identity check from the item search agent (ignored when unset).
        if (agentItemId != 0 && agentItemId != expectedItemId)
        {
            reason = $"agent item mismatch; {state}";
            return MarketProxyState.Loading;
        }

        if (reported <= 0)
        {
            reason = $"proxy count zero; {state}";
            return MarketProxyState.Loading;
        }

        // The unfiltered list must have loaded every proxy entry.
        if (logicalRows != reported)
        {
            reason = $"row count mismatch; {state}";
            return MarketProxyState.Loading;
        }

        var buffer = (MarketBoardListing*)((byte*)search + 0x30);
        for (var i = 0; i < reported; i++)
        {
            var row = buffer[i];
            if (row.ListingId == 0 || row.ItemId != expectedItemId || row.Quantity == 0 ||
                row.UnitPrice == 0 || row.UnitPrice > int.MaxValue)
            {
                reason = $"invalid row {i} (listing={row.ListingId} item={row.ItemId} qty={row.Quantity} price={row.UnitPrice}); {state}";
                listings.Clear();
                return MarketProxyState.Loading;
            }

            listings.Add(new MarketProxyListing(row.ListingId, row.RetainerId, (int)row.UnitPrice, row.IsHqItem));
        }

        reason = state;
        return MarketProxyState.Ready;
    }

    public readonly record struct MarketBackingRow(int UnitPrice, int Quantity, string Retainer, bool IsHq);

    /// <summary>
    /// Reads the result addon's backing rows (all logical rows, reflects the active filter).
    /// Returns false unless the row count agrees with the logical list and every row parses.
    /// </summary>
    public bool TryReadMarketBackingRows(out List<MarketBackingRow> rows)
    {
        rows = new List<MarketBackingRow>();
        var addonRef = _gui.GetAddonByName("ItemSearchResult", 1);
        if (addonRef.IsNull || !addonRef.IsVisible)
            return false;

        var addon = (AddonItemSearchResult*)addonRef.Address;
        if (addon == null || addon->Results == null || addon->ListItems == null)
            return false;

        var count = addon->ListItemsCount;
        if (count <= 0 || count > 100 || addon->Results->GetItemCount() != count)
            return false;

        for (var i = 0; i < count; i++)
        {
            var item = addon->ListItems[i];
            var price = ParseGil(item.Price.ToString());
            var qty = ParseGil(item.Quantity.ToString());
            if (price is not > 0 || qty is not > 0)
            {
                rows.Clear();
                return false;
            }

            rows.Add(new MarketBackingRow(price.Value, qty.Value,
                item.Retainer.ToString().Trim('\'', ' '), item.IsHq));
        }

        return true;
    }

    /// <summary>
    /// Resolves the open sell editor's market slot from AgentRetainer, validated against the market snapshot.
    /// </summary>
    public bool TryGetEditorMarketSlot(out int slot)
    {
        slot = -1;
        var module = AgentModule.Instance();
        var agent = module == null ? null : (AgentRetainer*)module->GetAgentByInternalId(AgentId.Retainer);
        if (agent == null || agent->SellItemInventoryType != InventoryType.RetainerMarket)
            return false;

        var candidate = agent->SellItemInventorySlot;
        if (candidate < 0 || candidate >= 20)
            return false;

        slot = candidate;
        return true;
    }

    /// <summary>Returns the names of the current character's retainers keyed by retainer ID.</summary>
    public Dictionary<ulong, string> GetOwnRetainerNamesById()
    {
        var result = new Dictionary<ulong, string>();
        var manager = RetainerManager.Instance();
        if (manager == null || !manager->IsReady)
            return result;

        var count = manager->GetRetainerCount();
        for (uint i = 0; i < count; i++)
        {
            var retainer = manager->GetRetainerBySortedIndex(i);
            if (retainer == null || retainer->RetainerId == 0)
                continue;

            var name = retainer->NameString.ToString().Trim();
            if (name.Length > 0)
                result[retainer->RetainerId] = name;
        }

        return result;
    }

    /// <summary>
    /// Checks a market row renderer for the HQ icon flag instead of trusting text decorations.
    /// </summary>
    public bool RowIsHq(AtkComponentListItemRenderer* renderer)
    {
        var state = GetHqIconState(renderer);
        if (!state.HasValue)
            return false;

        return state.Value.Visible;
    }

    public HqIconState? GetHqIconState(AtkComponentListItemRenderer* renderer)
    {
        var n = GetRendererNodeById(renderer, NodePaths.HqIconNodeId);
        if (n == null)
            return null;

        return new HqIconState(
            Visible: n->IsVisible(),
            Flags: n->NodeFlags,
            DrawFlags: n->DrawFlags,
            Alpha: n->Color.A);
    }

    public HqIconState? DumpHqIconState(AtkComponentListItemRenderer* renderer, int rowIndex, Action<string> log)
    {
        var state = GetHqIconState(renderer);
        if (!state.HasValue)
        {
            log($"[HQ] row {rowIndex}: node {NodePaths.HqIconNodeId} not found");
            return null;
        }

        var value = state.Value;
        log($"[HQ] row {rowIndex}: visible={value.Visible} flags=0x{value.Flags:X} draw=0x{value.DrawFlags:X} alpha={value.Alpha}");
        return value;
    }

    public string GetItemSearchResultErrorMessage()
    {
        // Message is empty/null when there's no error/status.
        var raw = ReadAddonTextNode("ItemSearchResult", NodePaths.ItemSearchResult_ErrorMessageNodeId);
        return NormalizeStatusText(raw);
    }

    /// <summary>
    /// Normalizes the ItemSearchResult status string and classifies it into one of the well-known outcomes.
    /// </summary>
    public ItemSearchResultStatus GetItemSearchResultStatus(out string message)
    {
        message = GetItemSearchResultErrorMessage();
        if (string.IsNullOrWhiteSpace(message))
            return ItemSearchResultStatus.None;

        var statuses = ItemSearchResultStatusStringsLoader.Value;
        if (statuses.NoItems.Contains(message))
            return ItemSearchResultStatus.NoItemsFound;

        if (statuses.PleaseWait.Contains(message))
            return ItemSearchResultStatus.PleaseWaitRetry;

        return ItemSearchResultStatus.OtherMessage;
    }

    private static string NormalizeStatusText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var sb = new StringBuilder(raw.Length);
        var lastWasSpace = false;

        foreach (var ch in raw)
        {
            if (char.IsControl(ch))
                continue;

            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length == 0 || lastWasSpace)
                    continue;

                sb.Append(' ');
                lastWasSpace = true;
                continue;
            }

            sb.Append(char.ToLowerInvariant(ch));
            lastWasSpace = false;
        }

        return sb.ToString().Trim();
    }

    #endregion

    #region ItemSearchResult status string helpers

    private static readonly string[] DefaultNoItemsStatusFallbacks =
    {
        "No items found.",
        "No items found",
    };

    private static readonly string[] DefaultPleaseWaitStatusFallbacks =
    {
        "Please wait and try your search again.",
        "Please wait and try your search again",
    };

    private static ItemSearchResultStatusStrings LoadItemSearchResultStatusStrings()
    {
        var noItems = new HashSet<string>(StringComparer.Ordinal);
        var pleaseWait = new HashSet<string>(StringComparer.Ordinal);

        foreach (var fallback in DefaultNoItemsStatusFallbacks)
            AddNormalizedStatus(noItems, fallback);

        foreach (var fallback in DefaultPleaseWaitStatusFallbacks)
            AddNormalizedStatus(pleaseWait, fallback);

        try
        {
            var sheet = Svc.Data.GetExcelSheet<Addon>();
            if (sheet != null)
            {
                AddAddonRowString(noItems, sheet.GetRowOrDefault(1959));
                AddAddonRowString(pleaseWait, sheet.GetRowOrDefault(1997));
            }
        }
        catch
        {
            // Dalamud data unavailable; fall back to English literals.
        }

        return new ItemSearchResultStatusStrings(noItems, pleaseWait);
    }

    private static void AddAddonRowString(HashSet<string> bucket, Addon? row)
    {
        if (row == null)
            return;

        AddNormalizedStatus(bucket, row.Value.Text.ToString());
    }

    private static void AddNormalizedStatus(HashSet<string> bucket, string? raw)
    {
        var normalized = NormalizeStatusText(raw);
        if (!string.IsNullOrEmpty(normalized))
            bucket.Add(normalized);
    }

    private sealed class ItemSearchResultStatusStrings
    {
        public ItemSearchResultStatusStrings(HashSet<string> noItems, HashSet<string> pleaseWait)
        {
            NoItems = noItems;
            PleaseWait = pleaseWait;
        }

        public HashSet<string> NoItems { get; }

        public HashSet<string> PleaseWait { get; }
    }

    #endregion

    #region Inventory (new listings)

    /// <summary>
    /// Does a single pass over the four bag containers and returns the first slot plus total count for that item/quality.
    /// </summary>
    public InventoryLookupResult FindItemInInventory(uint baseItemId, bool isHq, HashSet<long>? excludedSlotKeys = null, int minSlotQuantity = 0)
    {
        var container = 0;
        var slot = 0;
        var totalCount = 0;

        if (baseItemId == 0)
            return new InventoryLookupResult(InventoryLookupStatus.NotFound, 0, 0, 0, 0);

        var itemRow = Svc.Data.GetExcelSheet<Item>()?.GetRowOrDefault(baseItemId);
        if (!itemRow.HasValue)
            return new InventoryLookupResult(InventoryLookupStatus.NotFound, 0, 0, 0, 0);

        var inv = InventoryManager.Instance();
        if (inv == null)
            return new InventoryLookupResult(InventoryLookupStatus.NotFound, 0, 0, 0, 0);

        var foundSellable = false;
        var foundMatchingUnsellable = false;
        uint firstUnsellableSpiritbondOrCollectability = 0;

        foreach (var type in SellScanContainers)
        {
            var cont = inv->GetInventoryContainer(type);
            if (cont == null || !cont->IsLoaded)
                continue;

            for (var i = 0; i < cont->Size; i++)
            {
                var s = cont->GetInventorySlot(i);
                if (s == null) continue;
                if (s->Quantity <= 0) continue;

                // Base item match (must compare BASE id, not the full ItemId which differs for HQ).
                var slotBaseId = s->GetBaseItemId();
                if (slotBaseId != baseItemId) continue;

                // Quality match
                var slotIsHq = IsSlotHq(s);
                if (slotIsHq != isHq) continue;

                if (!IsInventorySlotSellable(s, itemRow))
                {
                    if (!foundMatchingUnsellable)
                    {
                        foundMatchingUnsellable = true;
                        firstUnsellableSpiritbondOrCollectability = s->GetSpiritbondOrCollectability();
                    }

                    continue;
                }

                totalCount += (int)s->Quantity;
                if (totalCount >= 999999)
                    totalCount = 999999;

                var slotKey = ((long)(uint)type << 32) | (uint)i;
                if (!foundSellable && (excludedSlotKeys == null || !excludedSlotKeys.Contains(slotKey)) &&
                    (minSlotQuantity <= 0 || s->Quantity >= minSlotQuantity))
                {
                    container = (int)type;
                    slot = i;
                    foundSellable = true;
                }
            }
        }

        if (foundSellable)
            return new InventoryLookupResult(InventoryLookupStatus.FoundSellable, container, slot, totalCount, 0);

        if (foundMatchingUnsellable)
            return new InventoryLookupResult(InventoryLookupStatus.FoundOnlyUnsellable, 0, 0, 0,
                firstUnsellableSpiritbondOrCollectability);

        return new InventoryLookupResult(InventoryLookupStatus.NotFound, 0, 0, 0, 0);
    }

    public bool TryGetAutoListInventoryCandidates(
        HashSet<ulong>? blacklist,
        out List<AutoListInventoryCandidate> candidates)
    {
        candidates = new List<AutoListInventoryCandidate>();
        var inv = InventoryManager.Instance();
        if (inv == null)
            return false;

        var grouped = new Dictionary<ulong, AutoListInventoryCandidate>();
        foreach (var type in SellScanContainers)
        {
            var container = inv->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                return false;

            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot == null || slot->Quantity <= 0)
                    continue;

                var itemId = slot->GetBaseItemId();
                if (itemId == 0)
                    continue;

                var isHq = IsSlotHq(slot);
                var key = Configuration.MakeSellKey(itemId, isHq);
                if (blacklist?.Contains(key) == true)
                    continue;

                var itemRow = Svc.Data.GetExcelSheet<Item>()?.GetRowOrDefault(itemId);
                if (!IsInventorySlotSellable(slot, itemRow))
                    continue;

                var quantity = Math.Min((int)slot->Quantity, 999999);
                if (grouped.TryGetValue(key, out var existing))
                {
                    var total = Math.Min(999999, existing.TotalQuantity + quantity);
                    grouped[key] = existing with { TotalQuantity = total };
                }
                else
                {
                    grouped[key] = new AutoListInventoryCandidate(
                        itemId,
                        isHq,
                        itemRow?.Name.ToString().Trim() ?? string.Empty,
                        quantity);
                }
            }
        }

        candidates = grouped.Values
            .OrderBy(candidate => candidate.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.ItemId)
            .ThenBy(candidate => candidate.IsHq ? 1 : 0)
            .ToList();
        return true;
    }

    public VendorInventorySnapshot GetVendorInventorySnapshot()
    {
        var stacks = new List<VendorInventoryStack>();
        var inv = InventoryManager.Instance();
        if (inv == null)
            return new VendorInventorySnapshot(false, stacks);

        var containers = new[] { InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4 };
        foreach (var type in containers)
        {
            var container = inv->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                return new VendorInventorySnapshot(false, stacks);

            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot == null || slot->Quantity <= 0)
                    continue;
                var itemId = slot->GetBaseItemId();
                if (itemId == 0)
                    continue;
                var row = Svc.Data.GetExcelSheet<Item>()?.GetRowOrDefault(itemId);
                stacks.Add(new VendorInventoryStack(
                    (int)type, i, itemId, IsSlotHq(slot), (int)slot->Quantity,
                    row?.Name.ToString().Trim() ?? $"Item {itemId}", row.HasValue,
                    row.HasValue && !row.Value.IsUntradable, slot->IsCollectable(),
                    !slot->IsCollectable() && slot->GetSpiritbondOrCollectability() != 0,
                    row?.PriceLow ?? 0));
            }
        }
        return new VendorInventorySnapshot(true, stacks);
    }

    public bool TryEnsureInventoryWindowOpen()
    {
        var module = AgentModule.Instance();
        if (module == null) return false;
        var inventoryAgent = module->GetAgentByInternalId(AgentId.Inventory);
        if (inventoryAgent == null) return false;
        var addonId = inventoryAgent->GetAddonId();
        if (addonId == 0)
        {
            inventoryAgent->Show();
            return false;
        }
        var addon = RaptureAtkUnitManager.Instance()->GetAddonById((ushort)addonId);
        if (addon == null)
        {
            inventoryAgent->Show();
            return false;
        }
        if (!addon->IsVisible)
        {
            addon->Open(1);
            return false;
        }
        return true;
    }

    public bool IsInventoryWindowVisible()
    {
        var module = AgentModule.Instance();
        if (module == null) return false;
        var inventoryAgent = module->GetAgentByInternalId(AgentId.Inventory);
        if (inventoryAgent == null) return false;
        var addonId = inventoryAgent->GetAddonId();
        var unitManager = RaptureAtkUnitManager.Instance();
        if (addonId == 0 || unitManager == null) return false;
        var addon = unitManager->GetAddonById((ushort)addonId);
        return addon != null && addon->IsVisible;
    }

    public bool TryOpenInventoryContextMenu(InventoryType containerType, int slotIndex)
    {
        var module = AgentModule.Instance();
        if (module == null) return false;
        var inventoryAgent = module->GetAgentByInternalId(AgentId.Inventory);
        var contextAgent = (AgentInventoryContext*)module->GetAgentByInternalId(AgentId.InventoryContext);
        if (inventoryAgent == null || contextAgent == null || !TryEnsureInventoryWindowOpen()) return false;
        contextAgent->OpenForItemSlot(containerType, slotIndex, 0, inventoryAgent->GetAddonId());
        return true;
    }

    public bool IsRetainerSellContextMenuOpen()
    {
        var module = AgentModule.Instance();
        if (module == null) return false;
        var agent = (AgentInventoryContext*)module->GetAgentByInternalId(AgentId.InventoryContext);
        if (agent == null || !agent->IsAgentActive()) return false;
        var addonId = agent->GetAddonId();
        if (addonId == 0) return false;
        var addon = RaptureAtkUnitManager.Instance()->GetAddonById((ushort)addonId);
        return addon != null && addon->IsVisible;
    }

    public bool TrySelectLiveRetainerVendorSell(
        int container, int slotIndex, uint itemId, bool isHq, int quantity,
        ulong expectedRetainerId, out bool selectionAttempted, out string diagnostic, System.Action? beforeSelection = null)
    {
        selectionAttempted = false;
        diagnostic = string.Empty;
        if (!TryGetActiveRetainer(out var retainerId, out var retainerName) || retainerId != expectedRetainerId)
        {
            diagnostic = $"active retainer mismatch; expected={expectedRetainerId}";
            return false;
        }
        var module = AgentModule.Instance();
        if (module == null)
        {
            diagnostic = $"retainer={retainerName}#{retainerId}; AgentModule unavailable";
            return false;
        }
        var agent = (AgentInventoryContext*)module->GetAgentByInternalId(AgentId.InventoryContext);
        if (agent == null)
        {
            diagnostic = $"retainer={retainerName}#{retainerId}; InventoryContext agent unavailable";
            return false;
        }

        var addonId = agent->GetAddonId();
        var unitManager = RaptureAtkUnitManager.Instance();
        var addon = addonId == 0 || unitManager == null ? null : unitManager->GetAddonById((ushort)addonId);
        var visible = addon != null && addon->IsVisible;
        var target = agent->TargetInventorySlot;
        var actualItemId = target == null ? 0u : target->GetBaseItemId();
        var actualHq = target != null && target->IsHighQuality();
        var actualQuantity = target == null ? 0 : (int)target->Quantity;
        var targetMatches = target != null && agent->TargetInventoryId == (InventoryType)container &&
                            agent->TargetInventorySlotId == slotIndex && actualItemId == itemId &&
                            actualHq == isHq && actualQuantity == quantity;
        var contextAddon = Svc.GameGui.GetAddonByName("ContextMenu", 1);
        if (contextAddon.IsNull || !contextAddon.IsVisible)
        {
            diagnostic = $"retainer={retainerName}#{retainerId}; context menu addon unavailable; agentActive={agent->IsAgentActive()}, addonId={addonId}, targetMatches={targetMatches}";
            return false;
        }
        if (!visible || !targetMatches)
        {
            diagnostic = $"retainer={retainerName}#{retainerId}; contextVisible={visible}; requested={container}/{slotIndex} item={itemId} HQ={isHq} qty={quantity}; actual={agent->TargetInventoryId}/{agent->TargetInventorySlotId} item={actualItemId} HQ={actualHq} qty={actualQuantity}; targetMatches={targetMatches}";
            return false;
        }

        try
        {
            var contextMenu = new AddonMaster.ContextMenu(contextAddon.Address);
            var entries = contextMenu.Entries;
            var rowCount = contextMenu.ListComponent == null ? 0 : contextMenu.ListItems.Count;
            var renderedEntryDetails = entries.Select((entry, index) =>
            {
                var text = (entry.Text ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Replace('|', '/');
                if (text.Length > 100) text = text[..100] + "…";
                return $"{index}:'{text}' enabled={entry.Enabled} rendered={index < rowCount}";
            });
            var matching = entries.Select((entry, index) => (entry, index))
                .Where(pair => string.Equals(pair.entry.Text?.Trim(), "Have Retainer Sell Items", StringComparison.Ordinal))
                .ToArray();
            diagnostic = $"retainer={retainerName}#{retainerId}; targetMatches=True; entries={entries.Length}; renderedRows={rowCount}; matches={matching.Length}; visibleEntries=[{string.Join(" | ", renderedEntryDetails)}]";
            if (matching.Length != 1) return false;
            var (sellEntry, displayIndex) = matching[0];
            var rendered = displayIndex < rowCount;
            diagnostic += $"; sellActionIndex={displayIndex}; text='{sellEntry.Text}'; enabled={sellEntry.Enabled}; rendered={rendered}";
            if (!rendered || !sellEntry.Enabled) return false;

            // Revalidate target immediately before touching the live menu entry.
            if (!TryGetActiveRetainer(out var currentRetainerId, out _) || currentRetainerId != expectedRetainerId ||
                !agent->IsAgentActive() || agent->TargetInventorySlot == null ||
                agent->TargetInventoryId != (InventoryType)container || agent->TargetInventorySlotId != slotIndex ||
                agent->TargetInventorySlot->GetBaseItemId() != itemId ||
                agent->TargetInventorySlot->IsHighQuality() != isHq || agent->TargetInventorySlot->Quantity != quantity)
            {
                diagnostic += "; final target revalidation failed";
                return false;
            }

            beforeSelection?.Invoke();
            selectionAttempted = true;
            var selected = sellEntry.Select();
            diagnostic += $"; selectionReturn={selected}";
            return true;
        }
        catch (Exception ex)
        {
            diagnostic = $"retainer={retainerName}#{retainerId}; visible-entry selection exception={ex.GetType().Name}: {ex.Message}";
            return selectionAttempted;
        }
    }

    public bool TrySelectLiveRetainerReturnListing(
        int visibleIndex,
        RetainerMarketListing expectedListing,
        IReadOnlyList<RetainerMarketListing> expectedMarketSnapshot,
        ulong expectedRetainerId,
        out bool selectionAttempted,
        out string diagnostic)
    {
        selectionAttempted = false;
        diagnostic = string.Empty;
        if (!TryGetActiveRetainer(out var retainerId, out var retainerName) ||
            retainerId != expectedRetainerId)
        {
            diagnostic = $"active retainer mismatch; expected={expectedRetainerId} actual={retainerId}";
            return false;
        }

        if (!TryGetRetainerMarketListings(out var listings) ||
            !MarketSnapshotMatchesBySlot(expectedMarketSnapshot, listings) ||
            listings.Count(listing => listing.Slot == expectedListing.Slot) != 1 ||
            listings.Single(listing => listing.Slot == expectedListing.Slot) != expectedListing)
        {
            diagnostic = $"market slot or complete market snapshot changed; visibleRow={visibleIndex} expectedMarketSlot={expectedListing.Slot} expected={expectedListing}";
            return false;
        }

        var addon = Svc.GameGui.GetAddonByName("ContextMenu", 1);
        if (addon.IsNull || !addon.IsVisible)
        {
            diagnostic = $"retainer={retainerName}#{retainerId}; ContextMenu unavailable";
            return false;
        }

        try
        {
            var menu = new AddonMaster.ContextMenu(addon.Address);
            var entries = menu.Entries;
            var rowCount = menu.ListComponent == null ? 0 : menu.ListItems.Count;
            var matching = entries.Select((entry, index) => (entry, index))
                .Where(pair => string.Equals(pair.entry.Text?.Trim(), "Return Items to Inventory", StringComparison.Ordinal))
                .ToArray();
            var entrySummary = string.Join("|", entries.Select((entry, index) =>
                $"{index}:{entry.Text}[enabled={entry.Enabled},native={entry.IsNativeEntry},callbackIndex={entry.Index},listIndex={entry.ListIndex}]"));
            diagnostic = $"retainer={retainerName}#{retainerId}; listingRow={visibleIndex}; marketSlot={expectedListing.Slot}; target={expectedListing.ItemId} HQ={expectedListing.IsHq} qty={expectedListing.Quantity}; menuEntries={entries.Length}; renderedRows={rowCount}; matches={matching.Length}; entries=[{entrySummary}]";
            if (matching.Length != 1)
                return false;

            var (entry, displayIndex) = matching[0];
            if (displayIndex >= rowCount || !entry.Enabled || !entry.IsNativeEntry)
            {
                diagnostic += $"; action rendered={displayIndex < rowCount} enabled={entry.Enabled} native={entry.IsNativeEntry} entryIndex={entry.Index} listIndex={entry.ListIndex}";
                return false;
            }

            if (!TryGetActiveRetainer(out var currentRetainerId, out _) || currentRetainerId != expectedRetainerId ||
                !TryGetRetainerMarketListings(out var currentListings) ||
                !MarketSnapshotMatchesBySlot(expectedMarketSnapshot, currentListings) ||
                currentListings.Count(listing => listing.Slot == expectedListing.Slot) != 1 ||
                currentListings.Single(listing => listing.Slot == expectedListing.Slot) != expectedListing)
            {
                diagnostic += "; final retainer/market-slot revalidation failed";
                return false;
            }

            selectionAttempted = true;
            var selected = entry.Select();
            diagnostic += $"; action='Return Items to Inventory'; displayedIndex={displayIndex}; entryIndex={entry.Index}; listIndex={entry.ListIndex}; native={entry.IsNativeEntry}; callback=(0,{entry.Index},0); selectReturned={selected}";
            return selected;
        }
        catch (Exception ex)
        {
            diagnostic = $"retainer={retainerName}#{retainerId}; return-action resolution failed: {ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private static bool MarketSnapshotMatchesBySlot(
        IReadOnlyList<RetainerMarketListing> expected,
        IReadOnlyList<RetainerMarketListing> actual)
        => expected.Count == actual.Count &&
           expected.OrderBy(listing => listing.Slot).SequenceEqual(actual.OrderBy(listing => listing.Slot));

    public void DismissInventoryContextMenu()
    {
        var module = AgentModule.Instance();
        if (module == null) return;
        var agent = module->GetAgentByInternalId(AgentId.InventoryContext);
        if (agent != null && agent->IsAgentActive()) agent->Hide();
    }

    public bool TryGetInventorySlot(InventoryType containerType, int slotIndex, out InventoryItem* inventorySlot)
    {
        inventorySlot = null;

        if (slotIndex < 0)
            return false;

        var inv = InventoryManager.Instance();
        if (inv == null)
            return false;

        var container = inv->GetInventoryContainer(containerType);
        if (container == null || !container->IsLoaded || slotIndex >= container->Size)
            return false;

        inventorySlot = container->GetInventorySlot(slotIndex);
        return inventorySlot != null;
    }

    /// <summary>
    /// Returns the native active-listing count for a retainer matched by unique normalized name in the ready roster,
    /// or null when the roster is not ready, the match is missing/ambiguous, or the count is out of range.
    /// </summary>
    public int? GetRetainerListedCountByName(string normalizedName)
    {
        var manager = RetainerManager.Instance();
        if (manager == null || !manager->IsReady || string.IsNullOrWhiteSpace(normalizedName))
            return null;

        var matches = 0;
        int? found = null;
        var count = manager->GetRetainerCount();
        for (uint i = 0; i < count; i++)
        {
            var retainer = manager->GetRetainerBySortedIndex(i);
            if (retainer == null || retainer->RetainerId == 0)
                continue;

            var name = RetainerRepricer.Configuration.NormalizeRetainerName(retainer->NameString.ToString().Trim());
            if (!string.Equals(name, normalizedName, StringComparison.OrdinalIgnoreCase))
                continue;

            matches++;
            found = retainer->MarketItemCount <= 20 ? retainer->MarketItemCount : null;
        }

        return matches == 1 ? found : null;
    }

    public bool TryGetActiveRetainer(out ulong retainerId, out string name)
    {
        retainerId = 0;
        name = string.Empty;

        var manager = RetainerManager.Instance();
        if (manager == null || !manager->IsReady)
            return false;

        var retainer = manager->GetActiveRetainer();
        if (retainer == null || !retainer->Available || retainer->RetainerId == 0)
            return false;

        var retainerName = retainer->NameString.ToString().Trim();
        if (retainerName.Length == 0)
            return false;

        retainerId = retainer->RetainerId;
        name = retainerName;
        return true;
    }

    public static bool IsMarketListable(Item? itemRow)
        => itemRow.HasValue && !itemRow.Value.IsUntradable && itemRow.Value.ItemSearchCategory.RowId != 0;

    public static bool IsInventorySlotSellable(InventoryItem* inventorySlot, Item? itemRow)
    {
        if (inventorySlot == null)
            return false;

        if (!IsMarketListable(itemRow))
            return false;

        return inventorySlot->IsCollectable() || inventorySlot->GetSpiritbondOrCollectability() == 0;
    }

    private static bool IsSlotHq(FFXIVClientStructs.FFXIV.Client.Game.InventoryItem* s)
    {
        return s->IsHighQuality();
    }

    /// <summary>
    /// Fires the InventoryGrid callback that opens RetainerSell for the given container/slot when the grid is visible.
    /// </summary>
    public bool TryOpenRetainerSellFromInventory(int container, int slot)
    {
        var unit = ResolveInventoryGridUnit();
        if (unit == null)
            return false;

        // Observed callback signature (InventoryGrid):
        // Callback.Fire(unit, 15, container, slot)
        Callback.Fire(unit, updateState: true, 15, container, slot);
        return true;
    }

    public void DumpInventoryGridState(uint itemId, Action<string> log)
    {
        var itemRow = Svc.Data.GetExcelSheet<Item>()?.GetRowOrDefault(itemId);
        if (!itemRow.HasValue)
        {
            log($"[INV][Grid] Item sheet row not found for itemId={itemId}.");
            return;
        }

        var targetLocations = new List<(InventoryType Container, int Slot)>();
        var inventory = InventoryManager.Instance();
        if (inventory != null)
        {
            foreach (var containerType in SellScanContainers)
            {
                var container = inventory->GetInventoryContainer(containerType);
                if (container == null || !container->IsLoaded)
                    continue;

                for (var slotIndex = 0; slotIndex < container->Size; slotIndex++)
                {
                    var slot = container->GetInventorySlot(slotIndex);
                    if (slot != null && slot->Quantity > 0 && slot->GetBaseItemId() == itemId)
                        targetLocations.Add((containerType, slotIndex));
                }
            }
        }

        log($"[INV][Grid] Target itemId={itemId} itemSheetIconId={itemRow.Value.Icon} locations={string.Join(", ", targetLocations.Select(x => $"{x.Container}:{x.Slot}"))}");

        if (targetLocations.Count == 0)
        {
            log($"[INV][Grid] No loaded inventory location found for itemId={itemId}.");
            return;
        }

        var rendererCount = 0;
        foreach (var location in targetLocations)
        {
            foreach (var addonName in GetInventoryGridAddonNames(location.Container))
            {
                for (var addonIndex = 1; addonIndex <= 10; addonIndex++)
                {
                    var addon = _gui.GetAddonByName(addonName, addonIndex);
                    if (addon.IsNull)
                        continue;

                    var unit = (AtkUnitBase*)addon.Address;
                    if (unit == null || !unit->IsVisible)
                        continue;

                    var grid = (AddonInventoryGrid*)unit;
                    var slotIndex = location.Slot;
                    if (slotIndex < 0 || slotIndex >= 35)
                        continue;

                    var dragDrop = grid->Slots[slotIndex].Value;
                    if (dragDrop == null)
                    {
                        log($"[INV][Grid] target={location.Container}:{location.Slot} addon={addonName} index={addonIndex} slot={slotIndex} component=null");
                        continue;
                    }

                    rendererCount++;
                    var icon = dragDrop->AtkComponentIcon;
                    var iconImage = icon == null ? null : icon->IconImage;
                    var ownerNode = dragDrop->AtkResNode;

                    var ownerState = ownerNode == null
                        ? "owner=null"
                        : $"ownerVisible={ownerNode->IsVisible()} ownerFlags=0x{ownerNode->NodeFlags:X} ownerDraw=0x{ownerNode->DrawFlags:X} ownerAlpha={ownerNode->Color.A}";
                    var iconState = icon == null
                        ? "icon=null"
                        : $"iconId={icon->IconId} iconFlags=0x{icon->Flags:X}";
                    var imageState = iconImage == null
                        ? "image=null"
                        : $"imageVisible={iconImage->IsVisible()} imageFlags=0x{iconImage->NodeFlags:X} imageDraw=0x{iconImage->DrawFlags:X} imageColor=({iconImage->Color.R},{iconImage->Color.G},{iconImage->Color.B},{iconImage->Color.A})";

                    log($"[INV][Grid] target={location.Container}:{location.Slot} addon={addonName} index={addonIndex} slot={slotIndex} componentFlags=0x{dragDrop->ComponentFlags:X} acceptedType={dragDrop->AcceptedType} visibilityFlags={dragDrop->VisibilityFlags} inputMode={dragDrop->InputMode} dragFlags=0x{dragDrop->Flags:X}({dragDrop->Flags}) {iconState} {imageState} {ownerState}");
                }
            }
        }

        log(rendererCount == 0
            ? $"[INV][Grid] No visible mapped renderer found for itemId={itemId}."
            : $"[INV][Grid] Found {rendererCount} visible mapped renderer(s) for itemId={itemId}.");
    }

    private static string[] GetInventoryGridAddonNames(InventoryType containerType)
        => containerType switch
        {
            InventoryType.Inventory1 => new[] { "InventoryGrid0" },
            InventoryType.Inventory2 => new[] { "InventoryGrid1" },
            InventoryType.Inventory3 => new[] { "InventoryGrid0E" },
            InventoryType.Inventory4 => new[] { "InventoryGrid1E" },
            InventoryType.Crystals => new[] { "InventoryGrid2E", "InventoryGrid3E" },
            _ => Array.Empty<string>(),
        };

    private AtkUnitBase* ResolveInventoryGridUnit()
    {
        foreach (var addonName in InventoryGridAddonNames)
        {
            var unit = FindVisibleInventoryGrid(addonName);
            if (unit != null)
                return unit;
        }

        return null;
    }

    private AtkUnitBase* FindVisibleInventoryGrid(string addonName)
    {
        const int maxIndexSearch = 10;
        var idx = FindVisibleAddonIndex(addonName, maxIndexSearch);
        if (idx < 0)
            return null;

        var addon = _gui.GetAddonByName(addonName, idx);
        if (addon.IsNull)
            return null;

        var unit = (AtkUnitBase*)addon.Address;
        if (unit == null || !unit->IsVisible)
            return null;

        return unit;
    }

    #endregion

    #region RetainerList

    /// <summary>
    /// Returns the visible RetainerList component so callers can count or read renderer text nodes.
    /// </summary>
    public AtkComponentList* GetRetainerList()
    {
        var unit = GetVisibleUnitBase("RetainerList", 1);
        if (unit == null) return null;

        var n = FindNodeById(&unit->UldManager, NodePaths.RetainerListNodeId);
        if (n == null) return null;

        var compNode = (AtkComponentNode*)n;
        var comp = compNode->Component;
        return comp != null ? (AtkComponentList*)comp : null;
    }

    #endregion

    #region RetainerSell (item name + asking price)

    public string? ReadRetainerSellItemNameRaw()
        => ReadAddonTextNode("RetainerSell", NodePaths.RetainerSell_ItemNameNodeId);

    // Back-compat shim (existing callers).
    public string? ReadRetainerSellItemName()
        => ReadRetainerSellItemNameRaw();

    public bool TryResolveRetainerMarketListingForEditor(
        out RetainerMarketListing resolvedListing,
        out List<RetainerMarketListing> listingSnapshot,
        out string diagnostic)
    {
        resolvedListing = default;
        listingSnapshot = new List<RetainerMarketListing>();
        diagnostic = string.Empty;

        var actualName = GetRetainerSellItemNameDisplay(stripHqGlyph: true)?.Trim() ?? string.Empty;
        var actualHq = IsRetainerSellItemHq();
        var actualPrice = ReadRetainerSellAskingPrice();
        var addon = Svc.GameGui.GetAddonByName("RetainerSell", 1);
        if (addon.IsNull || !addon.IsVisible)
        {
            diagnostic = "RetainerSell unavailable";
            return false;
        }

        var addonUnit = (AtkUnitBase*)addon.Address;
        if (addonUnit == null)
        {
            diagnostic = "RetainerSell unit unavailable";
            return false;
        }

        int actualQuantity;
        try
        {
            actualQuantity = new AddonMaster.RetainerSell(addonUnit).Quantity;
        }
        catch (Exception ex)
        {
            diagnostic = $"RetainerSell quantity unreadable: {ex.GetType().Name}: {ex.Message}";
            return false;
        }
        if (actualName.Length == 0 || actualPrice is null || actualQuantity <= 0)
        {
            diagnostic = $"editor identity unreadable: name='{actualName}' HQ={actualHq} price={actualPrice?.ToString() ?? "null"} qty={actualQuantity}";
            return false;
        }

        if (!TryGetRetainerMarketListings(out listingSnapshot))
        {
            diagnostic = $"RetainerMarket snapshot unavailable; editor name='{actualName}' HQ={actualHq} price={actualPrice} qty={actualQuantity}";
            return false;
        }

        // Prefer the agent's slot when it agrees with every editor field; otherwise use the unique-match resolver.
        if (TryGetEditorMarketSlot(out var agentSlot))
        {
            var byAgent = listingSnapshot.Where(listing => listing.Slot == agentSlot).ToArray();
            var agentName = byAgent.Length == 1
                ? Svc.Data.GetExcelSheet<Item>()?.GetRowOrDefault(byAgent[0].ItemId)?.Name.ToString().Trim()
                : null;
            if (byAgent.Length == 1 && byAgent[0].IsHq == actualHq &&
                byAgent[0].UnitPrice == actualPrice.Value && byAgent[0].Quantity == actualQuantity &&
                !string.IsNullOrWhiteSpace(agentName) &&
                (string.Equals(agentName, actualName, StringComparison.OrdinalIgnoreCase) ||
                 agentName.StartsWith(actualName, StringComparison.OrdinalIgnoreCase)))
            {
                resolvedListing = byAgent[0];
                diagnostic = $"editor identity from agent slot={agentSlot} item={resolvedListing.ItemId} HQ={actualHq} qty={actualQuantity} price={actualPrice}";
                return true;
            }
        }

        var itemSheet = Svc.Data.GetExcelSheet<Item>();
        var candidateItemIds = listingSnapshot
            .Select(listing => listing.ItemId)
            .Distinct()
            .Where(candidateId =>
            {
                var candidate = itemSheet?.GetRowOrDefault(candidateId);
                var candidateName = candidate?.Name.ToString().Trim();
                return !string.IsNullOrWhiteSpace(candidateName) &&
                       (string.Equals(candidateName, actualName, StringComparison.OrdinalIgnoreCase) ||
                        candidateName.StartsWith(actualName, StringComparison.OrdinalIgnoreCase));
            })
            .ToHashSet();

        var candidates = listingSnapshot
            .Where(listing => candidateItemIds.Contains(listing.ItemId) &&
                              listing.IsHq == actualHq &&
                              listing.UnitPrice == actualPrice.Value &&
                              listing.Quantity == actualQuantity)
            .ToArray();

        diagnostic = $"editor name='{actualName}' HQ={actualHq} qty={actualQuantity} price={actualPrice}; nameCandidates={candidateItemIds.Count}; fullIdentityMatches={candidates.Length}; matches=[{string.Join(",", candidates.Select(candidate => $"slot{candidate.Slot}:item{candidate.ItemId}"))}]";
        if (candidates.Length != 1)
        {
            diagnostic += candidates.Length == 0 ? "; resolution=unresolved" : "; resolution=ambiguous";
            return false;
        }

        resolvedListing = candidates[0];
        diagnostic += $"; resolvedMarketSlot={resolvedListing.Slot}";
        return true;
    }
    public string SanitizeRetainerSellItemName(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;

        var allowExtendedCharacters = IsJapaneseClient;

        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (IsAllowedRetainerSellCharacter(ch, allowExtendedCharacters))
                sb.Append(ch);
        }

        var s = sb.ToString().Trim();

        // Known prefix leak: "H'I(" before the real name, no closing ')'.
        var openParen = s.IndexOf('(');
        if (openParen >= 0 && openParen <= 6 && s.IndexOf(')', openParen + 1) < 0)
            s = s[(openParen + 1)..].TrimStart();

        // Prefix leak variant: "H%I&Name..." (and similar).
        // If there's an '&' very early (before the first space), assume payload prefix and cut after '&'.
        s = StripEarlyDelimiterPrefix(s);

        // Tail artifacts (IH / IH', etc.).
        s = StripRetainerSellPayloadArtifacts(s);

        // Normalize whitespace.
        return string.Join(" ", s.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim();
    }

    private static bool IsAllowedRetainerSellCharacter(char ch, bool allowExtendedCharacters)
    {
        if (ch == RetainerSell_HqGlyphChar)
            return true;

        if (char.IsControl(ch))
            return false;

        if (!allowExtendedCharacters)
            return ch >= 0x20 && ch <= 0x7E;

        return true;
    }

    private static string StripEarlyDelimiterPrefix(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;

        var firstSpace = s.IndexOf(' ');
        if (firstSpace < 0) firstSpace = s.Length;

        var amp = s.IndexOf('&');
        if (amp >= 0 && amp < firstSpace && amp <= 8)
            return s[(amp + 1)..].TrimStart();

        return s;
    }

    private static string StripRetainerSellPayloadArtifacts(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;

        s = s.Trim();

        if (s.EndsWith("IH'", StringComparison.Ordinal))
            s = s[..^3].TrimEnd();
        else if (s.EndsWith("IH", StringComparison.Ordinal))
            s = s[..^2].TrimEnd();

        while (s.Length > 0)
        {
            var last = s[^1];
            if (last == '\'' || last == ')' || last == '(')
                s = s[..^1].TrimEnd();
            else
                break;
        }

        return s;
    }


    public bool RetainerSellNameContainsHqGlyph(string? raw)
        => !string.IsNullOrEmpty(raw) && raw.IndexOf(RetainerSell_HqGlyphChar) >= 0;

    public bool IsRetainerSellItemHq()
        => RetainerSellNameContainsHqGlyph(ReadRetainerSellItemNameRaw());

    public string GetRetainerSellItemNameDisplay(bool stripHqGlyph = true)
    {
        var raw = ReadRetainerSellItemNameRaw();
        var cleaned = SanitizeRetainerSellItemName(raw);

        if (stripHqGlyph)
            cleaned = cleaned.Replace(RetainerSell_HqGlyphChar.ToString(), string.Empty).Trim();

        return cleaned;
    }

    public string? ReadRetainerSellAskingPriceText()
    {
        var comp = GetAddonComponent("RetainerSell", NodePaths.RetainerSell_AskingPriceNumericNodeId);
        if (comp == null) return null;

        return ReadComponentTextNode(comp, NodePaths.RetainerSell_AskingPriceTextNodeId);
    }

    public int? ReadRetainerSellAskingPrice()
        => ParseGil(ReadRetainerSellAskingPriceText());

    /// <summary>
    /// Reads the RetainerSell quantity: the numeric input's value and maximum (AddonRetainerSell->Quantity)
    /// and the addon's own quantity atk value. Returns false when the window or both readings are unavailable.
    /// </summary>
    public bool TryReadRetainerSellQuantity(out int atkValue, out int fieldValue, out int fieldMax)
    {
        atkValue = -1;
        fieldValue = -1;
        fieldMax = 0;

        var addon = Svc.GameGui.GetAddonByName("RetainerSell", 1);
        if (addon.IsNull || !addon.IsVisible)
            return false;

        var unit = (AtkUnitBase*)addon.Address;
        if (unit == null)
            return false;

        try
        {
            atkValue = new AddonMaster.RetainerSell(unit).Quantity;
        }
        catch
        {
            atkValue = -1;
        }

        try
        {
            var sell = (FFXIVClientStructs.FFXIV.Client.UI.AddonRetainerSell*)unit;
            var input = sell->Quantity;
            if (input != null)
            {
                fieldValue = input->Value;
                fieldMax = input->Data.Max;
            }
        }
        catch
        {
            fieldValue = -1;
            fieldMax = 0;
        }

        return atkValue >= 0 || fieldValue >= 0;
    }

    #endregion

    #region RetainerSellList (listed count)

    public bool TryGetRetainerMarketListings(out List<RetainerMarketListing> listings)
    {
        listings = new List<RetainerMarketListing>();
        var inventory = InventoryManager.Instance();
        if (inventory == null)
            return false;

        var market = inventory->GetInventoryContainer(InventoryType.RetainerMarket);
        if (market == null || !market->IsLoaded)
            return false;

        for (var slotIndex = 0; slotIndex < market->Size; slotIndex++)
        {
            var slot = market->GetInventorySlot(slotIndex);
            if (slot == null || slot->Quantity <= 0)
                continue;

            var itemId = slot->GetBaseItemId();
            if (itemId == 0)
                return false;

            listings.Add(new RetainerMarketListing(
                slotIndex,
                itemId,
                slot->IsHighQuality(),
                (int)slot->Quantity,
                (int)Math.Min((ulong)int.MaxValue, inventory->GetRetainerMarketPrice((short)slotIndex))));
        }

        return true;
    }

    public bool TryGetPlayerInventoryState(uint itemId, bool isHq, out int quantity, out bool hasEmptySlot)
    {
        quantity = 0;
        hasEmptySlot = false;
        if (itemId == 0)
            return false;

        var inventory = InventoryManager.Instance();
        if (inventory == null)
            return false;

        foreach (var type in new[]
                 {
                     InventoryType.Inventory1,
                     InventoryType.Inventory2,
                     InventoryType.Inventory3,
                     InventoryType.Inventory4,
                 })
        {
            var container = inventory->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                return false;

            for (var index = 0; index < container->Size; index++)
            {
                var slot = container->GetInventorySlot(index);
                if (slot == null)
                    return false;
                if (slot->Quantity <= 0)
                {
                    hasEmptySlot = true;
                    continue;
                }

                if (slot->GetBaseItemId() == itemId && slot->IsHighQuality() == isHq)
                    quantity = Math.Min(999999, quantity + (int)slot->Quantity);
            }
        }

        return true;
    }

    public string? ReadRetainerSellListCountText()
        => ReadAddonTextNode("RetainerSellList", NodePaths.RetainerSellList_CountNodeId);

    public int? ReadRetainerSellListListedCount()
        => ParseListedCount(ReadRetainerSellListCountText());

    public (int? listed, int? max) ReadRetainerSellListListedAndMax()
    {
        var raw = ReadRetainerSellListCountText();
        if (string.IsNullOrWhiteSpace(raw)) return (null, null);

        // Parse "N/20" (max may change later).
        int left = 0, right = 0;
        bool anyLeft = false, anyRight = false;
        bool onRight = false;

        foreach (var ch in raw)
        {
            if (ch == '/') { onRight = true; continue; }

            if (ch >= '0' && ch <= '9')
            {
                if (!onRight)
                {
                    anyLeft = true;
                    left = (left * 10) + (ch - '0');
                }
                else
                {
                    anyRight = true;
                    right = (right * 10) + (ch - '0');
                }
            }
        }

        return (anyLeft ? left : null, anyRight ? right : null);
    }

    #endregion

    #region Parsing helpers

    public static int? ParseGil(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;

        long value = 0;
        bool any = false;

        foreach (var ch in s)
        {
            if (ch >= '0' && ch <= '9')
            {
                any = true;
                value = (value * 10) + (ch - '0');
                if (value > int.MaxValue) return int.MaxValue;
            }
        }

        return any ? (int)value : null;
    }

    public static int? ParseListedCount(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;

        int value = 0;
        bool any = false;

        foreach (var ch in s)
        {
            if (ch == '/') break;

            if (ch >= '0' && ch <= '9')
            {
                any = true;
                value = (value * 10) + (ch - '0');
                if (value > 999) return 999;
            }
        }

        return any ? value : null;
    }

    #endregion

    #region Debug helpers

    public void DumpAddonNodeList(string addonName, Action<string> log)
    {
        var addon = _gui.GetAddonByName(addonName, 1);
        if (addon.IsNull)
        {
            log("[NodeList] addon not open");
            return;
        }

        var unit = (AtkUnitBase*)addon.Address;
        if (unit == null)
        {
            log("[NodeList] unit null");
            return;
        }

        var nl = unit->UldManager.NodeList;
        var count = unit->UldManager.NodeListCount;

        log($"[NodeList] {addonName} NodeListCount={count}");

        if (nl == null || count <= 0) return;

        for (int i = 0; i < count; i++)
        {
            var n = nl[i];
            if (n == null) continue;

            log($"[NodeList] i={i} id={n->NodeId} type={n->Type} x={n->X} y={n->Y}");
        }
    }

    public static string DumpNonAsciiCodepoints(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "<null/empty>";

        var sb = new StringBuilder();
        foreach (var ch in raw)
        {
            if (ch < 0x20 || ch > 0x7E)
                sb.Append($"U+{(int)ch:X4} ");
        }

        return sb.Length == 0 ? "<none>" : sb.ToString().Trim();
    }

    #endregion
}
