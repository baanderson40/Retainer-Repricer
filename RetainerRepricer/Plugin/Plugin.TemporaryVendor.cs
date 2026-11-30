using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using RetainerRepricer.Services;

namespace RetainerRepricer;

public unsafe sealed partial class Plugin
{
    internal sealed record TemporaryVendorEntry(uint ItemId, bool IsHq, string Name);

    // Session-only intent. Never serialize this queue or clear it when a run stops.
    private readonly Dictionary<ulong, Dictionary<ulong, TemporaryVendorEntry>> _temporaryVendorQueues = new();
    private readonly Dictionary<ulong, TemporaryVendorEntry> _temporaryVendorRunEntries = new();
    private readonly HashSet<ulong> _temporaryVendorDeferredKeys = new();
    private readonly HashSet<ulong> _temporaryVendorVerifiedKeys = new();
    private bool _temporaryVendorPassStarted;
    private bool _temporaryVendorActive;
    private bool _temporaryVendorSaleVerifiedThisRetainer;
    private DateTime _temporaryVendorInventoryWaitUtc = DateTime.MinValue;

    internal IReadOnlyList<TemporaryVendorEntry> GetTemporaryVendorEntries(ulong cid)
        => _temporaryVendorQueues.TryGetValue(cid, out var queue)
            ? queue.Values.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.IsHq).ToArray()
            : Array.Empty<TemporaryVendorEntry>();

    internal IReadOnlyList<(ulong CharacterId, TemporaryVendorEntry Entry)> GetAllTemporaryVendorEntries()
        => _temporaryVendorQueues
            .OrderBy(pair => pair.Key)
            .SelectMany(pair => pair.Value.Values
                .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.IsHq)
                .Select(entry => (pair.Key, entry)))
            .ToArray();

    internal bool IsTemporaryVendorQueued(ulong cid, uint itemId, bool isHq)
        => _temporaryVendorQueues.TryGetValue(cid, out var queue) &&
            queue.ContainsKey(Configuration.MakeSellKey(itemId, isHq));

    internal static bool IsTemporaryVendorStackEligible(VendorInventoryStack stack)
        => stack.ItemId != 0 && stack.Quantity > 0 && stack.ItemExists && stack.IsTradable &&
            !stack.IsCollectable && !stack.IsBound && stack.NpcSalePrice > 0;

    internal bool QueueTemporaryVendor(ulong cid, uint itemId, bool isHq)
    {
        if (cid == 0 || cid != CurrentCharacterId || !Configuration.PluginEnabled ||
            Configuration.IsCharacterBlacklisted(cid)) return false;
        var snapshot = _uiReader.GetVendorInventorySnapshot();
        if (!snapshot.IsComplete) return false;
        var stack = snapshot.Stacks.FirstOrDefault(candidate =>
            candidate.ItemId == itemId && candidate.IsHq == isHq && IsTemporaryVendorStackEligible(candidate));
        if (stack.ItemId == 0) return false;
        if (!_temporaryVendorQueues.TryGetValue(cid, out var queue))
            _temporaryVendorQueues[cid] = queue = new();
        var key = Configuration.MakeSellKey(itemId, isHq);
        if (!queue.TryAdd(key, new TemporaryVendorEntry(itemId, isHq, stack.Name))) return false;
        Log.Information("[RR][TempVendor] Queued all eligible stacks for next sell-enabled run: cid={Cid} itemId={ItemId} HQ={Hq}; no price threshold. Session only.",
            cid, itemId, isHq);
        return true;
    }

    internal bool RemoveTemporaryVendor(ulong cid, uint itemId, bool isHq)
    {
        if (!_temporaryVendorQueues.TryGetValue(cid, out var queue) ||
            !queue.Remove(Configuration.MakeSellKey(itemId, isHq))) return false;
        if (queue.Count == 0) _temporaryVendorQueues.Remove(cid);
        Log.Information("[RR][TempVendor] Removed queue entry: cid={Cid} itemId={ItemId} HQ={Hq}.",
            cid, itemId, isHq);
        return true;
    }

    private void ResetTemporaryVendorRunState()
    {
        _temporaryVendorRunEntries.Clear();
        _temporaryVendorDeferredKeys.Clear();
        _temporaryVendorVerifiedKeys.Clear();
        _temporaryVendorPassStarted = false;
        _temporaryVendorActive = false;
        _temporaryVendorSaleVerifiedThisRetainer = false;
        _temporaryVendorInventoryWaitUtc = DateTime.MinValue;
    }

    private void SnapshotTemporaryVendorQueue()
    {
        if (!_temporaryVendorQueues.TryGetValue(_runCharacterId, out var queue)) return;
        foreach (var pair in queue) _temporaryVendorRunEntries.Add(pair.Key, pair.Value);
    }

    private bool IsTemporaryVendorRunEntryLive(ulong key)
        => _temporaryVendorRunEntries.TryGetValue(key, out var expected) &&
            _temporaryVendorQueues.TryGetValue(_runCharacterId, out var queue) &&
            queue.TryGetValue(key, out var current) && ReferenceEquals(expected, current);

    private bool IsTemporaryVendorReservedForRun(uint itemId, bool isHq)
        => !_quickListRun && (_temporaryVendorRunEntries.ContainsKey(Configuration.MakeSellKey(itemId, isHq)) ||
            IsTemporaryVendorQueued(_runCharacterId, itemId, isHq));

    private bool TryStartTemporaryVendorPass(DateTime now)
    {
        if (_quickListRun || _temporaryVendorPassStarted || !ShouldSellThisRetainer ||
            _temporaryVendorRunEntries.Count == 0) return false;
        _temporaryVendorPassStarted = true;
        _temporaryVendorActive = true;
        _temporaryVendorInventoryWaitUtc = now;
        _runPhase = RunPhase.Sell_TemporaryVendor;
        _lastActionUtc = now;
        Log.Information("[RR][TempVendor] Starting queue pass for cid={Cid}; {Count} item-quality entries, no market lookups or price limits.",
            _runCharacterId, _temporaryVendorRunEntries.Count);
        return true;
    }

    private void TickTemporaryVendor(DateTime now)
    {
        if (!_temporaryVendorActive || _quickListRun || CurrentCharacterId != _runCharacterId ||
            !ShouldSellThisRetainer || Configuration.IsCharacterBlacklisted(_runCharacterId) ||
            !_uiReader.TryGetActiveRetainer(out var retainerId, out _) || retainerId != _currentRetainerId ||
            retainerId == 0)
        {
            Log.Warning("[RR][TempVendor] Context or selling permission changed; keeping pending entries and stopping.");
            StopRun(RunStopReason.Error);
            return;
        }
        _lastActionUtc = now;
        if (now - _temporaryVendorInventoryWaitUtc > TimeSpan.FromSeconds(10))
        {
            Log.Warning("[RR][TempVendor] Inventory or UI preparation timed out; queue retained and run stopped safely.");
            StopRun(RunStopReason.Error);
            return;
        }
        if (MarketWindowsStillOpen()) { CloseMarketWindows(); _lastActionUtc = now; return; }
        if (IsAddonVisible("RetainerSell")) { CloseRetainerSellIfOpen(); _lastActionUtc = now; return; }
        if (IsAddonVisible("ContextMenu")) { _uiReader.DismissInventoryContextMenu(); _lastActionUtc = now; return; }
        var snapshot = _uiReader.GetVendorInventorySnapshot();
        if (!snapshot.IsComplete) return;
        _temporaryVendorInventoryWaitUtc = now;
        foreach (var pair in _temporaryVendorRunEntries)
        {
            var key = pair.Key;
            var entry = pair.Value;
            if (_temporaryVendorDeferredKeys.Contains(key) || !IsTemporaryVendorRunEntryLive(key)) continue;
            var stack = snapshot.Stacks.FirstOrDefault(candidate => candidate.ItemId == entry.ItemId &&
                candidate.IsHq == entry.IsHq && IsTemporaryVendorStackEligible(candidate));
            if (stack.ItemId == 0)
            {
                if (_temporaryVendorVerifiedKeys.Contains(key))
                {
                    RemoveTemporaryVendor(_runCharacterId, entry.ItemId, entry.IsHq);
                    Log.Information("[RR][TempVendor] All eligible matching stacks verified sold: itemId={ItemId} HQ={Hq}.",
                        entry.ItemId, entry.IsHq);
                }
                else
                {
                    _temporaryVendorDeferredKeys.Add(key);
                    Log.Information("[RR][TempVendor] No eligible matching inventory stacks; entry retained: itemId={ItemId} HQ={Hq}.",
                        entry.ItemId, entry.IsHq);
                }
                continue;
            }
            ResetAutoVendorFallbackState();
            _currentSellItemId = stack.ItemId;
            _currentSellItemIsHq = stack.IsHq;
            _currentSellStackSize = stack.Quantity;
            _currentSellItemIsAutoDiscovered = false;
            _currentSellMinimumStackValue = 0;
            _pendingSellSlot = new InventorySlotRef { Container = stack.Container, Slot = stack.Slot };
            _hasPendingSellSlot = true;
            _vendorFallbackExpectedQuantity = stack.Quantity;
            _vendorFallbackBaselineQuantity = snapshot.Stacks.Where(candidate =>
                candidate.ItemId == stack.ItemId && candidate.IsHq == stack.IsHq).Sum(candidate => (long)candidate.Quantity);
            _vendorFallbackRetainerId = retainerId;
            _vendorFallbackStartedUtc = now;
            _vendorFallbackStage = VendorFallbackStage.Prepare;
            _runPhase = RunPhase.Sell_VendorFallback;
            _lastActionUtc = now;
            Log.Information("[RR][TempVendor] Preparing NPC sale: cid={Cid} itemId={ItemId} HQ={Hq} quantity={Quantity}.",
                _runCharacterId, stack.ItemId, stack.IsHq, stack.Quantity);
            return;
        }
        FinishTemporaryVendorPass(now);
    }

    private bool IsTemporaryVendorStillEligible()
    {
        if (!_temporaryVendorActive || CurrentCharacterId != _runCharacterId || !ShouldSellThisRetainer ||
            Configuration.IsCharacterBlacklisted(_runCharacterId) || !_hasPendingSellSlot ||
            !IsTemporaryVendorRunEntryLive(Configuration.MakeSellKey(_currentSellItemId, _currentSellItemIsHq)))
            return false;
        var snapshot = _uiReader.GetVendorInventorySnapshot();
        if (!snapshot.IsComplete) return false;
        var stack = snapshot.Stacks.FirstOrDefault(candidate =>
            candidate.Container == _pendingSellSlot.Container && candidate.Slot == _pendingSellSlot.Slot);
        return stack.ItemId == _currentSellItemId && stack.IsHq == _currentSellItemIsHq &&
            stack.Quantity == _vendorFallbackExpectedQuantity && IsTemporaryVendorStackEligible(stack) &&
            snapshot.Stacks.Where(candidate => candidate.ItemId == stack.ItemId && candidate.IsHq == stack.IsHq)
                .Sum(candidate => (long)candidate.Quantity) == _vendorFallbackBaselineQuantity;
    }

    private void FinishTemporaryVendorStack(DateTime now, bool verified)
    {
        var key = Configuration.MakeSellKey(_currentSellItemId, _currentSellItemIsHq);
        Log.Information("[RR][TempVendor] Stack result: cid={Cid} itemId={ItemId} HQ={Hq} quantity={Quantity} verified={Verified}; {Next}.",
            _runCharacterId, _currentSellItemId, _currentSellItemIsHq, _vendorFallbackExpectedQuantity, verified,
            verified ? "rescanning remaining stacks" : "entry retained; deferred for the rest of this run");
        if (verified) _temporaryVendorVerifiedKeys.Add(key);
        else _temporaryVendorDeferredKeys.Add(key);
        if (verified) _temporaryVendorSaleVerifiedThisRetainer = true;
        if (IsAddonVisible("ContextMenu")) _uiReader.DismissInventoryContextMenu();
        ResetAutoVendorFallbackState();
        _hasPendingSellSlot = false;
        _pendingSellSlot = default;
        _currentSellItemId = 0;
        _currentSellItemIsHq = false;
        _currentSellStackSize = 0;
        _temporaryVendorInventoryWaitUtc = now;
        _runPhase = RunPhase.Sell_TemporaryVendor;
        _lastActionUtc = now;
    }

    private void FinishTemporaryVendorPass(DateTime now)
    {
        _temporaryVendorActive = false;
        _processingListedItem = true;
        ResetNewListingAttempt();
        _runPhase = RunPhase.WaitingRetainerSellList;
        _lastActionUtc = now;
    }

    private bool TryConfirmTemporaryVendorExit(nint address)
    {
        try
        {
            var unit = (AtkUnitBase*)address;
            if (unit->AtkValues == null || unit->AtkValuesCount == 0) return false;
            var value = unit->AtkValues[0];
            if (value.Type is not (AtkValueType.String or AtkValueType.ConstString or AtkValueType.ManagedString) ||
                value.String.Value == null) return false;
            var length = 0;
            while (length < 2048 && value.String.Value[length] != 0) length++;
            if (length == 2048) return false;
            var prompt = Encoding.UTF8.GetString(new ReadOnlySpan<byte>(value.String.Value, length));
            LoadAutoRetainerBuybackPrompts();
            if (!_autoRetainerBuybackPrompts.Contains(prompt)) return false;
            var dialog = (AddonSelectYesno*)address;
            if (dialog->YesButton == null || !dialog->YesButton->IsEnabled || dialog->NoButton == null ||
                AutoRetainerBlockingDialogs.Any(name => name != "SelectYesno" && IsAutoRetainerAddonBlocking(name)))
                return false;
            // Called only inside the RR-owned, identity-checked vendor exit.
            new AddonMaster.SelectYesno(address) { RespectDisabledButtons = true, RespectHoldButtons = true }.Yes();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[RR][TempVendor] Buyback-exit confirmation failed; stopping without retry.");
            return false;
        }
    }
}
