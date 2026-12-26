using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using XASlave.Data;
using XASlave.Localization;
using XASlave.Services;

namespace XASlave.Windows;

public partial class SlaveWindow
{
    private sealed class XagmanRotationRow
    {
        public string Tony { get; init; } = "";
        public int Start { get; init; }
        public int Free { get; set; }
        public long Received { get; set; }
        public string RotationOwner { get; set; } = "";
        public long Gil { get; set; }
        // Scratch state stays local to the simulation, outside the serialized view.
        internal readonly Dictionary<XagmanForecastItemKey, long> Room = new();
        internal readonly Dictionary<XagmanForecastItemKey, long> Stock = new();
    }

    private sealed class XagmanRotationProjection
    {
        public List<XagmanRotationRow> Rows { get; } = new();
        public bool Missing { get; set; }
        public bool Uncertain { get; set; }
        public bool Old { get; set; }
        public bool Concurrent { get; set; }
        public long Units { get; set; }
        public long ExtraSlots { get; set; }
        public int ExtraTonys { get; set; }
        public string FirstOwner { get; set; } = "";
        public string FirstSupplyOwner { get; set; } = "";
        public string FirstAnySupplyOwner { get; set; } = "";
        public string FirstGilOwner { get; set; } = "";
        public long SupplyGap { get; set; }
        public long GilSupplyGap { get; set; }
        public long Used => Rows.Sum(row => (long)row.Start - row.Free);
        public long Spare => Rows.Where(row => row.RotationOwner.Length == 0).Sum(row => (long)row.Free);
    }

    private readonly record struct XagmanVisitItem(string Owner, XagmanForecastItemKey Key, long Give, long Take);

    private static bool MatchesXagmanProjectionRegion(string region, string source)
        => region == "All" || region.Equals(source, StringComparison.OrdinalIgnoreCase);

    private bool ReadXagmanVisits(XagmanTradeCapacityForecast forecast, string region, List<XagmanVisitItem> visits)
    {
        if (forecast.IsTruncated || forecast.VisitPlan is not { Length: >= 2 and <= 12002 } data
            || !data.StartsWith("1;", StringComparison.Ordinal)
            || forecast.SelectedOwnerCount != forecast.SelectedOwnerKeys.Count
            || forecast.KnownOwnerCount != forecast.SelectedOwnerCount
            || forecast.SelectedOwnerCount > XagmanTradeCapacityMaxPublishedOwnerKeys
            || forecast.Items.Count > XagmanTradeCapacityMaxPublishedItemRows) return false;
        var gives = new long[forecast.Items.Count];
        var takes = new long[forecast.Items.Count];
        var previous = -1;
        var seen = new HashSet<(int, int)>();
        foreach (var entry in data[2..].Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var cells = entry.Split(',');
            if (cells.Length != 4 || !int.TryParse(cells[0], out var owner) || owner < 0 || owner < previous
                || owner >= forecast.SelectedOwnerKeys.Count || !int.TryParse(cells[1], out var index)
                || index < 0 || index >= forecast.Items.Count || !seen.Add((owner, index))
                || !long.TryParse(cells[2], out var give) || give is < 0 or > int.MaxValue
                || !long.TryParse(cells[3], out var take) || take is < 0 or > int.MaxValue) return false;
            previous = owner;
            gives[index] += give;
            takes[index] += take;
            var item = forecast.Items[index];
            var name = forecast.SelectedOwnerKeys[owner];
            if (item.ItemId == 0 || string.IsNullOrWhiteSpace(name)
                || !NormalizeXagmanForecastRegion(GetXagmanRegionOfChar(name)).Equals(item.GroupKey, StringComparison.OrdinalIgnoreCase))
                return false;
            if (MatchesXagmanProjectionRegion(region, item.GroupKey))
                visits.Add(new(name, new(item.ItemId, item.IsHq), give, take));
        }
        return forecast.Items.Select((item, i) => gives[i] == (item.RemainingGive ?? item.IncomingToTonyQuantity)
            && takes[i] == (item.RemainingTake ?? item.NeededFromTonyQuantity)).All(matches => matches);
    }

    private static long AllocateXagmanSupply(XagmanRotationRow row, XagmanForecastItemKey key, long need)
    {
        var filled = Math.Min(need, row.Stock[key]);
        row.Stock[key] -= filled;
        if (IsXagmanGilItem(key.ItemId)) row.Gil -= filled;
        return need - filled;
    }

    private static long PlaceXagmanIncoming(XagmanRotationRow row, XagmanForecastItemKey key, long quantity, int stackSize)
    {
        if (IsXagmanGilItem(key.ItemId))
        {
            var accepted = Math.Min(quantity, Math.Max(0L, 999999999L - row.Gil));
            row.Gil += accepted;
            return accepted;
        }
        var room = row.Room.GetValueOrDefault(key);
        if (!IsXagmanElementalCrystalItem(key.ItemId) && quantity > room)
        {
            var slots = (int)Math.Min(row.Free, 1L + (quantity - room - 1L) / stackSize);
            row.Free -= slots;
            room += (long)slots * stackSize;
        }
        var moved = Math.Min(quantity, room);
        row.Room[key] = room - moved;
        row.Received += moved;
        return moved;
    }

    private XagmanRotationProjection ProjectXagmanRotation(XagmanTradeCapacityViewGroup group,
        IReadOnlyList<string> keys, IReadOnlyDictionary<string, XagmanForecastInventorySnapshot> snapshots,
        IReadOnlyList<XagmanTradeCapacityForecast> forecasts, bool priority)
    {
        var plan = new XagmanRotationProjection();
        var visits = new List<XagmanVisitItem>();
        var items = group.Items.ToDictionary(i => new XagmanForecastItemKey(i.ItemId, i.IsHq));
        var sizes = group.Items.ToDictionary(i => new XagmanForecastItemKey(i.ItemId, i.IsHq),
            i => IsXagmanElementalCrystalItem(i.ItemId) ? 9999 : Math.Max(1, i.StackSize));
        foreach (var forecast in forecasts)
        {
            if (!ReadXagmanVisits(forecast, group.GroupKey, visits)) plan.Missing = true;
            plan.Old |= forecast.VisitPlanUncertain;
            plan.Uncertain |= !forecast.SchedulingPoliciesComplete;
        }
        plan.Concurrent = forecasts.Count(f => f.Items.Any(item =>
            MatchesXagmanProjectionRegion(group.GroupKey, item.GroupKey)
            && (item.IncomingToTonyQuantity > 0 || item.NeededFromTonyQuantity > 0 || item.AllAvailableRequestCount > 0))) > 1;
        // Concurrent visits and older snapshots are advisories, not capacity limits.
        plan.Uncertain |= group.GroupKey == "Unknown";
        if (visits.Any(v => !sizes.ContainsKey(v.Key))) plan.Missing = true;
        if (plan.Missing) return plan;
        var reserve = GetXagmanTonyGilMinimum();
        XagmanRotationRow MakeRow(string name, XagmanForecastInventorySnapshot? inventory)
        {
            var free = inventory == null ? 140 : Math.Clamp(inventory.FreeSlots, 0, 140);
            var row = new XagmanRotationRow { Tony = name, Start = free, Free = free,
                Gil = inventory?.Gil ?? 0 };
            foreach (var (key, size) in sizes)
            {
                row.Room[key] = inventory?.GetPartialStackHeadroom(key, size)
                    ?? (IsXagmanElementalCrystalItem(key.ItemId) ? 9999L : 0L);
                row.Stock[key] = IsXagmanGilItem(key.ItemId) ? Math.Max(0L, row.Gil - reserve) : inventory?.GetQuantity(key) ?? 0;
            }
            return row;
        }
        foreach (var key in keys)
        {
            if (!snapshots.TryGetValue(key, out var inventory) || !inventory.IsKnown) plan.Missing = true;
            else plan.Old |= inventory.OlderSnapshot;
            if (inventory != null) plan.Rows.Add(MakeRow(key, inventory));
        }
        if (plan.Missing) return plan;
        int current = 0;
        XagmanRotationRow? extra = null;
        // A new owner cannot start a bag collection on a Tony already retired at zero slots.
        // Within a visit the active receiver can still finish compatible partial stacks.
        void Supply(XagmanVisitItem demand, int first)
        {
            var need = demand.Take;
            for (var i = first; i < plan.Rows.Count && need > 0; i++)
            {
                need = AllocateXagmanSupply(plan.Rows[i], demand.Key, need);
            }
            if (need == 0) return;
            if (plan.FirstAnySupplyOwner.Length == 0) plan.FirstAnySupplyOwner = demand.Owner;
            if (IsXagmanGilItem(demand.Key.ItemId))
            {
                plan.GilSupplyGap += need;
                if (plan.FirstGilOwner.Length == 0) plan.FirstGilOwner = demand.Owner;
            }
            else
            {
                plan.SupplyGap += need;
                if (plan.FirstSupplyOwner.Length == 0) plan.FirstSupplyOwner = demand.Owner;
            }
        }
        foreach (var visit in visits.GroupBy(v => v.Owner, StringComparer.OrdinalIgnoreCase))
        {
            if (visit.Any(v => v.Give > 0 && !IsXagmanGilItem(v.Key.ItemId) && !IsXagmanElementalCrystalItem(v.Key.ItemId)))
            {
                while (current < plan.Rows.Count && plan.Rows[current].Free == 0)
                    plan.Rows[current++].RotationOwner = visit.Key;
                if (extra?.Free == 0) extra = null;
            }
            foreach (var item in visit.Where(x => x.Give > 0))
            {
                var left = item.Give;
                if (!IsXagmanGilItem(item.Key.ItemId)) plan.Units += left;
                while (left > 0)
                {
                    var overflow = current >= plan.Rows.Count;
                    if (overflow && extra == null)
                    {
                        if (plan.FirstOwner.Length == 0) plan.FirstOwner = item.Owner;
                        // Bound hypothetical work even for corrupt or impractically large inputs.
                        if (plan.ExtraTonys >= 512) { plan.Missing = true; return plan; }
                        extra = MakeRow("", null);
                        plan.ExtraTonys++;
                    }
                    var row = overflow ? extra! : plan.Rows[current];
                    var before = row.Free;
                    var moved = PlaceXagmanIncoming(row, item.Key, left, sizes[item.Key]);
                    items[item.Key].RequiredCollectionSlots += before - row.Free;
                    if (overflow) plan.ExtraSlots += before - row.Free;
                    if (priority && !overflow)
                        row.Stock[item.Key] = IsXagmanGilItem(item.Key.ItemId)
                            ? Math.Max(0L, row.Gil - reserve) : row.Stock[item.Key] + moved;
                    left -= moved;
                    if (left == 0) break;
                    row.RotationOwner = item.Owner;
                    if (overflow) extra = null;
                    else current++;
                }
            }
            if (!priority)
                foreach (var demand in visit.Where(v => v.Take > 0)) Supply(demand, current);
        }
        // In collection-first runs suppliers become eligible again for restock. The frozen
        // projection includes stock on retired collectors. Never add their receipts twice.
        if (priority)
        {
            var baseline = xagmanPriorityTradeCapacityBaseline?.Groups.FirstOrDefault(g => g.GroupKey == group.GroupKey);
            if (baseline != null)
            {
                plan.Old |= baseline.Rotation.Old;
                plan.Concurrent |= baseline.Rotation.Concurrent;
                plan.Uncertain |= baseline.Rotation.Missing || baseline.Rotation.Uncertain;
                plan.SupplyGap = baseline.Rotation.SupplyGap;
                plan.GilSupplyGap = baseline.Rotation.GilSupplyGap;
                plan.FirstSupplyOwner = baseline.Rotation.FirstSupplyOwner;
                plan.FirstAnySupplyOwner = baseline.Rotation.FirstAnySupplyOwner;
                plan.FirstGilOwner = baseline.Rotation.FirstGilOwner;
            }
            else foreach (var demand in visits.Where(v => v.Take > 0)) Supply(demand, 0);
        }
        if (!priority && visits.Any(v => v.Take > 0) && visits.Any(v => v.Give > 0))
            plan.Uncertain = true;
        return plan;
    }

    private enum RotationSignal { Ready, Tight, Uncertain, Waiting, Short }

    private RotationSignal RotationStatus(XagmanTradeCapacityView view, XagmanTradeCapacityViewGroup group, bool supply)
    {
        var plan = group.Rotation;
        var missing = plan.Missing || view.MissingForecastPeerCount > 0 || view.StaleForecastPeerCount > 0
            || view.StalePresencePeerCount > 0 || view.TruncatedForecastPeerCount > 0
            || group.UnknownTonyCount > 0 || group.UnknownOwnerCount > 0 || view.UnknownOwnerCount > 0;
        if (missing) return RotationSignal.Waiting;
        if (view.DuplicateOwnerKeys.Count != 0) return RotationSignal.Uncertain;

        if (supply)
        {
            var ignoreGil = plugin.Configuration.XagmanIgnoreGilShortfalls;
            if (plan.SupplyGap > 0 || (!ignoreGil && plan.GilSupplyGap > 0)) return RotationSignal.Short;
            var open = group.Items.Any(item => item.AllAvailableRequestCount > 0 && !(ignoreGil && IsXagmanGilItem(item.ItemId)));
            return open || plan.Uncertain ? RotationSignal.Uncertain : RotationSignal.Ready;
        }

        if (plan.ExtraTonys > 0) return RotationSignal.Short;
        if (plan.Spare < 5) return RotationSignal.Tight;
        return plan.Uncertain ? RotationSignal.Uncertain : RotationSignal.Ready;
    }

    private RotationSignal OverallRotationStatus(XagmanTradeCapacityView view)
        => view.Groups.SelectMany(g => new[] { RotationStatus(view, g, false), RotationStatus(view, g, true) })
            .DefaultIfEmpty(RotationSignal.Waiting).Max();

    private static Vector4 RotationColor(RotationSignal signal) => signal switch
    {
        RotationSignal.Ready => new(0.4f, 1f, 0.4f, 1f),
        RotationSignal.Short => new(1f, 0.4f, 0.4f, 1f),
        RotationSignal.Tight or RotationSignal.Uncertain => new(1f, 0.8f, 0.3f, 1f),
        _ => new(0.65f, 0.65f, 0.65f, 1f),
    };

    private static string RotationLabel(RotationSignal signal) => signal switch
    {
        RotationSignal.Ready => UiLocale.Get("S211FA4C5D75B8418"),
        RotationSignal.Short => UiLocale.Get("SCA57F7A4DA7EC5D2"),
        RotationSignal.Tight => UiLocale.Get("SCE0CC8415D939A3A"),
        RotationSignal.Uncertain => UiLocale.Get("S6B95CAB318B4C9AB"),
        _ => UiLocale.Get("SF5E39F01AEF1AA42"),
    };

    private void DrawXagmanProjectionStatus(XagmanTradeCapacityView view)
    {
        var status = OverallRotationStatus(view);
        ImGui.TextColored(RotationColor(status), $"{UiLocale.Get("SF15497F3FC358CF9")} - {RotationLabel(status)}");
    }

    private void DrawXagmanTonyLastLogin(string tony, DateTime nowUtc)
    {
        if (!TryGetXagmanForecastCharacterInfo(tony, out var info) || info.LastLoggedIn == DateTime.MinValue)
        {
            ImGui.TextDisabled(UiLocale.Get("S3973E022E93220F9"));
            return;
        }

        var age = nowUtc - info.LastLoggedIn;
        var days = Math.Max(0, age.Days);
        var label = days == 1 ? UiLocale.Get("SFA665D95D29E83BC") : UiLocale.FormatKey("SAF78BEB0F18B8974", days);
        if (age.TotalDays > 45.0)
            ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), label);
        else
            ImGui.TextUnformatted(label);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiLocale.FormatKey("S4F55E7F945A50D21", info.LastLoggedIn.ToLocalTime()));
    }

    private void DrawXagmanRotation(XagmanTradeCapacityView view, XagmanTradeCapacityViewGroup group)
    {
        var plan = group.Rotation;
        var collection = RotationStatus(view, group, false);
        var supply = RotationStatus(view, group, true);
        ImGui.TextColored(RotationColor(collection), $"{UiLocale.Get("S7B790708FF1B1713")} - {RotationLabel(collection)}");
        ImGui.SameLine();
        ImGui.TextColored(RotationColor(supply), $"{UiLocale.Get("SBF428D3FF5C6E4DE")} - {RotationLabel(supply)}");
        if (collection == RotationSignal.Waiting) return;
        if (plan.Old) ImGui.TextDisabled(UiLocale.Get("SD3639B78228B4B6C"));
        if (plan.Concurrent) ImGui.TextDisabled(UiLocale.Get("S813564C8AC24426E"));
        ImGui.TextWrapped($"{UiLocale.Get("S7B790708FF1B1713")} {plan.Units:N0}   {UiLocale.Get("S87ED6E6AB08EB1C7")} {plan.Used:N0}/{group.KnownFreeSlots:N0}   {UiLocale.Get("SA3C6DCDA40FB34A8")} {plan.Spare:N0}");
        var mask = IsCharacterListAnonymizationEnabled();
        if (plan.FirstOwner.Length > 0)
        {
            ImGui.TextColored(RotationColor(collection), $"{UiLocale.Get("S37DF5E776DB7ECA8")} - {GetDisplayCharacterKey(plan.FirstOwner, mask)}");
            ImGui.TextWrapped($"{UiLocale.Get("SBDB6A81178FD8D09")} {plan.ExtraSlots:N0}   {UiLocale.Get("SD468D67F24787B47")} {plan.ExtraTonys}");
        }
        var supplyOwner = plugin.Configuration.XagmanIgnoreGilShortfalls ? plan.FirstSupplyOwner : plan.FirstAnySupplyOwner;
        if (supplyOwner.Length > 0)
            ImGui.TextColored(RotationColor(supply), $"{UiLocale.Get("SBF428D3FF5C6E4DE")} - {UiLocale.Get("S37DF5E776DB7ECA8")} - {GetDisplayCharacterKey(supplyOwner, mask)}");
        using var table = ImRaii.Table($"XagmanRotation##{group.GroupKey}", 8,
            ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY,
            ScaledVector(0f, Math.Clamp((plan.Rows.Count + 1) * 25f + 20f, 75f, 260f)));
        if (!table) return;
        UiNative.TableSetupColumn(UiLocale.Native("SC5A8D95238CD3EE8"), ImGuiTableColumnFlags.WidthFixed, Scale(190f));
        UiNative.TableSetupColumn(UiLocale.Native("S497351C18DB9E57E"), ImGuiTableColumnFlags.WidthFixed, Scale(120f));
        UiNative.TableSetupColumn(UiLocale.Native("S145067574B593EB0"), ImGuiTableColumnFlags.WidthFixed, Scale(90f));
        UiNative.TableSetupColumn(UiLocale.Native("S87ED6E6AB08EB1C7"), ImGuiTableColumnFlags.WidthFixed, Scale(90f));
        UiNative.TableSetupColumn(UiLocale.Native("SA3C6DCDA40FB34A8"), ImGuiTableColumnFlags.WidthFixed, Scale(90f));
        UiNative.TableSetupColumn(UiLocale.Native("S10A97F1872AEB755"), ImGuiTableColumnFlags.WidthFixed, Scale(120f));
        UiNative.TableSetupColumn(UiLocale.Native("S5185BC2896848871"), ImGuiTableColumnFlags.WidthFixed, Scale(200f));
        UiNative.TableSetupColumn(UiLocale.Native("S920E413C7D411B61"), ImGuiTableColumnFlags.WidthFixed, Scale(150f));
        UiNative.TableHeadersRow();
        var nowUtc = DateTime.UtcNow;
        foreach (var row in plan.Rows)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(GetDisplayCharacterKey(row.Tony, mask));
            ImGui.TableNextColumn();
            DrawXagmanTonyLastLogin(row.Tony, nowUtc);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.Start.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted((row.Start - row.Free).ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.Free.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.Received.ToString("N0", CultureInfo.InvariantCulture));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.RotationOwner.Length == 0 ? "-" : GetDisplayCharacterKey(row.RotationOwner, mask));
            ImGui.TableNextColumn();
            if (row == plan.Rows.Last() && plan.ExtraTonys > 0)
                ImGui.TextColored(RotationColor(collection), RotationLabel(collection));
            else if (row.Free == 0 || row.RotationOwner.Length > 0)
                ImGui.TextColored(RotationColor(RotationSignal.Tight), UiLocale.Get("S599F6FCA8915CB35"));
            else if (row.Free < 5)
                ImGui.TextColored(RotationColor(RotationSignal.Tight), RotationLabel(RotationSignal.Tight));
            else
                ImGui.TextColored(RotationColor(RotationSignal.Ready),
                    row.Received == 0 ? UiLocale.Get("SE674447337E83C13") : RotationLabel(RotationSignal.Ready));
        }
    }

    private string? xagmanInitialProjection;
    private bool xagmanProjectionRun;
    private int xagmanProjectionOwnerTotal;
    private int xagmanProjectionCompleted;
    private string? xagmanLatestProjection;

    private void BeginXagmanProjectionLog()
    {
        xagmanInitialProjection = xagmanLatestProjection = null;
        xagmanProjectionRun = !plugin.Configuration.XagmanOutsideNetworkHelper;
        xagmanProjectionOwnerTotal = xagmanProjectionCompleted = 0;
        if (!xagmanProjectionRun) return;
        if (xagmanTradeCapacityView is { } view && IsXagmanTradeCapacityViewCurrent(DateTime.UtcNow))
            LogXagmanProjection(view);
        else plugin.TaskRunner.AddLog("Xagman: starting forecast unavailable. Waiting for current peer and inventory data.");
        InvalidateXagmanTradeCapacityForecast();
    }

    private void LogXagmanProjection(XagmanTradeCapacityView view)
    {
        if (!xagmanProjectionRun) return;
        if (xagmanRunning)
        {
            var progress = GetXagmanOwnerProgressSnapshot(enabledOnly: false);
            xagmanProjectionCompleted = Math.Max(xagmanProjectionCompleted, progress.Completed);
        }
        xagmanProjectionOwnerTotal = Math.Max(xagmanProjectionOwnerTotal, view.SelectedOwnerCount);
        var summary = $"{OverallRotationStatus(view)} owners={view.SelectedOwnerCount} Tonys={view.SelectedTonyCount} " +
            string.Join(" | ", view.Groups.Select(g =>
                $"{g.GroupKey} collection={RotationStatus(view, g, false)} supply={RotationStatus(view, g, true)} items={g.Rotation.Units} slots={g.Rotation.Used}/{g.KnownFreeSlots} spare={g.Rotation.Spare} shortage={g.Rotation.ExtraSlots} extraTonys={g.Rotation.ExtraTonys} first={g.Rotation.FirstOwner} old={g.Rotation.Old} supplyGap={g.Rotation.SupplyGap} gilGap={g.Rotation.GilSupplyGap} firstSupply={g.Rotation.FirstSupplyOwner} firstGil={g.Rotation.FirstGilOwner} " +
                "TonySlots=[" + string.Join(", ", g.Rotation.Rows.Select(row => $"{row.Tony} {row.Start}->{row.Free} rotateAt={row.RotationOwner}")) + "]"));
        if (summary == xagmanLatestProjection) return;
        plugin.TaskRunner.AddLog($"Xagman: {(xagmanInitialProjection == null ? "initial" : "revised")} forecast {summary}");
        if (OverallRotationStatus(view) != RotationSignal.Waiting) xagmanInitialProjection ??= summary;
        xagmanLatestProjection = summary;
    }

    private void EndXagmanProjectionLog(string outcome)
    {
        if (!xagmanProjectionRun) return;
        xagmanProjectionRun = false;
        var progress = GetXagmanOwnerProgressSnapshot(enabledOnly: false);
        xagmanProjectionCompleted = Math.Max(xagmanProjectionCompleted, progress.Completed);
        plugin.TaskRunner.AddLog($"Xagman: forecast outcome={outcome}, Tony turns={xagmanTonyCompletedCharacters}, last reported owners={xagmanProjectionCompleted}/{xagmanProjectionOwnerTotal}, initial={xagmanInitialProjection ?? "unavailable"}, last={xagmanLatestProjection}");
        xagmanInitialProjection = xagmanLatestProjection = null;
    }
}
