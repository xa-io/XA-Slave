using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using XASlave.Data;
using XASlave.Localization;
using XASlave.Services;

namespace XASlave.Windows;

public partial class SlaveWindow
{
    private readonly Dictionary<string, int> onhSkippedGil = new(StringComparer.OrdinalIgnoreCase);
    private sealed record OnhOwnerForecastRow(string Owner, string Tony, long? Units, long? NewSlots,
        long? SlotsAfter, long? GilNeeded, long? GilShort, bool Estimated);
    private readonly List<OnhOwnerForecastRow> onhOwnerGilForecast = new();
    private readonly Dictionary<string, Dictionary<uint, (string Name, int Stack, long Units, long Slots)>> onhItemForecast = new(StringComparer.OrdinalIgnoreCase);

    // Consume compatible headroom first, then keep unused space in the newly opened stack.
    private static long AddOnhForecastStack(Dictionary<uint, long> room, uint id, long quantity, int stack)
    {
        var available = room.GetValueOrDefault(id);
        var overflow = Math.Max(0L, quantity - available);
        var opened = (overflow + stack - 1) / stack;
        room[id] = available + opened * stack - quantity;
        return opened;
    }
    private bool onhOwnerForecastLoaded;
    private int? onhReservedPay;
    private string onhReservationCapacity = string.Empty;
    private bool onhGilOnlySkip;

    private int SpendableOnhGil(int balance) => Math.Max(0, balance - OnhGilFloor);

    private List<XagmanOnhTonyBalance> BuildOnhTonyBalances(List<string> names)
    {
        var snapshots = CaptureOnhSnapshots(names, Array.Empty<XagmanItemEntry>());
        var rules = plugin.Configuration.XagmanItems.Concat(plugin.Configuration.XagmanOnhOwnerPlans
            .Where(IsValidOnhOwnerPlan).SelectMany(p => p.Rules)).ToList();
        var definitions = BuildXagmanForecastItemDefinitions(rules);
        var remoteNames = names.Where(name => !IsXagmanCurrentLocalCharacter(name)).ToList();
        var measured = CaptureOnhSnapshots(remoteNames, rules);
        var balances = new List<XagmanOnhTonyBalance>();
        foreach (var name in names)
        {
            if (!snapshots.TryGetValue(name, out var stock) || !stock.IsKnown || stock.Gil is < 0 or > XagmanWalletLimit) continue;
            var observed = IsXagmanCurrentLocalCharacter(name) ? DateTime.UtcNow :
                TryGetXagmanForecastCharacterInfo(name, out var info) ? info.XaDatabaseSnapshotUpdatedUtc : DateTime.MinValue;
            var local = IsXagmanCurrentLocalCharacter(name);
            var inventory = local ? BuildXagmanLiveForecastInventorySnapshot(definitions, includeAllBagItems: true)
                : measured.GetValueOrDefault(name);
            var balance = new XagmanOnhTonyBalance { Character = name, Slots = stock.FreeSlots, Gil = (int)stock.Gil,
                Pay = SpendableOnhGil((int)stock.Gil), MinimumGil = OnhGilFloor, ObservedUtc = observed };
            if (inventory is { IsKnown: true })
            {
                balance.PartialStackRoom = new();
                balance.AllBagItemsMeasured = local;
                var keys = local ? inventory.Stacks.Keys.AsEnumerable() : definitions.Select(i => i.Key);
                foreach (var key in keys.Where(k => k.ItemId != 1 && !XagmanTradeBatchPlanner.IsCrystal(k.ItemId)))
                {
                    var space = inventory.GetPartialStackHeadroom(key, GetXagmanForecastStackSize(key.ItemId));
                    if (!local || space > 0)
                        balance.PartialStackRoom[key.ItemId + (key.IsHq ? 1_000_000u : 0)] = (int)Math.Min(int.MaxValue, space);
                }
            }
            balances.Add(balance);
        }
        return balances;
    }

    private static int ForecastOnhGilDeposit(int held, int quantity, bool balance)
    {
        var keep = balance ? quantity : quantity == 0 ? 0 : held - quantity;
        return Math.Max(0, held - Math.Max(2, keep));
    }

    private static long ForecastOnhWalletAfterVisit(long balance, long deposit, long paid)
        => Math.Min(XagmanWalletLimit, balance + deposit) - paid;

    private void RefreshOnhOwnerGilForecast()
    {
        var cfg = plugin.Configuration;
        var owners = GetXagmanOnhSelectedOwnCharacterNames(cfg);
        var plans = BuildOnhOwnerPlans(owners);
        var pay = cfg.XagmanOnhTonyBalances.ToDictionary(t => t.Character, t => (long?)t.Pay, StringComparer.OrdinalIgnoreCase);
        var wallets = cfg.XagmanOnhTonyBalances.ToDictionary(t => t.Character, t => (long?)t.Gil, StringComparer.OrdinalIgnoreCase);
        var floors = cfg.XagmanOnhTonyBalances.ToDictionary(t => t.Character,
            t => t.MinimumGil ?? (t.Pay > 0 ? (int?)(t.Gil - t.Pay) : null), StringComparer.OrdinalIgnoreCase);
        var slots = cfg.XagmanOnhTonyBalances.ToDictionary(t => t.Character, t => (long?)t.Slots, StringComparer.OrdinalIgnoreCase);
        var balances = cfg.XagmanOnhTonyBalances.ToDictionary(t => t.Character, StringComparer.OrdinalIgnoreCase);
        var headroom = balances.ToDictionary(p => p.Key, p => p.Value.PartialStackRoom?.ToDictionary(
            r => r.Key, r => (long)Math.Max(0, r.Value)) ?? new Dictionary<uint, long>(), StringComparer.OrdinalIgnoreCase);
        var estimated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        onhOwnerGilForecast.Clear();
        onhItemForecast.Clear();
        onhOwnerForecastLoaded = true;
        foreach (var plan in plans)
        {
            var gil = plan.Rules.FirstOrDefault(r => r.ItemId == 1 && r.Mode != XagmanItemMode.Give);
            long? needed = gil == null ? 0 : gil.Mode == XagmanItemMode.Take
                ? (gil.Quantity > 0 ? gil.Quantity : null)
                : plan.Holdings.TryGetValue(1, out var held) ? Math.Max(0, gil.Quantity - held) : null;
            long? deposit = 0;
            var known = !plan.UnknownApplicability;
            var items = new List<(uint Id, string Name, int Stack, int Give)>();
            foreach (var r in plan.Rules.Where(r => r.Mode is XagmanItemMode.Give or XagmanItemMode.Balance))
            {
                if (r.SelectorKind != XagmanItemSelectorKind.ExactItem) { known = false; continue; }
                if (r.ItemId == 1)
                {
                    deposit = plan.Holdings.TryGetValue(1, out var ownerGil)
                        ? ForecastOnhGilDeposit(ownerGil, r.Quantity, r.Mode == XagmanItemMode.Balance) : null;
                    continue;
                }
                if (XagmanTradeBatchPlanner.IsCrystal(r.ItemId)) continue;
                if (!plan.Holdings.TryGetValue(r.ItemId + (r.IsHq ? 1_000_000u : 0), out var count)) { known = false; continue; }
                var give = r.Mode == XagmanItemMode.Balance ? Math.Max(0, count - r.Quantity)
                    : r.Quantity == 0 ? count : Math.Min(count, r.Quantity);
                var stack = Math.Max(1, GetXagmanForecastStackSize(r.ItemId));
                if (give > 0) items.Add((r.ItemId + (r.IsHq ? 1_000_000u : 0),
                    r.ItemName + (r.IsHq ? " HQ" : ""), stack, give));
            }
            // Show each eligible Tony as an alternative first arrival. Each column
            // models that Tony serving the owners in order, without pooling wallets.
            foreach (var name in cfg.XagmanOnhFriendTonyCharacters.Where(k => !cfg.XagmanServerMatchingEnabled
                || GetXagmanRegionOfChar(k) == GetXagmanRegionOfChar(plan.Character)))
            {
                long? gilShort = null;
                long? bagSlots = known ? 0 : null;
                if (!headroom.TryGetValue(name, out var room)) headroom[name] = room = new();
                if (!onhItemForecast.TryGetValue(name, out var details)) onhItemForecast[name] = details = new();
                balances.TryGetValue(name, out var snapshot);
                foreach (var item in items)
                {
                    if (item.Stack > 1 && snapshot?.AllBagItemsMeasured != true && snapshot?.PartialStackRoom?.ContainsKey(item.Id) != true)
                        estimated.Add(name);
                    var opened = AddOnhForecastStack(room, item.Id, item.Give, item.Stack);
                    bagSlots += opened;
                    var prior = details.GetValueOrDefault(item.Id);
                    details[item.Id] = (item.Name, item.Stack, prior.Units + item.Give, prior.Slots + opened);
                }
                if (pay.TryGetValue(name, out var available))
                {
                    var takeAll = gil is { Mode: XagmanItemMode.Take, Quantity: 0 };
                    if (!plan.UnknownApplicability && needed is long requested && available is long funds)
                        gilShort = Math.Max(0L, requested - funds);
                    // Arrival caps this visit's payout. Deposits become spendable for later visitors.
                    long? paid = needed == 0 ? 0 : takeAll ? available
                        : needed.HasValue && available.HasValue ? Math.Min(needed.Value, available.Value) : null;
                    var balance = wallets[name];
                    wallets[name] = !plan.UnknownApplicability && balance.HasValue && deposit.HasValue && paid.HasValue
                        ? ForecastOnhWalletAfterVisit(balance.Value, deposit.Value, paid.Value) : null;
                    pay[name] = floors[name] is int floor && wallets[name] is long after
                        ? Math.Max(0L, after - floor)
                        : !plan.UnknownApplicability && deposit == 0 ? available - paid : null;
                    slots[name] -= bagSlots;
                }
                onhOwnerGilForecast.Add(new(plan.Character, name, known ? items.Sum(i => (long)i.Give) : null,
                    bagSlots, slots.GetValueOrDefault(name), needed, gilShort, estimated.Contains(name)));
            }
        }
    }

    private void DrawOnhOwnerGilForecast(Configuration cfg)
    {
        if (!ImGui.CollapsingHeader(UiLocale.Get("SCB92B0E791095341") + "##onhOwnerForecast")) return;
        if (ImGui.Button(UiLocale.Get("S0E91610117029A62") + "##onhOwnerRefresh") || !onhOwnerForecastLoaded)
            RefreshOnhOwnerGilForecast();
        foreach (var name in cfg.XagmanOnhFriendTonyCharacters)
        {
            var t = cfg.XagmanOnhTonyBalances.FirstOrDefault(t => t.Character.Equals(name, StringComparison.OrdinalIgnoreCase));
            var rows = onhOwnerGilForecast.Where(r => r.Tony.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            ImGui.Separator();
            ImGui.TextUnformatted(name);
            if (t != null)
                ImGui.TextDisabled($"{UiLocale.Get("S1C41C2A178AA300D")} {t.Gil:N0}   ({UiLocale.Get("SDDD9818ABACFDE7A")} {t.Pay:N0})   {t.ObservedUtc.ToLocalTime():g}");
            if (rows.Count == 0) continue;
            var last = rows[^1];
            var totalSlots = rows.All(r => r.NewSlots.HasValue) ? rows.Sum(r => r.NewSlots) : null;
            var totalGilShort = rows.All(r => r.GilShort.HasValue) ? rows.Sum(r => r.GilShort) : null;
            DrawOnhFit(last.SlotsAfter, totalGilShort, last.Estimated);
            ImGui.SameLine();
            var capacity = UiLocale.FormatKey("SAA0E972FF9AAD6ED", OnhNumber(totalSlots), OnhNumber(t?.Slots));
            if (last.SlotsAfter is long after)
                capacity += after < 0 ? $"   {UiLocale.Get("S91A7AE692DB73732")} {OnhNumber(-after)}"
                    : $"   {UiLocale.Get("SA3C6DCDA40FB34A8")} {OnhNumber(after)}";
            ImGui.TextUnformatted(capacity);
            if (totalGilShort > 0)
                ImGui.TextColored(new Vector4(1f, .45f, .35f, 1f), $"{UiLocale.Get("S1C41C2A178AA300D")}   {UiLocale.Get("S91A7AE692DB73732")} {OnhNumber(totalGilShort)}");
            if (last.Estimated)
                ImGui.TextWrapped(UiLocale.Get("SE1D7DE25EB138E5A"));

            using (var table = ImRaii.Table("##onhOwners" + name, 6, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable))
            {
                if (table)
                {
                    OnhForecastHeaders("S4B1B8AA3608A26DA", "S37BAC4952BECF21A", "S82E8C6DDC68951B0",
                        "SA3C6DCDA40FB34A8", "S9C1E28BBFC43E7DE", "S920E413C7D411B61");
                    foreach (var row in rows)
                    {
                        OnhForecastCell(row.Owner);
                        OnhForecastCell(OnhNumber(row.Units));
                        OnhForecastCell(OnhNumber(row.NewSlots));
                        OnhForecastCell(OnhNumber(row.SlotsAfter));
                        OnhForecastCell(OnhNumber(row.GilNeeded));
                        ImGui.TableNextColumn();
                        DrawOnhFit(row.SlotsAfter, row.GilShort, row.Estimated);
                        if (row.GilShort > 0 && ImGui.IsItemHovered())
                            ImGui.SetTooltip($"{UiLocale.Get("S1C41C2A178AA300D")}   {UiLocale.Get("S91A7AE692DB73732")} {row.GilShort:N0}");
                    }
                    OnhForecastCell(UiLocale.Get("SC9B3C38247F744E1"));
                    OnhForecastCell(OnhNumber(rows.All(r => r.Units.HasValue) ? rows.Sum(r => r.Units) : null));
                    OnhForecastCell(OnhNumber(totalSlots));
                    OnhForecastCell(OnhNumber(last.SlotsAfter));
                    OnhForecastCell(OnhNumber(rows.All(r => r.GilNeeded.HasValue) ? rows.Sum(r => r.GilNeeded) : null));
                    ImGui.TableNextColumn();
                    DrawOnhFit(last.SlotsAfter, totalGilShort, last.Estimated);
                }
            }
            if (!onhItemForecast.TryGetValue(name, out var items) || items.Count == 0
                || !ImGui.TreeNode(UiLocale.Get("S652BCC3A47842889") + "##onhItems" + name)) continue;
            using (var table = ImRaii.Table("##onhStacks" + name, 4, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable))
            {
                if (table)
                {
                    OnhForecastHeaders("S652BCC3A47842889", "S37BAC4952BECF21A", "SE551641242CE7246", "S82E8C6DDC68951B0");
                    foreach (var item in items.Values.OrderBy(i => i.Name))
                    {
                        OnhForecastCell(item.Name);
                        OnhForecastCell(OnhNumber(item.Units));
                        OnhForecastCell(OnhNumber(item.Stack));
                        OnhForecastCell(OnhNumber(item.Slots));
                    }
                }
            }
            ImGui.TreePop();
        }
    }

    private static string OnhNumber(long? value) => value?.ToString("N0") ?? UiLocale.Get("SB764CDC0EAB71374");

    private static void OnhForecastHeaders(params string[] keys)
    {
        foreach (var key in keys)
            UiNative.TableSetupColumn(UiLocale.Native(key), ImGuiTableColumnFlags.WidthStretch, key == keys[0] ? 2.8f : 1f);
        UiNative.TableHeadersRow();
    }

    private static void OnhForecastCell(string value)
    {
        ImGui.TableNextColumn();
        var width = ImGui.GetContentRegionAvail().X;
        ImGui.TextUnformatted(value);
        if (ImGui.IsItemHovered() && ImGui.CalcTextSize(value).X > width)
            ImGui.SetTooltip(value);
    }

    private static void DrawOnhFit(long? slotsAfter, long? gilShort, bool estimated)
    {
        if (gilShort > 0 || (slotsAfter < 0 && !estimated))
            ImGui.TextColored(new Vector4(1f, .45f, .35f, 1f), UiLocale.Get("S91A7AE692DB73732"));
        else if (slotsAfter < 0)
            ImGui.TextColored(new Vector4(1f, .8f, .35f, 1f), UiLocale.Get("S379B77C8ADF6657F"));
        else if (!slotsAfter.HasValue || !gilShort.HasValue)
            ImGui.TextDisabled(UiLocale.Get("SB764CDC0EAB71374"));
        else
            ImGui.TextColored(new Vector4(.4f, 1f, .4f, 1f), UiLocale.Get("S5FA7AAC5375C5815"));
    }

    private bool LimitOnhGilGoal(OnhGoal goal, int held, int available)
    {
        var needed = Math.Max(0, goal.ReceiveTarget - held);
        if (goal.TakeAll && !goal.TakeAllAnnounced)
        {
            if (available > 0) return false;
            goal.TakeAllAnnounced = true;
            goal.ReceiveTarget = held;
        }
        else
        {
            if (needed <= available) return false;
            goal.ReceiveTarget = held + available;
        }
        onhSkippedGil[xagmanActiveCharacter] = (int)Math.Min(int.MaxValue,
            (long)onhSkippedGil.GetValueOrDefault(xagmanActiveCharacter) + Math.Max(0, needed - available));
        plugin.TaskRunner.AddLog($"Xagman ONH: {xagmanActiveCharacter} gil shortage with {xagmanOnhEngagedPartner}; requested {needed:N0}, available {available:N0}. Skipping unfunded gil.");
        return true;
    }
}
