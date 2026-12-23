using System;
using System.Collections.Generic;

namespace XASlave.Data;

public enum XagmanRole
{
    Tony,
    FranchiseOwner,
}

public enum XagmanTonyMode
{
    Resupply,
    Collection,
}

public enum XagmanRunPhase
{
    Legacy = 0,
    Collection = 1,
    Restock = 2,
}

public enum XagmanNetworkRecoveryAction
{
    Prepare = 1,
    Resume = 2,
    ReportIncident = 3,
}

public sealed class XagmanNetworkRecoveryDirective
{
    public int Revision { get; set; } = 1;
    public XagmanNetworkRecoveryAction Action { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string CoordinatorInstanceId { get; set; } = string.Empty;
    public string IncidentId { get; set; } = string.Empty;
    public int Epoch { get; set; }
    public int FailureCount { get; set; }
    public DateTime NotBeforeUtc { get; set; } = DateTime.MinValue;
    public List<string> ParticipantInstanceIds { get; set; } = new();
}

public enum XagmanItemMode
{
    Give = 0,
    Take = 1,
    Balance = 2,
    TopUp = 3,
}

public enum XagmanItemSelectorKind
{
    ExactItem = 0,
    GreenItemGcSeals = 1,
    GreenItemFcCreditsRankProgress = 2,
}

public enum XagmanItemApplicability
{
    All = 0,
    HasRetainers = 1,
    HasSubmarines = 2,
}

public enum XagmanStatus
{
    Idle,
    Preflight,
    Relogging,
    Traveling,
    AtMeetSpot,
    ReadyForQueue,
    WaitingRoom,
    Queued,
    Called,
    Trading,
    Standby,
    ReturningHome,
    Completed,
    Paused,
    Error,
}

[Serializable]
public sealed class XagmanItemEntry
{
    public XagmanItemSelectorKind SelectorKind { get; set; } = XagmanItemSelectorKind.ExactItem;
    public uint ItemId { get; set; }
    public string ItemName { get; set; } = string.Empty;
    public bool IsHq { get; set; }
    public XagmanItemMode Mode { get; set; } = XagmanItemMode.Give;
    public XagmanItemApplicability Applicability { get; set; } = XagmanItemApplicability.All;
    public int Quantity { get; set; } = 1;
}

[Serializable]
public sealed class XagmanOnhTonyBalance
{
    public string Character { get; set; } = string.Empty;
    public int Slots { get; set; } = -1;
    public int Gil { get; set; } = -1;
    public int Pay { get; set; } = -1;
    public int? MinimumGil { get; set; }
    public bool AllBagItemsMeasured { get; set; }
    public Dictionary<uint, int>? PartialStackRoom { get; set; }
    public DateTime ObservedUtc { get; set; }
}

[Serializable]
public sealed class XagmanOnhOwnerPlan
{
    public string Character { get; set; } = string.Empty;
    public int? FreeBagSlots { get; set; }
    public long? EstimatedDeliverySlots { get; set; }
    public DateTime ObservedUtc { get; set; }
    public List<XagmanItemEntry> Rules { get; set; } = new();
    // Wire item IDs preserve the HQ distinction. Missing means unknown.
    public Dictionary<uint, int> Holdings { get; set; } = new();
    public bool UnknownApplicability { get; set; }
    public bool CollectionFirst { get; set; }
}

[Serializable]
public sealed class XagmanNamedItemList
{
    public string Name { get; set; } = string.Empty;
    public List<XagmanItemEntry> Items { get; set; } = new();
}

[Serializable]
public sealed class XagmanTonyCharacterEntry
{
    public string CharacterNameWorld { get; set; } = string.Empty;
    public XagmanTonyMode Mode { get; set; } = XagmanTonyMode.Collection;
}

public sealed class XagmanTradeRequestEntry
{
    public XagmanItemSelectorKind SelectorKind { get; set; } = XagmanItemSelectorKind.ExactItem;
    public uint ItemId { get; set; }
    public string ItemName { get; set; } = string.Empty;
    public bool IsHq { get; set; }
    public XagmanItemMode Mode { get; set; }
    public int Quantity { get; set; }
    public int TargetQuantity { get; set; }
    public int CurrentQuantity { get; set; }
    public int GreenValueProtocolRevision { get; set; }
    public long TargetValueScaled2 { get; set; }
    public long CurrentValueScaled2 { get; set; }
    public long ValueDeficitScaled2 { get; set; }
    public bool GreenScanComplete { get; set; } = true;
    private string greenScanError = string.Empty;
    private global::XASlave.Localization.UiMessage? greenScanErrorMessage;
    public string GreenScanError { get => greenScanError; set { greenScanError = value; greenScanErrorMessage = null; } }

    [System.Text.Json.Serialization.JsonIgnore]
    [Newtonsoft.Json.JsonIgnore]
    internal global::XASlave.Localization.UiMessage GreenScanErrorMessage
    {
        get => global::XASlave.Localization.UiMessage.Capture(greenScanErrorMessage, greenScanError);
        set { greenScanErrorMessage = value; greenScanError = value.Original; }
    }
}

public sealed class XagmanPartialOwnerState
{
    public string CharacterNameWorld { get; set; } = string.Empty;
    public List<XagmanTradeRequestEntry> RequestedItems { get; set; } = new();
    public List<XagmanTradeRequestEntry> PendingGiveItems { get; set; } = new();
    private string reason = string.Empty;
    private global::XASlave.Localization.UiMessage? reasonMessage;
    public string Reason { get => reason; set { reason = value; reasonMessage = null; } }

    [System.Text.Json.Serialization.JsonIgnore]
    [Newtonsoft.Json.JsonIgnore]
    internal global::XASlave.Localization.UiMessage ReasonMessage
    {
        get => global::XASlave.Localization.UiMessage.Capture(reasonMessage, reason);
        set { reasonMessage = value; reason = value.Original; }
    }
}

public sealed class XagmanGreenValueSnapshot
{
    public DateTime GeneratedAtUtc { get; set; }
    public int Revision { get; set; }
    public bool Complete { get; set; }
    public string Error { get; set; } = string.Empty;
    public long GcSealsScaled2 { get; set; }
    public long FcCreditsScaled2 { get; set; }
    public long GcSealsTargetScaled2 { get; set; }
    public long FcCreditsTargetScaled2 { get; set; }
    public long DropboxGcSealsScaled2 { get; set; }
    public long DropboxFcCreditsScaled2 { get; set; }
    public int SafeItemCount { get; set; }
    public int DropboxSafeItemCount { get; set; }
    public int ExcludedItemCount { get; set; }
    public int BlockedKeyCount { get; set; }
}

public sealed class XagmanTradeCapacityForecast
{
    // Sparse per-visit quantities, indexed into SelectedOwnerKeys and Items. Empty = unavailable.
    public string VisitPlan { get; set; } = string.Empty;
    public bool VisitPlanUncertain { get; set; }
    public DateTime GeneratedAtUtc { get; set; }
    public string Revision { get; set; } = string.Empty;
    public int SelectedOwnerCount { get; set; }
    public int KnownOwnerCount { get; set; }
    public int UnknownOwnerCount { get; set; }
    public bool IsTruncated { get; set; }
    public bool SchedulingPoliciesComplete { get; set; }
    public List<string> SelectedOwnerKeys { get; set; } = new();
    public List<XagmanTradeCapacityForecastItem> Items { get; set; } = new();
}

public sealed class XagmanTradeCapacityForecastItem
{
    // Region for Server Matching, or the fixed aggregation source used by a fixed-world run.
    public string GroupKey { get; set; } = string.Empty;
    public uint ItemId { get; set; }
    public string ItemName { get; set; } = string.Empty;
    public bool IsHq { get; set; }
    public int StackSize { get; set; }
    public long IncomingToTonyQuantity { get; set; }
    public long NeededFromTonyQuantity { get; set; }
    // Only the advisory projection applies live goal adjustments. Preserve scheduling inputs.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? RemainingGive { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? RemainingTake { get; set; }
    public int AllAvailableRequestCount { get; set; }
    public int KnownOwnerCount { get; set; }
    public int UnknownOwnerCount { get; set; }
}

public sealed class XagmanTradeProgressPresence
{
    public string Session { get; set; } = string.Empty;
    public string PartnerSession { get; set; } = string.Empty;
    public bool Outgoing { get; set; }
    public string Scope { get; set; } = string.Empty;
    public string Character { get; set; } = string.Empty;
    public string PartnerInstanceId { get; set; } = string.Empty;
    public long ProgressSequence { get; set; }
    public long ScanSequence { get; set; }
    public bool Completed { get; set; }
    public bool Settling { get; set; }
    public bool Settled { get; set; }
    public DateTime ObservedAtUtc { get; set; }
    public double ScanAgeSeconds { get; set; } = double.MaxValue;
    public XagmanTradeProgressPresence Copy() => (XagmanTradeProgressPresence)MemberwiseClone();
}

public sealed class XagmanLiveTrade
{
    public DateTime SampleUtc { get; set; }
    public DateTime ProgressUtc { get; set; }
    public int Slots { get; set; } = -1;
    public int GilRoom { get; set; } = -1;
    public int Pending { get; set; } = -1;
    public bool? Busy { get; set; }
    public bool Open { get; set; }
    public bool Accepting { get; set; }
    public string StopRequest { get; set; } = string.Empty;
    public string ReadyRequest { get; set; } = string.Empty;
    public int Retries { get; set; }
    public XagmanLiveTrade Copy() => (XagmanLiveTrade)MemberwiseClone();
}

public sealed class XagmanPeerPresence
{
    public string InstanceId { get; set; } = string.Empty;
    public string PluginVersion { get; set; } = string.Empty;
    public string DropboxVersion { get; set; } = string.Empty;
    public int TradeVersionProtocolRevision { get; set; }
    public int ProcessId { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public bool IsLoggedIn { get; set; }
    public ulong ContentId { get; set; }
    public string CharacterName { get; set; } = string.Empty;
    public string HomeWorld { get; set; } = string.Empty;
    public string CurrentWorld { get; set; } = string.Empty;
    public uint TerritoryId { get; set; }
    public string TerritoryName { get; set; } = string.Empty;
    public bool LocalPositionAvailable { get; set; }
    public float LocalPositionX { get; set; }
    public float LocalPositionY { get; set; }
    public float LocalPositionZ { get; set; }
    public bool XagmanEnabled { get; set; }
    public XagmanRole Role { get; set; }
    public XagmanTonyMode TonyMode { get; set; }
    public XagmanStatus Status { get; set; }
    public string StatusText { get; set; } = string.Empty;
    public int CoordinationProtocolRevision { get; set; }
    public int GreenValueProtocolRevision { get; set; }
    public string RunId { get; set; } = string.Empty;
    // Recovery identity is separate from collection-first phases and exists in legacy runs too.
    public int NetworkRecoveryRevision { get; set; }
    public string RecoverySessionId { get; set; } = string.Empty;
    public string RecoveryCoordinatorInstanceId { get; set; } = string.Empty;
    public int RecoveryEpoch { get; set; }
    public int RecoveryReadyEpoch { get; set; }
    public int RecoveryResumeAckEpoch { get; set; }
    public string RecoveryIncidentId { get; set; } = string.Empty;
    public int RecoveryFailureCount { get; set; }
    public DateTime RecoveryNotBeforeUtc { get; set; } = DateTime.MinValue;
    public DateTime RecoveryReadinessObservedAtUtc { get; set; } = DateTime.MinValue;
    public bool RecoverySuspended { get; set; }
    public bool HasRecoveryCheckpoint { get; set; }
    public bool HasUnfinishedRecoveryWork { get; set; }
    public bool RecoveryTaskRunning { get; set; }
    public bool RecoveryLifestreamReadable { get; set; }
    public bool RecoveryLifestreamBusy { get; set; }
    public bool RecoveryDropboxReadable { get; set; }
    public bool RecoveryDropboxBusy { get; set; }
    public bool RecoveryTradeVisible { get; set; }
    public bool RecoveryAtUsableTitle { get; set; }
    public bool RecoverySafeIdle { get; set; }
    public bool CanResumeRecovery { get; set; }
    public bool CollectionFirstEnabled { get; set; }
    public bool CollectionFirstRequested { get; set; }
    public bool HasConditionalItemPolicies { get; set; }
    public XagmanRunPhase RunPhase { get; set; }
    public int PhaseTotalCharacters { get; set; }
    public int PhaseResolvedCharacters { get; set; }
    public bool PhaseComplete { get; set; }
    public bool CompletionDirectiveAcknowledged { get; set; }
    public string ActiveCharacter { get; set; } = string.Empty;
    public string PreferredTonyCharacter { get; set; } = string.Empty;
    public string MeetWorld { get; set; } = string.Empty;
    public string MeetAetheryte { get; set; } = string.Empty;
    // Server Matching: Tony advertises the server (data center) it is currently sweeping.
    // FOs engage only when their character's server matches; they wait (logged out) when the
    // sweep ordinal is below theirs, and treat themselves as skipped once it passes them.
    public bool ServerMatchingEnabled { get; set; }
    // Zero/missing means the older per-data-center protocol; it cannot join a regional run.
    public int RegionalRouteRevision { get; set; }
    public int ServerMatchingSweepOrdinal { get; set; } = -1;
    public string ServerMatchingActiveDataCenter { get; set; } = string.Empty;
    // FO advertises the server (data center) of the character it is currently processing or waiting on,
    // so the sweeping Tony can tell when a server still has owners pending versus drained.
    public string ServerMatchingPendingDataCenter { get; set; } = string.Empty;
    public DateTime QueueRequestedAtUtc { get; set; } = DateTime.MinValue;
    public DateTime TonyCompletionRequestedAtUtc { get; set; } = DateTime.MinValue;
    public int TotalCharacters { get; set; }
    public int CompletedCharacters { get; set; }
    // A roster result is absent for idle clients and older peers. Processed counts include skips.
    public bool? OwnerRosterSucceeded { get; set; }
    public int QueueNumber { get; set; }
    public XagmanLiveTrade? LiveTrade { get; set; }
    public XagmanTradeProgressPresence? TradeProgress { get; set; }
    public XagmanTradeProgressPresence? TradeSettlement { get; set; }
    public string ActiveTradePartner { get; set; } = string.Empty;
    public string ActiveTradePartnerInstanceId { get; set; } = string.Empty;
    public bool TonyRotationReady { get; set; }
    public string StandbyRotationTonyCharacter { get; set; } = string.Empty;
    public string StandbyRotationTonyInstanceId { get; set; } = string.Empty;
    public int MainInventoryFreeSlots { get; set; }
    // Explicit per-batch capacity exchange. Advisory MainInventoryFreeSlots never authorizes a trade.
    public int TradeCapacityProtocolRevision { get; set; }
    public uint TradeCapacityEntityId { get; set; }
    public string TradeCapacityRequestId { get; set; } = string.Empty;
    public string TradeCapacityRequestReceiverInstanceId { get; set; } = string.Empty;
    public string TradeCapacityRequestReceiverCharacter { get; set; } = string.Empty;
    public ulong TradeCapacityRequestReceiverContentId { get; set; }
    public string TradeCapacityResponseRequestId { get; set; } = string.Empty;
    public string TradeCapacityResponseRequesterInstanceId { get; set; } = string.Empty;
    public string TradeCapacityResponseRequesterCharacter { get; set; } = string.Empty;
    public ulong TradeCapacityResponseRequesterContentId { get; set; }
    public bool TradeCapacityResponseKnown { get; set; }
    public int TradeCapacityResponseFreeSlots { get; set; }
    public bool TradeCapacityResponseInventoryRejected { get; set; }
    public DateTime TradeCapacityResponseObservedAtUtc { get; set; } = DateTime.MinValue;
    public int Gil { get; set; }
    public int TonyGilMinimum { get; set; } = -1;
    public bool TonySellLocationActive { get; set; }
    public uint TonySellLocationTerritoryId { get; set; }
    public string TonySellLocationName { get; set; } = string.Empty;
    public float TonySellLocationX { get; set; }
    public float TonySellLocationY { get; set; }
    public float TonySellLocationZ { get; set; }
    public List<uint> ItemIds { get; set; } = new();
    public List<XagmanTradeRequestEntry> RequestedItems { get; set; } = new();
    // Supply passes are distinct from a collection-first phase and survive individual owner relogs.
    public int SupplyCycleRevision { get; set; }
    public string SupplyPassId { get; set; } = string.Empty;
    public string SupplyCoordinatorInstanceId { get; set; } = string.Empty;
    public bool SupplyPassComplete { get; set; }
    public string SupplyTransitionRegion { get; set; } = string.Empty;
    public string SupplyRemainingRegions { get; set; } = string.Empty;
    public bool SupplyPassClosing { get; set; }
    public int OwnerCompletionRevision { get; set; }
    public string OwnerCompletionToken { get; set; } = string.Empty;
    public bool OwnerCompletionAckReceived { get; set; }
    public Dictionary<string, string> OwnerCompletionAcknowledgements { get; set; } = new();
    public bool SupplyDrainOnly { get; set; }
    // Null is unknown/uninitialized; an empty list explicitly means no unresolved receiving policies.
    public List<string>? SupplyReceivingPolicyRegions { get; set; }
    public string CapacityDrainId { get; set; } = string.Empty;
    public int CapacityRecoveryEpoch { get; set; }
    public string CapacityRecoveryCoordinatorInstanceId { get; set; } = string.Empty;
    public string CapacityRecoveryRegion { get; set; } = string.Empty;
    public bool CapacityDrainReady { get; set; }
    public bool CapacityCollectionRestored { get; set; }
    public bool SupplyInventoryComplete { get; set; }
    public List<XagmanTradeRequestEntry> SupplyInventory { get; set; } = new();
    public List<XagmanPartialOwnerState> PartialOwners { get; set; } = new();
    public string SupplyDeferredOwner { get; set; } = string.Empty;
    public string SupplyDeferredOwnerInstanceId { get; set; } = string.Empty;
    public List<string> SupplyPendingDataCenters { get; set; } = new();
    public XagmanGreenValueSnapshot? GreenValueSnapshot { get; set; }
    public XagmanTradeCapacityForecast? TradeCapacityForecast { get; set; }
    public XagmanEtaReport? Eta { get; set; }
}

public sealed class XagmanPeerMessage
{
    public string MessageType { get; set; } = string.Empty;
    public string SenderInstanceId { get; set; } = string.Empty;
    public string TargetInstanceId { get; set; } = string.Empty;
    public DateTime SentAtUtc { get; set; }
    public string NetworkRecoverySessionId { get; set; } = string.Empty;
    public XagmanNetworkRecoveryDirective? NetworkRecovery { get; set; }
    // Optional stop-task behavior. Keeping the established message type lets older clients
    // still stop safely even though they cannot perform the newer result clear.
    public bool ClearResults { get; set; }
    public string SupplyPassId { get; set; } = string.Empty;
    // A terminal capacity drain still belongs to its frozen Collection phase.
    public string CapacityDrainId { get; set; } = string.Empty;
    public int CapacityRecoveryEpoch { get; set; }
    public int CoordinationProtocolRevision { get; set; }
    public int GreenValueProtocolRevision { get; set; }
    public string RunId { get; set; } = string.Empty;
    public bool CollectionFirstEnabled { get; set; }
    public XagmanRunPhase RunPhase { get; set; }
    public List<string> ExpectedFranchiseOwnerInstanceIds { get; set; } = new();
    public XagmanPeerPresence? Presence { get; set; }
    public List<XagmanPeerPresence> Peers { get; set; } = new();
}

public static class XagmanPeerMessageTypes
{
    public const string Register = "register";
    public const string PeerList = "peer-list";
    public const string StartTask = "start-task";
    public const string StopTask = "stop-task";
    public const string RecallTask = "recall-task";
    public const string CompleteTask = "complete-task";
    public const string NetworkRecovery = "network-recovery";
}
