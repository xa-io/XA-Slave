using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using XASlave.Data;
using XASlave.Services;
using XASlave.Services.Tasks;

namespace XASlave.Windows;

public partial class SlaveWindow
{
    // Separate from capacity/control-signal revisions: old invitation peers cannot
    // accidentally negotiate this owner-led collection contract.
    private const int XagmanOnhPairingRevision = 3;
    private const int XagmanOnhRegionalPairingRevision = 4;
    private const int XagmanWalletLimit = 999_999_999;
    private int? onhReservedSlots;
    private int? onhReservedGilRoom;
    private string onhPairRequest = string.Empty;
    private string onhPairSession = string.Empty;
    private string onhPairPartnerCharacter = string.Empty;
    private uint onhPairPartnerEntityId;
    private uint onhPairLocalEntityId;
    private DateTime onhPairCreatedUtc;
    private DateTime onhPairExpiresUtc;
    private DateTime onhPairNextSendUtc;
    private bool onhPairReady;
    private readonly Dictionary<string, DateTime> onhDeferredTonys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> onhClosedPairRequests = new(StringComparer.OrdinalIgnoreCase);
    private (PlayerPayload Sender, string Text)? onhPendingGoodbye;
    private readonly Dictionary<string, (string Request, string Session, uint LocalEntity, uint PartnerEntity, string Slave, string Dropbox, string Operation)>
        onhCompletedPairReceipts = new(StringComparer.OrdinalIgnoreCase);
    private bool onhOwnerCompletionAcknowledged;
    private DateTime onhOwnerCompletionDeadlineUtc;
    private DateTime onhOwnerCompletionNextSendUtc;
    private const int OnhReceiptWindowSeconds = 30;
    private DateTime onhLastTerminalOwnerUtc;
    private bool onhGilLimitPending;
    private bool onhRotateAfterWalletReceipt;
    private bool WaitingForOnhReceipt => (DateTime.UtcNow - onhLastTerminalOwnerUtc).TotalSeconds < OnhReceiptWindowSeconds;

    private bool IsXagmanOnhPairReady => !onhCollectionHeld && !onhIncomingRefusalPending
        && onhPairReady && onhPairRequest.Length != 0
        && onhPairSession == onhSession && onhPairPartnerEntityId == onhVersionPartnerEntityId
        && onhPairPartnerCharacter.Equals(xagmanOnhEngagedPartner, StringComparison.OrdinalIgnoreCase)
        && Plugin.ObjectTable.LocalPlayer?.EntityId == onhPairLocalEntityId;

    private void ResetXagmanOnhPairing(bool newRun = false)
    {
        if (onhPairRequest.Length != 0 && onhPairPartnerCharacter.Length != 0)
            onhClosedPairRequests[onhPairPartnerCharacter] = onhPairRequest;
        onhPairRequest = onhPairSession = onhPairPartnerCharacter = string.Empty;
        onhPairPartnerEntityId = onhPairLocalEntityId = 0;
        onhPairCreatedUtc = onhPairExpiresUtc = onhPairNextSendUtc = DateTime.MinValue;
        onhPairReady = false;
        onhReservedSlots = onhReservedGilRoom = onhReservedPay = null;
        onhGilOnlySkip = false;
        onhGilLimitPending = false;
        onhReservationCapacity = string.Empty;
        onhPendingGoodbye = null;
        onhOwnerCompletionAcknowledged = false;
        onhOwnerCompletionDeadlineUtc = onhOwnerCompletionNextSendUtc = DateTime.MinValue;
        // Deferral is temporary and is deliberately retained by exchange resets.
        // Otherwise the nearest busy Tony would immediately win discovery again.
        if (!newRun) return;
        onhNoticeReceipt = default;
        onhRotateAfterWalletReceipt = false;
        onhDeferredTonys.Clear();
        onhClosedPairRequests.Clear();
        onhCompletedPairReceipts.Clear();
        onhLastTerminalOwnerUtc = DateTime.MinValue;
    }

    private static string GetXagmanOnhActorKey(IPlayerCharacter actor)
        => actor.HomeWorld.RowId == 0 ? string.Empty : $"{actor.Name.TextValue}@{actor.HomeWorld.Value.Name}";

    private static bool IsXagmanOnhFullKey(string key)
        => !string.IsNullOrWhiteSpace(key) && key.IndexOf('@') > 0
            && key.LastIndexOf('@') == key.IndexOf('@') && !key.EndsWith('@');

    private bool IsXagmanOnhTonyDeferred(string key)
    {
        if (!onhDeferredTonys.TryGetValue(key, out var until)) return false;
        if (DateTime.UtcNow < until) return true;
        onhDeferredTonys.Remove(key);
        return false;
    }

    private bool FocusXagmanOnhPartner(string key)
    {
        var actor = FindXagmanOnhPlayer(key);
        if (actor == null || actor.EntityId == 0
            || (key.Equals(xagmanOnhEngagedPartner, StringComparison.OrdinalIgnoreCase)
                && onhPairPartnerEntityId != 0 && actor.EntityId != onhPairPartnerEntityId)) return false;
        Plugin.TargetManager.Target = actor;
        Plugin.TargetManager.FocusTarget = actor;
        return Plugin.TargetManager.Target?.EntityId == actor.EntityId
            && Plugin.TargetManager.FocusTarget?.EntityId == actor.EntityId;
    }

    private bool IsXagmanOnhPartnerInRange(string key)
    {
        var local = Plugin.ObjectTable.LocalPlayer;
        var actor = FindXagmanOnhPlayer(key);
        return local != null && actor != null && Vector3.Distance(local.Position, actor.Position)
            - local.HitboxRadius - actor.HitboxRadius <= XagmanOnhTradeStopDistance;
    }

    private bool ApproachXagmanOnhPartner(string key)
    {
        var local = Plugin.ObjectTable.LocalPlayer;
        var actor = FindXagmanOnhPlayer(key);
        if (local == null || actor == null || !FocusXagmanOnhPartner(key)) return false;
        if (IsXagmanOnhPartnerInRange(key))
        {
            if (!IsXagmanMovementActive()) return true;
            plugin.IpcClient.VnavStop();
            return false;
        }
        if (!IsXagmanMovementActive() && plugin.IpcClient.VnavIsReady())
            plugin.IpcClient.VnavPathfindAndMoveCloseTo(actor.Position, false, XagmanOnhTradeStopDistance);
        return false;
    }

    private bool TryGetXagmanOnhPairingSender(PlayerPayload sender, out IPlayerCharacter actor, out string key)
    {
        actor = null!;
        key = string.Empty;
        if (!xagmanRunning || !plugin.Configuration.XagmanOutsideNetworkHelper
            || xagmanActiveRole is not (XagmanRole.Tony or XagmanRole.FranchiseOwner)
            || Plugin.ObjectTable.LocalPlayer is not { } local
            || !xagmanActiveCharacter.Equals(MonthlyReloggerTask.GetCurrentCharacterNameWorld(), StringComparison.OrdinalIgnoreCase)) return false;
        var matches = Plugin.ObjectTable.OfType<IPlayerCharacter>().Where(p => p.IsTargetable && p.EntityId != 0
            && p.HomeWorld.RowId == sender.World.RowId
            && p.Name.TextValue.Equals(sender.PlayerName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count != 1 || Vector3.Distance(local.Position, matches[0].Position) > XagmanOnhScanRadius) return false;
        actor = matches[0];
        var actorKey = GetXagmanOnhActorKey(actor);
        key = actorKey;
        var roster = GetXagmanOnhPartnerRoster();
        return IsXagmanOnhFullKey(actorKey) && IsXagmanOnhPartnerInActiveRegion(actorKey)
            && roster.Any(entry => entry.Trim().Equals(actorKey, StringComparison.OrdinalIgnoreCase));
    }

    private bool TryGetXagmanOnhRegionalPairRoute(out string region, out uint worldId)
    {
        region = GetXagmanRegionOfChar(xagmanActiveCharacter);
        var world = WorldData.Worlds.FirstOrDefault(w => w.Name.Equals(GetXagmanActiveMeetWorld(), StringComparison.OrdinalIgnoreCase));
        worldId = world?.Id ?? 0;
        return world != null && world.Region.Equals(region, StringComparison.OrdinalIgnoreCase)
            && Plugin.ObjectTable.LocalPlayer?.CurrentWorld.RowId == worldId
            && IsXagmanAtMeetDestination(GetXagmanActiveMeetWorld(), GetXagmanActiveMeetAetheryte());
    }

    private bool SendXagmanOnhPairingTell(string operation, string request, string session, string recipient)
    {
        if (onhCollectionHeld || onhIncomingRefusalPending || !TryRequireXagmanOnhProviderIdentity(out _)) return false;
        var actor = FindXagmanOnhPlayer(recipient);
        var local = Plugin.ObjectTable.LocalPlayer;
        if (actor == null || local == null || local.EntityId == 0 || actor.EntityId == 0
            || !TryGetXagmanTradeVersions(out var slave, out var dropbox, out _)) return false;
        if (!CanSendOnhTell) return false;
        var revision = xagmanOnhRegionalMatching ? XagmanOnhRegionalPairingRevision : XagmanOnhPairingRevision;
        var text = FormattableString.Invariant($"/xa onh-pair {revision} {operation} {request} {session} {local.EntityId} {actor.EntityId} {slave} {dropbox}");
        if (xagmanOnhRegionalMatching)
        {
            if (!IsXagmanOnhPartnerInActiveRegion(recipient)
                || !TryGetXagmanOnhRegionalPairRoute(out var region, out var worldId)) return false;
            text += FormattableString.Invariant($" {region} {worldId}");
        }
        if (operation == "request")
        {
            if (onhPairPlan == null) return false;
            var rows = onhPairPlan;
            var manifest = FormatOnhRows(rows);
            if (rows.Count > 0 && System.Text.Encoding.UTF8.GetByteCount($"/tell {recipient} {text} {manifest}") <= 490)
                text += " " + manifest;
            var giving = XagmanOnhGiveRemaining();
            if (giving.Count > 0 && giving.Count <= OnhMaxRequestItems)
            {
                var offered = " give." + FormatOnhRows(giving);
                if (System.Text.Encoding.UTF8.GetByteCount($"/tell {recipient} {text}{offered}") <= 490)
                    text += offered;
            }
        }
        if (operation == "ready")
        {
            if (onhReservationCapacity.Length == 0)
            {
                if (!TryGetXagmanLiveLocalMainInventoryFreeSlots(out var slots)
                    || !XagmanTradeCapacityProtocol.IsCapacityValid(true, slots)
                    || !TryGetXagmanLiveGil(out var gil) || gil is < 0 or > XagmanWalletLimit) return false;
                onhReservationCapacity = FormattableString.Invariant($" slots.{slots} g.{XagmanWalletLimit - gil}");
                onhReservedPay = SpendableOnhGil(gil);
            }
            text += onhReservationCapacity;
            if (onhPairPlan != null)
            {
                var hash = OnhNeedSignature(onhPairPlan);
                text += " plan." + hash;
                if (request.EndsWith(hash, StringComparison.Ordinal) && onhPairPlan.Count > 0)
                {
                    var detail = " offer." + GetOnhSupplyOffer(onhPairPlan);
                    text += System.Text.Encoding.UTF8.GetByteCount($"/tell {recipient} {text}{detail} pay.{onhReservedPay}") <= 490 ? detail : " offer.partial";
                }
            }
            text += FormattableString.Invariant($" pay.{onhReservedPay}");
        }
        return TrySendPacedOnhTell(GetXagmanOnhActorKey(actor), text);
    }

    private void BeginXagmanOnhOwnerPairing(string key)
    {
        if (!TryRequireXagmanOnhProviderIdentity(out _)) return;
        var actor = FindXagmanOnhPlayer(key);
        var local = Plugin.ObjectTable.LocalPlayer;
        if (actor == null || local == null || (onhRetiredTonys.Contains(key) && !CanUseRetiredOnhSupplier(key))) return;
        if (!TrySetXagmanDropboxAutoAcceptOrStop(false,
            global::XASlave.Localization.UiMessage.Authored("ONH collection negotiation"))) return;
        ResetXagmanOnhExchange();
        xagmanOnhEngagedPartner = xagmanActiveTradePartner = GetXagmanOnhActorKey(actor);
        onhPairPartnerCharacter = xagmanOnhEngagedPartner;
        onhPairPlan = XagmanOnhReceiveRemaining();
        if (onhPairPlan.Count > OnhMaxRequestItems)
        { FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("S9917761E4E406EB7")); return; }
        onhPairRequest = (XagmanOnhGiveRemaining().Count == 0 ? "b" : "a") + Guid.NewGuid().ToString("N")[..15] + OnhNeedSignature(onhPairPlan);
        onhPairLocalEntityId = local.EntityId;
        onhPairPartnerEntityId = actor.EntityId;
        onhPairCreatedUtc = DateTime.UtcNow;
        onhPairExpiresUtc = onhPairCreatedUtc.AddSeconds(35);
        onhPairNextSendUtc = DateTime.MinValue;
        xagmanStatus = XagmanStatus.Queued;
        xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage,
            global::XASlave.Localization.UiMessage.Authored("Requesting an ONH collection exchange."));
        SetXagmanOnhPhase(XagmanOnhPhase.FoAwaitReservation);
    }

    private void DeferXagmanOnhTony()
    {
        var partner = xagmanOnhEngagedPartner;
        if (!onhPairReady && onhPairNextSendUtc != DateTime.MinValue && onhPairRequest.Length != 0 && partner.Length != 0)
            SendXagmanOnhPairingTell("abandon", onhPairRequest,
                onhPairSession.Length == 0 ? "-" : onhPairSession, partner);
        if (partner.Length != 0) onhDeferredTonys[partner] = DateTime.UtcNow.AddSeconds(10);
        ReleaseXagmanOnhOwnerPartner(false);
    }

    private void DriveXagmanOnhOwnerPairing()
    {
        var actor = FindXagmanOnhPlayer(xagmanOnhEngagedPartner);
        if (actor == null || actor.EntityId != onhPairPartnerEntityId
            || Plugin.ObjectTable.LocalPlayer?.EntityId != onhPairLocalEntityId)
        { DeferXagmanOnhTony(); return; }
        if (onhPairReady)
        {
            if (!TryRequireXagmanOnhTradeVersions(out var failure))
            { RejectXagmanOnhTradeVersions(failure); return; }
            if (!ApproachXagmanOnhPartner(xagmanOnhEngagedPartner)) return;
            if (onhReservedPay is { } available && onhGoals.FirstOrDefault(g => g.WireId == 1) is { } gilGoal)
            {
                var skipped = LimitOnhGilGoal(gilGoal, OnhOwnerHeld(1), available);
                if (available == 0 && skipped
                    && XagmanOnhGiveRemaining().Count == 0 && XagmanOnhReceiveRemaining().Count == 0)
                {
                    onhGilOnlySkip = true;
                    onhPendingNeeds.Remove(xagmanActiveCharacter);
                    BeginXagmanOnhCompletionConfirmation(owner: true);
                    return;
                }
            }
            var steps = BuildXagmanOnhTransfer(XagmanOnhGiveRemaining(), false);
            if (TryStartXagmanOnhSubTask(steps))
            {
                xagmanStatus = XagmanStatus.Trading;
                xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage,
                    global::XASlave.Localization.UiMessage.Authored("ONH collection is in progress."));
                SetXagmanOnhPhase(XagmanOnhPhase.FoGiving);
            }
            return;
        }
        if (DateTime.UtcNow >= onhPairExpiresUtc) { DeferXagmanOnhTony(); return; }
        if (DateTime.UtcNow < onhPairNextSendUtc) return;
        if (SendXagmanOnhPairingTell("request", onhPairRequest, "-", xagmanOnhEngagedPartner))
            onhPairNextSendUtc = onhPairNextSendUtc == DateTime.MinValue ? DateTime.UtcNow.AddSeconds(20) : DateTime.MaxValue;
    }

    private void DriveXagmanOnhTonyPairing()
    {
        var actor = FindXagmanOnhPlayer(xagmanOnhEngagedPartner);
        if (actor == null || actor.EntityId != onhPairPartnerEntityId
            || Plugin.ObjectTable.LocalPlayer?.EntityId != onhPairLocalEntityId
            || DateTime.UtcNow >= onhPairExpiresUtc)
        {
            if (!TrySetXagmanDropboxAutoAcceptOrStop(false,
                global::XASlave.Localization.UiMessage.Authored("ONH partner negotiation reset"))) return;
            ResetXagmanOnhExchange();
            xagmanOnhEngagedPartner = xagmanActiveTradePartner = string.Empty;
            SetXagmanOnhPhase(XagmanOnhPhase.TonySearch);
            return;
        }
        if (!TryRequireXagmanOnhTradeVersions(out var failure))
        { RejectXagmanOnhTradeVersions(failure); return; }
        if (!TryRequireXagmanReceiverAutoAccept(global::XASlave.Localization.UiMessage.Authored("ONH collection receiver"))) return;
        if (xagmanDropboxAutoAcceptState != true || xagmanBusyTradeAdmissionPending) return;
        if (!SendXagmanOnhPairingTell("ready", onhPairRequest, onhPairSession, xagmanOnhEngagedPartner)) return;
        onhPairReady = true;
        onhLastActivity = DateTime.UtcNow;
        xagmanStatus = XagmanStatus.Trading;
        xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage,
            global::XASlave.Localization.UiMessage.Authored("ONH collection is in progress."));
        GetXagmanBoundedTradeFailureKind(out onhReceiverErrorBaseline);
        SetXagmanOnhPhase(XagmanOnhPhase.TonyReceiving);
    }

    private void BeginXagmanOnhCompletionConfirmation(bool owner)
    {
        onhOwnerCompletionAcknowledged = false;
        if (owner && onhGilLimitPending)
        {
            var anotherReceiver = GetXagmanOnhPartnerRoster().Any(k => IsXagmanOnhPartnerInActiveRegion(k)
                && !k.Equals(xagmanOnhEngagedPartner, StringComparison.OrdinalIgnoreCase)
                && !onhRetiredTonys.Contains(k) && !HasOnhAttemptedSupplier(xagmanActiveCharacter, k));
            onhGoodbye = anotherReceiver ? "gil-limit" : "gil-limit-last";
        }
        else if (owner) onhGoodbye = OnhVisitOutcome();
        onhOwnerCompletionDeadlineUtc = DateTime.UtcNow.AddSeconds(OnhReceiptWindowSeconds);
        onhOwnerCompletionNextSendUtc = DateTime.MinValue;
        var phase = owner ? XagmanOnhPhase.FoConfirmCompletion : XagmanOnhPhase.TonyAwaitOwnerCompletion;
        xagmanStatus = XagmanStatus.Queued;
        xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage, GetXagmanOnhPhaseMessage(phase));
        SetXagmanOnhPhase(phase);
    }

    private void DriveXagmanOnhCompletionConfirmation()
    {
        if (xagmanOnhPhase == XagmanOnhPhase.FoConfirmCompletion && onhOwnerCompletionAcknowledged)
        {
            if (onhGilLimitPending)
            {
                onhFullSuppliers.Add(xagmanOnhEngagedPartner);
                onhCollectionPartnerUnavailable = true;
                onhCollectionSettlementConfirmed = true;
                var exhausted = onhGoodbye == "gil-limit-last";
                TryRetireXagmanOnhCollectionPartner();
                if (exhausted && !onhCollectionHeld) AdvanceXagmanOnhCharacter(false, incomplete: true);
                return;
            }
            if (onhPendingNeeds.ContainsKey(xagmanActiveCharacter)) FinishOnhPartialOwnerVisit();
            else AdvanceXagmanOnhCharacter(false);
            return;
        }
        if (DateTime.UtcNow >= onhOwnerCompletionDeadlineUtc)
        {
            if (!plugin.TaskRunner.IncompleteCharacters.Contains(xagmanActiveCharacter))
                plugin.TaskRunner.RecordIncompleteCharacter(xagmanActiveCharacter);
            HoldXagmanOnhRegionalWork(global::XASlave.Localization.UiMessage.Authored("ONH completion was not confirmed; remaining regional work has not been marked complete."));
            return;
        }
        if (xagmanOnhPhase != XagmanOnhPhase.FoConfirmCompletion || DateTime.UtcNow < onhOwnerCompletionNextSendUtc) return;
        if (SendXagmanOnhPairingTell(onhGoodbye, onhPairRequest, onhPairSession, xagmanOnhEngagedPartner))
            onhOwnerCompletionNextSendUtc = DateTime.UtcNow.AddSeconds(12);
    }

    private bool TryReceiveXagmanOnhPairingTell(PlayerPayload sender, string text)
    {
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts[0] != "/xa" || parts[1] != "onh-pair") return false;
        if (!Plugin.Framework.IsInFrameworkUpdateThread)
        {
            Plugin.RunOnGameThread(() => TryReceiveXagmanOnhPairingTell(sender, text));
            return true;
        }
        var expectedRevision = xagmanOnhRegionalMatching ? XagmanOnhRegionalPairingRevision : XagmanOnhPairingRevision;
        if (!string.IsNullOrEmpty(onhVersionFailure)) return true;
        var baseLength = xagmanOnhRegionalMatching ? 12 : 10;
        string planSignature = string.Empty;
        string offer = string.Empty;
        var payloadLength = parts.Length;
        List<(uint Id, int Quantity)>? arrivalNeeds = null;
        List<(uint Id, int Quantity)>? arrivalDeposit = null;
        if (payloadLength > baseLength && parts[3] == "request" && parts[^1].StartsWith("give.", StringComparison.Ordinal))
        {
            if (!TryParseOnhRows(parts[^1].Substring(5), out var deposit)) return true;
            arrivalDeposit = deposit;
            payloadLength--;
        }
        if (payloadLength == baseLength + 1 && parts[3] == "request")
        {
            if (!TryParseOnhRows(parts[payloadLength - 1], out var rows) || !parts[4].EndsWith(OnhNeedSignature(rows), StringComparison.Ordinal)) return true;
            arrivalNeeds = rows;
            payloadLength--;
        }
        int? pay = null;
        if (payloadLength >= baseLength + 3 && parts[3] == "ready" && parts[payloadLength - 1].StartsWith("pay.", StringComparison.Ordinal))
        {
            if (!int.TryParse(parts[payloadLength - 1].Substring(4), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPay)
                || parsedPay is < 0 or > XagmanWalletLimit) return true;
            pay = parsedPay;
            payloadLength--;
        }
        if (payloadLength == baseLength + 4 && parts[3] == "ready" && parts[payloadLength - 1].StartsWith("offer.", StringComparison.Ordinal))
        {
            offer = parts[payloadLength - 1].Substring(6);
            payloadLength--;
        }
        if (payloadLength == baseLength + 3 && parts[3] == "ready" && parts[payloadLength - 1].StartsWith("plan.", StringComparison.Ordinal))
        {
            planSignature = parts[payloadLength - 1].Substring(5);
            if (planSignature.Length != 16 || !planSignature.All(Uri.IsHexDigit)) return true;
            payloadLength--;
        }
        var compactCapacity = payloadLength == baseLength + 2 && parts[3] == "ready"
            && parts[baseLength].StartsWith("slots.", StringComparison.Ordinal)
            && parts[baseLength + 1].StartsWith("g.", StringComparison.Ordinal);
        var legacyCapacity = payloadLength == baseLength + 4 && parts[3] == "ready"
            && parts[baseLength] == "free-slots" && parts[baseLength + 2] == "gil-room";
        var hasCapacity = compactCapacity || legacyCapacity;
        if (onhCollectionHeld || onhIncomingRefusalPending || !TryRequireXagmanOnhProviderIdentity(out _)
            || (payloadLength != baseLength && !hasCapacity)
            || parts[2] != expectedRevision.ToString(CultureInfo.InvariantCulture)
            || !XagmanTradeCapacityProtocol.IsRequestIdValid(parts[4])
            || !uint.TryParse(parts[6], NumberStyles.None, CultureInfo.InvariantCulture, out var senderEntity)
            || !uint.TryParse(parts[7], NumberStyles.None, CultureInfo.InvariantCulture, out var receiverEntity)
            || !TryGetXagmanOnhPairingSender(sender, out var actor, out var key)
            || actor.EntityId != senderEntity || Plugin.ObjectTable.LocalPlayer?.EntityId != receiverEntity
            || !XagmanTradeVersionPolicy.TryNormalize(parts[8], out var slave)
            || !XagmanTradeVersionPolicy.TryNormalize(parts[9], out var dropbox)) return true;
        if (xagmanOnhRegionalMatching
            && (!TryGetXagmanOnhRegionalPairRoute(out var region, out var worldId)
                || !parts[10].Equals(region, StringComparison.Ordinal)
                || !uint.TryParse(parts[11], NumberStyles.None, CultureInfo.InvariantCulture, out var advertisedWorld)
                || advertisedWorld != worldId || actor.CurrentWorld.RowId != worldId)) return true;
        var operation = parts[3];
        var request = parts[4];
        var session = parts[5];
        if (operation is "request" or "busy" or "mismatch")
        {
            if (session != "-") return true;
        }
        else if (operation == "abandon" && session == "-") { }
        else if (!XagmanTradeCapacityProtocol.IsRequestIdValid(session)) return true;

        // A lost final reply may be retried after this Tony has released the exchange.
        // Only the exact completed request, actors, route and versions may replay its receipt.
        if ((operation is "complete" or "partial" or "later" or "short" or "gil-skip" or "gil-limit" or "gil-limit-last") && xagmanActiveRole == XagmanRole.Tony
            && onhCompletedPairReceipts.TryGetValue(key, out var receipt)
            && receipt.Operation == operation && receipt.Request == request && receipt.Session == session
            && receipt.LocalEntity == receiverEntity && receipt.PartnerEntity == senderEntity
            && receipt.Slave == slave && receipt.Dropbox == dropbox
            && TryGetXagmanTradeVersions(out var currentSlave, out var currentDropbox, out _)
            && currentSlave == receipt.Slave && currentDropbox == receipt.Dropbox)
        {
            SendXagmanOnhPairingTell(operation + "-ack", request, session, key);
            return true;
        }

        if (operation == "request" && xagmanActiveRole == XagmanRole.Tony)
        {
            if (request == onhPairRequest && key.Equals(xagmanOnhEngagedPartner, StringComparison.OrdinalIgnoreCase)
                && actor.EntityId == onhPairPartnerEntityId)
            {
                if (IsXagmanOnhPairReady && xagmanOnhPhase == XagmanOnhPhase.TonyReceiving && onhRequestCount < 0
                    && onhTradeStarted < onhPairCreatedUtc && !OnhTradeOpen && xagmanDropboxAutoAcceptState == true
                    && !xagmanBusyTradeAdmissionPending && (DateTime.UtcNow - onhPairCreatedUtc).TotalSeconds >= 18
                    && TryAcceptXagmanOnhPeerVersions(onhPairSession, slave, dropbox, sender, false, out _))
                    SendXagmanOnhPairingTell("ready", request, onhPairSession, key);
                return true;
            }
            if (onhClosedPairRequests.TryGetValue(key, out var closed) && closed == request) return true;
            if (onhRotateAfterWalletReceipt || xagmanOnhPhase != XagmanOnhPhase.TonySearch || xagmanOnhEngagedPartner.Length != 0
                || plugin.TaskRunner.IsRunning || OnhTradeOpen || !plugin.IpcClient.DropboxTryGetBusy(out var busy) || busy
                || xagmanOnhCompletedPartners.Contains(key) || onhFailedOwners.Contains(key))
            { SendXagmanOnhPairingTell("busy", request, "-", key); return true; }
            if (!TryGetXagmanTradeVersions(out var localSlave, out var localDropbox, out var failure))
            { RejectXagmanOnhTradeVersions(failure); return true; }
            if (!TryMatchXagmanTradeVersions(localSlave, localDropbox, slave, dropbox, out failure))
            {
                if (!SendXagmanOnhPairingTell("mismatch", request, "-", key))
                    plugin.TaskRunner.AddLog($"Xagman ONH: could not send the version mismatch tell to {key}.");
                StopXagmanOnhForVersionMismatch(failure);
                return true;
            }
            if (!TrySetXagmanDropboxAutoAcceptOrStop(false,
                global::XASlave.Localization.UiMessage.Authored("ONH collection negotiation"))) return true;
            ResetXagmanOnhExchange();
            xagmanOnhEngagedPartner = xagmanActiveTradePartner = key;
            onhPairPartnerCharacter = key;
            onhPairRequest = request;
            onhPairSession = onhSession = Guid.NewGuid().ToString("N");
            onhPairLocalEntityId = receiverEntity;
            onhPairPartnerEntityId = senderEntity;
            onhPairPlan = arrivalNeeds ?? GetOnhCachedNeeds(key);
            if (arrivalDeposit != null)
                plugin.TaskRunner.AddLog($"Xagman ONH: {key} offered deposit [{FormatOnhRows(arrivalDeposit)}].");
            if (onhPairPlan != null && request.EndsWith(OnhNeedSignature(onhPairPlan), StringComparison.Ordinal))
                plugin.TaskRunner.AddLog($"Xagman ONH: {key} confirmed the cached supply request.");
            onhPairCreatedUtc = DateTime.UtcNow;
            onhPairExpiresUtc = onhPairCreatedUtc.AddSeconds(35);
            onhPairNextSendUtc = DateTime.MinValue;
            if (!TryPinXagmanOnhTonyVersions(onhSession, localSlave, localDropbox, sender, out failure)
                || !TryAcceptXagmanOnhPeerVersions(onhSession, slave, dropbox, sender, false, out failure))
            { RejectXagmanOnhTradeVersions(failure); return true; }
            xagmanStatus = XagmanStatus.Queued;
            xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage,
                global::XASlave.Localization.UiMessage.Authored("Waiting for ONH receiver readiness."));
            SetXagmanOnhPhase(XagmanOnhPhase.TonyAwaitConfirmation);
            return true;
        }

        if (request != onhPairRequest || !key.Equals(xagmanOnhEngagedPartner, StringComparison.OrdinalIgnoreCase)
            || senderEntity != onhPairPartnerEntityId || receiverEntity != onhPairLocalEntityId) return true;
        if (session == onhPairSession)
        {
            if (xagmanActiveRole == XagmanRole.Tony && IsXagmanOnhPairReady
                && operation is ("complete" or "partial" or "later" or "short" or "gil-skip" or "gil-limit" or "gil-limit-last")
                && xagmanOnhPhase is (XagmanOnhPhase.TonyReceiving or XagmanOnhPhase.TonySendFinish or XagmanOnhPhase.TonyAwaitOwnerCompletion)
                && (!CanSendOnhTell || xagmanOnhPhase == XagmanOnhPhase.TonySendFinish || OnhTradeOpen || onhTradeBefore != null
                    || !plugin.IpcClient.DropboxTryGetBusy(out var settling) || settling))
            {
                onhPendingGoodbye ??= (sender, text);
                return true;
            }
            var gilLimit = (operation is "gil-limit" or "gil-limit-last") && IsXagmanOnhPairReady
                && xagmanOnhPhase == XagmanOnhPhase.TonyReceiving && !OnhTradeOpen
                && plugin.IpcClient.DropboxTryGetBusy(out var receivingBusy) && !receivingBusy;
            if ((gilLimit || (operation is "complete" or "partial" or "later" or "short" or "gil-skip")) && xagmanActiveRole == XagmanRole.Tony
                && (gilLimit || (operation == "gil-skip" ? xagmanOnhPhase == XagmanOnhPhase.TonyReceiving && onhPairReady
                    && onhReservedPay == 0 && !OnhTradeOpen && onhRequestCount < 0
                    : xagmanOnhPhase == XagmanOnhPhase.TonyAwaitOwnerCompletion
                        || (xagmanOnhPhase == XagmanOnhPhase.TonyReceiving && IsXagmanOnhPairReady
                            && onhRequestCount < 0 && !OnhTradeOpen && onhTradeBefore == null
                            && plugin.IpcClient.DropboxTryGetBusy(out var doneBusy) && !doneBusy))))
            {
                if (xagmanOnhPhase == XagmanOnhPhase.TonyAwaitOwnerCompletion && DateTime.UtcNow >= onhOwnerCompletionDeadlineUtc) return true;
                if (!TryAcceptXagmanOnhPeerVersions(session, slave, dropbox, sender, false, out var failure))
                { RejectXagmanOnhTradeVersions(failure); return true; }
                if (!SendXagmanOnhPairingTell(operation + "-ack", request, session, key)) return true;
                onhCompletedPairReceipts[key] = (Request: request, Session: session, LocalEntity: receiverEntity,
                    PartnerEntity: senderEntity, Slave: slave, Dropbox: dropbox, Operation: operation);
                onhLastTerminalOwnerUtc = DateTime.UtcNow;
                if (operation == "gil-limit" && HasXagmanOnhNextTonyInRegion()) onhRotateAfterWalletReceipt = true;
                if (operation is "complete" or "gil-skip") onhPendingNeeds.Remove(key);
                else RememberOnhPartialPartner(key, operation is "partial" or "short");
                if (operation == "gil-skip")
                    plugin.TaskRunner.AddLog($"Xagman ONH: {key} skipped its gil request because this Tony has no spendable gil. Owner visit finished.");
                if (operation is "short" or "gil-limit-last")
                {
                    onhFailedOwners.Add(key);
                    plugin.TaskRunner.AddLog(operation == "gil-limit-last"
                        ? $"Xagman ONH: {key} has outstanding collection and no remaining receiver."
                        : $"Xagman ONH: {key} exhausted its suppliers with outstanding needs.");
                }
                FinishXagmanOnhTonyEngagement(operation is "complete" or "gil-skip");
                return true;
            }
            if (xagmanActiveRole == XagmanRole.FranchiseOwner && xagmanOnhPhase == XagmanOnhPhase.FoConfirmCompletion
                && operation == onhGoodbye + "-ack")
            {
                if (DateTime.UtcNow >= onhOwnerCompletionDeadlineUtc) return true;
                if (!TryAcceptXagmanOnhPeerVersions(session, slave, dropbox, sender, false, out var failure))
                { RejectXagmanOnhTradeVersions(failure); return true; }
                onhOwnerCompletionAcknowledged = true;
                return true;
            }
        }
        if (operation == "abandon" && xagmanActiveRole == XagmanRole.Tony
            && (session == onhPairSession || session == "-")
            && xagmanOnhPhase is XagmanOnhPhase.TonyAwaitConfirmation or XagmanOnhPhase.TonyReceiving
            && onhTradeStarted < onhPairCreatedUtc && !OnhTradeOpen && !IsXagmanTradeCapacitySenderActive()
            && plugin.IpcClient.DropboxTryGetBusy(out var abandonedBusy) && !abandonedBusy)
        {
            // Coordination cancellation is not native trade cancellation. It can
            // release only a reservation that never began an item/control trade.
            if (!TrySetXagmanDropboxAutoAcceptOrStop(false,
                global::XASlave.Localization.UiMessage.Authored("ONH partner negotiation reset"))) return true;
            ResetXagmanOnhExchange();
            xagmanOnhEngagedPartner = xagmanActiveTradePartner = string.Empty;
            SetXagmanOnhPhase(XagmanOnhPhase.TonySearch);
            return true;
        }
        if (!onhPairReady && DateTime.UtcNow >= onhPairExpiresUtc) return true;
        if (xagmanActiveRole == XagmanRole.FranchiseOwner && xagmanOnhPhase == XagmanOnhPhase.FoAwaitReservation)
        {
            if (operation == "busy") { onhPairNextSendUtc = DateTime.MinValue; DeferXagmanOnhTony(); return true; }
            if (operation == "mismatch")
            {
                if (!TryGetXagmanTradeVersions(out var localSlave, out var localDropbox, out var failure))
                    RejectXagmanOnhTradeVersions(failure);
                else if (!TryMatchXagmanTradeVersions(slave, dropbox, localSlave, localDropbox, out failure))
                    StopXagmanOnhForVersionMismatch(failure);
                return true;
            }
            if (operation == "ready" && hasCapacity && pay.HasValue && !onhPairReady)
            {
                if (onhPairSession.Length != 0 && onhPairSession != session) return true;
                int slots = 0, gilRoom = 0;
                if (hasCapacity)
                {
                    var slotText = compactCapacity ? parts[baseLength].Substring("slots.".Length) : parts[baseLength + 1];
                    var gilText = compactCapacity ? parts[baseLength + 1].Substring("g.".Length) : parts[baseLength + 3];
                    if (!int.TryParse(slotText, NumberStyles.None, CultureInfo.InvariantCulture, out slots)
                        || !XagmanTradeCapacityProtocol.IsCapacityValid(true, slots)
                        || !int.TryParse(gilText, NumberStyles.None, CultureInfo.InvariantCulture, out gilRoom)
                        || gilRoom is < 0 or > XagmanWalletLimit) return true;
                }
                if (!TryAcceptXagmanOnhPeerVersions(session, slave, dropbox, sender,
                    initialTonyOffer: onhPairSession.Length == 0, out var failure))
                { RejectXagmanOnhTradeVersions(failure); return true; }
                if (hasCapacity && onhPairSession.Length == 0)
                {
                    onhConfirmedPlan = planSignature;
                    if (offer.Length > 0) plugin.TaskRunner.AddLog($"Xagman ONH: {key} supply offer for the confirmed owner request: {offer}.");
                    onhReservedPay = pay;
                    onhReservedSlots = slots;
                    onhReservedGilRoom = gilRoom;
                    plugin.TaskRunner.AddLog($"Xagman ONH: {key} can receive up to {slots} inventory stacks and {gilRoom:N0} gil.");
                }
                onhPairSession = onhSession = session;
                onhPairReady = true;
            }
            return true;
        }
        return true;
    }
}
