using System;
using System.Linq;

namespace RetainerRepricer;

public sealed partial class Plugin
{
    /// <summary>
    /// True when the current (not yet opened) retainer is verified to have no active listings and no
    /// pending list/vendor work, so opening it would accomplish nothing.
    /// Any uncertainty returns false so the existing flow runs.
    /// </summary>
    private unsafe bool ShouldSkipEmptyRetainer(string normalizedName, out string reason)
    {
        reason = string.Empty;
        if (_runScope != RunScope.AllEnabledRetainers)
            return false;

        var listed = _uiReader.GetRetainerListedCountByName(normalizedName);
        if (listed != 0)
            return false;

        // Verify the row we would click still shows this retainer.
        var list = _uiReader.GetRetainerList();
        if (list == null)
            return false;
        unsafe
        {
            var renderer = list->GetItemRenderer(_currentRetainerRowIndex);
            if (renderer == null)
                return false;
            var rowName = _uiReader.ReadRendererText(renderer, Ui.NodePaths.RetainerNameNodeId);
            if (string.IsNullOrWhiteSpace(rowName) ||
                !string.Equals(Configuration.NormalizeRetainerName(rowName), normalizedName, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        var pending = HasPendingListOrVendorWork(normalizedName);
        if (pending != false)
            return false;

        reason = "0 active listings and no eligible sell or vendor work";
        return true;
    }

    /// <summary>Read-only: true = work exists, false = verified none, null = unknown.</summary>
    private bool? HasPendingListOrVendorWork(string normalizedName)
    {
        if (!ShouldSellThisRetainer)
            return false;

        var snapshot = _uiReader.GetVendorInventorySnapshot();
        if (!snapshot.IsComplete)
            return null;

        if (!_quickListRun && !_temporaryVendorPassStarted)
        {
            foreach (var pair in _temporaryVendorRunEntries)
            {
                if (_temporaryVendorDeferredKeys.Contains(pair.Key) || !IsTemporaryVendorRunEntryLive(pair.Key))
                    continue;
                var entry = pair.Value;
                if (snapshot.Stacks.Any(stack => stack.ItemId == entry.ItemId && stack.IsHq == entry.IsHq &&
                                                 IsTemporaryVendorStackEligible(stack)))
                    return true;
            }
        }

        var hasRetainerName = Configuration.EnablePerRetainerCaps && normalizedName.Length > 0;
        foreach (var c in _sellQueue)
        {
            if (c.ItemId == 0 || IsTemporaryVendorReservedForRun(c.ItemId, c.IsHq))
                continue;
            if (c.IsAutoDiscovered && _sellState.AutoListBadRequestItems.Contains(c.ItemId))
                continue;
            if (_sellState.ReturnedListingItemKeys.Contains(Configuration.MakeSellKey(c.ItemId, c.IsHq)))
                continue;

            var (threshold, _) = ResolveStackSizeForRetainer(c, hasRetainerName ? normalizedName : string.Empty);

            if (hasRetainerName && !c.IsAutoDiscovered)
            {
                var requestedCap = Configuration.RetainerCapDefault;
                if (c.RetainerCaps is { Count: > 0 } caps)
                {
                    if (caps.TryGetValue(Configuration.MakeRetainerKey(CurrentCharacterId, normalizedName), out var storedCap) ||
                        caps.TryGetValue(normalizedName, out storedCap))
                        requestedCap = storedCap;
                }

                if (Math.Clamp(requestedCap, 0, Configuration.RetainerCapMax) <= 0)
                    continue;
            }

            var lookup = FindItemInInventory(c.ItemId, c.IsHq, out _);
            if (lookup.FoundSellable && lookup.TotalCount >= threshold)
                return true;
        }

        // Auto-List candidates that failed to load are unknown, not "none".
        var characterSettings = Configuration.GetCharacterSettings(_runCharacterId);
        if (characterSettings.AutoListInventoryItems && !_sellQueue.Any(c => c.IsAutoDiscovered))
        {
            var effectiveBlocklist = Configuration.GetEffectiveAutoListBlocklist(_runCharacterId);
            if (!_uiReader.TryGetAutoListInventoryCandidates(effectiveBlocklist, out _))
                return null;
        }

        return false;
    }
}
