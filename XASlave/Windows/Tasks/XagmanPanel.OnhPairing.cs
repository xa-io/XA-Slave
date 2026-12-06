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
    private static string GetXagmanOnhActorKey(IPlayerCharacter actor)
        => actor.HomeWorld.RowId == 0 ? string.Empty : $"{actor.Name.TextValue}@{actor.HomeWorld.Value.Name}";

    private static bool IsXagmanOnhFullKey(string key)
        => !string.IsNullOrWhiteSpace(key) && key.IndexOf('@') > 0
            && key.LastIndexOf('@') == key.IndexOf('@') && !key.EndsWith('@');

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


    private const float OnhMovementToleranceSquared = 0.01f;
    private const int OnhStationaryChecksRequired = 3;
    private sealed record OnhSighting(uint EntityId, DateTime FirstSeen, Vector3 Position, bool Moving)
    {
        public Vector3? TradeRangeAnchor { get; init; }
        public int StationaryChecks { get; init; }
    }
    private readonly Dictionary<string, OnhSighting> onhSightings = new(StringComparer.OrdinalIgnoreCase);
    private DateTime onhNextScan;
    private uint onhPairPartnerEntityId;
    private DateTime onhEmptyVisitSince;
    private uint onhApproachTarget;

    private void StopOnhApproach()
    {
        if (onhApproachTarget != 0 && IsXagmanMovementActive()) plugin.IpcClient.VnavStop();
        onhApproachTarget = 0;
    }

    private bool ScanOnhPartners()
    {
        var now = DateTime.UtcNow;
        if (now < onhNextScan) return false;
        onhNextScan = now.AddSeconds(1);
        var local = Plugin.ObjectTable.LocalPlayer;
        foreach (var key in GetXagmanOnhPartnerRoster())
        {
            var actor = FindXagmanOnhPlayer(key);
            if (local == null || actor == null || !IsXagmanOnhPartnerInActiveRegion(key)
                || Vector3.Distance(local.Position, actor.Position) > XagmanOnhScanRadius)
            {
                onhSightings.Remove(key);
                continue;
            }
            var position = actor.Position;
            var sighting = onhSightings.TryGetValue(key, out var prior) && actor.EntityId == prior.EntityId
                ? prior with { Position = position, Moving = Vector3.DistanceSquared(prior.Position, position) > OnhMovementToleranceSquared }
                : new OnhSighting(actor.EntityId, now, position, true);
            if (xagmanCustomMeetingEnabled && xagmanActiveRole == XagmanRole.FranchiseOwner)
            {
                var inRange = Vector3.Distance(local.Position, position) <= XagmanOnhTradeStopDistance;
                // Keep the first position so small movements cannot accumulate across samples.
                if (inRange && !sighting.Moving && sighting.TradeRangeAnchor is { } anchor
                    && Vector3.DistanceSquared(anchor, position) <= OnhMovementToleranceSquared)
                    sighting = sighting with { StationaryChecks = Math.Min(sighting.StationaryChecks + 1, OnhStationaryChecksRequired) };
                else
                    sighting = sighting with { TradeRangeAnchor = inRange ? position : null, StationaryChecks = 0 };
            }
            onhSightings[key] = sighting;
        }
        return true;
    }

    private bool IsOnhInTradeRange(IPlayerCharacter actor)
        => Plugin.ObjectTable.LocalPlayer is { } local && Vector3.Distance(local.Position, actor.Position) <= XagmanOnhTradeStopDistance;

    private enum OnhApproach { Wait, Move, Trade }

    private static OnhApproach GetOnhApproach(double secondsVisible, bool moving, bool coordinates, float distance)
    {
        if (secondsVisible < 5 || (!coordinates && moving)) return OnhApproach.Wait;
        if (distance <= XagmanOnhTradeStopDistance) return OnhApproach.Trade;
        return coordinates ? OnhApproach.Wait : OnhApproach.Move;
    }

    private void DriveXagmanOnhFoFindTony()
    {
        if (!ScanOnhPartners() || Plugin.ObjectTable.LocalPlayer is not { } local) return;
        var candidate = onhSightings.Where(pair => !onhRetiredTonys.Contains(pair.Key))
            .OrderBy(pair => Vector3.DistanceSquared(local.Position, pair.Value.Position)).FirstOrDefault();
        if (candidate.Value == null)
        { StopOnhApproach(); onhEmptyVisitSince = default; return; }
        var actor = FindXagmanOnhPlayer(candidate.Key);
        if (actor == null || actor.EntityId != candidate.Value.EntityId) { StopOnhApproach(); return; }
        if (onhApproachTarget != 0 && onhApproachTarget != actor.EntityId) StopOnhApproach();
        var approach = GetOnhApproach((DateTime.UtcNow - candidate.Value.FirstSeen).TotalSeconds,
            candidate.Value.Moving, xagmanCustomMeetingEnabled, Vector3.Distance(local.Position, actor.Position));
        if (xagmanCustomMeetingEnabled && candidate.Value.StationaryChecks < OnhStationaryChecksRequired)
            approach = OnhApproach.Wait;
        if (approach != OnhApproach.Trade)
        {
            onhEmptyVisitSince = default;
            if (approach == OnhApproach.Wait) StopOnhApproach();
            if (approach == OnhApproach.Move && !IsXagmanMovementActive() && plugin.IpcClient.VnavIsReady())
            {
                onhApproachTarget = actor.EntityId;
                plugin.IpcClient.VnavPathfindAndMoveCloseTo(actor.Position, false, XagmanOnhTradeStopDistance - 1);
            }
            return;
        }
        StopOnhApproach();
        if (IsXagmanMovementActive()) return;
        if (onhPairPartnerEntityId != actor.EntityId) onhEmptyVisitSince = default;
        xagmanOnhEngagedPartner = xagmanActiveTradePartner = candidate.Key;
        onhPairPartnerEntityId = actor.EntityId;
        if (SnapshotXagmanOnhInventory() is not { } inventory) return;
        var rows = XagmanOnhGiveRemaining(inventory);
        if (rows.Count == 0)
        {
            if (onhEmptyVisitSince == default) onhEmptyVisitSince = DateTime.UtcNow;
            if ((DateTime.UtcNow - onhEmptyVisitSince).TotalSeconds >= 15) AdvanceXagmanOnhCharacter(false);
            return;
        }
        onhSession = Guid.NewGuid().ToString("N");
        if (TryStartXagmanOnhSubTask(BuildXagmanOnhDelivery(rows)))
        {
            ShowOnhTradingStatus(candidate.Key);
            SetXagmanOnhPhase(XagmanOnhPhase.FoGiving);
        }
    }
}
