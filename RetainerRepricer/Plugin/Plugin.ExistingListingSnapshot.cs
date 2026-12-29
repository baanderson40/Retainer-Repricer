using System.Collections.Generic;

namespace RetainerRepricer;

public sealed partial class Plugin
{
    /// <summary>
    /// Seeds per-retainer existing-listing cap counts from the active retainer's loaded RetainerMarket
    /// container, so a sell-without-reprice pass doesn't open every listing just to count it.
    /// Counts are keyed by item ID + HQ/NQ, one per occupied slot. Any doubt rejects the whole snapshot,
    /// commits nothing, and leaves the editor scan to run as before.
    /// </summary>
    private bool TrySeedExistingListingCountsFromMarket()
    {
        if (!TryReadExistingListingCounts(out var counts, out var listed, out var reason))
        {
            Log.Information("[RR][Caps] Native listing snapshot rejected for {Retainer}: {Reason}; using editor scan.",
                DescribeCurrentRetainerForLog(), reason);
            return false;
        }

        _retainerExistingSellCounts.Clear();
        foreach (var (key, count) in counts)
            _retainerExistingSellCounts[key] = count;
        _needsExistingListingScan = false;

        Log.Information("[RR][Caps] Native listing snapshot accepted for {Retainer}: {Listed} listing(s), {Keys} item-quality key(s); editor scan skipped.",
            DescribeCurrentRetainerForLog(), listed, counts.Count);
        return true;
    }

    private bool TryReadExistingListingCounts(out Dictionary<ulong, int> counts, out int listed, out string reason)
    {
        counts = new Dictionary<ulong, int>();
        listed = 0;

        if (_currentRetainerId == 0)
        {
            reason = "run retainer identity unknown";
            return false;
        }

        if (!IsAddonVisible("RetainerSellList"))
        {
            reason = "RetainerSellList not visible";
            return false;
        }

        if (!_uiReader.TryGetActiveRetainer(out var before, out _) || before != _currentRetainerId)
        {
            reason = "active retainer does not match run retainer";
            return false;
        }

        if (!_uiReader.TryGetRetainerMarketListings(out var listings))
        {
            reason = "RetainerMarket container unloaded or unreadable";
            return false;
        }

        // IsLoaded alone isn't proof after a retainer switch; require agreement with the visible counter.
        var uiCount = _uiReader.ReadRetainerSellListListedCount();
        if (uiCount is null || uiCount.Value != listings.Count || listings.Count != _listedCountThisRetainer)
        {
            reason = $"count mismatch (market={listings.Count}, ui={uiCount?.ToString() ?? "null"}, captured={_listedCountThisRetainer})";
            return false;
        }

        if (!_uiReader.TryGetActiveRetainer(out var after, out _) || after != before)
        {
            reason = "active retainer changed during read";
            return false;
        }

        foreach (var listing in listings)
        {
            var key = Configuration.MakeSellKey(listing.ItemId, listing.IsHq);
            counts[key] = counts.TryGetValue(key, out var existing) ? existing + 1 : 1;
        }

        listed = listings.Count;
        reason = string.Empty;
        return true;
    }
}
