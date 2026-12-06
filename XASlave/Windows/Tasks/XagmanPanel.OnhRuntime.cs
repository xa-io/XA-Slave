using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.Chat;
using XASlave.Data;
using XASlave.Services;
using XASlave.Services.Tasks;

namespace XASlave.Windows;

// Offline deliveries use the local approval lists and observed trade activity.
public partial class SlaveWindow
{
    private enum XagmanOnhPhase
    {
        Idle,
        StartCharacter,      // launch the relog+travel sub-task for the current character
        AwaitStartup,        // relog+travel sub-task launched; resume here when it finishes

        FoFindTony,
        FoGiving,
        TonySearch,
        TonyReceiving,
        ReturningHome,
        Completed,
        Error,
    }

    private static global::XASlave.Localization.UiMessage GetXagmanOnhPhaseMessage(XagmanOnhPhase value)
        => value switch
        {
            XagmanOnhPhase.Idle => global::XASlave.Localization.UiMessage.Key("SAB0171CA0494D441"),
            XagmanOnhPhase.StartCharacter => global::XASlave.Localization.UiMessage.Key("S18A256D257EBC835"),
            XagmanOnhPhase.AwaitStartup => global::XASlave.Localization.UiMessage.Key("S18951979DFBF87A2"),
            XagmanOnhPhase.FoFindTony => global::XASlave.Localization.UiMessage.Key("SF1CDA68741501B0D"),
            XagmanOnhPhase.FoGiving => global::XASlave.Localization.UiMessage.Key("SEBDA7F07AABD3CD5"),
            XagmanOnhPhase.TonySearch => global::XASlave.Localization.UiMessage.Key("SE46287AED3FC46F3"),
            XagmanOnhPhase.TonyReceiving => global::XASlave.Localization.UiMessage.Key("S05F4BE0A4FF9EF83"),
            XagmanOnhPhase.ReturningHome => global::XASlave.Localization.UiMessage.Key("SF92BBC0FDA7E1F62"),
            XagmanOnhPhase.Completed => global::XASlave.Localization.UiMessage.Key("S22A970D2E5B1CC23"),
            XagmanOnhPhase.Error => global::XASlave.Localization.UiMessage.Key("S54A0E8C17EBB21A1"),
            _ => global::XASlave.Localization.UiMessage.Raw(value.ToString()),
        };

    // ONH run state.
    private XagmanOnhPhase xagmanOnhPhase = XagmanOnhPhase.Idle;
    private readonly List<string> xagmanOnhRunList = new();
    private int xagmanOnhIndex = -1;
    private bool xagmanOnhRegionalMatching;
    private readonly List<string> xagmanOnhPartnerRoster = new();
    private bool xagmanOnhSubTaskFailed;
    private bool xagmanOnhSubTaskCompleted;
    private bool onhStartupPending;
    private bool onhReceiverEnabledLogged;

    // The partner this character is currently engaged with (FO -> its Tony, or Tony -> its FO).
    private string xagmanOnhEngagedPartner = string.Empty;

    // Tony receiving bookkeeping.
    private readonly HashSet<string> xagmanOnhCompletedPartners = new(StringComparer.OrdinalIgnoreCase);

    private const float XagmanOnhTradeStopDistance = 6f;
    private const float XagmanOnhScanRadius = 100f;

    private static bool HasXagmanOnhMeetDestination(Configuration cfg)
        => !string.IsNullOrWhiteSpace(cfg.XagmanTargetWorld) && !string.IsNullOrWhiteSpace(cfg.XagmanTargetAetheryte);

    private IReadOnlyList<string> GetXagmanOnhPartnerRoster()
        => xagmanOnhRegionalMatching || xagmanOnhPartnerRoster.Count > 0 ? xagmanOnhPartnerRoster
            : xagmanActiveRole == XagmanRole.Tony
                ? plugin.Configuration.XagmanOnhFriendFoCharacters : plugin.Configuration.XagmanOnhFriendTonyCharacters;

    private bool IsXagmanOnhPartnerInActiveRegion(string key)
        => !xagmanOnhRegionalMatching
            || (!string.IsNullOrWhiteSpace(GetXagmanRegionOfChar(xagmanActiveCharacter))
                && GetXagmanRegionOfChar(key).Equals(GetXagmanRegionOfChar(xagmanActiveCharacter), StringComparison.OrdinalIgnoreCase));

    private bool HasXagmanOnhNextTonyInRegion()
        => xagmanOnhRunList.Any(k => !k.Equals(xagmanActiveCharacter, StringComparison.OrdinalIgnoreCase)
            && !onhExhaustedCollectors.Contains(k) && IsXagmanOnhPartnerInActiveRegion(k));

    private bool IsXagmanOnhRegionComplete()
        => GetXagmanOnhPartnerRoster().Count > 0
            && GetXagmanOnhPartnerRoster().Where(IsXagmanOnhPartnerInActiveRegion)
                .All(key => xagmanOnhCompletedPartners.Contains(key) || onhFailedOwners.Contains(key));

    private void HoldXagmanOnhRegionalWork(global::XASlave.Localization.UiMessage reason)
    {
        // Preserve the pinned roster, goals and receipts until the operator explicitly stops.
        HoldXagmanOnhCollection(reason.Original);
        xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage, reason);
    }

    // Entry point wired to the Start button when Outside Network Helper is enabled.
    private void StartXagmanOnhRun()
    {
        var cfg = plugin.Configuration;
        if (xagmanRunning)
            return;

        if (!TryCaptureXagmanCustomMeetingSettings())
            return;

        if (!cfg.XagmanServerMatchingEnabled && !HasXagmanOnhMeetDestination(cfg))
        {
            SetXagmanOnhUiStatus(global::XASlave.Localization.UiMessage.Key("S6FDD70B9E13253C7"));
            return;
        }

        var runList = cfg.XagmanRole == XagmanRole.Tony
            ? GetSelectedXagmanTonyCharacters().Select(entry => entry.CharacterNameWorld)
                .Where(key => !string.IsNullOrWhiteSpace(key)).ToList()
            : GetSelectedXagmanFranchiseCharacters()
                .Where(key => !string.IsNullOrWhiteSpace(key)).ToList();

        if (runList.Count == 0)
        {
            SetXagmanOnhUiStatus(global::XASlave.Localization.UiMessage.Key("S057075F486F04288"));
            return;
        }
        var partnerRoster = NormalizeXagmanOnhCharacterNames(
            cfg.XagmanRole == XagmanRole.Tony ? cfg.XagmanOnhFriendFoCharacters : cfg.XagmanOnhFriendTonyCharacters);
        if (!cfg.XagmanServerMatchingEnabled)
            partnerRoster.RemoveAll(key => !IsXagmanOnhFullKey(key) || string.IsNullOrWhiteSpace(GetXagmanRegionOfChar(key)));
        if (partnerRoster.Count == 0)
        {
            SetXagmanOnhUiStatus(cfg.XagmanRole == XagmanRole.Tony
                ? global::XASlave.Localization.UiMessage.Key("S44BCBBEC41C64412")
                : global::XASlave.Localization.UiMessage.Key("S2143DED8F5414829"));
            return;
        }
        if (cfg.XagmanServerMatchingEnabled
            && partnerRoster.Any(key => !IsXagmanOnhFullKey(key) || string.IsNullOrWhiteSpace(GetXagmanRegionOfChar(key))))
        {
            SetXagmanOnhUiStatus(global::XASlave.Localization.UiMessage.Authored("ONH regional matching requires valid imported character names and home worlds."));
            return;
        }
        ResetXagmanServerMatchingRunState();
        PinXagmanMeetRouteSnapshot(cfg.XagmanServerMatchingEnabled);
        foreach (var character in runList)
        {
            var meetWorld = GetXagmanFixedMeetWorld();
            global::XASlave.Localization.UiMessage routeFailure;
            var valid = cfg.XagmanServerMatchingEnabled
                ? TryValidateXagmanRegionalMeetForCharacterMessage(character, out meetWorld, out routeFailure)
                : TryValidateXagmanMeetTravelMessage(character, meetWorld, out routeFailure);
            if (valid)
                continue;

            ReportXagmanTravelRouteError(
                global::XASlave.Localization.UiMessage.Format("S9E9AAA3CCF5AEB1A", character, meetWorld, routeFailure));
            SetXagmanOnhUiStatus(global::XASlave.Localization.UiMessage.Capture(ref xagmanStatusTextUiMessage, xagmanStatusText));
            ResetXagmanMeetRouteSnapshot();
            return;
        }

        if (cfg.XagmanRole == XagmanRole.FranchiseOwner)
        {
            if (!TryPrepareXagmanOwnerPolicyRunCapabilities(
                    runList,
                    "Outside Network Helper Franchise Owner start"))
            {
                ResetXagmanMeetRouteSnapshot();
                return;
            }
        }
        else
        {
            ClearXagmanOwnerPolicyRunCapabilities();
        }

        // ONH never uses the peer network. Make sure it is disconnected.
        if (plugin.XagmanPeers != null && !plugin.XagmanPeers.IsDisposed && plugin.XagmanPeers.IsStarted)
            plugin.SetXagmanPeerConnectionsEnabled(false);

        ClearXagmanRunSnapshot();
        HaltAutoCollectionForPriorityTask("Xagman");
        plugin.TaskRunner.ClearRunHistory();
        xagmanCharacterFailureReasons.Clear();
        xagmanSkipFcReturnAfterFailureCharacter = string.Empty;
        ResetXagmanTravelFailureMonitor();
        plugin.TaskRunner.AddLog($"Xagman ONH: starting {cfg.XagmanRole} run with {runList.Count} selected character(s).");
        foreach (var regionGroup in runList.GroupBy(GetXagmanRegionOfChar))
        {
            var regionLabel = string.IsNullOrWhiteSpace(regionGroup.Key) ? "unknown" : regionGroup.Key;
            plugin.TaskRunner.AddLog(
                $"Xagman ONH: roster region {regionLabel}: {regionGroup.Count()} character(s): {string.Join(", ", regionGroup)}.");
        }
        AutoOpenTaskLogIfVerbose(ref xagmanShowLog);

        ResetXagmanOnhState();
        onhFinishedPartners.Clear();
        onhShortPartners.Clear();
        onhLastRole = cfg.XagmanRole;
        onhLocalFinished.Clear();
        xagmanOnhRegionalMatching = cfg.XagmanServerMatchingEnabled;
        if (xagmanOnhRegionalMatching)
        {
            runList = NormalizeXagmanOnhCharacterNames(runList)
                .OrderBy(key => Array.IndexOf(WorldData.RegionOrder, GetXagmanRegionOfChar(key)))
                .ToList();
        }
        xagmanOnhPartnerRoster.AddRange(partnerRoster);
        xagmanOnhRunList.AddRange(runList);
        xagmanOnhIndex = 0;
        var wasRunningBeforeTradeSafetyStart = xagmanRunning;
        if (!TryBeginXagmanTradeSafetySession(global::XASlave.Localization.UiMessage.Key("S007648E8D7B842AA")))
        {
            if (!wasRunningBeforeTradeSafetyStart || xagmanRunning || xagmanStatus != XagmanStatus.Error)
            {
                xagmanStatus = XagmanStatus.Error;
                xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage, global::XASlave.Localization.UiMessage.Key("S0C5CB5A72A548814"));
            }
            plugin.TaskRunner.AddLog($"Xagman ONH: {xagmanStatusText}");
            ResetXagmanMeetRouteSnapshot();
            return;
        }

        SetXagmanRunning(true);
        xagmanActiveRole = cfg.XagmanRole;
        xagmanActiveCharacter = string.Empty;
        xagmanActiveTradePartner = string.Empty;
        xagmanObservedDropboxBusy = false;
        SetXagmanActiveMeetDestination(
            xagmanOnhRegionalMatching ? GetXagmanRegionMeetWorld(GetXagmanRegionOfChar(runList[0])) : GetXagmanFixedMeetWorld(),
            GetXagmanSharedMeetLocation());
        xagmanStatus = XagmanStatus.Preflight;
        xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage, global::XASlave.Localization.UiMessage.Format("SF5E0EB0E23ADFAD1", runList.Count));

        if (cfg.XagmanRole == XagmanRole.Tony)
        {
            xagmanTonyTotalCharacters = runList.Count;
            xagmanTonyCompletedCharacters = 0;

        }
        else
        {
            xagmanOwnerTotalCharacters = runList.Count;
            xagmanOwnerCompletedCharacters = 0;
        }
        if (!TryStartXagmanOnhCollectionObservation())
        {
            FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Authored("ONH trade messages are unavailable for the current game language."));
            return;
        }
        if (!plugin.AutoRefuseTrade.SetOnhTradeAdmission(AdmitXagmanOnhTrade, ObserveXagmanOnhTradeStart, SuppressXagmanOnhIncomingTrade, allowOutgoing: cfg.XagmanRole == XagmanRole.FranchiseOwner))
        {
            FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("S47D1B5A2992A717E"));
            return;
        }
        plugin.TaskRunner.TotalItems = runList.Count;
        plugin.TaskRunner.CompletedItems = 0;

        plugin.TaskRunner.AddLog(
            $"Xagman ONH: started as {cfg.XagmanRole} for {runList.Count} character(s); meet {GetXagmanActiveMeetDestinationLabel()}.");
        SetXagmanOnhPhase(XagmanOnhPhase.StartCharacter);
    }

    private void SetXagmanOnhUiStatus(global::XASlave.Localization.UiMessage messagePresentation)
    {
        var message = messagePresentation.Original;
        arImportStatus = global::XASlave.Localization.UiMessage.Store(ref arImportStatusUiMessage, messagePresentation);
        arImportStatusExpiry = DateTime.UtcNow.AddSeconds(8);
    }

    // Cleared on stop (called from StopXagmanTask) and at the start of a run.
    private void ResetXagmanOnhState()
    {
        onhFinishedPartners.UnionWith(xagmanOnhCompletedPartners);
        onhFinishedPartners.UnionWith(onhRetiredTonys);
        onhShortPartners.UnionWith(onhFailedOwners);
        plugin.AutoRefuseTrade.SetOnhTradeAdmission(null);
        onhStartupPending = false;
        ResetXagmanOnhProtocol();
        xagmanOnhPhase = XagmanOnhPhase.Idle;
        xagmanOnhRunList.Clear();
        xagmanOnhIndex = -1;
        xagmanOnhRegionalMatching = false;
        xagmanOnhPartnerRoster.Clear();
        xagmanOnhSubTaskFailed = false;
        xagmanOnhSubTaskCompleted = false;
        xagmanOnhEngagedPartner = string.Empty;
        xagmanOnhCompletedPartners.Clear();
    }

    private void SetXagmanOnhPhase(XagmanOnhPhase phase)
    {
        xagmanOnhPhase = phase;
    }

    // Per-frame driver. Called from UpdateXagmanFrameworkTick when ONH is running and no TaskRunner
    // sub-task is currently executing.
    private void UpdateXagmanOnhRuntime()
    {
        if (!xagmanRunning || !plugin.Configuration.XagmanOutsideNetworkHelper)
            return;
        if (xagmanOnhPhase == XagmanOnhPhase.Completed)
        {
            // Completion owns the runner through logout and the title-screen wait.
            if (!plugin.TaskRunner.IsRunning) TryConsumeXagmanOnhSubTaskCompletion();
            return;
        }
        if (onhCollectionHeld) return;
        if (!UpdateXagmanOnhIncomingRefusal()) return;
        if (!TryRequireXagmanOnhProviderIdentity(out _)) return;
        if (xagmanOnhPhase is XagmanOnhPhase.TonySearch or XagmanOnhPhase.TonyReceiving)
        {
            if (!EnsureOnhTonyReceiverEnabled()) return;
        }
        UpdateOnhTradeActivity();
        if (plugin.TaskRunner.IsRunning) return;
        if (onhStartupPending)
        {
            if (!TryConsumeXagmanOnhSubTaskCompletion()) return;
            onhStartupPending = false;
            DriveXagmanOnhAfterStartup();
            return;
        }
        switch (xagmanOnhPhase)
        {
            case XagmanOnhPhase.StartCharacter:
                DriveXagmanOnhStartCharacter();
                break;
            case XagmanOnhPhase.FoFindTony:
                DriveXagmanOnhFoFindTony();
                break;
            case XagmanOnhPhase.FoGiving:
                if (!TryConsumeXagmanOnhSubTaskCompletion())
                    return;
                DriveXagmanOnhFoAfterGive();
                break;
            case XagmanOnhPhase.TonySearch:
                DriveXagmanOnhTonySearch();
                break;
            case XagmanOnhPhase.TonyReceiving:
                DriveXagmanOnhTonyReceiving();
                break;
            case XagmanOnhPhase.ReturningHome:
                if (!TryConsumeXagmanOnhSubTaskCompletion()) return;
                if (onhReturnFailed) FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("SF99490EDDEE7F06D"));
                else FinishXagmanOnhCharacter(onhReturningFailed, onhReturningIncomplete, onhReturningRotation);
                break;
        }
    }

    private bool TryStartXagmanOnhSubTask(List<TaskStep> steps)
    {
        xagmanOnhSubTaskCompleted = false;
        return plugin.TaskRunner.Start(
            global::XASlave.Localization.UiMessage.Key("S0A1690A11A18319C"),
            steps,
            onFinished: () => xagmanOnhSubTaskCompleted = true,
            onLog: message => Plugin.Log.Information($"[TaskLogs] {message}"),
            suppressLogoutCancel: true,
            preserveRunHistory: true);
    }

    private bool TryConsumeXagmanOnhSubTaskCompletion()
    {
        if (xagmanOnhSubTaskCompleted)
        {
            xagmanOnhSubTaskCompleted = false;
            return true;
        }

        if (plugin.TaskRunner.StatusText is "Cancelled" or "Halted")
            FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Format("SE581E9D9211D7AB3", GetXagmanOnhPhaseMessage(xagmanOnhPhase), (plugin.TaskRunner.StatusText == "Cancelled" ? global::XASlave.Localization.UiMessage.Key("S8B47045EB7B8CA42") : global::XASlave.Localization.UiMessage.Key("S9399371668888E71"))));

        return false;
    }

    // ---- Shared per-character startup ----

    private void DriveXagmanOnhStartCharacter()
    {
        if (xagmanOnhIndex < 0 || xagmanOnhIndex >= xagmanOnhRunList.Count)
        {
            CompleteXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("SEE16A13BC9967CA3"), finishedRoster: false);
            return;
        }

        var charKey = xagmanOnhRunList[xagmanOnhIndex];
        xagmanActiveCharacter = charKey;
        var meetWorld = GetXagmanFixedMeetWorld();
        if (xagmanOnhRegionalMatching && !TryValidateXagmanRegionalMeetForCharacterMessage(charKey, out meetWorld, out var routeFailure))
        {
            FailXagmanOnhRun(routeFailure);
            return;
        }
        SetXagmanActiveMeetDestination(meetWorld, GetXagmanSharedMeetLocation());
        ResetXagmanOnhCharacterProtocol();
        ClearXagmanExpectedTravelLogoutWindow();
        xagmanOnhSubTaskFailed = false;
        xagmanOnhEngagedPartner = string.Empty;
        xagmanActiveTradePartner = string.Empty;
        xagmanObservedDropboxBusy = false;

        plugin.TaskRunner.AddLog($"Xagman ONH: preparing {charKey} ({xagmanOnhIndex + 1}/{xagmanOnhRunList.Count}).");

        var steps = BuildXagmanOnhStartupSteps(
            charKey,
            plugin.Configuration.XagmanRole == XagmanRole.Tony);
        if (!TryStartXagmanOnhSubTask(steps))
        {
            plugin.TaskRunner.AddLog($"Xagman ONH: could not start the startup sub-task for {charKey}; retrying next tick.");
            return;
        }

        onhStartupPending = true;
        onhReceiverEnabledLogged = false;
        SetXagmanOnhPhase(XagmanOnhPhase.AwaitStartup);
    }

    private List<TaskStep> BuildXagmanOnhStartupSteps(string charKey, bool isTony)
    {
        var runner = plugin.TaskRunner;
        var helper = new MonthlyReloggerTask(plugin);
        var steps = new List<TaskStep>();

        bool ShouldSkipStartup() => xagmanOnhSubTaskFailed;

        if (plugin.Configuration.XagmanUsePreflightOnFirstCharacter && xagmanOnhIndex == 0)
            steps.AddRange(helper.BuildPreFlightOnlySteps(new List<string> { charKey }, runner, RunXagmanPreflightArMultiGuard));

        AddXagmanRelogSteps(
            steps,
            charKey,
            runner,
            () =>
            {
                xagmanStatus = XagmanStatus.Relogging;
                xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage, global::XASlave.Localization.UiMessage.Format("S7B20348EE6C12574", charKey));
            },
            () =>
            {
                xagmanStatus = XagmanStatus.Traveling;
                xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage, global::XASlave.Localization.UiMessage.Format("SC6206531396E6801", charKey, GetXagmanActiveMeetDestinationLabel()));
            },
            () =>
            {
                xagmanOnhSubTaskFailed = true;
                runner.AddLog($"Xagman ONH: failed to relog to {charKey}.");
            },
            ShouldSkipStartup,
            onSafeWaitComplete: isTony && !xagmanCustomMeetingEnabled ? ArmOnhTonyReceiver : null);

        AddXagmanTeleportSteps(
            steps,
            global::XASlave.Localization.UiMessage.Key("SF19BAEEC30EC8680"),
            GetXagmanActiveMeetDestinationCommand,
            runner,
            () => IsXagmanAtMeetDestination(GetXagmanActiveMeetWorld(), GetXagmanActiveMeetAetheryte()),
            false,
            () =>
            {
                xagmanStatus = XagmanStatus.Traveling;
                xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage, global::XASlave.Localization.UiMessage.Format("SC6206531396E6801", charKey, GetXagmanActiveMeetDestinationLabel()));
            },
            () =>
            {
                xagmanStatus = XagmanStatus.AtMeetSpot;
                xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage, global::XASlave.Localization.UiMessage.Format("SC53F997DEC16257A", charKey, GetXagmanActiveMeetDestinationLabel()));
            },
            () =>
            {
                xagmanOnhSubTaskFailed = true;
                runner.AddLog($"Xagman ONH: failed to travel {charKey} to {GetXagmanActiveMeetDestinationLabel()}.");
            },
            ShouldSkipStartup,
            waitStartTimeoutSec: 600f,
            reissueWhileWaiting: true,
            expectCrossDataCenterLogout: true,
            travelSourceCharacterProvider: () => charKey,
            travelDestinationWorldProvider: GetXagmanActiveMeetWorld);

        AddXagmanCustomMeetingStep(steps, charKey, ShouldSkipStartup,
            onArrival: isTony && xagmanCustomMeetingEnabled ? ArmOnhTonyReceiver : null);
        if (isTony) return steps;

        // Prepare Dropbox before FO delivery.
        {
            steps.Add(new TaskStep
            {
                NameMessage = global::XASlave.Localization.UiMessage.Format("SB0BBE6ACE1042AD3", charKey),
                ShouldSkip = ShouldSkipStartup,
                OnEnter = OpenXagmanDropboxWindow,
                IsComplete = () => true,
                TimeoutSec = 2f,
            });
            steps.Add(new TaskStep
            {
                NameMessage = global::XASlave.Localization.UiMessage.Format("S5CD3315AC4F5BEC3", charKey),
                ShouldSkip = ShouldSkipStartup,
                OnEnter = OpenXagmanDropboxTradeTab,
                IsComplete = () => true,
                TimeoutSec = 2f,
            });
            steps.Add(MonthlyReloggerTask.MakeDelay(global::XASlave.Localization.UiMessage.Format("S63F05866EC61C9B8", charKey), 1.0f, ShouldSkipStartup));
            steps.Add(new TaskStep
            {
                NameMessage = global::XASlave.Localization.UiMessage.Format("S15140D2161A17A49", charKey),
                ShouldSkip = ShouldSkipStartup,
                OnEnter = ClearXagmanDropbox,
                IsComplete = () => true,
                TimeoutSec = 2f,
            });
        }

        return steps;
    }

    private void ArmOnhTonyReceiver()
    {
        if (xagmanOnhPhase != XagmanOnhPhase.AwaitStartup || xagmanOnhSubTaskFailed || onhCollectionHeld) return;
        OpenXagmanDropboxWindow();
        OpenXagmanDropboxTradeTab();
        if (!TryClearXagmanDropbox(out var failure))
        {
            HoldXagmanOnhCollection(failure);
            return;
        }
        SetXagmanOnhPhase(XagmanOnhPhase.TonySearch);
        if (!onhIncomingRefusalPending) EnsureOnhTonyReceiverEnabled();
    }

    private bool EnsureOnhTonyReceiverEnabled()
    {
        if (xagmanDropboxAutoAcceptState != true &&
            !TryRequireXagmanReceiverAutoAccept(global::XASlave.Localization.UiMessage.Key("S67F517169AD87F95"))) return false;
        if (xagmanDropboxAutoAcceptState != true) return false;
        if (!onhReceiverEnabledLogged)
        {
            plugin.TaskRunner.AddLog($"Xagman ONH: Dropbox auto-accept enabled for {xagmanActiveCharacter}.");
            onhReceiverEnabledLogged = true;
        }
        return true;
    }

    private void DriveXagmanOnhAfterStartup()
    {
        if (xagmanOnhSubTaskFailed)
        {
            plugin.TaskRunner.AddLog($"Xagman ONH: skipping {xagmanActiveCharacter} after a startup failure.");
            AdvanceXagmanOnhCharacter(failed: true);
            return;
        }

        if (!IsXagmanAtMeetDestination(GetXagmanActiveMeetWorld(), GetXagmanActiveMeetAetheryte()))
        {
            plugin.TaskRunner.AddLog($"Xagman ONH: {xagmanActiveCharacter} is not at the meet spot after startup; skipping.");
            AdvanceXagmanOnhCharacter(failed: true);
            return;
        }

        if (xagmanActiveRole == XagmanRole.Tony)
        {
            // An approved owner may already be trading while the startup runner finishes.
            if (xagmanOnhPhase == XagmanOnhPhase.AwaitStartup)
                HoldXagmanOnhCollection("Tony finished startup before reaching the receiver readiness step.");
            return;
        }

        if (ResolveXagmanItemsForOwner(GetOnhGiveItems(plugin.Configuration), xagmanActiveCharacter, out var unknown)
            .Any(item => !IsOnhGiveRule(item)) || unknown)
        {
            var reason = unknown ? global::XASlave.Localization.UiMessage.Key("SB764CDC0EAB71374")
                : global::XASlave.Localization.UiMessage.Key("S3168A58264B0E7E8");
            HoldXagmanOnhRegionalWork(reason);
            return;
        }
        if (SnapshotXagmanOnhInventory() == null)
        {
            HoldXagmanOnhRegionalWork(global::XASlave.Localization.UiMessage.Key("SB764CDC0EAB71374"));
            return;
        }
        InitializeXagmanOnhOwnerGoals();
        xagmanOnhEngagedPartner = string.Empty;
        xagmanStatus = XagmanStatus.AtMeetSpot;
        xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage, global::XASlave.Localization.UiMessage.Format("SDB748F2E2B41D4BD", xagmanActiveCharacter));
        SetXagmanOnhPhase(XagmanOnhPhase.FoFindTony);
    }

    // ---- Presence / proximity helpers ----

    // ---- Advancement / completion ----

    private void AdvanceXagmanOnhCharacter(bool failed, bool incomplete = false, bool rotateForFull = false)
    {
        if ((xagmanOnhRegionalMatching || rotateForFull) && xagmanActiveRole == XagmanRole.Tony
            && !IsXagmanOnhRegionComplete() && !HasXagmanOnhNextTonyInRegion())
        {
            if (!plugin.TaskRunner.IncompleteCharacters.Contains(xagmanActiveCharacter))
                plugin.TaskRunner.RecordIncompleteCharacter(xagmanActiveCharacter);
            HoldXagmanOnhRegionalWork(global::XASlave.Localization.UiMessage.Authored("ONH regional work remains, but no Tony is available in this region."));
            return;
        }
        if (rotateForFull && xagmanActiveRole == XagmanRole.Tony)
        {
            onhExhaustedCollectors.Add(xagmanActiveCharacter);
            var next = xagmanOnhRunList.FirstOrDefault(k => !onhExhaustedCollectors.Contains(k) && IsXagmanOnhPartnerInActiveRegion(k));
            if (next != null)
            {
                ScheduleOnhRelog(next);
                return;
            }
        }
        BeginXagmanOnhReturnHome(failed, incomplete, rotateForFull);
    }

    private void FinishXagmanOnhCharacter(bool failed, bool incomplete, bool rotateForFull)
    {
        var charKey = xagmanActiveCharacter;
        if (!string.IsNullOrWhiteSpace(charKey))
        {
            if (failed && !plugin.TaskRunner.FailedCharacters.Contains(charKey))
                plugin.TaskRunner.RecordFailedCharacter(charKey);
            else if (incomplete && !plugin.TaskRunner.IncompleteCharacters.Contains(charKey))
                plugin.TaskRunner.RecordIncompleteCharacter(charKey);
        }

        xagmanActiveTradePartner = string.Empty;
        xagmanOnhEngagedPartner = string.Empty;
        xagmanObservedDropboxBusy = false;
        if (!TrySetXagmanDropboxAutoAcceptOrStop(false, global::XASlave.Localization.UiMessage.Format("S8AE27137F1B12B9A", charKey)))
            return;
        ClearXagmanFocusTarget();

        // A collector rotation preserves outstanding owner visits.
        if (onhScheduledRelog && !failed && !incomplete)
        {
            onhScheduledRelog = false;
            xagmanOnhIndex = xagmanOnhRunList.IndexOf(onhNextCharacter);
            SetXagmanOnhPhase(XagmanOnhPhase.StartCharacter);
            return;
        }
        onhScheduledRelog = false;
        if (rotateForFull) onhExhaustedCollectors.Add(charKey);
        onhLocalFinished.Add(charKey);
        if (!failed && !incomplete && !rotateForFull)
            ClearCompletedXagmanOnhSelections(charKey);
        xagmanOnhIndex++;
        if (xagmanActiveRole == XagmanRole.FranchiseOwner)
        {
            var next = xagmanOnhRunList.Where(k => !onhLocalFinished.Contains(k))
                .OrderByDescending(IsXagmanOnhPartnerInActiveRegion)
                .FirstOrDefault();
            xagmanOnhIndex = next == null ? xagmanOnhRunList.Count : xagmanOnhRunList.IndexOf(next);
        }
        if (xagmanActiveRole == XagmanRole.Tony && IsXagmanOnhRegionComplete())
        {
            // Spare Tonys are capacity reserves, not additional passes through completed owners.
            while (xagmanOnhIndex < xagmanOnhRunList.Count
                && IsXagmanOnhPartnerInActiveRegion(xagmanOnhRunList[xagmanOnhIndex]))
                xagmanOnhIndex++;
        }
        if (xagmanActiveRole == XagmanRole.Tony)
            xagmanTonyCompletedCharacters = Math.Min(xagmanOnhIndex, xagmanTonyTotalCharacters);
        else
            xagmanOwnerCompletedCharacters = Math.Min(onhLocalFinished.Count, xagmanOwnerTotalCharacters);
        plugin.TaskRunner.CompletedItems = onhLocalFinished.Count;

        if (xagmanOnhIndex >= xagmanOnhRunList.Count)
        {
            if (rotateForFull)
                plugin.TaskRunner.AddLog("Xagman ONH: no more Tony characters to rotate to after filling up.");
            CompleteXagmanOnhRun(rotateForFull ? global::XASlave.Localization.UiMessage.Key("SF2E4827831242F27") : global::XASlave.Localization.UiMessage.Key("SEE16A13BC9967CA3"),
                finishedRoster: !failed && !incomplete && !rotateForFull, runCompletionActions: true);
            return;
        }
        SetXagmanOnhPhase(XagmanOnhPhase.StartCharacter);
    }

    private void ClearCompletedXagmanOnhSelections(string character)
    {
        var cfg = plugin.Configuration;
        var runner = plugin.TaskRunner;
        bool NeedsRetry(string key) => runner.FailedCharacters.Contains(key) || runner.IncompleteCharacters.Contains(key);
        if (xagmanActiveRole == XagmanRole.FranchiseOwner)
        {
            if (NeedsRetry(character)) return;
            var index = cfg.XagmanFranchiseCharacters.FindIndex(key => string.Equals(key, character, StringComparison.OrdinalIgnoreCase));
            if (xagmanFranchiseSelectedIndices.Remove(index)) InvalidateXagmanTradeCapacityForecast();
            return;
        }

        // Release the regional collectors and spares together after the last owner finishes.
        if (!GetXagmanOnhPartnerRoster().Where(IsXagmanOnhPartnerInActiveRegion).All(xagmanOnhCompletedPartners.Contains)) return;
        var finished = xagmanOnhRunList.Where(IsXagmanOnhPartnerInActiveRegion)
            .Where(key => !NeedsRetry(key)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (xagmanTonySelectedIndices.RemoveWhere(index => index >= 0 && index < cfg.XagmanTonyCharacters.Count
            && finished.Contains(cfg.XagmanTonyCharacters[index].CharacterNameWorld)) > 0)
            InvalidateXagmanTradeCapacityForecast();
    }

    private void CompleteXagmanOnhRun(global::XASlave.Localization.UiMessage reason, bool finishedRoster, bool runCompletionActions = false)
    {
        var fullySuccessful = finishedRoster && plugin.TaskRunner.IncompleteCharacters.Count == 0 && plugin.TaskRunner.FailedCharacters.Count == 0
            && onhFailedOwners.Count == 0
            && (xagmanActiveRole != XagmanRole.Tony || (xagmanOnhCompletedPartners.Count > 0
                && GetXagmanOnhPartnerRoster().All(xagmanOnhCompletedPartners.Contains)));
        plugin.TaskRunner.AddLog($"Xagman ONH: run complete ({reason}).");
        xagmanStatus = XagmanStatus.Completed;
        xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage, global::XASlave.Localization.UiMessage.Format("S095D250E9CFA75A3", reason));
        SetXagmanOnhPhase(XagmanOnhPhase.Completed);
        AutoCleanXagmanQueueResults();
        var cfg = plugin.Configuration;
        if (!runCompletionActions || !(cfg.XagmanLogoutOnComplete || cfg.XagmanKillGameOnComplete || cfg.XagmanEnableArMultiOnComplete))
        {
            StopXagmanTask(closeMiniOnSuccess: fullySuccessful, refreshCompletionDatabase: true);
            return;
        }

        var runner = plugin.TaskRunner;
        var steps = new List<TaskStep>();
        AddXagmanCompletionDatabasePullStep(steps);
        AddXagmanCompletionSteps(steps, runner, "ONH completion", onFailure: MarkXagmanCompletionWarning, allowAutoClean: false);
        if (!runner.Start(global::XASlave.Localization.UiMessage.Key("S0A1690A11A18319C"), steps,
            onFinished: () => StopXagmanTask(closeMiniOnSuccess: fullySuccessful),
            onLog: message => Plugin.Log.Information($"[TaskLogs] {message}"),
            preserveRunHistory: true))
            FailXagmanOnhRun(global::XASlave.Localization.UiMessage.Key("S9399371668888E71"));
    }

    private void FailXagmanOnhRun(global::XASlave.Localization.UiMessage reason)
    {
        if (onhCollectionHeld) return;
        plugin.TaskRunner.AddLog($"Xagman ONH: stopping due to error - {reason}.");
        SetXagmanOnhPhase(XagmanOnhPhase.Error);
        if (plugin.TaskRunner.IsRunning) plugin.TaskRunner.RequestHalt(reason.Original);
        TryStopXagmanDropboxTradeQueue();
        if (AddonHelper.IsAddonVisible("Trade")) TryAbortXagmanTradeWindow();
        ClearXagmanDropbox();
        var tradeSafetyClosed = TryEndXagmanTradeSafetySession("Outside Network Helper failure");
        ClearXagmanFocusTarget();
        SetXagmanRunning(false);
        ResetXagmanMeetRouteSnapshot();
        ResetXagmanOnhState();
        xagmanStatus = XagmanStatus.Error;
        xagmanStatusText = global::XASlave.Localization.UiMessage.Store(ref xagmanStatusTextUiMessage, (tradeSafetyClosed ? global::XASlave.Localization.UiMessage.Format("SF2F5692FC26C5994", reason) : (xagmanTradeSafetySessionActive ? global::XASlave.Localization.UiMessage.Format("S0B28A1FA80092370", reason) : global::XASlave.Localization.UiMessage.Format("S4F7FFB836308E5B6", reason))));
    }
}
