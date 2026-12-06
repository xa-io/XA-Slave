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
    private sealed class OnhGoal
    {
        public uint Id;
        public bool Hq;
        public int GiveFloor;
        public int ReceiveTarget;
        public bool TakeAll;
        public bool TakeAllAnnounced;
        public bool Collect;
        public uint WireId => Id + (Hq ? 1_000_000u : 0);
    }

    private readonly List<OnhGoal> onhGoals = new();
    private readonly List<string> onhWaitingOwners = new();
    private readonly HashSet<string> onhRetiredTonys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> onhFailedOwners = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, (uint Id, int Quantity)> onhRequestParts = new();
    private readonly Dictionary<uint, int> onhSupplyAnnounced = new();
    private readonly Queue<int> onhReceivedSignals = new();
    private readonly Queue<string> onhTellOutbox = new();
    private string onhSession = string.Empty;
    private int onhRequestCount = -1;
    private int onhSignalSequence;
    private int onhAcknowledgedSequence;
    private DateTime onhLastTellSent;
    private bool CanSendOnhTell => (DateTime.UtcNow - onhLastTellSent).TotalSeconds >= 5;

    private bool TrySendPacedOnhTell(string recipient, string text)
    {
        if (!CanSendOnhTell) return false;
        onhLastTellSent = DateTime.UtcNow;
        return ChatHelper.TrySend($"/tell {recipient} {text}");
    }
    private int onhLastReceivedSequence;
    private (string Text, string Ack, string Partner, uint Local, uint Remote, DateTime Until) onhNoticeReceipt;
    private int onhLastNoticeSequence;
    private int onhLastNoticeAmount;
    private int onhArmedSequence;
    private int onhArmedAmount;
    private DateTime onhArmedAt;
    private DateTime onhPhaseSince;
    private DateTime onhLastQueueScan;
    private DateTime onhLastActivity;
    private bool onhTransferFailed;
    private bool onhGiveBlocked;
    private bool onhReportedBagLimit;
    private DateTime onhNextBagLimitTell;
    private bool onhReceiverSawBagError;
    private string onhReceiverErrorBaseline = string.Empty;
    private bool onhCollectionDone;
    private bool onhRemoteTransferStop;
    private bool onhPartnerSelling;
    private DateTime onhPartnerSellSince;
    private bool onhSellHasOwner;
    private bool onhSaleCompleted;
    private bool onhSaleSucceeded;
    private bool onhSaleReturnFailed;
    private bool onhReturningFailed;
    private bool onhReturningIncomplete;
    private bool onhReturningRotation;
    private bool onhReturnFailed;
    private Dictionary<uint, int>? onhTradeBefore;
    private bool onhTradeOpened;
    private DateTime onhTradeStarted;
    private DateTime onhTradeClosed;
    private string onhTradePartner = string.Empty;
    private int onhOutgoingSignalAmount;
    private bool onhOutgoingSignalConfirmed;
    private int onhSignalGilAdjustment;
    private const int OnhMaxRequestItems = 64;

    private int OnhGilFloor => Math.Max(5000, plugin.Configuration.XagmanTonyGilMinimum);
    private bool OnhTradeOpen => AddonHelper.IsAddonVisible("Trade");
    private int OnhHeld(uint wireId) => GetXagmanLiveLocalItemQuantity(wireId % 1_000_000, wireId >= 1_000_000, false);
    private int OnhOwnerHeld(uint wireId) => wireId == 1 ? Math.Max(0, OnhHeld(1) - onhSignalGilAdjustment) : OnhHeld(wireId);
    private bool OnhRequestsComplete => onhRequestCount >= 0 && onhRequestParts.Count == onhRequestCount;

    private void ResetXagmanOnhProtocol()
    {
        onhOwnerVisits.Clear();
        onhAttemptedSuppliers.Clear();
        onhExhaustedCollectors.Clear();
        onhResumeCollector = string.Empty;
        onhScheduledRelog = false;
        StopXagmanOnhCollectionObservation();
        onhCollectionHeld = false;
        ResetXagmanOnhSaleResolution();
        ResetXagmanOnhPairing(newRun: true);
        onhRetiredTonys.Clear();
        onhFullSuppliers.Clear();
        onhFailedOwners.Clear();
        onhWaitingOwners.Clear();
        ResetXagmanOnhCharacterProtocol();
    }

    private void ResetXagmanOnhCharacterProtocol()
    {
        onhGoals.Clear();
        onhSignalGilAdjustment = 0;
        onhTradeBefore = null;
        onhTradeOpened = false;
        onhGiveBlocked = false;
        onhCollectionDone = false;
        ResetXagmanOnhExchange();
    }

    private void ResetXagmanOnhExchange()
    {
        ResetXagmanOnhCollection();
        ResetXagmanOnhPairing();
        ResetXagmanOnhTradeVersions();
        onhSession = string.Empty;
        onhConfirmedPlan = string.Empty;
        onhPairPlan = null;
        onhDeferOwner = false;
        onhRequestParts.Clear();
        onhSupplyAnnounced.Clear();
        onhRequestCount = -1;
        onhReceivedSignals.Clear();
        onhTellOutbox.Clear();
        onhAcknowledgedSequence = 0;
        onhLastNoticeSequence = onhLastNoticeAmount = 0;
        onhSignalSequence = onhLastReceivedSequence = onhArmedSequence = onhArmedAmount = 0;
        onhTransferFailed = false;
        onhRemoteTransferStop = false;
        onhReportedBagLimit = false;
        onhReceiverSawBagError = false;
        onhNextBagLimitTell = DateTime.MinValue;
        onhPartnerSelling = false;
        onhSaleCompleted = onhSaleSucceeded = onhSaleReturnFailed = false;
        onhSellHasOwner = false;
        onhOutgoingSignalAmount = 0;
        onhOutgoingSignalConfirmed = false;
        onhLastActivity = onhPhaseSince = DateTime.UtcNow;
    }

    private IPlayerCharacter? FindXagmanOnhPlayer(string key)
    {
        if (!IsXagmanOnhFullKey(key)) return null;
        var matches = Plugin.ObjectTable.OfType<IPlayerCharacter>().Where(p => p.IsTargetable && p.EntityId != 0
            && GetXagmanOnhActorKey(p).Equals(key.Trim(), StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private bool AdmitXagmanOnhTrade(uint entityId)
    {
        if (!xagmanRunning || !plugin.Configuration.XagmanOutsideNetworkHelper
            || onhCollectionHeld || onhIncomingRefusalPending || onhCollectionPartnerUnavailable || onhCollectionCancellationObserved || !IsXagmanOnhPairReady
            || string.IsNullOrWhiteSpace(xagmanOnhEngagedPartner)
            || xagmanOnhPhase is XagmanOnhPhase.ReturningHome or XagmanOnhPhase.StartCharacter or XagmanOnhPhase.AwaitStartup
                or XagmanOnhPhase.FoConfirmCompletion or XagmanOnhPhase.TonyAwaitOwnerCompletion
                or XagmanOnhPhase.TonySelling or XagmanOnhPhase.TonyReturnFromSale or XagmanOnhPhase.TonyAwaitSaleResolution)
            return false;
        var actor = FindXagmanOnhPlayer(xagmanOnhEngagedPartner);
        return actor != null && actor.EntityId == entityId && TryRequireXagmanOnhTradeVersions(out _);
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

    private void ObserveXagmanOnhTradeStart(uint entityId)
    {
        if (!AdmitXagmanOnhTrade(entityId)) return;
        ObserveXagmanOnhCollectionTradeStart(entityId);
        // SendTradeRequest and the incoming-status hook may observe the same trade.
        if (onhTradeBefore != null)
        {
            if (OnhTradeOpen || (!onhTradeOpened && (DateTime.UtcNow - onhTradeStarted).TotalSeconds < 0.5)) return;
            FinishXagmanOnhTradeObservation();
        }
        onhTradeBefore = SnapshotXagmanOnhInventory();
        onhTradePartner = xagmanOnhEngagedPartner;
        onhTradeStarted = DateTime.UtcNow;
        onhTradeClosed = DateTime.MinValue;
        onhTradeOpened = false;
    }

    private void ObserveXagmanOnhTrade()
    {
        UpdateXagmanOnhSaleReturnNotice();
        if (onhCollectionHeld) return;
        if (onhRemoteTransferStop)
        {
            onhRemoteTransferStop = false;
            onhTransferFailed = true;
            CleanupXagmanDropboxTradeAttempt(global::XASlave.Localization.UiMessage.Key("S68D386B1258AD49E"));
            if (!TryRequireXagmanReceiverAutoAccept(global::XASlave.Localization.UiMessage.Key("SDDFB5DEBCC9EB1E1"))) return;
        }
        if (onhTellOutbox.Count > 0 && CanSendOnhTell)
        {
            if (!SendXagmanOnhTell(onhTellOutbox.Dequeue()))
            { FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("S663273F993F1ED0B")); return; }
        }
        if (onhTradeBefore == null) return;
        if (OnhTradeOpen)
        {
            onhTradeOpened = true;
            onhTradeClosed = DateTime.MinValue;
            onhLastActivity = DateTime.UtcNow;
            return;
        }
        if (onhTradeClosed == DateTime.MinValue) onhTradeClosed = DateTime.UtcNow;
        if ((onhTradeOpened && (DateTime.UtcNow - onhTradeClosed).TotalSeconds >= 0.5)
            || (!onhTradeOpened && (DateTime.UtcNow - onhTradeStarted).TotalSeconds >= 3))
            FinishXagmanOnhTradeObservation();
    }

    private void FinishXagmanOnhTradeObservation()
    {
        var before = onhTradeBefore;
        var after = SnapshotXagmanOnhInventory();
        onhTradeBefore = null;
        if (before == null || after == null
            || !onhTradePartner.Equals(xagmanOnhEngagedPartner, StringComparison.OrdinalIgnoreCase)) return;
        var gilDelta = after[1] - before[1];
        var itemsChanged = before.Keys.Union(after.Keys).Any(k => k != 1 && before.GetValueOrDefault(k) != after.GetValueOrDefault(k));
        if (gilDelta != 0 || itemsChanged) onhLastActivity = DateTime.UtcNow;
        if (itemsChanged) return;
        if (onhOutgoingSignalAmount > 0 && gilDelta == -onhOutgoingSignalAmount)
        {
            onhOutgoingSignalConfirmed = true;
            if (xagmanActiveRole == XagmanRole.FranchiseOwner) onhSignalGilAdjustment += gilDelta;
        }
        if (gilDelta == onhArmedAmount && gilDelta is 1 or 2 && onhArmedSequence > onhLastReceivedSequence
            && (DateTime.UtcNow - onhArmedAt).TotalSeconds <= 90)
        {
            onhReceivedSignals.Enqueue(gilDelta);
            onhLastReceivedSequence = onhArmedSequence;
            onhArmedAmount = 0;
            if (xagmanActiveRole == XagmanRole.FranchiseOwner) onhSignalGilAdjustment += gilDelta;
            plugin.TaskRunner.AddLog($"Xagman ONH: verified {gilDelta}-gil signal from {onhTradePartner}.");
        }
    }

    private bool SendXagmanOnhTell(string text)
    {
        var player = FindXagmanOnhPlayer(xagmanOnhEngagedPartner);
        if (player == null) return false;
        return TrySendPacedOnhTell(GetXagmanOnhActorKey(player), text);
    }

    private void ReceiveXagmanOnhTell(IHandleableChatMessage message)
    {
        // TellIncoming is base log kind 13; ignore links/commands in every other channel.
        if (!xagmanRunning || onhCollectionHeld || onhIncomingRefusalPending || ((int)message.LogKind & 0x7f) != 13) return;
        var senderPayload = message.Sender.Payloads.OfType<PlayerPayload>().FirstOrDefault();
        var sender = senderPayload?.PlayerName;
        if (string.IsNullOrWhiteSpace(sender)) return;
        var text = message.Message.TextValue.Trim();
        if (text.Length > 490 || senderPayload == null) return;
        if (TryReceiveXagmanOnhPairingTell(senderPayload, text)) return;
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (TryReceiveXagmanOnhSaleReturn(parts, senderPayload)) return;
        if (text == onhNoticeReceipt.Text && DateTime.UtcNow < onhNoticeReceipt.Until
            && Plugin.ObjectTable.LocalPlayer?.EntityId == onhNoticeReceipt.Local
            && TryGetXagmanOnhPairingSender(senderPayload, out var replayActor, out var replayPartner)
            && replayActor.EntityId == onhNoticeReceipt.Remote && replayPartner.Equals(onhNoticeReceipt.Partner, StringComparison.OrdinalIgnoreCase)
            && TryGetXagmanTradeVersions(out var replaySlave, out var replayDropbox, out _)
            && TryMatchXagmanTradeVersions(parts[7], parts[8], replaySlave, replayDropbox, out _))
        {
            SendXagmanOnhSaleResolutionTell(replayPartner, onhNoticeReceipt.Ack);
            return;
        }
        var senderKey = $"{sender}@{senderPayload.World.Value.Name}";
        var roster = GetXagmanOnhPartnerRoster();
        if (!roster.Any(k => k.Trim().Equals(senderKey, StringComparison.OrdinalIgnoreCase))
            || !senderKey.Equals(xagmanOnhEngagedPartner, StringComparison.OrdinalIgnoreCase)) return;
        if (!TryGetXagmanOnhVersionPartner(senderPayload, out _, out _)) return;
        if (xagmanOnhPhase == XagmanOnhPhase.FoAwaitReservation && parts.Length >= 6
            && parts[0] == "/xa" && parts[1] == "onh" && parts[3] == "signal" && parts[5] == "1")
        {
            RejectXagmanOnhTradeVersions("ONH collection requires owner-led protocol support on both clients.");
            return;
        }
        if (TryReceiveXagmanTradeCapacityTell(parts, senderPayload)) return;
        if (parts.Length >= 5 && parts[0] == "/xa" && parts[1] == "onh"
            && XagmanTradeCapacityProtocol.IsRequestIdValid(parts[2])
            && int.TryParse(parts[4], out var legacySequence) && legacySequence > 0)
        {
            var currentLegacySignal = parts[2] == onhSession
                && ((parts.Length == 6 && parts[3] == "signal" && parts[5] is "1" or "2" && legacySequence > onhLastReceivedSequence)
                    || (parts.Length == 5 && parts[3] == "armed" && legacySequence == onhSignalSequence)
                    || (parts.Length == 5 && parts[3] == "selling" && legacySequence > onhLastReceivedSequence
                        && xagmanActiveRole == XagmanRole.FranchiseOwner));
            if (currentLegacySignal)
            { RejectXagmanOnhTradeVersions("The peer omitted Tony's XA Slave and Dropbox version handshake. Update XA Slave on that client."); return; }
        }
        if (parts.Length == 8 && parts[0] == "/xa" && parts[1] == "onh" && parts[2] == onhSession
            && parts[3] == "selling" && int.TryParse(parts[4], out var sellSeq) && sellSeq > onhLastReceivedSequence
            && xagmanActiveRole == XagmanRole.FranchiseOwner
            && xagmanOnhPhase is XagmanOnhPhase.FoGiving or XagmanOnhPhase.FoSettle or XagmanOnhPhase.FoSendDoneGil or XagmanOnhPhase.FoAwaitSale)
        {
            if ((onhCollectionCancellationObserved && !onhReportedBagLimit) || onhCollectionPartnerUnavailable
                || onhRetiredTonys.Contains(xagmanOnhEngagedPartner)) return;
            if (parts[5] != XagmanTradeVersionPolicy.Revision.ToString(CultureInfo.InvariantCulture))
            { RejectXagmanOnhTradeVersions("The seller does not support the required Tony version handshake."); return; }
            if (!TryAcceptXagmanOnhPeerVersions(parts[2], parts[6], parts[7], senderPayload, false, out var versionFailure))
            { RejectXagmanOnhTradeVersions(versionFailure); return; }
            if (!TryGetXagmanOnhVersionSuffix(out var versionSuffix, out versionFailure))
            { RejectXagmanOnhTradeVersions(versionFailure); return; }
            onhPartnerSelling = true;
            onhPartnerSellSince = DateTime.UtcNow;
            onhLastReceivedSequence = sellSeq;
            onhRemoteTransferStop = true;
            xagmanOnhGilSendAborted = true;
            onhTellOutbox.Enqueue($"/xa onh {onhSession} armed {sellSeq} {versionSuffix}");
            plugin.TaskRunner.AddLog($"Xagman ONH: {sender} is selling; pausing collection without retiring this Tony.");
            return;
        }
        if (parts.Length == 9 && parts[0] == "/xa" && parts[1] == "onh" && (parts[3] == "signal" || parts[3] == "notice")
            && Guid.TryParseExact(parts[2], "N", out _)
            && int.TryParse(parts[4], out var seq) && seq > 0 && seq >= onhLastReceivedSequence
            && int.TryParse(parts[5], out var amount) && amount == 2)
        {
            if (onhSession != parts[2]) return;
            if (parts[6] != XagmanTradeVersionPolicy.Revision.ToString(CultureInfo.InvariantCulture))
            { RejectXagmanOnhTradeVersions("The peer does not support the required Tony version handshake."); return; }
            var allowedPhase = xagmanActiveRole == XagmanRole.Tony
                ? xagmanOnhPhase is XagmanOnhPhase.TonySupplying or XagmanOnhPhase.TonyReceiving
                : xagmanOnhPhase is XagmanOnhPhase.FoGiving or XagmanOnhPhase.FoSettle or XagmanOnhPhase.FoReceiving or XagmanOnhPhase.FoAwaitSale;
            var notice = parts[3] == "notice";
            bool replay = notice && seq == onhLastReceivedSequence && seq == onhLastNoticeSequence && amount == onhLastNoticeAmount;
            if ((!allowedPhase && !replay) || (seq == onhLastReceivedSequence && !replay)
                || (notice && !onhReservedPay.HasValue)) return;
            if (!TryAcceptXagmanOnhPeerVersions(parts[2], parts[7], parts[8], senderPayload, false, out var signalVersionFailure))
            { RejectXagmanOnhTradeVersions(signalVersionFailure); return; }
            if (!TryGetXagmanOnhVersionSuffix(out var versionSuffix, out signalVersionFailure))
            { RejectXagmanOnhTradeVersions(signalVersionFailure); return; }
            if (notice)
            {
                var noticeAck = $"/xa onh {onhSession} armed {seq} {versionSuffix}";
                if (!SendXagmanOnhTell(noticeAck) || replay) return;
                onhNoticeReceipt = (text, noticeAck, senderKey, onhPairLocalEntityId, onhPairPartnerEntityId, DateTime.UtcNow.AddSeconds(20));
                onhLastNoticeSequence = onhLastReceivedSequence = seq;
                onhLastNoticeAmount = amount;
                if (amount == 2 && xagmanOnhPhase is XagmanOnhPhase.FoGiving or XagmanOnhPhase.TonySupplying)
                    onhRemoteTransferStop = true;
                onhReceivedSignals.Enqueue(amount);
                onhLastActivity = DateTime.UtcNow;
                return;
            }
            onhArmedSequence = seq;
            onhArmedAmount = amount;
            onhArmedAt = DateTime.UtcNow;
            if (amount == 2 && xagmanOnhPhase is XagmanOnhPhase.FoGiving or XagmanOnhPhase.TonySupplying)
                onhRemoteTransferStop = true;
            var ack = $"/xa onh {onhSession} armed {seq} {versionSuffix}";
            if (onhTellOutbox.Count < 8 && !onhTellOutbox.Contains(ack)) onhTellOutbox.Enqueue(ack);
            return;
        }
        if (parts.Length == 8 && parts[0] == "/xa" && parts[1] == "onh" && parts[2] == onhSession && parts[3] == "armed"
            && int.TryParse(parts[4], out var ackSeq) && ackSeq > 0 && ackSeq == onhSignalSequence)
        {
            if (parts[5] != XagmanTradeVersionPolicy.Revision.ToString(CultureInfo.InvariantCulture))
            { RejectXagmanOnhTradeVersions("The peer does not support the required Tony version handshake."); return; }
            if (!TryAcceptXagmanOnhPeerVersions(parts[2], parts[6], parts[7], senderPayload, false, out var versionFailure))
            { RejectXagmanOnhTradeVersions(versionFailure); return; }
            onhAcknowledgedSequence = ackSeq;
            return;
        }
        if (!TryRequireXagmanOnhTradeVersions(out _)) return;
        if (parts.Length == 4 && parts[0] == "/xa" && parts[1] == "onh" && parts[2] == onhSession
            && parts[3] == "bag-full" && xagmanActiveRole == XagmanRole.Tony
            && xagmanOnhPhase == XagmanOnhPhase.TonyReceiving && IsXagmanOnhPairReady)
        {
            onhReportedBagLimit = true;
            return;
        }
        if (parts.Length == 4 && parts[0] == "/xa" && parts[1] == "onh" && parts[2] == onhSession
            && parts[3] == "bag-error" && IsXagmanOnhCollectionTransfer && IsXagmanOnhPairReady
            && xagmanTradeBatch is { Trading: true })
        {
            onhReceiverSawBagError = true;
            return;
        }
        ReceiveOnhManifest(parts);
    }

    private static string FormatOnhRows(IEnumerable<(uint Id, int Quantity)> rows)
        => string.Join(",", rows.Select(row => FormattableString.Invariant($"{row.Id}:{row.Quantity}")));

    private static bool TryParseOnhRows(string text, out List<(uint Id, int Quantity)> rows)
    {
        rows = new();
        var ids = new HashSet<uint>();
        foreach (var entry in text.Split(','))
        {
            var pair = entry.Split(':');
            if (rows.Count >= OnhMaxRequestItems || pair.Length != 2
                || !uint.TryParse(pair[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                || id % 1_000_000 == 0 || id >= 2_000_000 || id == 1_000_001 || !ids.Add(id)
                || !int.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out var quantity)) return false;
            rows.Add((id, quantity));
        }
        return rows.Count > 0;
    }

    private List<TaskStep> BuildOnhManifestSteps(string operation, List<(uint Id, int Quantity)> rows, int slots)
    {
        var steps = new List<TaskStep>();
        var hash = OnhNeedSignature(rows);
        if (operation == "needs" && hash == onhConfirmedPlan)
        {
            AppendXagmanOnhTell(steps, $"/xa onh {onhSession} needs {slots} {hash} cached");
            return steps;
        }
        // Leave room for the tell target and command. Split only oversized manifests.
        for (int start = 0; start < rows.Count;)
        {
            int count = 1;
            while (start + count < rows.Count && FormatOnhRows(rows.GetRange(start, count + 1)).Length <= 300) count++;
            var data = FormatOnhRows(rows.GetRange(start, count));
            AppendXagmanOnhTell(steps, $"/xa onh {onhSession} {operation} {slots} {hash} {start}/{rows.Count} {data}");
            start += count;
        }
        return steps;
    }

    private void ReceiveOnhManifest(string[] parts)
    {
        if (parts.Length is not (7 or 8) || parts[0] != "/xa" || parts[1] != "onh" || parts[2] != onhSession
            || OnhRequestsComplete || !IsXagmanOnhPairReady) return;
        bool needs = parts[3] == "needs" && xagmanActiveRole == XagmanRole.Tony && xagmanOnhPhase == XagmanOnhPhase.TonyReceiving;
        bool supplied = parts[3] == "supplied" && xagmanActiveRole == XagmanRole.FranchiseOwner
            && xagmanOnhPhase is XagmanOnhPhase.FoReceiving or XagmanOnhPhase.FoSendDoneGil;
        if ((!needs && !supplied) || !int.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out var slots)
            || !XagmanTradeCapacityProtocol.IsCapacityValid(true, slots)) return;
        List<(uint Id, int Quantity)> rows;
        int start = 0, total;
        if (parts.Length == 7)
        {
            if (!needs || parts[6] != "cached" || onhPairPlan == null || parts[5] != OnhNeedSignature(onhPairPlan)) return;
            rows = onhPairPlan;
            total = rows.Count;
        }
        else
        {
            var range = parts[6].Split('/');
            if (range.Length != 2 || !int.TryParse(range[0], out start) || !int.TryParse(range[1], out total)
                || !TryParseOnhRows(parts[7], out rows)) return;
        }
        if (total < 1 || total > OnhMaxRequestItems || start < 0 || start > total - rows.Count
            || (onhRequestCount >= 0 && onhRequestCount != total)) return;
        onhRequestCount = total;
        for (int i = 0; i < rows.Count; i++) onhRequestParts[start + i] = rows[i];
        onhLastActivity = DateTime.UtcNow;
        if (!OnhRequestsComplete) return;
        var manifest = onhRequestParts.OrderBy(p => p.Key).Select(p => p.Value).ToList();
        if (manifest.Select(r => r.Id).Distinct().Count() != total || OnhNeedSignature(manifest) != parts[5]
            || (supplied && (total != onhSupplyStart.Count || manifest.Any(r => !onhSupplyStart.ContainsKey(r.Id)))))
        { FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("S743BC65723D58AE5")); return; }
        if (needs) onhReservedSlots = slots;
        else
        {
            foreach (var row in manifest)
            {
                onhSupplyAnnounced[row.Id] = row.Quantity;
                var goal = onhGoals.First(g => g.WireId == row.Id);
                int before = onhSupplyStart[row.Id];
                if (row.Id == 1) LimitOnhGilGoal(goal, before, row.Quantity);
                if (goal.TakeAll && !goal.TakeAllAnnounced)
                {
                    goal.ReceiveTarget = (int)Math.Min(int.MaxValue, (long)before + row.Quantity);
                    goal.TakeAllAnnounced = true;
                }
            }
        }
        onhReceivedSignals.Enqueue(1);
    }

    private void RefreshXagmanOnhQueue()
    {
        if ((DateTime.UtcNow - onhLastQueueScan).TotalSeconds < 1) return;
        onhLastQueueScan = DateTime.UtcNow;
        var local = Plugin.ObjectTable.LocalPlayer;
        if (local == null) return;
        onhWaitingOwners.RemoveAll(name => FindXagmanOnhPlayer(name) is not { } p
            || Vector3.Distance(p.Position, local.Position) > XagmanOnhScanRadius
            || xagmanOnhCompletedPartners.Contains(name) || onhFailedOwners.Contains(name) || !IsXagmanOnhPartnerInActiveRegion(name));
        foreach (var key in GetXagmanOnhPartnerRoster())
        {
            var name = key.Trim();
            var p = FindXagmanOnhPlayer(name);
            if (p == null || !IsXagmanOnhPartnerInActiveRegion(name) || Vector3.Distance(p.Position, local.Position) > XagmanOnhScanRadius
                || xagmanOnhCompletedPartners.Contains(name) || onhFailedOwners.Contains(name) || onhWaitingOwners.Contains(name, StringComparer.OrdinalIgnoreCase)
                || name.Equals(xagmanOnhEngagedPartner, StringComparison.OrdinalIgnoreCase)) continue;
            onhWaitingOwners.Add(name);
            plugin.TaskRunner.AddLog($"Xagman ONH: queued {name} (position {onhWaitingOwners.Count}).");
        }
    }

    private void InitializeXagmanOnhOwnerGoals()
    {
        onhGoals.Clear();
        if (onhOwnerVisits.TryGetValue(xagmanActiveCharacter, out var visit))
        {
            onhGoals.AddRange(visit.Goals);
            onhSignalGilAdjustment = visit.GilAdjustment;
            onhCollectionDone = visit.Collected;
            return;
        }
        foreach (var item in ResolveXagmanItemsForOwner(plugin.Configuration.XagmanItems, xagmanActiveCharacter))
        {
            if (item.SelectorKind != XagmanItemSelectorKind.ExactItem) continue;
            var held = GetXagmanLiveLocalItemQuantity(item.ItemId, item.IsHq, false);
            var goal = new OnhGoal { Id = item.ItemId, Hq = item.IsHq, GiveFloor = held, ReceiveTarget = 0,
                Collect = item.Mode is XagmanItemMode.Give or XagmanItemMode.Balance };
            if (item.Mode == XagmanItemMode.Give) goal.GiveFloor = item.Quantity <= 0 ? 0 : Math.Max(0, held - item.Quantity);
            if (item.Mode == XagmanItemMode.Balance) goal.GiveFloor = Math.Min(held, Math.Max(0, item.Quantity));
            if (item.Mode is XagmanItemMode.TopUp or XagmanItemMode.Balance) goal.ReceiveTarget = Math.Max(0, item.Quantity);
            if (item.Mode == XagmanItemMode.Take)
            {
                goal.TakeAll = item.Quantity <= 0;
                goal.ReceiveTarget = (int)Math.Min(int.MaxValue, (long)held + Math.Max(0, item.Quantity));
            }
            if (item.ItemId == 1) goal.GiveFloor = Math.Max(2, goal.GiveFloor);
            onhGoals.Add(goal);
        }
    }

    private List<(uint Id, int Quantity)> XagmanOnhGiveRemaining()
        => onhGoals.Where(g => g.Collect && !onhCollectionDone).Select(g => (Id: g.WireId, Quantity: Math.Max(0, OnhOwnerHeld(g.WireId) - g.GiveFloor)))
            .Where(x => x.Quantity > 0).ToList();

    private List<(uint Id, int Quantity)> XagmanOnhReceiveRemaining()
        => onhGoals.Where(g => (g.TakeAll && !g.TakeAllAnnounced) || g.ReceiveTarget > OnhOwnerHeld(g.WireId))
            .Select(g => (g.WireId, g.TakeAll && !g.TakeAllAnnounced ? 0 : Math.Max(0, g.ReceiveTarget - OnhOwnerHeld(g.WireId)))).ToList();

    private void DriveXagmanOnhFoFindTony()
    {
        if (GetXagmanOnhPartnerRoster().Any(IsXagmanOnhPartnerInActiveRegion) && OnhNoRemainingSupplier(xagmanActiveCharacter))
        {
            onhPendingNeeds[xagmanActiveCharacter] = XagmanOnhReceiveRemaining();
            plugin.TaskRunner.AddLog($"Xagman ONH: no eligible trading partner remains for {xagmanActiveCharacter}.");
            AdvanceXagmanOnhCharacter(false, incomplete: true);
            return;
        }
        var tony = FindNearbyXagmanOnhRosterMember(GetXagmanOnhPartnerRoster(), onhRetiredTonys, out _);
        if (tony.Length == 0)
        {
            xagmanStatus = XagmanStatus.Standby;
            xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage,
                global::XASlave.Localization.UiMessage.Authored("Waiting for an available imported Tony."));
            MaybeLogOnhWait("no eligible Tony nearby; waiting for rotation or arrival.");
            return;
        }
        if (!tony.Equals(xagmanOnhEngagedPartner, StringComparison.OrdinalIgnoreCase))
        {
            ResetXagmanOnhExchange();
            xagmanOnhEngagedPartner = xagmanActiveTradePartner = tony;
        }
        if (!ApproachXagmanOnhPartner(tony)) return;
        BeginXagmanOnhOwnerPairing(tony);
    }

    private void DriveXagmanOnhFoAfterGive()
    {
        if (TryRetireXagmanOnhCollectionPartner()) return;
        onhCollectionTransferActive = false;
        if (onhGilLimitPending)
        {
            BeginXagmanOnhCompletionConfirmation(owner: true);
            return;
        }
        onhGiveBlocked = XagmanOnhGiveRemaining().Count > 0;
        if (!onhGiveBlocked) onhCollectionDone = true;
        if (!TryRequireXagmanReceiverAutoAccept(global::XASlave.Localization.UiMessage.Key("S8AE8498B0D5B49A9"))) return;
        xagmanOnhFoSettleSinceUtc = DateTime.UtcNow;
        SetXagmanOnhPhase(XagmanOnhPhase.FoSettle);
    }

    private void DriveXagmanOnhFoSettle()
    {
        if (onhReceivedSignals.TryDequeue(out var signal) && signal == 2)
        {
            onhFullSuppliers.Add(xagmanOnhEngagedPartner);
            ReleaseXagmanOnhOwnerPartner(true);
            return;
        }
        if (onhGiveBlocked)
        {
            if (!IsXagmanOnhPartnerPresent(xagmanOnhEngagedPartner)) { ReleaseXagmanOnhOwnerPartner(true); return; }
            if ((DateTime.UtcNow - xagmanOnhFoSettleSinceUtc).TotalSeconds > 120)
                FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("SA748FEC12F29D282"));
            else if (onhReportedBagLimit && DateTime.UtcNow >= onhNextBagLimitTell && CanSendOnhTell)
            {
                SendXagmanOnhTell($"/xa onh {onhSession} bag-full");
                onhNextBagLimitTell = DateTime.UtcNow.AddSeconds(20);
            }
            else MaybeLogOnhWait("collection paused; waiting for Tony's 2-gil rotation signal.");
            return;
        }
        if ((DateTime.UtcNow - xagmanOnhFoSettleSinceUtc).TotalSeconds < 3 || OnhTradeOpen) return;
        var rows = XagmanOnhReceiveRemaining();
        onhDeferOwner = plugin.Configuration.XagmanPrioritizeCharactersGivingItemsFirst
            && HasXagmanConditionalItemPolicies(plugin.Configuration.XagmanItems) && rows.Count > 0
            && !onhOwnerVisits.ContainsKey(xagmanActiveCharacter)
            && xagmanOnhRunList.Any(k => k != xagmanActiveCharacter && IsXagmanOnhPartnerInActiveRegion(k)
                && !onhLocalFinished.Contains(k) && !onhOwnerVisits.ContainsKey(k));
        if (onhDeferOwner) rows.Clear();
        onhSupplyStart.Clear();
        foreach (var row in rows) onhSupplyStart[row.Id] = OnhOwnerHeld(row.Id);
        if (rows.Count > OnhMaxRequestItems) { FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("S9917761E4E406EB7")); return; }
        if (!plugin.IpcClient.DropboxTryGetBusy(out var busy) || busy || onhTradeBefore != null) return;
        if (rows.Count == 0)
        {
            if (onhDeferOwner) onhPendingNeeds[xagmanActiveCharacter] = XagmanOnhReceiveRemaining();
            else onhPendingNeeds.Remove(xagmanActiveCharacter);
            BeginXagmanOnhCompletionConfirmation(owner: true);
            return;
        }
        if (xagmanDropboxAutoAcceptState != true || xagmanBusyTradeAdmissionPending) return;
        if (!TryGetXagmanLiveLocalMainInventoryFreeSlots(out var slots))
        { FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("S029D72042BCE47A6")); return; }
        onhSupplyAnnounced.Clear();
        var steps = BuildOnhManifestSteps("needs", rows, slots);
        if (TryStartXagmanOnhSubTask(steps)) SetXagmanOnhPhase(XagmanOnhPhase.FoSendDoneGil);
    }

    private void DriveXagmanOnhFoAfterDoneGil()
    {
        if (xagmanOnhGilSendAborted) { FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("SFB9F8F69E27E772D")); return; }
        if (!TryRequireXagmanReceiverAutoAccept(global::XASlave.Localization.UiMessage.Key("S09DAE4D64B1A7CF7"))) return;
        onhPhaseSince = onhLastActivity = DateTime.UtcNow;
        SetXagmanOnhPhase(XagmanOnhPhase.FoReceiving);
    }

    private void ReleaseXagmanOnhOwnerPartner(bool retire)
    {
        if (!TrySetXagmanDropboxAutoAccept(false))
        { HoldXagmanOnhCollection("Receiver acceptance could not be disabled before releasing the owner partner."); return; }
        if (retire) onhRetiredTonys.Add(xagmanOnhEngagedPartner);
        plugin.TaskRunner.AddLog($"Xagman ONH: {(retire ? "retired" : "released")} Tony {xagmanOnhEngagedPartner}; preserving outstanding inventory goals.");
        xagmanOnhEngagedPartner = xagmanActiveTradePartner = string.Empty;
        onhGiveBlocked = false;
        ResetXagmanOnhExchange();
        SetXagmanOnhPhase(XagmanOnhPhase.FoFindTony);
    }

    private void DriveXagmanOnhTonySearch()
    {
        // Give a completed owner time to repeat a lost receipt before any departure.
        if (WaitingForOnhReceipt) return;
        if (onhRotateAfterWalletReceipt)
        {
            onhRotateAfterWalletReceipt = false;
            AdvanceXagmanOnhCharacter(false, rotateForFull: true);
            return;
        }
        if (DateTime.UtcNow < onhNextRosterCheckUtc) return;
        onhNextRosterCheckUtc = DateTime.UtcNow.AddSeconds(1);
        if (IsXagmanOnhRegionComplete())
        {
            AdvanceXagmanOnhCharacter(false);
            return;
        }
        if (TrySwitchOnhSupplier()) return;
        if (TryGetXagmanLiveLocalMainInventoryFreeSlots(out var freeSlots) && freeSlots <= XagmanOnhTonyMinFreeSlots
            && !GetXagmanOnhPartnerRoster().Any(owner => IsXagmanOnhPartnerInActiveRegion(owner)
                && !xagmanOnhCompletedPartners.Contains(owner) && OnhSupplierHasWork(owner, xagmanActiveCharacter)))
        { StartXagmanOnhFullInventoryRecovery(false); return; }
        xagmanStatus = XagmanStatus.Standby;
        xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage,
            global::XASlave.Localization.UiMessage.Authored("Waiting for a valid owner collection request."));
        MaybeLogOnhWait("Tony waiting for an eligible owner to request collection.");
    }

    private void DriveXagmanOnhTonyReceiving()
    {
        if (onhReceivedSignals.TryPeek(out var signal))
        {
            if (signal == 2) { onhReceivedSignals.Dequeue(); FailXagmanOnhRemoteOwner(); return; }
            if (signal == 1 && OnhRequestsComplete)
            {
                if (OnhTradeOpen || onhTradeBefore != null || !plugin.IpcClient.DropboxTryGetBusy(out var busy) || busy) return;
                onhReceivedSignals.Dequeue();
                var rows = onhRequestParts.OrderBy(x => x.Key).Select(x => x.Value).ToList();
                if (rows.Select(x => x.Id).Distinct().Count() != rows.Count) { FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("S743BC65723D58AE5")); return; }
                if (TryStartXagmanOnhSubTask(BuildXagmanOnhTransfer(rows, true))) SetXagmanOnhPhase(XagmanOnhPhase.TonySupplying);
                return;
            }
        }
        // An empty-slot count alone cannot predict merges. Let Dropbox attempt the
        // full queue; recover only after a rejection in this exchange.
        if (onhReportedBagLimit && !OnhTradeOpen && onhTradeBefore == null
            && plugin.IpcClient.DropboxTryGetBusy(out var receiverBusy) && !receiverBusy)
        { StartXagmanOnhFullInventoryRecovery(true); return; }
        GetXagmanBoundedTradeFailureKind(out var errorText);
        if (errorText.Length == 0) onhReceiverErrorBaseline = string.Empty;
        if (OnhTradeOpen && errorText != onhReceiverErrorBaseline && IsXagmanInventoryCapacityFailure(errorText))
            onhReceiverSawBagError = true;
        if (onhReceiverSawBagError && !onhReportedBagLimit && DateTime.UtcNow >= onhNextBagLimitTell && CanSendOnhTell)
        {
            SendXagmanOnhTell($"/xa onh {onhSession} bag-error");
            onhNextBagLimitTell = DateTime.UtcNow.AddSeconds(20);
        }
        if (!IsXagmanOnhPartnerPresent(xagmanOnhEngagedPartner)
            || (DateTime.UtcNow - onhLastActivity).TotalSeconds > 120)
        {
            plugin.TaskRunner.AddLog("Xagman ONH: active owner disappeared or timed out; exchange incomplete, releasing queue slot.");
            FinishXagmanOnhTonyEngagement(false);
        }
    }

    private void FinishXagmanOnhTonyEngagement(bool completed = true)
    {
        var name = xagmanOnhEngagedPartner;
        if (completed)
        {
            xagmanOnhCompletedPartners.Add(name);
            onhLastTerminalOwnerUtc = DateTime.UtcNow;
        }
        onhWaitingOwners.RemoveAll(x => x.Equals(name, StringComparison.OrdinalIgnoreCase));
        CleanupXagmanDropboxTradeAttempt(global::XASlave.Localization.UiMessage.Key("SC4697A92FC94FC0D"));
        xagmanOnhEngagedPartner = xagmanActiveTradePartner = string.Empty;
        ResetXagmanOnhExchange();
        SetXagmanOnhPhase(XagmanOnhPhase.TonySearch);
    }

    private void FailXagmanOnhRemoteOwner()
    {
        onhFailedOwners.Add(xagmanOnhEngagedPartner);
        plugin.TaskRunner.AddLog($"Xagman ONH: owner {xagmanOnhEngagedPartner} sent 2 gil: resupply FAILED because owner cannot accept more; releasing owner and serving the next queue entry.");
        FinishXagmanOnhTonyEngagement(false);
    }

    private void StartXagmanOnhTonyRotationSignal()
    {
        CleanupXagmanDropboxTradeAttempt(global::XASlave.Localization.UiMessage.Key("S51F35A8468A36665"));
        if (TryStartXagmanOnhSubTask(BuildXagmanOnhSendGilSteps(xagmanOnhEngagedPartner, global::XASlave.Localization.UiMessage.Key("S2FEED9732E92C0C1"), 2)))
            SetXagmanOnhPhase(XagmanOnhPhase.TonySendRotate);
    }

    private void StartXagmanOnhFullInventoryRecovery(bool hasOwner)
    {
        // Collection uses the next selected Tony before considering last-Tony selling.
        if (HasXagmanOnhNextTonyInRegion() || !plugin.Configuration.XagmanSellWhenInventoryFull)
        {
            if (hasOwner) StartXagmanOnhTonyRotationSignal();
            else AdvanceXagmanOnhCharacter(false, rotateForFull: true);
            return;
        }
        CleanupXagmanDropboxTradeAttempt(global::XASlave.Localization.UiMessage.Key("S92BDF2B8B06C0DCC"));
        if (!xagmanRunning) return;
        if (plugin.IpcClient.DropboxIsBusy()) { FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("SEF4021FA692408FE")); return; }
        onhSellHasOwner = hasOwner;
        onhSaleCompleted = onhSaleSucceeded = onhSaleReturnFailed = false;
        if (!hasOwner)
        {
            xagmanOnhEngagedPartner = xagmanActiveTradePartner = string.Empty;
            StartXagmanOnhSeller();
            return;
        }
        var seq = ++onhSignalSequence;
        var steps = new List<TaskStep>();
        if (!TryGetXagmanOnhVersionSuffix(out var versionSuffix, out var versionFailure))
        { RejectXagmanOnhTradeVersions(versionFailure); return; }
        AppendXagmanOnhTell(steps, $"/xa onh {onhSession} selling {seq} {versionSuffix}");
        steps.Add(new TaskStep
        {
            NameMessage = global::XASlave.Localization.UiMessage.Key("SFC2033409E9B060D"),
            IsComplete = () => onhAcknowledgedSequence == seq,
            TimeoutSec = 15,
            OnTimeout = () => FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("S990A243C38B842D2")),
        });
        if (TryStartXagmanOnhSubTask(steps)) SetXagmanOnhPhase(XagmanOnhPhase.TonyPauseForSale);
    }

    private void StartXagmanOnhSeller()
    {
        SetXagmanOnhPhase(XagmanOnhPhase.TonySelling);
        xagmanStatus = XagmanStatus.Paused;
        // Reuse the normal seller, including direct-XA versus AR selection, gil cap,
        // vendor path, capacity verification and uncertain-cleanup safeguards.
        if (!TryStartXagmanTonySellWhenInventoryFull(xagmanOnhEngagedPartner, (succeeded, uncertain) =>
            {
                if (!xagmanRunning || xagmanOnhPhase != XagmanOnhPhase.TonySelling) return;
                if (uncertain) { FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("S85CFDE754AC94C85")); return; }
                onhSaleSucceeded = succeeded;
                onhSaleCompleted = true;
                xagmanStatus = XagmanStatus.Traveling;
            }))
        {
            onhSaleSucceeded = false;
            onhSaleCompleted = true;
            xagmanStatus = XagmanStatus.Traveling;
        }
    }

    private void ReturnXagmanOnhFromSale()
    {
        var steps = new List<TaskStep>();
        steps.Add(new TaskStep
        {
            NameMessage = global::XASlave.Localization.UiMessage.Key("S4766BBF3442D4076"),
            IsComplete = () =>
            {
                if (AddonHelper.IsAddonVisible("Shop"))
                { AddonHelper.FireCallbackAndClose("Shop", -1); return false; }
                return CharacterSafetyHelper.IsCharacterSafeWaitReady();
            },
            TimeoutSec = 15,
            OnTimeout = () => FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("S48DB4408676787D5")),
        });
        AddXagmanTeleportSteps(steps, global::XASlave.Localization.UiMessage.Key("S6604736E1D66E93A"), GetXagmanActiveMeetDestinationCommand, plugin.TaskRunner,
            () => IsXagmanAtMeetDestination(GetXagmanActiveMeetWorld(), GetXagmanActiveMeetAetheryte()), true,
            () => { xagmanStatus = XagmanStatus.Traveling; xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage, global::XASlave.Localization.UiMessage.Key("SC4490041E92783F2")); },
            () =>
            {
                if (!IsXagmanAtMeetDestination(GetXagmanActiveMeetWorld(), GetXagmanActiveMeetAetheryte())) onhSaleReturnFailed = true;
            },
            () => onhSaleReturnFailed = true, expectCrossDataCenterLogout: true,
            travelSourceCharacterProvider: () => xagmanActiveCharacter,
            travelDestinationWorldProvider: GetXagmanActiveMeetWorld);
        AddXagmanCustomMeetingStep(steps, xagmanActiveCharacter, () => onhSaleReturnFailed);
        if (TryStartXagmanOnhSubTask(steps)) SetXagmanOnhPhase(XagmanOnhPhase.TonyReturnFromSale);
    }

    private bool DriveXagmanOnhExtendedPhase()
    {
        switch (xagmanOnhPhase)
        {
            case XagmanOnhPhase.FoConfirmCompletion:
            case XagmanOnhPhase.TonyAwaitOwnerCompletion:
                DriveXagmanOnhCompletionConfirmation();
                return true;
            case XagmanOnhPhase.FoAwaitSale:
                xagmanStatus = XagmanStatus.Paused;
                xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage, global::XASlave.Localization.UiMessage.Format("SAD03D2DA370A07B0", xagmanOnhEngagedPartner));
                if (onhReceivedSignals.TryPeek(out var saleSignal) && saleSignal == 2)
                {
                    onhPartnerSelling = false;
                    onhReceivedSignals.Dequeue();
                    ReleaseXagmanOnhOwnerPartner(true);
                    return true;
                }
                else if ((DateTime.UtcNow - onhPartnerSellSince).TotalSeconds > 2400)
                    FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("S4FDDDF89575C5614"));
                else MaybeLogOnhWait($"waiting for {xagmanOnhEngagedPartner} to sell and return; collection progress retained.");
                return true;
            case XagmanOnhPhase.TonyPauseForSale:
                if (!TryConsumeXagmanOnhSubTaskCompletion()) return true;
                StartXagmanOnhSeller();
                return true;
            case XagmanOnhPhase.TonySelling:
                if (!onhSaleCompleted)
                {
                    if (plugin.TaskRunner.StatusText is "Cancelled" or "Halted") FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("S85CFDE754AC94C85"));
                    return true;
                }
                ReturnXagmanOnhFromSale();
                return true;
            case XagmanOnhPhase.TonyReturnFromSale:
                if (!TryConsumeXagmanOnhSubTaskCompletion()) return true;
                if (onhSaleReturnFailed) { FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("SF01C0DB40735EFBD")); return true; }
                if (!onhSaleSucceeded)
                {
                    if (onhSellHasOwner && IsXagmanOnhPartnerPresent(xagmanOnhEngagedPartner)) AnnounceXagmanOnhSaleReturn(unavailable: true);
                    else AdvanceXagmanOnhCharacter(false, rotateForFull: true);
                    return true;
                }
                if (!onhSellHasOwner || !IsXagmanOnhPartnerPresent(xagmanOnhEngagedPartner))
                { FinishXagmanOnhTonyEngagement(false); return true; }
                AnnounceXagmanOnhSaleReturn();
                return true;
            case XagmanOnhPhase.TonyAwaitSaleResolution:
                if (!onhSaleReturnAcknowledged) return true;
                onhSaleReturnText = string.Empty;
                if (onhSaleReturnUnavailable) AdvanceXagmanOnhCharacter(false, rotateForFull: true);
                else FinishXagmanOnhTonyEngagement(false);
                return true;
            case XagmanOnhPhase.FoReceiving:
                if (onhReceivedSignals.TryPeek(out var pending) && pending == 1
                    && (OnhTradeOpen || onhTradeBefore != null || !plugin.IpcClient.DropboxTryGetBusy(out var settling) || settling)) return true;
                if (onhReceivedSignals.TryDequeue(out var signal))
                {
                    if (signal == 2) { ReleaseXagmanOnhOwnerPartner(true); return true; }
                    if (SnapshotXagmanOnhInventory() == null || onhSupplyStart.Any(pair => !onhSupplyAnnounced.TryGetValue(pair.Key, out var offered)
                        || (long)OnhOwnerHeld(pair.Key) < (long)pair.Value + offered))
                    {
                        FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("S91C2BD61954E3FD1"));
                        return true;
                    }
                    if (!onhDeferOwner)
                    {
                        var otherSupplier = GetXagmanOnhPartnerRoster().Any(k => IsXagmanOnhPartnerInActiveRegion(k)
                            && !k.Equals(xagmanOnhEngagedPartner, StringComparison.OrdinalIgnoreCase)
                            && !HasOnhAttemptedSupplier(xagmanActiveCharacter, k) && (!onhRetiredTonys.Contains(k) || CanUseRetiredOnhSupplier(k)));
                        foreach (var goal in onhGoals.Where(g => g.TakeAll && g.WireId != 1 && g.TakeAllAnnounced && otherSupplier))
                            goal.TakeAllAnnounced = false;
                    }
                    var satisfied = onhGoals.All(g => (!g.TakeAll || g.TakeAllAnnounced)
                        && OnhOwnerHeld(g.WireId) >= g.ReceiveTarget);
                    if (satisfied) onhPendingNeeds.Remove(xagmanActiveCharacter);
                    else onhPendingNeeds[xagmanActiveCharacter] = XagmanOnhReceiveRemaining();
                    BeginXagmanOnhCompletionConfirmation(owner: true);
                    return true;
                }
                if (XagmanOnhOwnerCapacityFailure())
                {
                    CleanupXagmanDropboxTradeAttempt(global::XASlave.Localization.UiMessage.Key("SF87E3F1CB0689F10"));
                    if (TryStartXagmanOnhSubTask(BuildXagmanOnhSendGilSteps(xagmanOnhEngagedPartner, global::XASlave.Localization.UiMessage.Key("S4498B971C279B0E7"), 2)))
                        SetXagmanOnhPhase(XagmanOnhPhase.FoSendFailed);
                }
                else if ((DateTime.UtcNow - onhLastActivity).TotalSeconds > 180)
                    FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("SE1E5E0649AE02395"));
                return true;
            case XagmanOnhPhase.FoSendFailed:
                if (!TryConsumeXagmanOnhSubTaskCompletion()) return true;
                if (xagmanOnhGilSendAborted) FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("S694AD62038A6A27A"));
                else AdvanceXagmanOnhCharacter(true);
                return true;
            case XagmanOnhPhase.TonySupplying:
                if (!TryConsumeXagmanOnhSubTaskCompletion()) return true;
                if (onhReceivedSignals.TryPeek(out var failedSignal) && failedSignal == 2)
                { onhReceivedSignals.Dequeue(); FailXagmanOnhRemoteOwner(); return true; }
                if (onhTransferFailed)
                {
                    if (!IsXagmanOnhPartnerPresent(xagmanOnhEngagedPartner))
                    { FinishXagmanOnhTonyEngagement(false); return true; }
                    if (!TryRequireXagmanReceiverAutoAccept(global::XASlave.Localization.UiMessage.Key("S074D3795AF9A26FC"))) return true;
                    if ((DateTime.UtcNow - onhLastActivity).TotalSeconds > 30)
                        FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("SE63EBAD5E06A7CB0"));
                    else xagmanOnhSubTaskCompleted = true;
                    return true;
                }
                // Settlement is verified by the owner; its goodbye determines whether this visit was partial.
                var supplied = onhSupplyAnnounced.Select(p => (Id: p.Key, Quantity: p.Value)).ToList();
                if (TryStartXagmanOnhSubTask(BuildOnhManifestSteps("supplied", supplied, 0)))
                    SetXagmanOnhPhase(XagmanOnhPhase.TonySendFinish);
                return true;
            case XagmanOnhPhase.TonySendFinish:
                if (!TryConsumeXagmanOnhSubTaskCompletion()) return true;
                if (xagmanOnhGilSendAborted) FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("S5EA4394FF3E98275"));
                else BeginXagmanOnhCompletionConfirmation(owner: false);
                return true;
            case XagmanOnhPhase.TonySendRotate:
                if (!TryConsumeXagmanOnhSubTaskCompletion()) return true;
                if (xagmanOnhGilSendAborted) FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("S3B3120E7984606E7"));
                else AdvanceXagmanOnhCharacter(false, rotateForFull: true);
                return true;
            case XagmanOnhPhase.ReturningHome:
                if (!TryConsumeXagmanOnhSubTaskCompletion()) return true;
                if (onhReturnFailed) FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("SF99490EDDEE7F06D"));
                else FinishXagmanOnhCharacter(onhReturningFailed, onhReturningIncomplete, onhReturningRotation);
                return true;
            default: return false;
        }
    }

    private void AppendXagmanOnhTell(List<TaskStep> steps, string text)
    {
        steps.Add(new TaskStep
        {
            NameMessage = global::XASlave.Localization.UiMessage.Key("S13E3A5D142ADFD9C"),
            ShouldSkip = () => onhPartnerSelling,
            IsComplete = () => CanSendOnhTell && SendXagmanOnhTell(text),
            TimeoutSec = 20,
            OnTimeout = () => FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("SFDA9E7A2FF7636E4")),
        });
    }

    private bool XagmanOnhOwnerCapacityFailure()
    {
        if (IsXagmanTradeCapacitySenderActive()) return false;
        if (!AddonHelper.IsAddonVisible("_TextError")) return false;
        var text = string.Join(" ", AddonHelper.GetAddonTextEntries("_TextError"));
        return text.Contains("inventory full", StringComparison.OrdinalIgnoreCase)
            || text.Contains("cannot carry", StringComparison.OrdinalIgnoreCase)
            || text.Contains("insufficient inventory", StringComparison.OrdinalIgnoreCase)
            || (GetXagmanTradeFailureKind(out _) != XagmanTradeFailureKind.None
                && TryGetXagmanLiveLocalMainInventoryFreeSlots(out var freeSlots) && freeSlots == 0);
    }

    private List<TaskStep> BuildXagmanOnhTransfer(List<(uint Id, int Quantity)> rows, bool supplying)
    {
        ResetXagmanOnhCollection();
        onhCollectionTransferActive = !supplying && rows.Count > 0;
        onhTransferFailed = false;
        var steps = new List<TaskStep>();
        var targets = new Dictionary<uint, int>();
        var planned = new List<(uint Id, int Quantity)>();
        var queuedRows = 0;
        var boundedCompleted = false;
        var controlReserve = onhReservedPay.HasValue ? 0 : 2;
        var tonyGilLimited = !supplying && onhReservedPay == null && onhReservedGilRoom == 0;
        foreach (var row in rows)
        {
            var available = GetXagmanLiveLocalItemQuantity(row.Id % 1_000_000, row.Id >= 1_000_000);
            if (row.Id == 1)
            {
                available = Math.Max(0, available - (supplying ? OnhGilFloor + controlReserve : controlReserve));
                if (supplying && onhReservedPay is int promised) available = Math.Min(available, promised);
            }
            var amount = row.Quantity == 0 && supplying ? available : Math.Min(available, row.Quantity);
            if (!supplying && row.Id == 1 && onhReservedGilRoom is int room)
            {
                // Legacy peers need wallet room for the one-gil completion trade.
                var receivable = Math.Max(0, room - (onhReservedPay.HasValue ? 0 : 1));
                tonyGilLimited |= amount > receivable;
                amount = Math.Min(amount, receivable);
            }
            if (supplying && row.Id != 1)
            {
                onhSupplyAnnounced[row.Id] = amount;
            }
            if (amount <= 0 && !(supplying && row.Id == 1)) continue;
            planned.Add((row.Id, amount));
            targets[row.Id] = OnhHeld(row.Id) - amount;
        }
        steps.Add(MonthlyReloggerTask.MakeDelay(global::XASlave.Localization.UiMessage.Key("S1BF168ACED3A423A"), 2f));
        steps.Add(new TaskStep
        {
            NameMessage = global::XASlave.Localization.UiMessage.Key("S9D2C2F40FA4BC84E"),
            OnEnter = () =>
            {
                if (!TryRequireXagmanOnhTradeVersions(out var failure))
                { RejectXagmanOnhTradeVersions(failure); return; }
                OpenXagmanDropboxWindow();
                OpenXagmanDropboxTradeTab();
                if (!TryClearXagmanDropbox(out _) || !TrySetXagmanDropboxAutoAcceptOrStop(false, global::XASlave.Localization.UiMessage.Key("S4E84B6471C8CD19D"))
                    || !FocusXagmanOnhPartner(xagmanOnhEngagedPartner)) onhTransferFailed = true;
            }, IsComplete = () => true, TimeoutSec = 2,
        });
        steps.Add(MonthlyReloggerTask.MakeDelay(global::XASlave.Localization.UiMessage.Key("S9DDE364F2BE9A65F"), 1f));
        steps.Add(new TaskStep
        {
            NameMessage = global::XASlave.Localization.UiMessage.Key("S896438A1D17D63B3"),
            OnEnter = () =>
            {
                if (onhTransferFailed) return;
                if (!TryRequireXagmanOnhTradeVersions(out var failure))
                { RejectXagmanOnhTradeVersions(failure); return; }
                foreach (var row in planned)
                {
                    var amount = row.Quantity;
                    if (row.Id == 1)
                    {
                        amount = Math.Min(amount, Math.Max(0, GetXagmanOwnGil() - (supplying ? OnhGilFloor + controlReserve : controlReserve)));
                    }
                    if (supplying && row.Id == 1)
                    {
                        onhSupplyAnnounced[row.Id] = amount;
                    }
                    targets[row.Id] = OnhHeld(row.Id) - amount;
                    if (amount == 0) continue;
                    queuedRows++;
                    if (!plugin.IpcClient.DropboxSetItemQuantity(row.Id % 1_000_000, row.Id >= 1_000_000, amount)
                        || !plugin.IpcClient.DropboxTryGetItemQuantity(row.Id % 1_000_000, row.Id >= 1_000_000, out var queued)
                        || queued != amount) onhTransferFailed = true;
                }
                if (!FocusXagmanOnhPartner(xagmanOnhEngagedPartner)) onhTransferFailed = true;
                if (onhTransferFailed) ClearXagmanDropbox();
                else if (queuedRows > 0 && !StartXagmanDropboxTrade("ONH exact item transfer"))
                {
                    onhTransferFailed = true;
                    if (!supplying) HoldXagmanOnhCollection("The ONH collection could not be started safely.");
                    else HaltXagmanCapacityTrade("The ONH transfer could not be started safely; outstanding inventory goals are retained.");
                }
                onhPhaseSince = DateTime.UtcNow;
            }, IsComplete = () => true, TimeoutSec = 2,
        });
        steps.Add(new TaskStep
        {
            NameMessage = global::XASlave.Localization.UiMessage.Key("S11DD8C95E768089F"),
            IsComplete = () =>
            {
                if (onhTransferFailed || queuedRows == 0) return true;
                var batchProgress = PollXagmanCapacityTrade(out var batchFailure);
                if (batchProgress == XagmanBatchProgress.Pending) return false;
                if (batchProgress == XagmanBatchProgress.Failed)
                {
                    onhTransferFailed = true;
                    if (!supplying) HoldXagmanOnhCollection(batchFailure);
                    else HaltXagmanCapacityTrade(batchFailure);
                    return true;
                }
                if (batchProgress == XagmanBatchProgress.CapacityBlocked)
                {
                    // A full owner cannot be repaired by retiring a stocked Tony or claiming completion.
                    if (supplying)
                    {
                        onhTransferFailed = true;
                        HaltXagmanCapacityTrade("The ONH owner has no free bag slots; requested supply remains incomplete.");
                    }
                    else
                    {
                        onhReportedBagLimit = true;
                        onhFullSuppliers.Add(xagmanOnhEngagedPartner);
                    }
                    return true;
                }
                if (batchProgress == XagmanBatchProgress.LegacyFailure)
                {
                    if (!supplying && xagmanBatchLegacyFailureKind == XagmanTradeFailureKind.TradeCanceled
                        && onhCollectionCancellationObserved)
                    {
                        onhCollectionPartnerUnavailable = true;
                        onhCollectionSettlementConfirmed = true;
                        return true;
                    }
                    onhTransferFailed = true;
                    plugin.TaskRunner.AddLog($"Xagman ONH: trade stopped before completion: {batchFailure}");
                    CleanupXagmanDropboxTradeAttempt(global::XASlave.Localization.UiMessage.Key("S3B1C5D0D954822B5"));
                    return true;
                }
                if (batchProgress == XagmanBatchProgress.Completed) boundedCompleted = true;
                if (!IsXagmanOnhPartnerPresent(xagmanOnhEngagedPartner))
                { onhTransferFailed = true; CleanupXagmanDropboxTradeAttempt(global::XASlave.Localization.UiMessage.Key("S89E0F08137FA8605")); return true; }
                var failure = GetXagmanTradeFailureKind(out _);
                if (!boundedCompleted && (DateTime.UtcNow - onhPhaseSince).TotalSeconds > 2 && failure != XagmanTradeFailureKind.None)
                { onhTransferFailed = true; CleanupXagmanDropboxTradeAttempt(global::XASlave.Localization.UiMessage.Key("S3B1C5D0D954822B5")); return true; }
                if (plugin.IpcClient.DropboxIsBusy() || OnhTradeOpen || onhTradeBefore != null) return false;
                if (targets.All(x => OnhHeld(x.Key) <= x.Value)) return true;
                if ((DateTime.UtcNow - onhPhaseSince).TotalSeconds < 10) return false;
                onhTransferFailed = true;
                return true;
            }, TimeoutSec = 3600f,
            OnTimeout = () => { onhTransferFailed = true; CleanupXagmanDropboxTradeAttempt(global::XASlave.Localization.UiMessage.Key("S89826927007964E4")); },
        });
        steps.Add(new TaskStep
        {
            NameMessage = global::XASlave.Localization.UiMessage.Key("SB7A2305A9354AC9E"),
            OnEnter = () =>
            {
                if (onhCollectionHeld || onhCollectionPartnerUnavailable || onhReportedBagLimit) return;
                if (tonyGilLimited && !onhTransferFailed && (queuedRows == 0 || boundedCompleted))
                {
                    onhGilLimitPending = true;
                    return;
                }
                ClearXagmanDropbox();
                TryRequireXagmanReceiverAutoAccept(global::XASlave.Localization.UiMessage.Key("SD1DBFC3ACE79748B"));
                onhLastActivity = DateTime.UtcNow;
            }, IsComplete = () => true, TimeoutSec = 2,
        });
        return steps;
    }

    private List<TaskStep> BuildXagmanOnhSendGilSteps(string targetKey, global::XASlave.Localization.UiMessage contextLabel, int amount = 1)
    {
        xagmanOnhGilSendAborted = false;
        var steps = new List<TaskStep>();
        if (!TryGetXagmanOnhVersionSuffix(out var versionSuffix, out var versionFailure))
        { RejectXagmanOnhTradeVersions(versionFailure); return steps; }
        var seq = ++onhSignalSequence;
        // Clients that negotiated pay use a scoped tell for coordination. A wallet
        // below its floor can still complete an item trade or acknowledge a rotation.
        var useNotice = onhReservedPay.HasValue;
        var operation = useNotice ? "notice" : "signal";
        var signalText = $"/xa onh {onhSession} {operation} {seq} {amount} {versionSuffix}";
        var nextSignalRetryUtc = DateTime.MinValue;
        AppendXagmanOnhTell(steps, signalText);
        steps.Add(new TaskStep
        {
            NameMessage = global::XASlave.Localization.UiMessage.Key("SFFB247E0AB2906DD"),
            OnEnter = () => nextSignalRetryUtc = DateTime.UtcNow.AddSeconds(12),
            IsComplete = () =>
            {
                if (onhAcknowledgedSequence == seq || xagmanOnhGilSendAborted || !string.IsNullOrEmpty(onhVersionFailure)) return true;
                if (DateTime.UtcNow >= nextSignalRetryUtc)
                {
                    if (!TryValidateXagmanOnhLocalVersions(out var failure))
                    { RejectXagmanOnhTradeVersions(failure); return true; }
                    // The owner may still be entering its receive phase when the
                    // first tell arrives. Retry this exact offer within the same timeout.
                    SendXagmanOnhTell(signalText);
                    nextSignalRetryUtc = DateTime.UtcNow.AddSeconds(12);
                }
                return false;
            },
            TimeoutSec = 30,
            OnTimeout = () => HoldXagmanOnhCollection("The partner did not acknowledge the ONH control message before the delivery deadline."),
        });
        if (useNotice) return steps;
        steps.Add(new TaskStep
        {
            NameMessage = global::XASlave.Localization.UiMessage.Format("SCA00E6D061DCEBE7", contextLabel),
            ShouldSkip = () => xagmanOnhGilSendAborted,
            IsComplete = () => IsXagmanOnhPartnerInRange(targetKey),
            TimeoutSec = 15, OnTimeout = () => xagmanOnhGilSendAborted = true,
        });
        steps.Add(new TaskStep
        {
            NameMessage = global::XASlave.Localization.UiMessage.Format("S5C7D543804EE4C30", amount),
            ShouldSkip = () => xagmanOnhGilSendAborted,
            OnEnter = () =>
            {
                if (!TryRequireXagmanOnhTradeVersions(out var failure))
                { RejectXagmanOnhTradeVersions(failure); return; }
                OpenXagmanDropboxWindow();
                OpenXagmanDropboxTradeTab();
                if (!TryClearXagmanDropbox(out _) || !TrySetXagmanDropboxAutoAcceptOrStop(false, global::XASlave.Localization.UiMessage.Key("SEE3984428C9C76EC"))
                    || !FocusXagmanOnhPartner(targetKey)) xagmanOnhGilSendAborted = true;
            }, IsComplete = () => true, TimeoutSec = 2,
        });
        steps.Add(MonthlyReloggerTask.MakeDelay(global::XASlave.Localization.UiMessage.Key("S8CF90E20F5BB2374"), 1f));
        steps.Add(new TaskStep
        {
            NameMessage = global::XASlave.Localization.UiMessage.Format("S6ED935E234DF4B92", amount, contextLabel),
            ShouldSkip = () => xagmanOnhGilSendAborted,
            OnEnter = () =>
            {
                if (!TryRequireXagmanOnhTradeVersions(out var failure))
                { RejectXagmanOnhTradeVersions(failure); return; }
                var floor = xagmanActiveRole == XagmanRole.Tony ? OnhGilFloor : 0;
                onhOutgoingSignalAmount = amount;
                onhOutgoingSignalConfirmed = false;
                if (!FocusXagmanOnhPartner(targetKey) || GetXagmanOwnGil() - amount < floor
                    || !plugin.IpcClient.DropboxSetItemQuantity(1, false, amount)
                    || !plugin.IpcClient.DropboxTryGetItemQuantity(1, false, out var queued) || queued != amount
                    || !StartXagmanDropboxTrade($"ONH {amount}-gil {contextLabel}")) xagmanOnhGilSendAborted = true;
            }, IsComplete = () => true, TimeoutSec = 2,
        });
        steps.Add(new TaskStep
        {
            NameMessage = global::XASlave.Localization.UiMessage.Format("S1DD5E8F196C819B5", amount),
            ShouldSkip = () => xagmanOnhGilSendAborted,
            IsComplete = () => onhOutgoingSignalConfirmed && !OnhTradeOpen && !plugin.IpcClient.DropboxIsBusy(),
            TimeoutSec = 60,
            OnTimeout = () => { xagmanOnhGilSendAborted = true; CleanupXagmanDropboxTradeAttempt(global::XASlave.Localization.UiMessage.Key("S06C891AAF3DF4024")); },
        });
        steps.Add(new TaskStep
        {
            NameMessage = global::XASlave.Localization.UiMessage.Key("SE57203BA47146381"),
            OnEnter = () =>
            {
                onhOutgoingSignalAmount = 0;
                ClearXagmanDropbox();
                TryRequireXagmanReceiverAutoAccept(global::XASlave.Localization.UiMessage.Key("S77F870DBB2ACA6FE"));
                plugin.TaskRunner.AddLog($"Xagman ONH: {contextLabel}: {amount}-gil delivery {(xagmanOnhGilSendAborted ? "FAILED" : "verified")}.");
            }, IsComplete = () => true, TimeoutSec = 2,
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
        var steps = new List<TaskStep>();
        AddXagmanTeleportSteps(steps, global::XASlave.Localization.UiMessage.Key("S64EE74CBF4FDAAF0"), () => "fc", plugin.TaskRunner, null, true,
            () => { xagmanStatus = XagmanStatus.ReturningHome; xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage, global::XASlave.Localization.UiMessage.Format("SA9F0BA7C25CD7E82", xagmanActiveCharacter)); },
            () => RememberXagmanRecentFcReturn(xagmanActiveCharacter), () => onhReturnFailed = true, expectCrossDataCenterLogout: true);
        if (TryStartXagmanOnhSubTask(steps)) SetXagmanOnhPhase(XagmanOnhPhase.ReturningHome);
    }
}
