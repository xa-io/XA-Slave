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
    private sealed record OnhCapacityRow(string Character, bool Owner, long? Slots, XagmanOnhOwnerPlan? Plan = null);
    private List<string> onhCapacityLocalRoster = new();
    private List<string> onhCapacityRemoteRoster = new();
    private List<OnhCapacityRow> onhCapacityRows = new();
    private XagmanRole? onhCapacityRole;
    private bool onhCapacityDirty = true;

    private List<XagmanOnhTonyBalance> BuildOnhTonyBalances(List<string> names)
    {
        var balances = new List<XagmanOnhTonyBalance>();
        foreach (var name in names)
        {
            var balance = new XagmanOnhTonyBalance { Character = name };
            if (IsXagmanCurrentLocalCharacter(name) && TryGetXagmanLiveLocalMainInventoryFreeSlots(out var liveSlots))
            {
                balance.Slots = liveSlots;
                balance.ObservedUtc = DateTime.UtcNow;
            }
            else if (TryGetXagmanForecastCharacterInfo(name, out var info)
                && info.MainInventoryTotalSlots > 0 && info.MainInventoryFreeSlots is >= 0 and <= 140
                && info.MainInventoryFreeSlots <= info.MainInventoryTotalSlots
                && IsXagmanTradeCapacityInventorySnapshotFresh(info, DateTime.UtcNow))
            {
                balance.Slots = info.MainInventoryFreeSlots;
                balance.ObservedUtc = info.XaDatabaseSnapshotUpdatedUtc;
            }
            balances.Add(balance);
        }
        return balances;
    }

    private long? EstimateOnhDeliverySlots(XagmanOnhOwnerPlan plan)
    {
        if (plan.UnknownApplicability) return null;
        long slots = 0;
        foreach (var rule in plan.Rules)
        {
            // v2 exports can include receiving rules and legacy balance policies.
            if (rule.Mode is not (XagmanItemMode.Give or XagmanItemMode.Balance)) continue;
            if (rule.SelectorKind != XagmanItemSelectorKind.ExactItem) return null;
            if (rule.ItemId == 1 || XagmanTradeBatchPlanner.IsCrystal(rule.ItemId)) continue;
            if (OnhGiveQuantity(plan, rule) is not int give) return null;
            var stack = Math.Max(1, GetXagmanForecastStackSize(rule.ItemId));
            slots += ((long)give + stack - 1) / stack;
        }
        return slots;
    }

    private static int? OnhGiveQuantity(XagmanOnhOwnerPlan plan, XagmanItemEntry rule)
    {
        if (rule.Mode is not (XagmanItemMode.Give or XagmanItemMode.Balance)) return 0;
        var id = rule.ItemId + (rule.IsHq ? 1_000_000u : 0);
        if (!plan.Holdings.TryGetValue(id, out var held)) return null;
        return rule.Mode == XagmanItemMode.Balance ? Math.Max(0, held - rule.Quantity)
            : rule.Quantity == 0 ? held : Math.Min(held, rule.Quantity);
    }

    private void RefreshOnhCapacity(Configuration cfg, List<string> local, List<string> remote)
    {
        var tony = cfg.XagmanRole == XagmanRole.Tony;
        var owners = tony ? cfg.XagmanOnhOwnerPlans : BuildOnhOwnerPlans(local);
        var tonys = tony ? BuildOnhTonyBalances(local) : cfg.XagmanOnhTonyBalances;
        var rows = new List<OnhCapacityRow>();
        foreach (var name in tony ? remote : local)
        {
            var plan = owners.FirstOrDefault(p => name.Equals(p.Character, StringComparison.OrdinalIgnoreCase));
            long? slots = null;
            if (plan != null && IsValidOnhOwnerPlan(plan))
                slots = plan.EstimatedDeliverySlots ?? EstimateOnhDeliverySlots(plan);
            rows.Add(new(name, true, slots, plan));
        }
        foreach (var name in tony ? local : remote)
        {
            var balance = tonys.FirstOrDefault(t => name.Equals(t.Character, StringComparison.OrdinalIgnoreCase));
            rows.Add(new(name, false, balance is { Slots: >= 0 and <= 140 } ? balance.Slots : null));
        }
        onhCapacityRows = rows;
        onhCapacityLocalRoster = local.ToList();
        onhCapacityRemoteRoster = remote.ToList();
        onhCapacityRole = cfg.XagmanRole;
        onhCapacityDirty = false;
    }

    private void DrawOnhForecast(Configuration cfg)
    {
        var expanded = ImGui.CollapsingHeader(UiLocale.Get("SCB92B0E791095341") + "##onhCapacity");
        var local = NormalizeXagmanOnhCharacterNames(GetXagmanOnhSelectedOwnCharacterNames(cfg));
        var (remote, _) = GetXagmanOnhFriendContext(cfg);
        var refresh = expanded && ImGui.Button(UiLocale.Get("S0E91610117029A62") + "##onhRefresh");
        if (refresh || onhCapacityDirty || onhCapacityRole != cfg.XagmanRole
            || !local.SequenceEqual(onhCapacityLocalRoster) || !remote.SequenceEqual(onhCapacityRemoteRoster))
            RefreshOnhCapacity(cfg, local, remote);
        if (expanded && cfg.XagmanRole == XagmanRole.Tony && local.Count > 0 &&
            !local.SequenceEqual(cfg.XagmanOnhLastExportedTonys, StringComparer.OrdinalIgnoreCase))
            ImGui.TextWrapped(UiLocale.Get("S5DF890AA4BBADF4F"));
        foreach (var region in onhCapacityRows.GroupBy(row => cfg.XagmanServerMatchingEnabled ? GetXagmanRegionOfChar(row.Character) : string.Empty))
        {
            var needed = region.Where(row => row.Owner).Sum(row => row.Slots ?? 0);
            var free = region.Where(row => !row.Owner).Sum(row => row.Slots ?? 0);
            var missing = region.Count(row => !row.Slots.HasValue);
            var missingReceivers = region.Count(row => !row.Owner && !row.Slots.HasValue);
            var shortage = needed - free - 140L * missingReceivers;
            if (!expanded && shortage <= 0 && missing == 0) continue;
            if (region.Key.Length > 0) ImGui.TextUnformatted(region.Key);
            if (shortage > 0)
                ImGui.TextColored(new Vector4(1f, .45f, .35f, 1f), UiLocale.FormatKey("S7F5F2C6B98E1D9EB", shortage));
            ImGui.TextUnformatted(UiLocale.FormatKey("SAA0E972FF9AAD6ED", needed.ToString("N0"), free.ToString("N0")));
            if (missing > 0) ImGui.TextWrapped(UiLocale.FormatKey("S04861A334169540D", missing));
            if (!expanded) continue;
            using var table = ImRaii.Table("##onhSlotRows" + region.Key, 3,
                ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable);
            if (!table) continue;
            foreach (var key in new[] { "S1405A63E8A78B85C", "SA5154634FACCCE96", "S4ACCDB057C31F6F5" })
                UiNative.TableSetupColumn(UiLocale.Native(key), ImGuiTableColumnFlags.WidthStretch);
            UiNative.TableHeadersRow();
            foreach (var row in region)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                var showItems = row.Plan is { Rules.Count: > 0 } && ImGui.TreeNode(row.Character);
                if (row.Plan is not { Rules.Count: > 0 }) ImGui.TextUnformatted(row.Character);
                ImGui.TableNextColumn();
                var slots = row.Slots?.ToString("N0") ?? UiLocale.Get("SB764CDC0EAB71374");
                ImGui.TextUnformatted(row.Owner ? slots : "-");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(row.Owner ? "-" : slots);
                if (showItems)
                {
                    foreach (var item in row.Plan!.Rules.Where(r => r.Mode is XagmanItemMode.Give or XagmanItemMode.Balance))
                    {
                        var amount = OnhGiveQuantity(row.Plan, item);
                        if (amount == 0) continue;
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted($"{item.ItemName}{(item.IsHq ? " HQ" : "")} × {amount?.ToString("N0") ?? UiLocale.Get("SB764CDC0EAB71374")}");
                    }
                    ImGui.TreePop();
                }
            }
        }
    }
}
