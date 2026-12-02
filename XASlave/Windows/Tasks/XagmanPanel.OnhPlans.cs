using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Dalamud.Bindings.ImGui;
using XASlave.Data;
using XASlave.Localization;
using XASlave.Services;

namespace XASlave.Windows;

public partial class SlaveWindow
{
    private readonly Dictionary<string, List<(uint Id, int Quantity)>> onhPendingNeeds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (List<OnhGoal> Goals, int GilAdjustment, bool Collected)> onhOwnerVisits = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> onhAttemptedSuppliers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> onhFinishedPartners = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> onhShortPartners = new(StringComparer.OrdinalIgnoreCase);
    private XagmanRole? onhLastRole;
    private readonly HashSet<string> onhLocalFinished = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Owner, string Partner, uint Item, long Quantity, string StatusKey)> onhForecastRows = new();
    private Dictionary<string, XagmanForecastInventorySnapshot> onhTonySnapshots = new(StringComparer.OrdinalIgnoreCase);
    private List<(uint Id, int Quantity)>? onhPairPlan;
    private List<XagmanOnhOwnerPlan>? onhRunPlans;
    private bool onhForecastLoaded;
    private string onhGoodbye = "complete";
    private string onhConfirmedPlan = string.Empty;
    private readonly Dictionary<uint, int> onhSupplyStart = new();
    private readonly HashSet<string> onhExhaustedCollectors = new(StringComparer.OrdinalIgnoreCase);
    private string onhResumeCollector = string.Empty;
    private bool onhDeferOwner;
    private bool onhScheduledRelog;

    private static bool IsValidOnhOwnerPlan(XagmanOnhOwnerPlan? plan)
        => plan != null && IsXagmanOnhFullKey(plan.Character) && plan.Rules is { Count: <= 256 }
            && plan.Holdings != null && plan.Holdings.Values.All(v => v >= 0)
            && plan.Rules.All(r => r != null && Enum.IsDefined(r.Mode) && Enum.IsDefined(r.SelectorKind)
                && Enum.IsDefined(r.Applicability) && r.Quantity >= 0
                && (r.SelectorKind != XagmanItemSelectorKind.ExactItem || r.ItemId is > 0 and < 1_000_000));

    private Dictionary<string, XagmanForecastInventorySnapshot> CaptureOnhSnapshots(List<string> names, IEnumerable<XagmanItemEntry> rules)
    {
        ClearXagmanTradeCapacityInventorySearchCache();
        var definitions = BuildXagmanForecastItemDefinitions(rules);
        var budget = xagmanTradeCapacityQueryBudget;
        try
        {
            xagmanTradeCapacityQueryBudget = definitions.Count;
            return BuildXagmanForecastInventorySnapshots(names, definitions);
        }
        finally { xagmanTradeCapacityQueryBudget = budget; }
    }

    private List<XagmanOnhOwnerPlan> BuildOnhOwnerPlans(List<string> names)
    {
        var items = plugin.Configuration.XagmanItems;
        var snapshots = CaptureOnhSnapshots(names, items);
        var plans = new List<XagmanOnhOwnerPlan>();
        foreach (var name in names)
        {
            var rules = ResolveXagmanItemsForOwner(items, name, out var unknown);
            var plan = new XagmanOnhOwnerPlan
            {
                Character = name, Rules = rules, UnknownApplicability = unknown,
                CollectionFirst = plugin.Configuration.XagmanPrioritizeCharactersGivingItemsFirst && HasXagmanConditionalItemPolicies(items),
            };
            if (snapshots.TryGetValue(name, out var stock) && stock.IsKnown)
            {
                plan.ObservedUtc = IsXagmanCurrentLocalCharacter(name) ? DateTime.UtcNow :
                    TryGetXagmanForecastCharacterInfo(name, out var info) ? info.XaDatabaseSnapshotUpdatedUtc : DateTime.MinValue;
                foreach (var r in rules.Where(r => r.SelectorKind == XagmanItemSelectorKind.ExactItem))
                    plan.Holdings[r.ItemId + (r.IsHq ? 1_000_000u : 0)] = (int)Math.Min(int.MaxValue,
                        r.ItemId == 1 ? stock.Gil : stock.GetQuantity(new(r.ItemId, r.IsHq)));
            }
            plans.Add(plan);
        }
        return plans;
    }

    private static List<(uint Id, int Quantity)>? ImportedOnhNeeds(XagmanOnhOwnerPlan plan)
    {
        if (plan.UnknownApplicability || plan.Rules.Any(r => r.SelectorKind != XagmanItemSelectorKind.ExactItem)) return null;
        var rows = new List<(uint Id, int Quantity)>();
        foreach (var r in plan.Rules)
        {
            if (r.Mode == XagmanItemMode.Give) continue;
            uint id = r.ItemId + (r.IsHq ? 1_000_000u : 0);
            var qty = r.Quantity;
            if (r.Mode != XagmanItemMode.Take)
            {
                if (!plan.Holdings.TryGetValue(id, out var held)) return null;
                qty = Math.Max(0, qty - held);
            }
            if (qty > 0 || r.Mode == XagmanItemMode.Take) rows.Add((id, qty));
        }
        return rows.Count <= OnhMaxRequestItems && rows.Select(r => r.Id).Distinct().Count() == rows.Count ? rows : null;
    }

    private static string OnhNeedSignature(List<(uint Id, int Quantity)> rows)
    {
        var text = string.Join(",", rows.OrderBy(r => r.Id).Select(r => FormattableString.Invariant($"{r.Id}:{r.Quantity}")));
        return Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(text)))[..16];
    }

    private string GetOnhSupplyOffer(List<(uint Id, int Quantity)> rows)
    {
        var amounts = new List<string>();
        bool all = true;
        foreach (var row in rows)
        {
            var item = new XagmanItemEntry { ItemId = row.Id % 1_000_000, IsHq = row.Id >= 1_000_000 };
            if (!TryReadXagmanGiveQuantity(item, out var stock)) return "unknown";
            if (row.Id == 1) stock = SpendableOnhGil(stock);
            var quantity = row.Quantity == 0 ? stock : Math.Min(row.Quantity, stock);
            if (row.Quantity == 0 || quantity < row.Quantity)
            {
                all = false;
                amounts.Add(FormattableString.Invariant($"{row.Id}:{quantity}"));
            }
        }
        if (all) return "all";
        var detail = string.Join(",", amounts);
        return detail.Length <= 100 ? detail : "partial";
    }

    private sealed class OnhRegionSlotForecast
    {
        public List<string> Receivers = new();
        public long? InitialSlots;
        public long? RemainingSlots;
        public Dictionary<uint, long> OverflowRoom { get; } = new();
        public List<(string Owner, long? Units, long? NewSlots, long? Remaining, long? GilNeeded)> Visits { get; } = new();
    }

    private readonly Dictionary<string, OnhRegionSlotForecast> onhRegionSlots = new();
    private List<string> onhForecastTonys = new();
    private List<string> onhForecastOwners = new();
    private bool onhForecastRegionalMatching;

    private void RefreshOnhSupplyForecast()
    {
        onhForecastLoaded = true;
        var cfg = plugin.Configuration;
        var tonys = GetXagmanOnhSelectedOwnCharacterNames(cfg);
        onhForecastTonys = tonys;
        onhForecastOwners = cfg.XagmanOnhFriendFoCharacters.ToList();
        onhForecastRegionalMatching = cfg.XagmanServerMatchingEnabled;
        var imported = onhRunPlans ?? cfg.XagmanOnhOwnerPlans;
        var plans = onhForecastOwners.Select(owner => imported.FirstOrDefault(p => IsValidOnhOwnerPlan(p)
            && owner.Equals(p.Character, StringComparison.OrdinalIgnoreCase)) ?? new XagmanOnhOwnerPlan
            { Character = owner, UnknownApplicability = true }).ToList();
        onhTonySnapshots = CaptureOnhSnapshots(tonys, plans.SelectMany(p => p.Rules));
        onhForecastRows.Clear();
        var allocated = new Dictionary<(string, uint), long>();
        var incoming = new Dictionary<(string, uint), long>();
        var collectionFirst = plans.Count > 0 && plans.All(p => p.CollectionFirst);
        var freeSlots = onhTonySnapshots.ToDictionary(p => p.Key, p => p.Value.FreeSlots, StringComparer.OrdinalIgnoreCase);
        var stackRoom = tonys.ToDictionary(t => t, t => new Dictionary<uint, long>(), StringComparer.OrdinalIgnoreCase);
        var gilRoom = onhTonySnapshots.ToDictionary(p => p.Key, p => Math.Max(0L, XagmanWalletLimit - p.Value.Gil), StringComparer.OrdinalIgnoreCase);
        onhRegionSlots.Clear();
        void AllocateCollection(XagmanOnhOwnerPlan plan)
        {
            var region = cfg.XagmanServerMatchingEnabled ? GetXagmanRegionOfChar(plan.Character) : string.Empty;
            var receivers = tonys.Where(t => !cfg.XagmanServerMatchingEnabled || GetXagmanRegionOfChar(t) == region).ToList();
            if (!onhRegionSlots.TryGetValue(region, out var projection))
            {
                long? initial = receivers.All(t => onhTonySnapshots[t].IsKnown)
                    ? receivers.Sum(t => (long)onhTonySnapshots[t].FreeSlots) : null;
                onhRegionSlots[region] = projection = new() { Receivers = receivers, InitialSlots = initial, RemainingSlots = initial };
            }
            long newSlots = 0, units = 0;
            var known = !plan.UnknownApplicability && !plan.Rules.Any(r => r.SelectorKind != XagmanItemSelectorKind.ExactItem
                && r.Mode is XagmanItemMode.Give or XagmanItemMode.Balance);
            foreach (var rule in plan.Rules.Where(r => r.SelectorKind == XagmanItemSelectorKind.ExactItem
                && r.Mode is XagmanItemMode.Give or XagmanItemMode.Balance))
            {
                var id = rule.ItemId + (rule.IsHq ? 1_000_000u : 0);
                if (!plan.Holdings.TryGetValue(id, out var held))
                {
                    if (id != 1 && !XagmanTradeBatchPlanner.IsCrystal(id)) known = false;
                    onhForecastRows.Add((plan.Character, "", id, 0, "SB764CDC0EAB71374"));
                    continue;
                }
                var give = rule.Mode == XagmanItemMode.Balance ? Math.Max(0, held - rule.Quantity)
                    : rule.Quantity == 0 ? held : Math.Min(held, rule.Quantity);
                if (id == 1) give = Math.Min(give, Math.Max(0, held - 2));
                var stackSize = Math.Max(1, GetXagmanForecastStackSize(rule.ItemId));
                var bagItem = id != 1 && !XagmanTradeBatchPlanner.IsCrystal(id);
                if (bagItem) units += give;
                bool unknownCapacity = false;
                foreach (var tony in receivers)
                {
                    if (give == 0) break;
                    if (!onhTonySnapshots[tony].IsKnown) { unknownCapacity = true; continue; }
                    if (bagItem && !stackRoom[tony].ContainsKey(id))
                        stackRoom[tony][id] = onhTonySnapshots[tony].GetPartialStackHeadroom(new(rule.ItemId, rule.IsHq), stackSize);
                    var room = id == 1 ? gilRoom[tony] : XagmanTradeBatchPlanner.IsCrystal(id)
                        ? Math.Max(0, 9999 - onhTonySnapshots[tony].GetQuantity(new(id, false))
                            - onhForecastRows.Where(row => row.Partner == tony && row.Item == id && row.StatusKey == "S08A0C33F913A1237").Sum(row => row.Quantity))
                        : stackRoom[tony][id] + (long)freeSlots[tony] * stackSize;
                    var count = (int)Math.Min(give, room);
                    if (count <= 0) continue;
                    onhForecastRows.Add((plan.Character, tony, id, count, "S08A0C33F913A1237"));
                    incoming[(tony, id)] = incoming.GetValueOrDefault((tony, id)) + count;
                    if (id == 1) gilRoom[tony] -= count;
                    else if (bagItem)
                    {
                        var opened = AddOnhForecastStack(stackRoom[tony], id, count, stackSize);
                        freeSlots[tony] -= (int)opened;
                        newSlots += opened;
                    }
                    give -= count;
                }
                if (give > 0)
                {
                    onhForecastRows.Add((plan.Character, "", id, give, unknownCapacity ? "SB764CDC0EAB71374" : "S91A7AE692DB73732"));
                    if (bagItem) newSlots += AddOnhForecastStack(projection.OverflowRoom, id, give, stackSize);
                }
            }
            long? needed = known && projection.InitialSlots.HasValue ? newSlots : null;
            projection.RemainingSlots -= needed;
            var needs = ImportedOnhNeeds(plan);
            var gil = needs?.Where(r => r.Id == 1).ToList();
            long? gilNeeded = gil == null || gil.Any(r => r.Quantity == 0) ? null : gil.Sum(r => (long)r.Quantity);
            projection.Visits.Add((plan.Character, known ? units : null, needed, projection.RemainingSlots, gilNeeded));
        }
        if (collectionFirst)
            foreach (var plan in plans) AllocateCollection(plan);
        foreach (var plan in plans)
        {
            if (!collectionFirst) AllocateCollection(plan);
            var needs = ImportedOnhNeeds(plan);
            if (plan.Rules.Any(r => r.SelectorKind != XagmanItemSelectorKind.ExactItem))
            {
                onhForecastRows.Add((plan.Character, "", 0, 0, "S3168A58264B0E7E8"));
                continue;
            }
            if (needs == null)
            {
                onhForecastRows.Add((plan.Character, "", 0, 0, "SB764CDC0EAB71374"));
                continue;
            }
            foreach (var row in needs)
            {
                long remaining = row.Quantity;
                bool unknown = false;
                foreach (var tony in tonys.Where(t => !cfg.XagmanServerMatchingEnabled || GetXagmanRegionOfChar(t) == GetXagmanRegionOfChar(plan.Character)))
                {
                    if (!onhTonySnapshots.TryGetValue(tony, out var stock) || !stock.IsKnown) { unknown = true; continue; }
                    var key = (tony, row.Id);
                    var received = incoming.GetValueOrDefault(key);
                    var available = row.Id == 1 ? Math.Max(0, stock.Gil + received - OnhGilFloor) :
                        stock.GetQuantity(new(row.Id % 1_000_000, row.Id >= 1_000_000)) + received;
                    available -= allocated.GetValueOrDefault(key);
                    var offer = Math.Max(0, row.Quantity == 0 ? available : Math.Min(available, remaining));
                    if (offer == 0) continue;
                    allocated[key] = allocated.GetValueOrDefault(key) + offer;
                    onhForecastRows.Add((plan.Character, tony, row.Id, offer, "SDDD9818ABACFDE7A"));
                    remaining -= offer;
                    if (row.Quantity > 0 && remaining == 0) break;
                }
                if (remaining > 0 || (unknown && row.Quantity == 0))
                    onhForecastRows.Add((plan.Character, "", row.Id, Math.Max(remaining, 0), unknown ? "SB764CDC0EAB71374" : "S91A7AE692DB73732"));
            }
        }

    }

    private void DrawOnhLocalQueue(Configuration cfg)
    {
        ImGui.TextUnformatted(UiLocale.Get(cfg.XagmanRole == XagmanRole.FranchiseOwner ? "SF2913870F9E2B4AE" : "SC5A8D95238CD3EE8"));
        var roster = xagmanRunning ? xagmanOnhRunList : GetXagmanOnhSelectedOwnCharacterNames(cfg);
        var showResults = cfg.XagmanRole == onhLastRole;
        var failed = plugin.TaskRunner.FailedCharacters;
        var shortOwners = plugin.TaskRunner.IncompleteCharacters;
        var next = roster.FirstOrDefault(k => k != xagmanActiveCharacter && !onhLocalFinished.Contains(k));
        if (onhScheduledRelog) next = onhNextCharacter;
        foreach (var key in roster.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var status = showResults && failed.Contains(key) ? "S031A8F0F659DF890" :
                showResults && shortOwners.Contains(key) ? "S91A7AE692DB73732" : showResults && onhLocalFinished.Contains(key) ? "S22A970D2E5B1CC23" :
                xagmanRunning && key == xagmanActiveCharacter ? "S92340695899BD2D8" :
                onhOwnerVisits.ContainsKey(key) ? "SA4D50FB854036548" : key == next ? "S1FF57A29D7C9D11B" : "S331551B0DE4157C9";
            ImGui.TextUnformatted($"{key}   {UiLocale.Get(status)}");
            DrawOnhRemaining(key);
        }
        ImGui.Separator();
    }

    private void DrawOnhRemaining(string key)
    {
        if (onhSkippedGil.TryGetValue(key, out var shortage))
            ImGui.TextUnformatted($"{UiLocale.Get("S1C41C2A178AA300D")}   {UiLocale.Get("S91A7AE692DB73732")}   {(shortage == 0 ? UiLocale.Get("S680FF55706A1AB03") : shortage.ToString("N0"))}");
        if (!onhPendingNeeds.TryGetValue(key, out var rows)) return;
        foreach (var row in rows)
        {
            var quantity = row.Quantity == 0 ? UiLocale.Get("S680FF55706A1AB03") : row.Quantity.ToString();
            ImGui.TextUnformatted($"  #{row.Id} x {quantity}");
        }
    }

    private void DrawOnhForecast(Configuration cfg)
    {
        if (cfg.XagmanRole == XagmanRole.FranchiseOwner) { DrawOnhOwnerGilForecast(cfg); return; }
        if (!ImGui.CollapsingHeader(UiLocale.Get("SCB92B0E791095341") + "##onhPlan")) return;
        var selected = GetXagmanOnhSelectedOwnCharacterNames(cfg);
        if (ImGui.Button(UiLocale.Get("S0E91610117029A62") + "##onhForecast") || !onhForecastLoaded
            || !selected.SequenceEqual(onhForecastTonys, StringComparer.OrdinalIgnoreCase)
            || !cfg.XagmanOnhFriendFoCharacters.SequenceEqual(onhForecastOwners, StringComparer.OrdinalIgnoreCase)
            || cfg.XagmanServerMatchingEnabled != onhForecastRegionalMatching)
            RefreshOnhSupplyForecast();
        var shortOnSlots = onhRegionSlots.Values.Any(group => group.Visits.Any(visit => visit.Remaining < 0));
        if (shortOnSlots || !selected.SequenceEqual(cfg.XagmanOnhLastExportedTonys, StringComparer.OrdinalIgnoreCase))
            ImGui.TextWrapped(UiLocale.Get("S5DF890AA4BBADF4F"));
        else if (selected.Count > 0)
            ImGui.TextDisabled(UiLocale.Get("S7D29633825186C70"));
        foreach (var (region, projection) in onhRegionSlots)
        {
            if (region.Length > 0) ImGui.TextUnformatted(region);
            if (projection.Receivers.Count > 0)
                ImGui.TextWrapped(string.Join(", ", projection.Receivers));
            var remaining = projection.RemainingSlots;
            var deficit = projection.Visits.Where(v => v.Remaining < 0).Select(v => v.Remaining).LastOrDefault();
            if (deficit < 0)
                ImGui.TextColored(new Vector4(1f, .45f, .35f, 1f), UiLocale.FormatKey("SCCA0017470F5C1EB", OnhNumber(deficit)));
            else DrawOnhFit(remaining, 0, false);
            ImGui.SameLine();
            ImGui.TextUnformatted(UiLocale.FormatKey("SAA0E972FF9AAD6ED",
                OnhNumber(projection.InitialSlots - remaining), OnhNumber(projection.InitialSlots)));
            using var visits = ImRaii.Table("##onhTonyVisits" + region, 6, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable);
            if (!visits) continue;
            OnhForecastHeaders("S4B1B8AA3608A26DA", "S37BAC4952BECF21A", "S82E8C6DDC68951B0", "SA3C6DCDA40FB34A8", "S9C1E28BBFC43E7DE", "SD88A381E9CB39AA3");
            foreach (var visit in projection.Visits)
                DrawOnhTonyForecastRow(visit.Owner, visit.Units, visit.NewSlots, visit.Remaining, visit.GilNeeded);
            DrawOnhTonyForecastRow(UiLocale.Get("SC9B3C38247F744E1"),
                projection.Visits.All(v => v.Units.HasValue) ? projection.Visits.Sum(v => v.Units) : null,
                projection.InitialSlots - remaining, remaining,
                projection.Visits.All(v => v.GilNeeded.HasValue) ? projection.Visits.Sum(v => v.GilNeeded) : null);
        }
        if (!ImGui.TreeNode(UiLocale.Get("S652BCC3A47842889") + "##onhAllocationDetails")) return;
        DrawOnhAllocationDetails(cfg);
        ImGui.TreePop();
    }

    private static void DrawOnhTonyForecastRow(string owner, long? count, long? slots, long? remaining, long? gil)
    {
        OnhForecastCell(owner);
        OnhForecastCell(OnhNumber(count));
        OnhForecastCell(OnhNumber(slots));
        ImGui.TableNextColumn();
        if (remaining < 0) ImGui.TextColored(new Vector4(1f, .45f, .35f, 1f), OnhNumber(remaining));
        else ImGui.TextUnformatted(OnhNumber(remaining));
        OnhForecastCell(OnhNumber(gil));
        ImGui.TableNextColumn();
        DrawOnhFit(remaining, 0, false);
    }

    private void DrawOnhAllocationDetails(Configuration cfg)
    {
        using var table = ImRaii.Table("##onhAllocations", 5, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable);
        if (!table) return;
        OnhForecastHeaders("S4B1B8AA3608A26DA", "SC5A8D95238CD3EE8", "S652BCC3A47842889", "S37BAC4952BECF21A", "S920E413C7D411B61");
        foreach (var row in onhForecastRows.Where(r => cfg.XagmanOnhFriendFoCharacters.Contains(r.Owner, StringComparer.OrdinalIgnoreCase)))
        {
            var rule = cfg.XagmanOnhOwnerPlans.FirstOrDefault(p => p.Character == row.Owner)?.Rules
                .FirstOrDefault(r => r.ItemId + (r.IsHq ? 1_000_000u : 0) == row.Item);
            var name = string.IsNullOrWhiteSpace(rule?.ItemName) ? row.Item.ToString() : rule.ItemName;
            OnhForecastCell(row.Owner);
            OnhForecastCell(row.Partner);
            OnhForecastCell(row.Item == 0 ? string.Empty : $"{name}{(rule?.IsHq == true ? " HQ" : "")}");
            OnhForecastCell(OnhNumber(row.Quantity));
            OnhForecastCell(UiLocale.Get(row.StatusKey));
        }
    }

    private List<(uint Id, int Quantity)>? GetOnhCachedNeeds(string owner)
    {
        if (onhPendingNeeds.TryGetValue(owner, out var pending)) return pending.ToList();
        var plan = (onhRunPlans ?? plugin.Configuration.XagmanOnhOwnerPlans).FirstOrDefault(p =>
            p.Character.Equals(owner, StringComparison.OrdinalIgnoreCase));
        return plan != null && IsValidOnhOwnerPlan(plan) ? ImportedOnhNeeds(plan) : null;
    }

    private bool TryBuildOnhPlanConfirmation(List<(uint Id, int Quantity)> rows, out string text)
    {
        text = string.Empty;
        if (string.IsNullOrEmpty(onhConfirmedPlan)) return false;
        var hash = OnhNeedSignature(rows);
        var prefix = $"/xa onh {onhSession} needs {onhConfirmedPlan} {hash}";
        if (hash == onhConfirmedPlan) { text = prefix; return true; }
        var baseline = GetOnhCachedNeeds(xagmanActiveCharacter);
        if (baseline == null || OnhNeedSignature(baseline) != onhConfirmedPlan) return false;
        var current = rows.ToDictionary(r => r.Id, r => r.Quantity);
        var previous = baseline.ToDictionary(r => r.Id, r => r.Quantity);
        var changes = current.Keys.Union(previous.Keys).Order().Where(id =>
            current.GetValueOrDefault(id, -1) != previous.GetValueOrDefault(id, -1))
            .Select(id => FormattableString.Invariant($"{id}:{current.GetValueOrDefault(id, -1)}"));
        text = prefix + " " + string.Join(",", changes);
        return text.Length <= 160;
    }

    private bool TryReceiveOnhPlanConfirmation(string[] parts)
    {
        if (parts.Length < 4 || parts[0] != "/xa" || parts[1] != "onh" || parts[3] != "needs") return false;
        if (parts.Length is not (6 or 7) || parts[2] != onhSession || onhPairPlan == null
            || xagmanActiveRole != XagmanRole.Tony || xagmanOnhPhase != XagmanOnhPhase.TonyReceiving
            || parts[4] != OnhNeedSignature(onhPairPlan) || onhRequestCount >= 0) return true;
        var next = onhPairPlan.ToDictionary(r => r.Id, r => r.Quantity);
        if (parts.Length == 7)
        {
            foreach (var change in parts[6].Split(','))
            {
                var pair = change.Split(':');
                if (pair.Length != 2 || !uint.TryParse(pair[0], out var id) || id % 1_000_000 == 0
                    || id >= 2_000_000 || id == 1_000_001 || !int.TryParse(pair[1], out var qty) || qty < -1) return true;
                if (qty == -1) next.Remove(id); else next[id] = qty;
            }
        }
        var rows = next.Select(p => (Id: p.Key, Quantity: p.Value)).ToList();
        if (rows.Count > OnhMaxRequestItems || OnhNeedSignature(rows) != parts[5]) return true;
        for (var i = 0; i < rows.Count; i++) onhRequestParts[i] = rows[i];
        onhRequestCount = rows.Count;
        onhLastActivity = DateTime.UtcNow;
        return true;
    }

    private bool HasOnhAttemptedSupplier(string owner, string tony)
        => onhAttemptedSuppliers.TryGetValue(owner, out var tried) && tried.Contains(tony);

    private void RecordOnhSupplier(string owner, string tony)
    {
        if (!onhAttemptedSuppliers.TryGetValue(owner, out var tried))
            onhAttemptedSuppliers[owner] = tried = new(StringComparer.OrdinalIgnoreCase);
        tried.Add(tony);
    }

    private void RememberOnhPartialPartner(string owner, bool supplied)
    {
        if (!supplied) return;
        RecordOnhSupplier(owner, xagmanActiveCharacter);
        // Only an acknowledged, settled supply pass reaches this point. The owner
        // revalidates these estimates against live inventory before every new visit.
        onhPendingNeeds[owner] = onhRequestParts.Values
            .Where(r => r.Quantity == 0 || r.Quantity > onhSupplyAnnounced.GetValueOrDefault(r.Id))
            .Select(r => (r.Id, Quantity: Math.Max(0, r.Quantity - onhSupplyAnnounced.GetValueOrDefault(r.Id))))
            .ToList();
    }

    private void FinishOnhPartialOwnerVisit()
    {
        var owner = xagmanActiveCharacter;
        var tony = xagmanOnhEngagedPartner;
        if (!onhDeferOwner) RecordOnhSupplier(owner, tony);
        onhOwnerVisits[owner] = (onhGoals.ToList(), onhSignalGilAdjustment, onhCollectionDone);
        var remaining = string.Join(", ", onhPendingNeeds[owner].Select(r => $"{r.Id}:{r.Quantity}"));
        plugin.TaskRunner.AddLog($"Xagman ONH: {owner} acknowledged {onhGoodbye} with {tony}; remaining supply [{remaining}].");
        if (onhGoodbye == "short")
        {
            AdvanceXagmanOnhCharacter(false, incomplete: true);
            return;
        }
        var next = xagmanOnhRunList.FirstOrDefault(k => k != owner && IsXagmanOnhPartnerInActiveRegion(k)
            && !onhLocalFinished.Contains(k) && !onhOwnerVisits.ContainsKey(k));
        next ??= xagmanOnhRunList.FirstOrDefault(k => k != owner && IsXagmanOnhPartnerInActiveRegion(k)
            && !onhLocalFinished.Contains(k) && !HasOnhAttemptedSupplier(k, tony));
        if (next == null)
        {
            ReleaseXagmanOnhOwnerPartner(false);
            return;
        }
        ScheduleOnhRelog(next);
    }

    private bool OnhNoRemainingSupplier(string owner) => GetXagmanOnhPartnerRoster().Where(IsXagmanOnhPartnerInActiveRegion)
        .All(k => (onhRetiredTonys.Contains(k) && !CanUseRetiredOnhSupplier(k)) || HasOnhAttemptedSupplier(owner, k));

    private void ScheduleOnhRelog(string next)
    {
        plugin.TaskRunner.AddLog($"Xagman ONH: switching from {xagmanActiveCharacter} to {next}; keeping settled trade progress.");
        onhScheduledRelog = true;
        onhNextCharacter = next;
        BeginXagmanOnhReturnHome(false, false, false);
    }

    private bool OnhSupplierHasWork(string owner, string tony)
    {
        if (HasOnhAttemptedSupplier(owner, tony)) return false;
        var needs = GetOnhCachedNeeds(owner);
        if (needs == null) return false;
        return needs.Any(row => tony.Equals(xagmanActiveCharacter, StringComparison.OrdinalIgnoreCase)
            ? GetXagmanLiveLocalItemQuantity(row.Id % 1_000_000, row.Id >= 1_000_000) > (row.Id == 1 ? OnhGilFloor : 0)
            : onhTonySnapshots.TryGetValue(tony, out var stock) && stock.IsKnown &&
                (row.Id == 1 ? stock.Gil > OnhGilFloor : stock.GetQuantity(new(row.Id % 1_000_000, row.Id >= 1_000_000)) > 0));
    }

    private readonly HashSet<string> onhFullSuppliers = new(StringComparer.OrdinalIgnoreCase);

    private bool CanUseRetiredOnhSupplier(string tony)
        => onhFullSuppliers.Contains(tony) && !string.IsNullOrEmpty(xagmanActiveCharacter) && XagmanOnhGiveRemaining().Count == 0
            && !HasOnhAttemptedSupplier(xagmanActiveCharacter, tony) && XagmanOnhReceiveRemaining().Count > 0;

    private DateTime onhNextRosterCheckUtc;
    private string onhNextCharacter = string.Empty;
    private string OnhVisitOutcome()
    {
        if (onhGilOnlySkip) return "gil-skip";
        if (onhDeferOwner) return "later";
        if (!onhPendingNeeds.ContainsKey(xagmanActiveCharacter)) return "complete";
        return GetXagmanOnhPartnerRoster().Where(IsXagmanOnhPartnerInActiveRegion).All(k =>
            k.Equals(xagmanOnhEngagedPartner, StringComparison.OrdinalIgnoreCase) ||
            (onhRetiredTonys.Contains(k) && !CanUseRetiredOnhSupplier(k)) || HasOnhAttemptedSupplier(xagmanActiveCharacter, k)) ? "short" : "partial";
    }

    private bool TrySwitchOnhSupplier()
    {
        var pending = GetXagmanOnhPartnerRoster().Where(IsXagmanOnhPartnerInActiveRegion)
            .Where(k => !xagmanOnhCompletedPartners.Contains(k) && !onhFailedOwners.Contains(k)).ToList();
        if (pending.Count == 0) return false;
        var current = xagmanActiveCharacter;
        bool CanServe(string tony) => pending.Any(owner => !HasOnhAttemptedSupplier(owner, tony)
            && (!onhExhaustedCollectors.Contains(tony) || OnhSupplierHasWork(owner, tony)));
        if (onhResumeCollector.Length > 0 && onhResumeCollector != current && IsXagmanOnhPartnerInActiveRegion(onhResumeCollector) && CanServe(onhResumeCollector)
            && !pending.Any(owner => OnhSupplierHasWork(owner, current)))
        {
            var collector = onhResumeCollector;
            onhResumeCollector = string.Empty;
            ScheduleOnhRelog(collector);
            return true;
        }
        if (CanServe(current)) return false;
        var next = xagmanOnhRunList.Where(k => k != current && IsXagmanOnhPartnerInActiveRegion(k) && CanServe(k))
            .OrderByDescending(k => pending.Count(owner => OnhSupplierHasWork(owner, k)))
            .FirstOrDefault();
        if (next == null)
        {
            foreach (var owner in pending)
                plugin.TaskRunner.AddLog($"Xagman ONH: no remaining supplier for {owner}.");
            HoldXagmanOnhRegionalWork(UiMessage.Key("S91A7AE692DB73732"));
            return true;
        }
        if (onhResumeCollector.Length == 0 || !IsXagmanOnhPartnerInActiveRegion(onhResumeCollector)) onhResumeCollector = current;
        ScheduleOnhRelog(next);
        return true;
    }
}
