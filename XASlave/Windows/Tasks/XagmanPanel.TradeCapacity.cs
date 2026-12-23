using System;
using System.Globalization;
using System.Linq;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using XASlave.Data;
using XASlave.Services;
using XASlave.Services.Tasks;

namespace XASlave.Windows;

public partial class SlaveWindow
{
    private enum XagmanTradeCapacityState { Pending, Ready, Invalid }
    private sealed class XagmanCapacityRequest
    {
        public required string Id;
        public required XagmanTradeCapacityIdentity Local;
        public required XagmanTradeCapacityIdentity Peer;
        public required DateTime StartedUtc;
        public bool Onh;
        public uint ReceiverEntityId;
        public long TaskRunId;
        public DateTime ReceivedUtc;
        public DateTime RemoteObservedUtc;
        public bool ReceiverReportedBagError;
        public bool Known;
        public int FreeSlots;
    }

    private sealed record XagmanCapacityResponse(string Id, XagmanTradeCapacityIdentity Local,
        XagmanTradeCapacityIdentity Peer, bool Known, int FreeSlots, DateTime ObservedUtc)
    {
        internal string ErrorBaseline = string.Empty;
        internal bool SawTrade;
        internal bool InventoryRejected;
        internal bool RecoveryStopped;
        internal bool RecoveryReady;
        internal DateTime QuietSince;
        internal object? ReceiverProvider;
    }

    private XagmanCapacityRequest? xagmanCapacityRequest;
    private XagmanCapacityResponse? xagmanCapacityResponse;

    private void ResetXagmanTradeCapacityExchange()
    {
        xagmanCapacityRequest = null;
        xagmanCapacityResponse = null;
    }

    private string GetXagmanTradeCapacityScope()
        => plugin.Configuration.XagmanOutsideNetworkHelper ? "onh/" + onhSession
            : string.Join("/", xagmanNetworkSession, xagmanNetworkEpoch.ToString(CultureInfo.InvariantCulture),
                IsXagmanCollectionFirstRunActive() ? xagmanRunId : string.Empty,
                IsXagmanCollectionFirstRunActive() ? ((int)xagmanRunPhase).ToString(CultureInfo.InvariantCulture) : string.Empty,
                IsXagmanSupplyCycleActive() ? (xagmanActiveRole == XagmanRole.Tony ? xagmanSupplyPassId : xagmanOwnerSupplyPassId) : string.Empty);

    private static string GetXagmanTradeCapacityPeerScope(XagmanPeerPresence peer)
        => string.Join("/", peer.RecoverySessionId, peer.RecoveryEpoch.ToString(CultureInfo.InvariantCulture),
            peer.CollectionFirstEnabled ? peer.RunId : string.Empty,
            peer.CollectionFirstEnabled ? ((int)peer.RunPhase).ToString(CultureInfo.InvariantCulture) : string.Empty,
            peer.SupplyPassId);

    private bool TryGetXagmanTradeCapacityLocal(out XagmanTradeCapacityIdentity identity)
    {
        identity = null!;
        var current = MonthlyReloggerTask.GetCurrentCharacterNameWorld();
        if (!xagmanRunning || !Plugin.PlayerState.IsLoaded || Plugin.ObjectTable.LocalPlayer == null
            || xagmanStatus is XagmanStatus.Error or XagmanStatus.Idle or XagmanStatus.Relogging or XagmanStatus.ReturningHome
            || Plugin.PlayerState.ContentId == 0 || string.IsNullOrWhiteSpace(current)
            || !current.Equals(xagmanActiveCharacter, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(xagmanActiveTradePartner)) return false;
        if (plugin.Configuration.XagmanOutsideNetworkHelper)
        {
            if (!XagmanTradeCapacityProtocol.IsRequestIdValid(onhSession)) return false;
            var actor = FindXagmanOnhPlayer(xagmanOnhEngagedPartner);
            if (actor == null || actor.EntityId == 0) return false;
            identity = new(plugin.InstanceId, current, Plugin.PlayerState.ContentId, string.Empty,
                $"{actor.Name.TextValue}@{actor.HomeWorld.Value.Name}", GetXagmanTradeCapacityScope());
            return true;
        }
        if (IsXagmanNetworkRecoveryHolding || string.IsNullOrWhiteSpace(xagmanNetworkSession)
            || string.IsNullOrWhiteSpace(xagmanActiveTradePartnerInstanceId)) return false;
        identity = new(plugin.InstanceId, current, Plugin.PlayerState.ContentId, xagmanActiveTradePartnerInstanceId,
            xagmanActiveTradePartner, GetXagmanTradeCapacityScope());
        return true;
    }

    private bool TryGetXagmanTradeCapacityConnectedPeer(XagmanTradeCapacityIdentity local,
        out XagmanPeerPresence peer, out XagmanTradeCapacityIdentity identity, XagmanPeerPresence? admittedPeer = null)
    {
        peer = null!;
        identity = null!;
        var candidate = admittedPeer;
        if (candidate == null)
        {
            var matches = plugin.XagmanPeers.Peers.Where(other => other.InstanceId == local.PartnerInstanceId).ToList();
            if (matches.Count != 1) return false;
            candidate = matches[0];
        }
        if (candidate.InstanceId != local.PartnerInstanceId
            || !candidate.XagmanEnabled || !candidate.IsLoggedIn || candidate.ContentId == 0
            || candidate.TradeCapacityEntityId == 0
            || candidate.Role == xagmanActiveRole || candidate.Role is not (XagmanRole.Tony or XagmanRole.FranchiseOwner)
            || !XagmanTradeCapacityProtocol.IsFresh(DateTime.UtcNow, candidate.LastSeenUtc, 5)
            || !string.Equals(candidate.ActiveCharacter, local.PartnerCharacter, StringComparison.OrdinalIgnoreCase)
            || !string.Equals($"{candidate.CharacterName}@{candidate.HomeWorld}", local.PartnerCharacter, StringComparison.OrdinalIgnoreCase)
            || candidate.ActiveTradePartnerInstanceId != plugin.InstanceId
            || !string.Equals(candidate.ActiveTradePartner, local.Character, StringComparison.OrdinalIgnoreCase)
            || !IsXagmanPeerInCurrentRunPhase(candidate) || !IsXagmanPeerInSupplyCoordinatorScope(candidate)
            || candidate.CollectionFirstEnabled != IsXagmanCollectionFirstRunActive()
            || (IsXagmanSupplyCycleActive() && candidate.SupplyPassId != (xagmanActiveRole == XagmanRole.Tony ? xagmanSupplyPassId : xagmanOwnerSupplyPassId))
            || candidate.RecoverySuspended || candidate.RecoverySessionId != xagmanNetworkSession
            || candidate.RecoveryEpoch != xagmanNetworkEpoch
            || candidate.Status is XagmanStatus.Error or XagmanStatus.Idle or XagmanStatus.Relogging or XagmanStatus.ReturningHome)
            return false;
        peer = candidate;
        identity = new(candidate.InstanceId, candidate.ActiveCharacter, candidate.ContentId,
            candidate.ActiveTradePartnerInstanceId, candidate.ActiveTradePartner, GetXagmanTradeCapacityPeerScope(candidate));
        return true;
    }

    private bool TryGetXagmanTradeCapacityOnhPeer(XagmanTradeCapacityIdentity local,
        out XagmanTradeCapacityIdentity identity)
    {
        identity = null!;
        if (xagmanOnhPhase is not (XagmanOnhPhase.FoGiving or XagmanOnhPhase.TonyReceiving)) return false;
        var actor = FindXagmanOnhPlayer(xagmanOnhEngagedPartner);
        if (actor == null || actor.EntityId != onhPairPartnerEntityId) return false;
        identity = new(string.Empty, $"{actor.Name.TextValue}@{actor.HomeWorld.Value.Name}", actor.EntityId,
            string.Empty, local.Character, GetXagmanTradeCapacityScope());
        return true;
    }

    private XagmanTradeCapacityState GetXagmanTradeCapacityAdmission(Func<XagmanPeerPresence?, bool>? validateSupply,
        out string failure, out XagmanPeerPresence? admittedPeer)
    {
        var admission = ReadXagmanTradeVersionAdmission(out failure, out admittedPeer);
        if (validateSupply == null)
        {
            admittedPeer = null;
            return admission == XagmanTradeVersionAdmission.Ready
                ? XagmanTradeCapacityState.Ready : XagmanTradeCapacityState.Invalid;
        }
        if (admission == XagmanTradeVersionAdmission.Invalid) return XagmanTradeCapacityState.Invalid;
        failure = string.Empty;
        var currentSupply = validateSupply(admittedPeer);
        return admission == XagmanTradeVersionAdmission.Ready && currentSupply
            ? XagmanTradeCapacityState.Ready : XagmanTradeCapacityState.Pending;
    }

    private bool RequestXagmanTradeCapacity(string requestId, out string failure,
        Func<XagmanPeerPresence?, bool>? validateSupply = null)
    {
        if (GetXagmanTradeCapacityAdmission(validateSupply, out failure, out var admittedPeer) != XagmanTradeCapacityState.Ready)
            return false;
        if (!XagmanTradeCapacityProtocol.IsRequestIdValid(requestId))
        { failure = "Invalid capacity request identifier."; return false; }
        if (xagmanCapacityRequest?.Id == requestId)
            return PollXagmanTradeCapacity(requestId, out _, out failure) != XagmanTradeCapacityState.Invalid;
        if (!TryGetXagmanTradeCapacityLocal(out var local))
        { failure = "The live sender character or trade lock is unavailable."; return false; }
        var onh = plugin.Configuration.XagmanOutsideNetworkHelper;
        XagmanTradeCapacityIdentity peerIdentity;
        uint receiverEntityId;
        if (onh)
        {
            if (!TryGetXagmanTradeCapacityOnhPeer(local, out peerIdentity))
            { failure = "The ONH receiver is not in the active exchange."; return false; }
            receiverEntityId = checked((uint)peerIdentity.CharacterId);
        }
        else
        {
            if (!TryGetXagmanTradeCapacityConnectedPeer(local, out var peer, out peerIdentity, admittedPeer))
            { failure = "Fresh receiver identity and mutual trade lock could not be verified."; return false; }
            if (peer.TradeCapacityProtocolRevision != XagmanTradeCapacityProtocol.Revision)
            { failure = "The receiver does not support the required trade-capacity protocol."; return false; }
            receiverEntityId = peer.TradeCapacityEntityId;
        }
        xagmanCapacityRequest = new XagmanCapacityRequest
        {
            Id = requestId, Local = local, Peer = peerIdentity, StartedUtc = DateTime.UtcNow,
            Onh = onh,
            ReceiverEntityId = receiverEntityId,
            TaskRunId = plugin.TaskRunner.CurrentRunId,
        };
        // ONH already bound the receiver during pairing. Capacity recovery is a
        // partner handoff, so it never needs an additional slot-count tell.
        if (!onh) PublishXagmanPresence();
        return true;
    }

    private XagmanTradeCapacityState PollXagmanTradeCapacity(string requestId, out int freeSlots, out string failure,
        Func<XagmanPeerPresence?, bool>? validateSupply = null)
    {
        freeSlots = 0;
        var admission = GetXagmanTradeCapacityAdmission(validateSupply, out failure, out var admittedPeer);
        if (admission != XagmanTradeCapacityState.Ready) return admission;
        var request = xagmanCapacityRequest;
        if (request == null || request.Id != requestId)
        { failure = "The capacity request was canceled or replaced."; return XagmanTradeCapacityState.Invalid; }
        if (!plugin.TaskRunner.IsRunning || plugin.TaskRunner.CurrentRunId != request.TaskRunId)
        { failure = "The capacity request's owning task ended or changed."; return XagmanTradeCapacityState.Invalid; }
        if (!XagmanTradeCapacityProtocol.IsFresh(DateTime.UtcNow, request.StartedUtc, 15))
        { failure = "Fresh receiver capacity was not confirmed within 15 seconds."; return XagmanTradeCapacityState.Invalid; }
        if (request.Onh != plugin.Configuration.XagmanOutsideNetworkHelper
            || !TryGetXagmanTradeCapacityLocal(out var local)
            || !XagmanTradeCapacityProtocol.MatchesIdentity(request.Local, local))
        { failure = "The sender character, partner or exchange changed."; return XagmanTradeCapacityState.Invalid; }
        if (request.Onh)
        {
            if (!TryGetXagmanTradeCapacityOnhPeer(local, out var peerIdentity)
                || !XagmanTradeCapacityProtocol.MatchesIdentity(request.Peer, peerIdentity))
            { failure = "The ONH receiver identity changed or left the active exchange."; return XagmanTradeCapacityState.Invalid; }
            failure = "ONH rotates collectors after a rejected delivery.";
            return XagmanTradeCapacityState.Invalid;
        }
        else
        {
            if (!TryGetXagmanTradeCapacityConnectedPeer(local, out var peer, out var peerIdentity, admittedPeer)
                || !XagmanTradeCapacityProtocol.MatchesIdentity(request.Peer, peerIdentity)
                || peer.TradeCapacityEntityId != request.ReceiverEntityId
                || peer.TradeCapacityProtocolRevision != XagmanTradeCapacityProtocol.Revision)
            { failure = "Receiver identity, protocol, freshness or trade lock changed."; return XagmanTradeCapacityState.Invalid; }
            if (request.ReceivedUtc == DateTime.MinValue && peer.TradeCapacityResponseRequestId == request.Id
                && peer.TradeCapacityResponseRequesterInstanceId == local.InstanceId
                && string.Equals(peer.TradeCapacityResponseRequesterCharacter, local.Character, StringComparison.OrdinalIgnoreCase)
                && peer.TradeCapacityResponseRequesterContentId == local.CharacterId
                && peer.TradeCapacityResponseObservedAtUtc > DateTime.MinValue)
            {
                request.ReceivedUtc = DateTime.UtcNow;
                request.RemoteObservedUtc = peer.TradeCapacityResponseObservedAtUtc;
                request.Known = peer.TradeCapacityResponseKnown;
                request.FreeSlots = peer.TradeCapacityResponseFreeSlots;
            }
        }
        if (request.ReceivedUtc == DateTime.MinValue) return XagmanTradeCapacityState.Pending;
        if (!XagmanTradeCapacityProtocol.IsFresh(DateTime.UtcNow, request.ReceivedUtc, 3)
            || !XagmanTradeCapacityProtocol.IsCapacityValid(request.Known, request.FreeSlots))
        { failure = request.Known ? "Receiver capacity is invalid or expired." : "Receiver inventory is not loaded; capacity is unknown."; return XagmanTradeCapacityState.Invalid; }
        freeSlots = request.FreeSlots;
        return XagmanTradeCapacityState.Ready;
    }

    // The offer may take longer than a capacity sample remains usable for a new Begin.
    // Its immutable identity still has to hold until that physical offer settles.
    private bool IsXagmanTradeCapacityBindingCurrent(string requestId, out string failure)
        => GetXagmanTradeCapacityBinding(requestId, null, out failure) == XagmanTradeCapacityState.Ready;

    private XagmanTradeCapacityState GetXagmanTradeCapacityBinding(string requestId,
        Func<XagmanPeerPresence?, bool>? validateSupply, out string failure)
    {
        var admission = GetXagmanTradeCapacityAdmission(validateSupply, out failure, out var admittedPeer);
        if (admission != XagmanTradeCapacityState.Ready) return admission;
        var request = xagmanCapacityRequest;
        if (request == null || request.Id != requestId
            || !plugin.TaskRunner.IsRunning || plugin.TaskRunner.CurrentRunId != request.TaskRunId
            || request.Onh != plugin.Configuration.XagmanOutsideNetworkHelper
            || !TryGetXagmanTradeCapacityLocal(out var local)
            || !XagmanTradeCapacityProtocol.MatchesIdentity(request.Local, local))
        { failure = "The capacity-limited sender or exchange identity changed."; return XagmanTradeCapacityState.Invalid; }
        if (request.Onh)
        {
            if (TryGetXagmanTradeCapacityOnhPeer(local, out var onhPeer)
                && XagmanTradeCapacityProtocol.MatchesIdentity(request.Peer, onhPeer)) return XagmanTradeCapacityState.Ready;
        }
        else if (TryGetXagmanTradeCapacityConnectedPeer(local, out var peer, out var identity, admittedPeer)
            && peer.TradeCapacityProtocolRevision == XagmanTradeCapacityProtocol.Revision
            && peer.TradeCapacityEntityId == request.ReceiverEntityId
            && XagmanTradeCapacityProtocol.MatchesIdentity(request.Peer, identity))
        {
            if (peer.TradeCapacityResponseRequestId == request.Id
                && peer.TradeCapacityResponseRequesterInstanceId == local.InstanceId
                && peer.TradeCapacityResponseRequesterContentId == local.CharacterId
                && peer.TradeCapacityResponseInventoryRejected)
                request.ReceiverReportedBagError = true;
            return XagmanTradeCapacityState.Ready;
        }
        failure = "The capacity-limited receiver, session or mutual trade lock changed.";
        return XagmanTradeCapacityState.Invalid;
    }

    private XagmanTradeCapacityState FocusXagmanTradeCapacityPartner(string requestId,
        Func<XagmanPeerPresence?, bool>? validateSupply, out string failure)
    {
        var binding = GetXagmanTradeCapacityBinding(requestId, validateSupply, out failure);
        if (binding != XagmanTradeCapacityState.Ready) return binding;
        var request = xagmanCapacityRequest!;
        return TryFocusXagmanTradeReceiver(request.ReceiverEntityId, request.Peer.Character, out failure)
            ? XagmanTradeCapacityState.Ready : XagmanTradeCapacityState.Invalid;
    }

    private bool TryFocusXagmanTradeReceiver(uint entityId, string character, out string failure)
    {
        failure = string.Empty;
        var matches = Plugin.ObjectTable.OfType<IPlayerCharacter>()
            .Where(actor => actor.IsTargetable && actor.EntityId == entityId
                && string.Equals($"{actor.Name.TextValue}@{actor.HomeWorld.Value.Name}", character,
                    StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count != 1)
        { failure = "The exact receiver character, home world and entity could not be found."; return false; }
        Plugin.TargetManager.Target = matches[0];
        Plugin.TargetManager.FocusTarget = matches[0];
        if (Plugin.TargetManager.Target?.EntityId != entityId
            || Plugin.TargetManager.FocusTarget?.EntityId != entityId)
        { failure = "The exact receiver could not be confirmed as both target and focus target."; return false; }
        return true;
    }

    private XagmanTradeFailureKind GetXagmanBoundedTradeFailureKind(out string matchedText)
    {
        matchedText = string.Empty;
        if (!AddonHelper.IsAddonVisible("_TextError")) return XagmanTradeFailureKind.None;
        matchedText = AddonHelper.GetAddonTextEntries("_TextError")
            .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text) && IsXagmanInventoryCapacityFailure(text)) ?? string.Empty;
        if (matchedText.Length > 0) return XagmanTradeFailureKind.TradeNotComplete;
        return GetXagmanTradeFailureKind(out matchedText);
    }

    private void ApplyXagmanTradeCapacityPresence(XagmanPeerPresence presence)
    {
        presence.TradeCapacityProtocolRevision = XagmanTradeCapacityProtocol.Revision;
        presence.TradeCapacityEntityId = Plugin.PlayerState.IsLoaded ? Plugin.ObjectTable.LocalPlayer?.EntityId ?? 0 : 0;
        if (plugin.Configuration.XagmanOutsideNetworkHelper || !TryRequireXagmanTradeVersions(out _)
            || !TryGetXagmanTradeCapacityLocal(out var local)
            || !TryGetXagmanTradeCapacityConnectedPeer(local, out var peer, out var peerIdentity)) return;
        var request = xagmanCapacityRequest;
        if (request is { Onh: false } && plugin.TaskRunner.IsRunning && plugin.TaskRunner.CurrentRunId == request.TaskRunId
            && XagmanTradeCapacityProtocol.MatchesIdentity(request.Local, local)
            && XagmanTradeCapacityProtocol.MatchesIdentity(request.Peer, peerIdentity))
        {
            presence.TradeCapacityRequestId = request.Id;
            presence.TradeCapacityRequestReceiverInstanceId = request.Peer.InstanceId;
            presence.TradeCapacityRequestReceiverCharacter = request.Peer.Character;
            presence.TradeCapacityRequestReceiverContentId = request.Peer.CharacterId;
        }
        if (peer.TradeCapacityProtocolRevision != XagmanTradeCapacityProtocol.Revision
            || !XagmanTradeCapacityProtocol.IsRequestIdValid(peer.TradeCapacityRequestId)
            || peer.TradeCapacityRequestReceiverInstanceId != local.InstanceId
            || !string.Equals(peer.TradeCapacityRequestReceiverCharacter, local.Character, StringComparison.OrdinalIgnoreCase)
            || peer.TradeCapacityRequestReceiverContentId != local.CharacterId) return;
        var response = GetOrSampleXagmanTradeCapacityResponse(peer.TradeCapacityRequestId, local, peerIdentity);
        presence.TradeCapacityResponseRequestId = response.Id;
        presence.TradeCapacityResponseRequesterInstanceId = response.Peer.InstanceId;
        presence.TradeCapacityResponseRequesterCharacter = response.Peer.Character;
        presence.TradeCapacityResponseRequesterContentId = response.Peer.CharacterId;
        presence.TradeCapacityResponseKnown = response.Known;
        presence.TradeCapacityResponseFreeSlots = response.FreeSlots;
        presence.TradeCapacityResponseInventoryRejected = response.InventoryRejected;
        presence.TradeCapacityResponseObservedAtUtc = response.ObservedUtc;
    }

    private bool IsXagmanTradeCapacitySenderActive()
    {
        if (!TryRequireXagmanTradeVersions(out _) || !TryGetXagmanTradeCapacityLocal(out var local)) return false;
        if (plugin.Configuration.XagmanOutsideNetworkHelper) return false;
        if (!TryGetXagmanTradeCapacityConnectedPeer(local, out var peer, out var identity)
            || peer.TradeCapacityProtocolRevision != XagmanTradeCapacityProtocol.Revision
            || !XagmanTradeCapacityProtocol.IsRequestIdValid(peer.TradeCapacityRequestId)
            || peer.TradeCapacityRequestReceiverInstanceId != local.InstanceId
            || !string.Equals(peer.TradeCapacityRequestReceiverCharacter, local.Character, StringComparison.OrdinalIgnoreCase)
            || peer.TradeCapacityRequestReceiverContentId != local.CharacterId) return false;
        // Observe a new nonce before ordinary receiver cleanup can release its lock between batches.
        GetOrSampleXagmanTradeCapacityResponse(peer.TradeCapacityRequestId, local, identity);
        // The peer's fresh presence still advertises this exact active transfer.
        // A full Dropbox queue can span many windows and outlive the initial slot sample.
        return true;
    }

    private XagmanCapacityResponse GetOrSampleXagmanTradeCapacityResponse(string requestId,
        XagmanTradeCapacityIdentity local, XagmanTradeCapacityIdentity peer)
    {
        if (xagmanCapacityResponse is { } cached && cached.Id == requestId
            && XagmanTradeCapacityProtocol.MatchesIdentity(cached.Local, local)
            && XagmanTradeCapacityProtocol.MatchesIdentity(cached.Peer, peer))
        {
            if (!plugin.Configuration.XagmanOutsideNetworkHelper && !cached.InventoryRejected)
            {
                cached.SawTrade |= AddonHelper.IsAddonVisible("Trade");
                GetXagmanBoundedTradeFailureKind(out var text);
                if (text.Length == 0) cached.ErrorBaseline = string.Empty;
                else if (cached.SawTrade && text != cached.ErrorBaseline && IsXagmanInventoryCapacityFailure(text))
                    cached.InventoryRejected = true;
            }
            return cached;
        }
        var known = TryGetXagmanLiveLocalMainInventoryFreeSlots(out var freeSlots)
            && XagmanTradeCapacityProtocol.IsCapacityValid(true, freeSlots);
        var response = new XagmanCapacityResponse(requestId, local, peer, known, known ? freeSlots : 0, DateTime.UtcNow);
        GetXagmanBoundedTradeFailureKind(out response.ErrorBaseline);
        plugin.DropboxQueue.TryCaptureXagmanProviderIdentity(out response.ReceiverProvider, out _);
        response.SawTrade = AddonHelper.IsAddonVisible("Trade");
        return xagmanCapacityResponse = response;
    }

}
