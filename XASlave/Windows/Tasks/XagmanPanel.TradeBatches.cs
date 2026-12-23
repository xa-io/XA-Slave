using System;
using System.Collections.Generic;
using System.Linq;
using XASlave.Data;
using XASlave.Services;

namespace XASlave.Windows;

public partial class SlaveWindow
{
    private enum XagmanBatchProgress { None, Pending, Completed, CapacityBlocked, Failed, LegacyFailure }

    private sealed class XagmanTradeBatchRun
    {
        internal required string Character;
        internal required string Partner;
        internal required string PartnerInstance;
        internal required ulong ContentId;
        internal required long TaskRunId;
        internal required bool OutsideNetwork;
        internal required string OnhSession;
        internal required string Context;
        internal required object ProviderIdentity;
        internal required string SlaveVersion;
        internal required string DropboxVersion;
        internal required List<XagmanTradeBatchItem> Remaining;
        internal List<XagmanTradeBatchItem> Offered = new();
        internal Dictionary<(uint, bool), int> Before = new();
        internal string RequestId = string.Empty;
        internal string LastCapacityError = string.Empty;
        internal string FailureText = string.Empty;
        internal XagmanTradeFailureKind FailureKind;
        internal DateTime StartedAt;
        internal DateTime QuietSince;
        internal bool StartedPhysicalOffer;
        internal bool Trading;
        internal bool SawBusy;
        internal bool Stopping;
        internal bool LegacyFailure;
        internal int NoProgress;
        internal bool RecoveringCapacity;
        internal bool TradeWindowWasOpen;
        internal int PendingPhysicalEntries = -1;
        internal DateTime LastDeliveryUtc;
        internal DateTime OfferUtc;
        internal DateTime NextInventoryCheck;
        internal long VerifiedDelivered;
        internal bool AwaitingRestart;
        internal int StallRetries;
        internal Dictionary<(uint, bool), int>? SettledTotals;
    }

    private XagmanTradeBatchRun? xagmanTradeBatch;
    private bool xagmanRestartFailed;
    private XagmanTradeFailureKind xagmanBatchLegacyFailureKind;
    private bool HasXagmanCapacityTradeStarted => xagmanTradeBatch?.StartedPhysicalOffer == true;

    private bool ReconcileXagmanTradeBatchForTimeout()
    {
        var run = xagmanTradeBatch;
        if (run == null) return true;
        if (!run.Trading)
        {
            CancelXagmanTradeBatch();
            return true;
        }
        if (!plugin.DropboxQueue.IsXagmanProviderIdentityCurrent(run.ProviderIdentity, out _)
            || !plugin.DropboxQueue.TryCaptureXagmanTradeStacks(out var stacks, out _)) return false;
        var result = XagmanTradeBatchAccounting.Reconcile(run.Remaining, run.Offered, run.Before, SumXagmanTradeStacks(stacks));
        if (!result.IsValid) return false;
        run.Remaining = result.Remaining.ToList();
        plugin.TaskRunner.AddLog($"Xagman: settled timeout reconciliation delivered {result.DeliveredQuantity}; {run.Remaining.Count} item goals remain.");
        CancelXagmanTradeBatch();
        return true;
    }

    private void CancelXagmanTradeBatch()
    {
        xagmanTradeBatch = null;
        ResetXagmanTradeCapacityExchange();
    }

    private void GuardXagmanTradeBatchLifecycle()
    {
        if (xagmanTradeBatch is not { } run
            || (plugin.TaskRunner.IsRunning && plugin.TaskRunner.CurrentRunId == run.TaskRunId)) return;
        FailXagmanTradeBatch("The task owning the bounded trade ended; remaining goals were not completed.", out var failure);
        HaltXagmanCapacityTrade(failure, haltOwningTask: plugin.TaskRunner.CurrentRunId == run.TaskRunId);
    }

    private bool TryStartXagmanCapacityTrade(string context, out bool handled,
        Func<XagmanPeerPresence?, bool>? validateSupply = null)
    {
        handled = true;
        try { return StartXagmanCapacityTradeCore(context, out handled, validateSupply); }
        catch (Exception error)
        {
            FailXagmanTradeBatch("Could not establish a capacity-limited transfer: " + error.Message, out _);
            Plugin.Log.Error(error, "[Xagman] Could not establish a capacity-limited transfer.");
            return false;
        }
    }

    private bool StartXagmanCapacityTradeCore(string context, out bool handled,
        Func<XagmanPeerPresence?, bool>? validateSupply)
    {
        handled = true;
        if (xagmanTradeBatch != null)
        {
            plugin.TaskRunner.AddLog("Xagman: another capacity-limited transfer is still active.");
            return false;
        }
        var failure = string.Empty;
        if (validateSupply == null && !TryRequireXagmanTradeVersions(out failure))
        {
            plugin.TaskRunner.AddLog($"Xagman: cannot prepare the outgoing trade: {failure}");
            return false;
        }
        if (!TryGetXagmanTradeVersions(out var slaveVersion, out var dropboxVersion, out failure))
        {
            plugin.TaskRunner.AddLog($"Xagman: cannot prepare the outgoing trade: {failure}");
            return false;
        }
        if (!plugin.DropboxQueue.TryCaptureXagmanProviderIdentity(out var providerIdentity, out failure)
            || !plugin.DropboxQueue.TryCaptureXagmanQueue(out var selected, out failure))
        {
            plugin.TaskRunner.AddLog($"Xagman: cannot capture the outgoing selection: {failure}");
            return false;
        }
        // Control gil retains its acknowledged signal path. Policy-driven ONH collection gil
        // uses the same settlement/accounting as other collection, including cancellation.
        if (selected.All(item => item.ItemId == 1) && !IsXagmanOnhCollectionTransfer) { handled = false; return true; }
        xagmanBatchLegacyFailureKind = XagmanTradeFailureKind.None;
        if (!plugin.DropboxQueue.TryCaptureXagmanTradeStacks(out var stacks, out failure))
        {
            plugin.TaskRunner.AddLog($"Xagman: cannot measure outgoing inventory: {failure}");
            return false;
        }
        var held = SumXagmanTradeStacks(stacks);
        var remaining = selected.Select(item => item with
            { Quantity = Math.Min(item.Quantity, held.GetValueOrDefault((item.ItemId, item.IsHq))) })
            .Where(item => item.Quantity > 0).ToList();
        if (remaining.Count == 0)
        {
            plugin.TaskRunner.AddLog("Xagman: the selected outgoing items are no longer available.");
            return false;
        }
        if (!Plugin.PlayerState.IsLoaded || !IsXagmanCurrentLocalCharacter(xagmanActiveCharacter)
            || string.IsNullOrWhiteSpace(xagmanActiveTradePartner)) return false;
        var run = new XagmanTradeBatchRun
        {
            Character = xagmanActiveCharacter, Partner = xagmanActiveTradePartner,
            PartnerInstance = xagmanActiveTradePartnerInstanceId, ContentId = Plugin.PlayerState.ContentId,
            TaskRunId = plugin.TaskRunner.CurrentRunId, OutsideNetwork = plugin.Configuration.XagmanOutsideNetworkHelper,
            OnhSession = onhSession, Context = context, Remaining = remaining, ProviderIdentity = providerIdentity,
            SlaveVersion = slaveVersion, DropboxVersion = dropboxVersion,
        };
        GetXagmanBoundedTradeFailureKind(out run.LastCapacityError);
        var admission = CheckXagmanTradeBatchAdmission(run, validateSupply, out failure);
        if (admission == XagmanBatchProgress.Pending) return false;
        if (admission == XagmanBatchProgress.Failed
            || (!selected.SequenceEqual(remaining) && !plugin.DropboxQueue.TryReplaceXagmanQueue(remaining, out failure)))
        {
            plugin.TaskRunner.AddLog($"Xagman: cannot establish a bounded outgoing selection: {failure}");
            return false;
        }
        xagmanTradeBatch = run;
        if (RequestNextXagmanTradeCapacity(run, out failure, validateSupply)) return true;
        if (ReferenceEquals(xagmanTradeBatch, run)) CancelXagmanTradeBatch();
        if (!string.IsNullOrEmpty(failure)) plugin.TaskRunner.AddLog($"Xagman: {failure}");
        return false;
    }

    private bool RequestNextXagmanTradeCapacity(XagmanTradeBatchRun run, out string failure,
        Func<XagmanPeerPresence?, bool>? validateSupply = null)
    {
        if (!TryValidateXagmanBatchLocalVersions(run, out failure)
            || (validateSupply == null && !TryRequireXagmanTradeVersions(out failure)))
            return false;
        ResetXagmanTradeCapacityExchange();
        run.RequestId = Guid.NewGuid().ToString("N");
        run.StartedAt = DateTime.UtcNow;
        run.QuietSince = DateTime.MinValue;
        run.Trading = run.SawBusy = run.Stopping = run.LegacyFailure = false;
        run.AwaitingRestart = false;
        run.NextInventoryCheck = DateTime.MinValue;
        run.VerifiedDelivered = 0;
        run.Offered.Clear();
        run.PendingPhysicalEntries = -1;
        run.TradeWindowWasOpen = false;
        if (run.OutsideNetwork && IsXagmanOnhCollectionTransfer)
        {
            onhCollectionLocalCleanup = false;
            onhCollectionTradeAdmitted = false;
        }
        return RequestXagmanTradeCapacity(run.RequestId, out failure, validateSupply);
    }

    private bool TryValidateXagmanBatchVersions(XagmanTradeBatchRun run, out string failure)
    {
        return TryRequireXagmanTradeVersions(out failure) && TryValidateXagmanBatchLocalVersions(run, out failure);
    }

    private bool TryValidateXagmanBatchLocalVersions(XagmanTradeBatchRun run, out string failure)
    {
        if (!TryGetXagmanTradeVersions(out var slaveVersion, out var dropboxVersion, out failure))
            return false;
        if (slaveVersion != run.SlaveVersion || dropboxVersion != run.DropboxVersion)
        {
            failure = "The loaded XA Slave or Dropbox version changed during the trade; remaining items were not dispatched.";
            return false;
        }
        return true;
    }

    private XagmanBatchProgress CheckXagmanTradeBatchAdmission(XagmanTradeBatchRun run,
        Func<XagmanPeerPresence?, bool>? validateSupply, out string failure)
    {
        if (validateSupply == null)
            return TryValidateXagmanBatchVersions(run, out failure) ? XagmanBatchProgress.None : XagmanBatchProgress.Failed;
        if (!TryValidateXagmanBatchLocalVersions(run, out failure)) return XagmanBatchProgress.Failed;
        return GetXagmanTradeCapacityAdmission(validateSupply, out failure, out _) switch
        {
            XagmanTradeCapacityState.Ready => XagmanBatchProgress.None,
            XagmanTradeCapacityState.Pending => XagmanBatchProgress.Pending,
            _ => XagmanBatchProgress.Failed,
        };
    }

    private static Dictionary<(uint, bool), int> SumXagmanTradeStacks(IReadOnlyList<XagmanTradeBatchStack> stacks)
        => stacks.GroupBy(stack => (stack.ItemId, stack.IsHq))
            .ToDictionary(group => group.Key, group => checked((int)group.Sum(stack => (long)stack.Quantity)));

    private XagmanBatchProgress PollXagmanCapacityTrade(out string failure,
        Func<XagmanPeerPresence?, bool>? validateSupply = null)
    {
        failure = string.Empty;
        var run = xagmanTradeBatch;
        if (run == null) return XagmanBatchProgress.None;
        try
        {
            var now = DateTime.UtcNow;
            // Only Tony's first connected supply offer may yield without entering settlement.
            if (run.StartedPhysicalOffer || run.OutsideNetwork) validateSupply = null;
            var versionsCurrent = validateSupply == null
                ? TryValidateXagmanBatchVersions(run, out failure)
                : TryValidateXagmanBatchLocalVersions(run, out failure);
            if (!versionsCurrent
                || !plugin.DropboxQueue.IsXagmanProviderIdentityCurrent(run.ProviderIdentity, out failure))
                return FailXagmanTradeBatch(failure, out failure);
            if (!xagmanRunning || !Plugin.PlayerState.IsLoaded || Plugin.PlayerState.ContentId != run.ContentId
                || !IsXagmanCurrentLocalCharacter(run.Character) || plugin.TaskRunner.CurrentRunId != run.TaskRunId
                || !string.Equals(run.Partner, xagmanActiveTradePartner, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(run.PartnerInstance, xagmanActiveTradePartnerInstanceId, StringComparison.Ordinal)
                || run.OutsideNetwork != plugin.Configuration.XagmanOutsideNetworkHelper
                || (run.OutsideNetwork && run.OnhSession != onhSession))
                return FailXagmanTradeBatch("Trade ownership changed; remaining items were not dispatched.", out failure);
            if (!plugin.IpcClient.DropboxTryGetBusy(out var busy))
                return FailXagmanTradeBatch("Dropbox activity is unreadable; remaining items were not dispatched.", out failure);
            var tradeOpen = AddonHelper.IsAddonVisible("Trade");
            var collectorDeparted = run.OutsideNetwork && run.Trading
                && FindXagmanOnhPlayer(run.Partner)?.EntityId != onhPairPartnerEntityId;
            if (run.Trading && !collectorDeparted && !IsXagmanTradeCapacityBindingCurrent(run.RequestId, out failure))
                return FailXagmanTradeBatch(failure, out failure);
            if (!run.Trading)
            {
                if (busy || tradeOpen)
                    return FailXagmanTradeBatch("An unexpected trade started while receiver capacity was being checked.", out failure);
                var admission = CheckXagmanTradeBatchAdmission(run, validateSupply, out failure);
                if (admission == XagmanBatchProgress.Pending) return admission;
                if (admission == XagmanBatchProgress.Failed) return FailXagmanTradeBatch(failure, out failure);
                if (!plugin.DropboxQueue.TryCaptureXagmanTradeStacks(out var stacks, out failure))
                    return FailXagmanTradeBatch(failure, out failure);
                run.Before = SumXagmanTradeStacks(stacks);
                if (run.SettledTotals is { } settled && (settled.Count != run.Before.Count
                    || settled.Any(pair => !run.Before.TryGetValue(pair.Key, out var count) || count != pair.Value)))
                    return FailXagmanTradeBatch("Inventory changed after settlement. No retry was sent.", out failure);
                if (run.RecoveringCapacity)
                {
                    var capacity = PollXagmanTradeCapacity(run.RequestId, out var slots, out failure, validateSupply);
                    if (capacity == XagmanTradeCapacityState.Pending) return XagmanBatchProgress.Pending;
                    if (capacity == XagmanTradeCapacityState.Invalid) return FailXagmanTradeBatch(failure, out failure);
                    if (run.SettledTotals != null)
                    {
                        if (!TryGetXagmanTradeCapacityLocal(out var local)
                            || !TryGetXagmanTradeCapacityConnectedPeer(local, out var peer, out _)
                            || peer.TradeCapacityResponseRequestId != run.RequestId
                            || !XagmanTradeCapacityProtocol.IsFresh(now, peer.TradeCapacityResponseObservedAtUtc, 5)
                            || FreshXagmanLiveTrade(peer) is not { Accepting: true, Busy: false, Open: false, Pending: 0, Slots: >= 0 } live)
                            return FailXagmanTradeBatch("Receiver readiness expired before retry. Remaining items were retained.", out failure);
                        slots = Math.Min(slots, live.Slots);
                        if (run.Remaining.Any(item => item.ItemId == 1 && item.Quantity > live.GilRoom))
                            return FailXagmanTradeBatch("Receiver gil capacity is insufficient or unknown. Remaining items were retained.", out failure);
                    }
                    var plan = XagmanTradeBatchPlanner.PlanRecoveryQueue(run.Remaining, stacks, slots);
                    if (!plan.IsValid) return FailXagmanTradeBatch(plan.FailureReason, out failure);
                    if (plan.Selected.Count == 0)
                    {
                        if (slots != 0)
                            return FailXagmanTradeBatch("Pending trade items became unavailable; no delivery was credited.", out failure);
                        CancelXagmanTradeBatch();
                        return XagmanBatchProgress.CapacityBlocked;
                    }
                    run.Offered = plan.Selected.ToList();
                    if (!plugin.DropboxQueue.TryReplaceXagmanQueue(run.Offered, out failure))
                        return FailXagmanTradeBatch(failure, out failure);
                    plugin.TaskRunner.AddLog($"Xagman: receiver reported {slots} free slots; retrying {plan.BagSlots} bag stacks.");
                }
                else
                {
                    // The caller has already loaded the full selection. Dropbox owns the
                    // physical trade windows until it drains that queue or reports an error.
                    if (!plugin.DropboxQueue.TryCaptureXagmanQueue(out var queued, out failure, requireIdle: true))
                        return FailXagmanTradeBatch(failure, out failure);
                    if (!queued.SequenceEqual(run.Remaining) || queued.Any(item =>
                        item.Quantity > run.Before.GetValueOrDefault((item.ItemId, item.IsHq))))
                        return FailXagmanTradeBatch("The prepared Dropbox queue or its inventory changed before dispatch.", out failure);
                    run.Offered = queued.ToList();
                }
                var focus = FocusXagmanTradeCapacityPartner(run.RequestId, validateSupply, out failure);
                if (focus == XagmanTradeCapacityState.Pending) return XagmanBatchProgress.Pending;
                if (focus == XagmanTradeCapacityState.Invalid)
                    return FailXagmanTradeBatch(failure, out failure);
                ResetXagmanTradeCamera(run.Context);
                if (validateSupply != null)
                {
                    if (!TryValidateXagmanBatchLocalVersions(run, out failure)
                        || !plugin.DropboxQueue.IsXagmanProviderIdentityCurrent(run.ProviderIdentity, out failure))
                        return FailXagmanTradeBatch(failure, out failure);
                    var binding = GetXagmanTradeCapacityBinding(run.RequestId, validateSupply, out failure);
                    if (binding == XagmanTradeCapacityState.Pending) return XagmanBatchProgress.Pending;
                    if (binding == XagmanTradeCapacityState.Invalid)
                        return FailXagmanTradeBatch(failure, out failure);
                }
                else if (!TryValidateXagmanBatchVersions(run, out failure))
                    return FailXagmanTradeBatch(failure, out failure);
                // Dropbox splits queued gil across windows using its own positive per-window limit.
                if (run.Offered.Any(item => item.ItemId == 1) && !plugin.DropboxQueue.TryGetXagmanTradeMaxGil(out _, out failure))
                    return FailXagmanTradeBatch(failure, out failure);
                if (!plugin.IpcClient.DropboxBeginTrading())
                    return FailXagmanTradeBatch("Dropbox rejected the bounded trade start.", out failure);
                run.SettledTotals = null;
                run.OfferUtc = now;
                run.StartedPhysicalOffer = true;
                run.Trading = true;
                run.StartedAt = now;
                run.QuietSince = DateTime.MinValue;
                xagmanObservedDropboxBusy = true;
                if (!run.OutsideNetwork) PublishXagmanPresence();
                plugin.TaskRunner.AddLog($"Xagman: started Dropbox with {run.Offered.Count} item selections for {run.Partner}.");
                return XagmanBatchProgress.Pending;
            }

            var kind = GetXagmanBoundedTradeFailureKind(out var text);
            if (run.OutsideNetwork && IsXagmanOnhCollectionTransfer)
            {
                if (!run.Stopping && (now - run.StartedAt).TotalSeconds > 60)
                {
                    kind = XagmanTradeFailureKind.TradeNotComplete;
                    text = "ONH delivery stopped making progress.";
                }
                else if (collectorDeparted)
                {
                    kind = XagmanTradeFailureKind.TradeCanceled;
                    text = "The active ONH collector left before delivery settled.";
                }
                else if (onhCollectionCancellationObserved && !IsXagmanInventoryCapacityFailure(text))
                {
                    kind = XagmanTradeFailureKind.TradeCanceled;
                    text = "ONH admitted collection cancellation";
                }
                else if (kind == XagmanTradeFailureKind.TradeCanceled)
                {
                    // Visible English error text is neither a fresh event nor a scoped cancellation.
                    kind = XagmanTradeFailureKind.None;
                    text = string.Empty;
                }
            }
            if (!run.OutsideNetwork && xagmanCapacityRequest?.ReceiverReportedBagError == true)
            {
                kind = XagmanTradeFailureKind.TradeNotComplete;
                text = "Connected receiver reported insufficient inventory space";
            }
            var capacityError = IsXagmanInventoryCapacityFailure(text);
            if (run.Stopping && capacityError && text != run.LastCapacityError)
            {
                run.RecoveringCapacity = true;
                run.LegacyFailure = false;
            }
            if (kind == XagmanTradeFailureKind.None) run.LastCapacityError = string.Empty;
            if (!run.Stopping && kind != XagmanTradeFailureKind.None
                && text != run.LastCapacityError)
            {
                run.LastCapacityError = text;
                run.LegacyFailure = !capacityError;
                run.FailureKind = kind;
                run.FailureText = text;
                run.Stopping = true;
                run.StartedAt = now;
                if (capacityError) run.RecoveringCapacity = true;
                if (!TryStopXagmanDropboxTradeQueue(preserveCapacityBatch: true))
                    return FailXagmanTradeBatch("Dropbox could not be stopped after trade rejection.", out failure);
                if (!TrySetXagmanDropboxAutoAccept(false))
                    return FailXagmanTradeBatch("Dropbox passive acceptance could not be disabled after trade rejection.", out failure);
                if (tradeOpen) TryAbortXagmanTradeWindow();
            }
            var pending = 0;
            if (!run.Stopping && !plugin.DropboxQueue.TryGetXagmanPendingEntryCount(run.ProviderIdentity, out pending, out failure))
                return FailXagmanTradeBatch(failure, out failure);
            if (!run.Stopping && (tradeOpen != run.TradeWindowWasOpen || pending != run.PendingPhysicalEntries))
            {
                run.StartedAt = now;
                run.TradeWindowWasOpen = tradeOpen;
                run.PendingPhysicalEntries = pending;
                if (!run.OutsideNetwork) PublishXagmanPresence();
            }
            run.SawBusy |= busy || tradeOpen || pending > 0;
            if (!run.OutsideNetwork && !run.Stopping && (busy || tradeOpen || pending > 0))
            {
                if (now >= run.NextInventoryCheck)
                {
                    run.NextInventoryCheck = now.AddSeconds(5);
                    if (plugin.DropboxQueue.TryCaptureXagmanTradeStacks(out var current, out _))
                    {
                        var observation = XagmanTradeBatchAccounting.Reconcile(run.Remaining, run.Offered,
                            run.Before, SumXagmanTradeStacks(current));
                        // A high-water mark prevents a fluctuating scan from extending the deadline.
                        if (observation.IsValid && observation.DeliveredQuantity > run.VerifiedDelivered)
                        {
                            run.VerifiedDelivered = observation.DeliveredQuantity;
                            run.LastDeliveryUtc = run.StartedAt = now;
                            PublishXagmanPresence();
                        }
                    }
                }
                var lastMovement = run.LastDeliveryUtc > run.OfferUtc ? run.LastDeliveryUtc : run.OfferUtc;
                if (XagmanTradeNeedsRestart((now - run.StartedAt).TotalSeconds, (now - lastMovement).TotalSeconds))
                    return BeginXagmanTradeRestart(run, now, busy, tradeOpen, pending, out failure);
            }
            if (run.AwaitingRestart)
            {
                if ((now - run.StartedAt).TotalSeconds > 15)
                    return FailXagmanTradeBatch($"Trade restart timed out for {run.Partner}: local busy={busy}, window={tradeOpen}, receiver readiness unconfirmed.", out failure);
                if (!IsXagmanRestartReceiverReady(run) || GetXagmanTradeFailureKind(out _) == XagmanTradeFailureKind.TradeCanceled)
                {
                    run.QuietSince = DateTime.MinValue;
                    return XagmanBatchProgress.Pending;
                }
            }
            if (busy || tradeOpen || pending > 0)
            {
                run.QuietSince = DateTime.MinValue;
                if ((now - run.StartedAt).TotalSeconds > (run.Stopping ? 15 : 60))
                    return FailXagmanTradeBatch("The bounded trade did not settle before its deadline.", out failure);
                return XagmanBatchProgress.Pending;
            }
            if (!run.SawBusy && !run.Stopping && (now - run.StartedAt).TotalSeconds < 10)
                return XagmanBatchProgress.Pending;
            if (run.QuietSince == DateTime.MinValue) run.QuietSince = now;
            if ((now - run.QuietSince).TotalSeconds < 0.75) return XagmanBatchProgress.Pending;
            if (!plugin.DropboxQueue.TryCaptureXagmanTradeStacks(out var afterStacks, out failure))
                return FailXagmanTradeBatch(failure, out failure);
            var after = SumXagmanTradeStacks(afterStacks);
            var reconciled = XagmanTradeBatchAccounting.Reconcile(run.Remaining, run.Offered, run.Before, after);
            if (!reconciled.IsValid)
                return FailXagmanTradeBatch(reconciled.FailureReason, out failure);
            if (!run.OutsideNetwork && !run.Stopping && reconciled.Remaining.Count > 0
                && reconciled.DeliveredQuantity < run.Offered.Sum(item => (long)item.Quantity))
                return BeginXagmanTradeRestart(run, now, busy, tradeOpen, pending, out failure);
            if (!run.OutsideNetwork && reconciled.DeliveredQuantity < run.VerifiedDelivered)
                return FailXagmanTradeBatch("Settled inventory contradicted earlier trade progress.", out failure);
            run.Remaining = reconciled.Remaining.ToList();
            var delivered = reconciled.DeliveredQuantity;
            if (!run.OutsideNetwork) InvalidateXagmanTradeCapacityForecast();
            var cleared = run.Stopping
                ? plugin.DropboxQueue.TryClearStoppedXagmanQueue(run.ProviderIdentity, stopConfirmed: true, out failure)
                : plugin.DropboxQueue.TryReplaceXagmanQueue(Array.Empty<XagmanTradeBatchItem>(), out failure);
            if (!cleared)
                return FailXagmanTradeBatch(failure, out failure);
            if (run.LegacyFailure)
            {
                xagmanBatchLegacyFailureKind = run.FailureKind;
                failure = run.FailureText;
                CancelXagmanTradeBatch();
                return XagmanBatchProgress.LegacyFailure;
            }
            if (run.Remaining.Count == 0)
            {
                CancelXagmanTradeBatch();
                return XagmanBatchProgress.Completed;
            }
            if (run.AwaitingRestart)
            {
                if (delivered > 0) run.StallRetries = 0;
                if (run.StallRetries >= 3)
                    return FailXagmanTradeBatch("Three coordinated retries made no progress. Remaining items were retained.", out failure);
                run.StallRetries++;
                run.SettledTotals = after;
                run.RecoveringCapacity = true;
                run.NoProgress = 0;
                plugin.TaskRunner.AddLog($"Xagman: {run.Partner} confirmed restart. Delivered={delivered}, remaining={run.Remaining.Sum(item => (long)item.Quantity)}, retry={run.StallRetries}/3.");
                return RequestNextXagmanTradeCapacity(run, out failure)
                    ? XagmanBatchProgress.Pending : FailXagmanTradeBatch(failure, out failure);
            }
            if (delivered > 0) run.StallRetries = 0;
            if (!run.RecoveringCapacity && !run.OutsideNetwork)
                return FailXagmanTradeBatch("Dropbox ended with undelivered quantities and no inventory-space rejection.", out failure);
            if (run.OutsideNetwork)
            {
                CancelXagmanTradeBatch();
                return XagmanBatchProgress.CapacityBlocked;
            }
            run.NoProgress = delivered > 0 ? 0 : run.NoProgress + 1;
            if (run.NoProgress >= 3)
                return FailXagmanTradeBatch("Three bounded trade attempts made no inventory progress; remaining items are retained.", out failure);
            return RequestNextXagmanTradeCapacity(run, out failure)
                ? XagmanBatchProgress.Pending : FailXagmanTradeBatch(failure, out failure);
        }
        catch (Exception error)
        {
            Plugin.Log.Error(error, "[Xagman] Capacity-limited trade failed.");
            return FailXagmanTradeBatch("Capacity-limited trade failed: " + error.Message, out failure);
        }
    }

    // Queue activity can buy time, but repeated open/close cycles cannot mask a stall.
    private static bool XagmanTradeNeedsRestart(double idleSeconds, double secondsWithoutDelivery)
        => idleSeconds > 60 || secondsWithoutDelivery > 120;

    private static bool XagmanRestartMatches(XagmanLiveTrade live, string requestId)
        => live.Accepting && live.Busy == false && !live.Open && live.Pending == 0
            && !string.IsNullOrEmpty(requestId) && live.ReadyRequest == requestId;

    private static XagmanLiveTrade? FreshXagmanLiveTrade(XagmanPeerPresence peer)
    {
        var now = DateTime.UtcNow;
        return peer.IsLoggedIn && !peer.RecoverySuspended && peer.LiveTrade is { } live
            && XagmanTradeCapacityProtocol.IsFresh(now, peer.LastSeenUtc, 5)
            && XagmanTradeCapacityProtocol.IsFresh(now, live.SampleUtc, 5) ? live : null;
    }

    private XagmanLiveTrade CaptureXagmanLiveTrade(XagmanPeerPresence presence)
    {
        var live = new XagmanLiveTrade { SampleUtc = DateTime.UtcNow, Open = AddonHelper.IsAddonVisible("Trade") };
        if (TryGetXagmanLiveLocalMainInventoryFreeSlots(out var slots)) live.Slots = slots;
        if (TryGetXagmanLiveGil(out var gil) && gil is >= 0 and <= 999999999) live.GilRoom = 999999999 - gil;
        if (plugin.IpcClient.DropboxTryGetBusy(out var busy)) live.Busy = busy;
        if (plugin.DropboxQueue.TryCaptureXagmanProviderIdentity(out var provider, out _)
            && plugin.DropboxQueue.TryGetXagmanPendingEntryCount(provider, out var pending, out _))
            live.Pending = pending;
        if (presence.TradeProgress != null && xagmanTradeWait is { } wait)
            live.ProgressUtc = wait.LastProgressUtc;
        if (xagmanTradeBatch is { OutsideNetwork: false } run && run.RequestId == presence.TradeCapacityRequestId)
        {
            if (run.LastDeliveryUtc > live.ProgressUtc) live.ProgressUtc = run.LastDeliveryUtc;
            if (run.AwaitingRestart && run.Stopping) live.StopRequest = run.RequestId;
            live.Retries = run.StallRetries;
        }
        if (presence.TradeCapacityResponseRequestId.Length > 0
            && TryGetXagmanTradeCapacityLocal(out var local)
            && TryGetXagmanTradeCapacityConnectedPeer(local, out var sender, out _)
            && sender.TradeCapacityRequestId == presence.TradeCapacityResponseRequestId
            && FreshXagmanLiveTrade(sender) is { } outgoing)
        {
            // Tony can be a passive receiver with no local TaskRunner inventory monitor.
            if (outgoing.ProgressUtc > live.ProgressUtc) live.ProgressUtc = outgoing.ProgressUtc;
            live.Retries = outgoing.Retries;
        }
        if (xagmanCapacityResponse is { } response && response.Id == presence.TradeCapacityResponseRequestId
            && response.ReceiverProvider != null && ReferenceEquals(response.ReceiverProvider, provider)
            && xagmanDropboxAutoAcceptState == true && live is { Open: false, Busy: false, Pending: 0 }
            && TryReadXagmanNetworkDropboxQueue(out var accepting, out var queued) && accepting && !queued)
        {
            live.Accepting = true;
            if (response.RecoveryReady) live.ReadyRequest = response.Id;
        }
        return live;
    }

    private XagmanBatchProgress BeginXagmanTradeRestart(XagmanTradeBatchRun run, DateTime now,
        bool busy, bool open, int pending, out string failure)
    {
        failure = string.Empty;
        run.AwaitingRestart = true;
        if (!TryGetXagmanTradeCapacityLocal(out var local)
            || !TryGetXagmanTradeCapacityConnectedPeer(local, out var peer, out _)
            || peer.TradeCapacityResponseRequestId != run.RequestId
            || peer.TradeCapacityResponseRequesterInstanceId != plugin.InstanceId
            || peer.TradeCapacityResponseRequesterContentId != run.ContentId
            || FreshXagmanLiveTrade(peer) is not { } remote)
            return FailXagmanTradeBatch("Trade stalled without fresh matching receiver status. No retry was sent.", out failure);

        plugin.TaskRunner.AddLog($"Xagman: settling {run.Partner}, request={run.RequestId}, busy={busy}, open={open}, pending={pending}, receiver busy={remote.Busy}, open={remote.Open}, pending={remote.Pending}, slots={remote.Slots}, verified={run.VerifiedDelivered}, elapsed={(now - run.OfferUtc).TotalSeconds:F0}s.");
        run.Stopping = true;
        run.StartedAt = now;
        run.QuietSince = DateTime.MinValue;
        if (!TryStopXagmanDropboxTradeQueue(preserveCapacityBatch: true) || !TrySetXagmanDropboxAutoAccept(false))
            return FailXagmanTradeBatch("Trade restart could not stop the original queue and disable acceptance.", out failure);
        PublishXagmanPresence();
        if (open) TryAbortXagmanTradeWindow();
        return XagmanBatchProgress.Pending;
    }

    private bool IsXagmanRestartReceiverReady(XagmanTradeBatchRun run)
        => TryGetXagmanTradeCapacityLocal(out var local)
            && TryGetXagmanTradeCapacityConnectedPeer(local, out var peer, out _)
            && peer.TradeCapacityResponseRequestId == run.RequestId
            && peer.TradeCapacityResponseRequesterInstanceId == plugin.InstanceId
            && peer.TradeCapacityResponseRequesterContentId == run.ContentId
            && FreshXagmanLiveTrade(peer) is { } live && XagmanRestartMatches(live, run.RequestId);

    // Only the passive side of this exact exchange may acknowledge. Never abort a
    // receiver's outgoing queue or transfer a receipt to a new provider or nonce.
    private void UpdateXagmanTradeRestartReceiver()
    {
        if (xagmanTradeBatch != null || xagmanCapacityResponse is not { RecoveryReady: false } response
            || response.ReceiverProvider == null
            || !TryGetXagmanTradeCapacityLocal(out var local)
            || !TryGetXagmanTradeCapacityConnectedPeer(local, out var peer, out var identity)
            || peer.TradeCapacityRequestId != response.Id || peer.TradeCapacityRequestReceiverInstanceId != plugin.InstanceId
            || peer.TradeCapacityRequestReceiverContentId != local.CharacterId
            || FreshXagmanLiveTrade(peer) is not { } remote || remote.StopRequest != response.Id
            || GetCurrentXagmanTradeProgressPresence() is { Settling: true }
            || !XagmanTradeCapacityProtocol.MatchesIdentity(response.Local, local)
            || !XagmanTradeCapacityProtocol.MatchesIdentity(response.Peer, identity)
            || !TryRequireXagmanTradeVersions(out _)
            || !plugin.DropboxQueue.IsXagmanProviderIdentityCurrent(response.ReceiverProvider, out _)) return;
        if (!response.RecoveryStopped)
        {
            if (!TryReadXagmanNetworkDropboxQueue(out _, out var selected) || selected
                || !plugin.DropboxQueue.TryGetXagmanPendingEntryCount(response.ReceiverProvider, out var entries, out _) || entries != 0
                || !TrySetXagmanDropboxAutoAccept(false)
                || !plugin.IpcClient.DropboxTryGetBusy(out var receiverBusy)
                || (receiverBusy && !TryStopXagmanDropboxTradeQueue(preserveCapacityBatch: true))) return;
            response.RecoveryStopped = true;
            if (AddonHelper.IsAddonVisible("Trade")) TryAbortXagmanTradeWindow();
            plugin.TaskRunner.AddLog($"Xagman: receiver settling request {response.Id} from {peer.ActiveCharacter}.");
            PublishXagmanPresence();
            return;
        }
        if (remote.Busy != false || remote.Open || AddonHelper.IsAddonVisible("Trade")
            || GetXagmanTradeFailureKind(out _) == XagmanTradeFailureKind.TradeCanceled
            || !plugin.IpcClient.DropboxTryGetBusy(out var busy) || busy
            || !plugin.DropboxQueue.TryGetXagmanPendingEntryCount(response.ReceiverProvider, out var pending, out _) || pending != 0)
        {
            response.QuietSince = DateTime.MinValue;
            return;
        }
        if (response.QuietSince == DateTime.MinValue) response.QuietSince = DateTime.UtcNow;
        if ((DateTime.UtcNow - response.QuietSince).TotalSeconds < 1) return;
        if (!TryRequireXagmanReceiverAutoAccept(global::XASlave.Localization.UiMessage.Authored("the current receiver exchange"))
            || xagmanDropboxAutoAcceptState != true || !TryReadXagmanNetworkDropboxQueue(out var accepting, out var queued)
            || !accepting || queued) return;
        response.RecoveryReady = true;
        PublishXagmanPresence();
    }

    private XagmanBatchProgress FailXagmanTradeBatch(string reason, out string failure)
    {
        // Never clear a possibly live provider queue. Ordinary halt/recovery retains the
        // original live-inventory goals and requires a safe, confirmed cleanup before reuse.
        if (xagmanTradeBatch is { } run)
        {
            if (plugin.DropboxQueue.IsXagmanProviderIdentityCurrent(run.ProviderIdentity, out _))
            {
                if (!TryStopXagmanDropboxTradeQueue(preserveCapacityBatch: true))
                    reason += " Dropbox stop is unconfirmed; captured work may still be active.";
                if (!TrySetXagmanDropboxAutoAccept(false))
                    reason += " Dropbox passive acceptance could not be disabled.";
                if (AddonHelper.IsAddonVisible("Trade")) TryAbortXagmanTradeWindow();
            }
            else reason += " Dropbox was replaced; the new provider was left untouched.";
        }
        xagmanRestartFailed = xagmanTradeBatch is { AwaitingRestart: true } or { StallRetries: > 0 };
        failure = reason;
        CancelXagmanTradeBatch();
        plugin.TaskRunner.AddLog("Xagman: " + reason);
        return XagmanBatchProgress.Failed;
    }

    private void HaltXagmanCapacityTrade(string reason, bool haltOwningTask = true)
    {
        xagmanStatus = XagmanStatus.Error;
        xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage,
            xagmanRestartFailed ? global::XASlave.Localization.UiMessage.Key("SCBA233163081BE45")
                : global::XASlave.Localization.UiMessage.Authored("Trade capacity could not be confirmed. See the task log."));
        plugin.TaskRunner.AddLog("Xagman: " + reason);
        xagmanRestartFailed = false;
        if (haltOwningTask) plugin.TaskRunner.RequestHalt(reason);
        PublishXagmanPresence();
    }

    private static bool IsXagmanInventoryCapacityFailure(string text)
        => text.Contains("insufficient inventory", StringComparison.OrdinalIgnoreCase)
            || text.Contains("sufficient inventory space", StringComparison.OrdinalIgnoreCase)
            || text.Contains("inventory full", StringComparison.OrdinalIgnoreCase);
}
