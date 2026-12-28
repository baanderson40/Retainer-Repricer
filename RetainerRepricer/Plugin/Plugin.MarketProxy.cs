using System;
using System.Collections.Generic;

namespace RetainerRepricer;

public sealed partial class Plugin
{
    // Loaded market listings (up to 100) read from the client's ItemSearch proxy. Lets HQ pricing see
    // listings beyond the ten rendered rows without applying the HQ filter.
    private const double MarketProxySettleSeconds = 1.0d;

    private uint _proxyExpectedItemId;
    private List<Ui.UiReader.MarketProxyListing>? _proxySnapshot;
    private DateTime _proxyWaitStartUtc;
    private bool _proxyGaveUp;
    private bool _proxyHqLoaded;

    // True only when this item's results window was opened by our own Compare Prices click,
    // so its data cannot belong to an earlier interaction.
    private bool _proxyFresh;
    private string _proxyLastReason = string.Empty;
    private bool _proxyOwnershipUnknown;

    /// <summary>Picks the lowest eligible HQ price from the result addon's backing rows (HQ-filtered or not).</summary>
    private bool TryPickHqFromBackingRows(int? gateFloor, out int price, out string seller)
    {
        price = 0;
        seller = string.Empty;
        if (!_proxyFresh || !_uiReader.TryReadMarketBackingRows(out var rows))
            return false;

        var found = false;
        foreach (var row in rows)
        {
            // A readable seller name is required so ownership can be verified.
            if (!row.IsHq || string.IsNullOrWhiteSpace(row.Retainer) ||
                (gateFloor.HasValue && row.UnitPrice < gateFloor.Value))
                continue;
            if (found && row.UnitPrice >= price)
                continue;

            price = row.UnitPrice;
            seller = row.Retainer;
            found = true;
        }

        if (found)
            Log.Debug($"[RR] Market HQ ref (backing rows) price={price}");
        return found;
    }

    private void ResetMarketProxyState(uint expectedItemId)
    {
        _proxyFresh = false;
        _proxyOwnershipUnknown = false;
        _proxyExpectedItemId = expectedItemId;
        _proxySnapshot = null;
        _proxyWaitStartUtc = DateTime.MinValue;
        _proxyGaveUp = false;
        _proxyHqLoaded = false;
    }

    /// <summary>
    /// Returns true when the caller must wait another tick for the proxy to settle.
    /// Otherwise the proxy is either captured in <see cref="_proxySnapshot"/> or abandoned for the renderer path.
    /// </summary>
    private bool ShouldWaitForMarketProxy(DateTime now)
    {
        if (!_currentIsHq || _proxyExpectedItemId == 0 || _proxyGaveUp || _proxySnapshot != null ||
            _isrHqFilterApplied || _isrHqFilterFallbackTried)
            return false;

        if (!_proxyFresh)
        {
            _proxyGaveUp = true;
            Log.Debug("[RR] Market results were already open; proxy not trusted, using rendered rows.");
            return false;
        }

        var state = _uiReader.TryReadMarketProxy(_proxyExpectedItemId, out var listings, out var proxyReason);
        _proxyLastReason = proxyReason;
        if (state == Ui.UiReader.MarketProxyState.Ready)
        {
            _proxySnapshot = listings;
            _proxyHqLoaded = listings.Exists(l => l.IsHq);
            Log.Debug($"[RR] Market proxy ready: {listings.Count} listings, hqLoaded={_proxyHqLoaded}; {proxyReason}");
            return false;
        }

        if (_proxyWaitStartUtc == DateTime.MinValue)
            _proxyWaitStartUtc = now;

        if (state == Ui.UiReader.MarketProxyState.Loading &&
            (now - _proxyWaitStartUtc).TotalSeconds < MarketProxySettleSeconds)
            return true;

        _proxyGaveUp = true;
        Log.Debug($"[RR] Market proxy {state}; using rendered rows. reason: {_proxyLastReason}");
        return false;
    }

    /// <summary>Picks the lowest eligible HQ unit price among all loaded listings.</summary>
    private bool TryPickHqFromProxy(int? gateFloor, out int price, out string seller)
    {
        price = 0;
        seller = string.Empty;
        if (_proxySnapshot is not { } listings)
            return false;

        var found = false;
        var bestIndex = -1;
        for (var i = 0; i < listings.Count; i++)
        {
            var row = listings[i];
            if (!row.IsHq)
                continue;
            if (gateFloor.HasValue && row.UnitPrice < gateFloor.Value)
                continue;
            if (found && row.UnitPrice >= price)
                continue;

            price = row.UnitPrice;
            bestIndex = i;
            found = true;
        }

        if (!found)
            return false;

        var best = listings[bestIndex];
        var roster = _uiReader.GetOwnRetainerNamesById();

        // Ownership is only known with a nonzero listing retainer ID and a ready roster.
        if (best.RetainerId == 0 || roster.Count == 0)
        {
            Log.Information($"[RR] Market HQ ref (proxy) row={bestIndex + 1} price={price} retainerId={best.RetainerId}; " +
                            "ownership unknown (no ID or roster); trying verified UI rows.");
            price = 0;
            _proxyOwnershipUnknown = true;
            return false;
        }

        var mine = roster.TryGetValue(best.RetainerId, out var ownName);
        if (mine)
            seller = ownName!;

        Log.Debug($"[RR] Market HQ ref source=proxy row={bestIndex + 1} retainerId={best.RetainerId} price={price} mine={mine}");
        return true;
    }
}
