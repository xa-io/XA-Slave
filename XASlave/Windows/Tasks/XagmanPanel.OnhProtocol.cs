using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Dalamud.Game.Chat;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using FFXIVClientStructs.FFXIV.Client.Game;
using XASlave.Data;
using XASlave.Services;
using XASlave.Services.Tasks;

namespace XASlave.Windows;

public partial class SlaveWindow
{
    private sealed record OnhGoal(uint WireId, int GiveFloor);
    private readonly List<OnhGoal> onhGoals = new();
    private readonly List<string> onhWaitingOwners = new();
    private readonly HashSet<string> onhRetiredTonys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> onhFailedOwners = new(StringComparer.OrdinalIgnoreCase);
    private string onhSession = string.Empty;
    private bool onhReceiverCancelled, onhReceiverTraded;
    private string onhReceiverErrorBaseline = string.Empty;
    private DateTime onhTradeStarted, onhLastActivity;
    private readonly Dictionary<string, DateTime> onhOwnerQuietSince = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> onhOwnersAtMeeting = new(StringComparer.OrdinalIgnoreCase);
    private bool onhReturningFailed;
    private bool onhReturningIncomplete;
    private bool onhReturningRotation;
    private bool onhReturnFailed;
    private bool OnhTradeOpen => AddonHelper.IsAddonVisible("Trade");

    private void ResetXagmanOnhProtocol()
    {
        StopOnhApproach();
        StopXagmanOnhCollectionObservation();
        onhCollectionHeld = false;
        onhRetiredTonys.Clear();
        onhExhaustedCollectors.Clear();
        onhOwnerQuietSince.Clear();
        onhFailedOwners.Clear();
        onhScheduledRelog = false;
        ResetXagmanOnhCharacterProtocol();
    }

    private void ResetXagmanOnhCharacterProtocol()
    {
        onhGoals.Clear();
        onhSightings.Clear();
        onhWaitingOwners.Clear();
        onhOwnersAtMeeting.Clear();
        ResetOnhVisit();
    }

    private void ResetOnhVisit()
    {
        ResetXagmanOnhCollection();
        onhReceiverCancelled = onhReceiverTraded = false;
        onhPairPartnerEntityId = 0;
        onhSession = xagmanOnhEngagedPartner = xagmanActiveTradePartner = string.Empty;
    }
    private IPlayerCharacter? FindXagmanOnhPlayer(string key)
    {
        if (!IsXagmanOnhFullKey(key)) return null;
        var matches = Plugin.ObjectTable.OfType<IPlayerCharacter>().Where(p => p.IsTargetable && p.EntityId != 0
            && GetXagmanOnhActorKey(p).Equals(key.Trim(), StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private unsafe Dictionary<uint, int>? SnapshotXagmanOnhInventory()
    {
        var manager = InventoryManager.Instance();
        if (manager == null || Plugin.ObjectTable.LocalPlayer == null) return null;
        if (!TryGetXagmanLiveGil(out var gil)) return null;
        var result = new Dictionary<uint, int> { [1] = gil };
        foreach (var type in XagmanMainInventoryTypes.Concat(XagmanCrystalInventoryTypes))
        {
            if (!NativeArrayAccess.TryGetInventoryContainer(manager, type, out var bag) || !bag->IsLoaded) return null;
            for (var i = 0; i < bag->Size; i++)
            {
                if (!NativeArrayAccess.TryGetInventorySlot(bag, i, out var item)) return null;
                if (item->ItemId == 0) continue;
                var key = item->GetBaseItemId() + (item->IsHighQuality() ? 1_000_000u : 0);
                result[key] = result.GetValueOrDefault(key) + (int)item->Quantity;
            }
        }
        return result;
    }


    private bool AdmitXagmanOnhTrade(uint entityId)
    {
        if (!xagmanRunning || !plugin.Configuration.XagmanOutsideNetworkHelper || !IsXagmanCurrentLocalCharacter(xagmanActiveCharacter)
            || onhCollectionHeld
            || onhIncomingRefusalPending || onhReceiverCancelled || onhCollectionCancellationObserved) return false;
        if (xagmanOnhPhase == XagmanOnhPhase.TonySearch)
            return xagmanDropboxAutoAcceptState == true && !xagmanOnhSubTaskFailed
                && IsXagmanAtMeetDestination(GetXagmanActiveMeetWorld(), GetXagmanActiveMeetAetheryte())
                && FindOnhDeliverer(entityId) != null;
        return xagmanOnhPhase is (XagmanOnhPhase.TonyReceiving or XagmanOnhPhase.FoGiving)
            && entityId == onhPairPartnerEntityId && FindXagmanOnhPlayer(xagmanOnhEngagedPartner)?.EntityId == entityId;
    }

    private string? FindOnhDeliverer(uint entityId)
    {
        // FO owns the five-second approach delay. The receiver checks the live roster immediately.
        foreach (var key in GetXagmanOnhPartnerRoster())
            if (IsXagmanOnhPartnerInActiveRegion(key) && FindXagmanOnhPlayer(key) is { } actor
                && actor.EntityId == entityId && IsOnhInTradeRange(actor))
                return key;
        return null;
    }

    private void ObserveXagmanOnhTradeStart(uint entityId)
    {
        if (!AdmitXagmanOnhTrade(entityId)) return;
        if (xagmanOnhPhase == XagmanOnhPhase.TonySearch && FindOnhDeliverer(entityId) is { } owner)
        {
            ResetOnhVisit();
            xagmanOnhEngagedPartner = xagmanActiveTradePartner = owner;
            onhPairPartnerEntityId = entityId;
            GetXagmanBoundedTradeFailureKind(out onhReceiverErrorBaseline);
            ShowOnhTradingStatus(owner);
            xagmanOnhCompletedPartners.Remove(owner);
            onhOwnerQuietSince.Remove(owner);
            SetXagmanOnhPhase(XagmanOnhPhase.TonyReceiving);
        }
        onhReceiverTraded = false;
        onhTradeStarted = onhLastActivity = DateTime.UtcNow;
        ObserveXagmanOnhCollectionTradeStart(entityId);
    }

    private void ShowOnhTradingStatus(string partner)
    {
        xagmanStatus = XagmanStatus.Trading;
        xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage,
            global::XASlave.Localization.UiMessage.Format("SE92013994095E6AD", partner));
    }

    private void UpdateOnhTradeActivity()
    {
        if (xagmanOnhPhase == XagmanOnhPhase.TonyReceiving && OnhTradeOpen)
            onhLastActivity = DateTime.UtcNow;
    }

    private void InitializeXagmanOnhOwnerGoals()
    {
        onhGoals.Clear();
        foreach (var item in ResolveXagmanItemsForOwner(GetOnhGiveItems(plugin.Configuration), xagmanActiveCharacter))
        {
            if (!IsOnhGiveRule(item)) continue;
            var held = GetXagmanLiveLocalItemQuantity(item.ItemId, item.IsHq, false);
            var floor = item.Quantity <= 0 ? 0 : Math.Max(0, held - item.Quantity);
            onhGoals.Add(new(item.ItemId + (item.IsHq ? 1_000_000u : 0), floor));
        }
    }

    private List<(uint Id, int Quantity)> XagmanOnhGiveRemaining(Dictionary<uint, int> inventory)
        => onhGoals.Select(g => (Id: g.WireId, Quantity: inventory.GetValueOrDefault(g.WireId) - g.GiveFloor)).Where(row => row.Quantity > 0).ToList();

    private void DriveXagmanOnhFoAfterGive()
    {
        if (SnapshotXagmanOnhInventory() is not { } inventory)
        { HoldXagmanOnhCollection("Cannot reconcile the owner's inventory after delivery."); return; }
        if (!xagmanOnhSubTaskFailed && XagmanOnhGiveRemaining(inventory).Count == 0)
        { AdvanceXagmanOnhCharacter(false); return; }
        onhRetiredTonys.Add(xagmanOnhEngagedPartner);
        xagmanStatus = XagmanStatus.Standby;
        xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage, global::XASlave.Localization.UiMessage.Key("S99098C464623EAD9"));
        plugin.TaskRunner.AddLog($"Xagman ONH: delivery interrupted. Waiting for another approved Tony for {xagmanActiveCharacter}.");
        CleanupXagmanDropboxTradeAttempt(global::XASlave.Localization.UiMessage.Key("SC4697A92FC94FC0D"));
        ResetOnhVisit();
        onhSightings.Clear();
        SetXagmanOnhPhase(XagmanOnhPhase.FoFindTony);
    }

    private void DriveXagmanOnhTonySearch()
    {
        if (!ScanOnhPartners()) return;
        var now = DateTime.UtcNow;
        foreach (var (key, sighting) in onhSightings)
        {
            if ((now - sighting.FirstSeen).TotalSeconds >= 5 && FindXagmanOnhPlayer(key) is { } actor
                && IsOnhInTradeRange(actor)) onhOwnersAtMeeting.Add(key);
        }
        // An owner with an empty queue leaves without opening a trade window.
        foreach (var key in onhOwnersAtMeeting.Where(key => !onhSightings.ContainsKey(key)).ToArray())
        {
            onhOwnersAtMeeting.Remove(key);
            if (!xagmanOnhCompletedPartners.Contains(key)) onhOwnerQuietSince.TryAdd(key, now);
        }
        var full = TryGetXagmanLiveLocalMainInventoryFreeSlots(out var slots) && slots == 0;
        foreach (var (owner, since) in onhOwnerQuietSince.ToArray())
        {
            if ((now - since).TotalSeconds < 15) continue;
            if (full && onhSightings.ContainsKey(owner))
            {
                onhOwnerQuietSince.Remove(owner);
                AdvanceXagmanOnhCharacter(false, rotateForFull: true);
                return;
            }
            xagmanOnhCompletedPartners.Add(owner);
            onhOwnerQuietSince.Remove(owner);
        }
        if (IsXagmanOnhRegionComplete()) { AdvanceXagmanOnhCharacter(false); return; }
        if (full && onhOwnerQuietSince.Count == 0)
        {
            AdvanceXagmanOnhCharacter(false, rotateForFull: true);
            return;
        }
        xagmanStatus = XagmanStatus.Standby;
        xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage,
            global::XASlave.Localization.UiMessage.Format("S16EC8507B5298E96", xagmanActiveCharacter, GetXagmanActiveMeetWorld(), GetXagmanActiveMeetAetheryte()));
        onhWaitingOwners.Clear();
        onhWaitingOwners.AddRange(onhSightings.Keys.Where(key => !xagmanOnhCompletedPartners.Contains(key)));
    }

    private void DriveXagmanOnhTonyReceiving()
    {
        ScanOnhPartners();
        GetXagmanBoundedTradeFailureKind(out var error);
        if (error.Length == 0) onhReceiverErrorBaseline = string.Empty;
        if (error != onhReceiverErrorBaseline && IsXagmanInventoryCapacityFailure(error)) onhReceiverCancelled = true;
        if (OnhTradeOpen || !plugin.IpcClient.DropboxTryGetBusy(out var busy) || busy)
        { onhLastActivity = DateTime.UtcNow; return; }
        if (onhReceiverCancelled)
        { AdvanceXagmanOnhCharacter(false, rotateForFull: true); return; }
        if (onhReceiverTraded)
            onhOwnerQuietSince[xagmanOnhEngagedPartner] = onhLastActivity;
        else
        {
            if ((DateTime.UtcNow - onhLastActivity).TotalSeconds < 15) return;
            AdvanceXagmanOnhCharacter(false, rotateForFull: true);
            return;
        }
        ResetOnhVisit();
        SetXagmanOnhPhase(XagmanOnhPhase.TonySearch);
    }

    private List<TaskStep> BuildXagmanOnhDelivery(List<(uint Id, int Quantity)> rows)
    {
        ResetXagmanOnhCollection();
        onhCollectionTransferActive = true;
        var steps = new List<TaskStep>();
        steps.Add(new TaskStep
        {
            NameMessage = global::XASlave.Localization.UiMessage.Key("S896438A1D17D63B3"),
            OnEnter = () =>
            {
                var collector = FindXagmanOnhPlayer(xagmanOnhEngagedPartner);
                if (collector == null || collector.EntityId != onhPairPartnerEntityId || !IsOnhInTradeRange(collector)) return;
                OpenXagmanDropboxWindow();
                OpenXagmanDropboxTradeTab();
                if (!TryClearXagmanDropbox(out _) || !TrySetXagmanDropboxAutoAccept(false)
                    || !FocusXagmanOnhPartner(xagmanOnhEngagedPartner))
                { HoldXagmanOnhCollection("Could not prepare the delivery queue."); return; }
                foreach (var (id, quantity) in rows)
                {
                    if (!plugin.IpcClient.DropboxSetItemQuantity(id % 1_000_000, id >= 1_000_000, quantity)
                        || !plugin.IpcClient.DropboxTryGetItemQuantity(id % 1_000_000, id >= 1_000_000, out var queued)
                        || queued != quantity)
                    { HoldXagmanOnhCollection("Dropbox could not verify the full delivery queue."); return; }
                }
                if (!StartXagmanDropboxTrade("ONH delivery")) HoldXagmanOnhCollection("Could not start the delivery queue.");
            },
            IsComplete = () => true, TimeoutSec = 2,
        });
        steps.Add(new TaskStep
        {
            NameMessage = global::XASlave.Localization.UiMessage.Key("S11DD8C95E768089F"),
            IsComplete = () =>
            {
                var progress = PollXagmanCapacityTrade(out var failure);
                if (progress == XagmanBatchProgress.Failed) HoldXagmanOnhCollection(failure);
                return progress != XagmanBatchProgress.Pending;
            },
            TimeoutSec = 3600,
            OnTimeout = () => HoldXagmanOnhCollection("The delivery queue did not settle."),
        });
        return steps;
    }

    private void BeginXagmanOnhReturnHome(bool failed, bool incomplete, bool rotate)
    {
        onhReturningFailed = failed;
        onhReturningIncomplete = incomplete;
        onhReturningRotation = rotate;
        onhReturnFailed = false;
        CleanupXagmanDropboxTradeAttempt(global::XASlave.Localization.UiMessage.Key("S0628F92194C44786"));
        if (plugin.IpcClient.DropboxIsBusy())
        { FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("S246F51001770EE35")); return; }
        if (!xagmanRunning || onhCollectionHeld) return;
        if (!plugin.Configuration.XagmanAutoReturnToFc)
        {
            plugin.TaskRunner.AddLog($"Xagman ONH: skipping FC return for {xagmanActiveCharacter} because Return to FC is off.");
            FinishXagmanOnhCharacter(failed, incomplete, rotate);
            return;
        }
        var steps = new List<TaskStep>();
        AddXagmanTeleportSteps(steps, global::XASlave.Localization.UiMessage.Key("S64EE74CBF4FDAAF0"), () => "fc", plugin.TaskRunner, null, true,
            () => { xagmanStatus = XagmanStatus.ReturningHome; xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage, global::XASlave.Localization.UiMessage.Format("SA9F0BA7C25CD7E82", xagmanActiveCharacter)); },
            () => RememberXagmanRecentFcReturn(xagmanActiveCharacter), () => onhReturnFailed = true, expectCrossDataCenterLogout: true);
        if (TryStartXagmanOnhSubTask(steps)) SetXagmanOnhPhase(XagmanOnhPhase.ReturningHome);
    }
}
