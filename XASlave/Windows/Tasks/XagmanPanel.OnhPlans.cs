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
    private readonly HashSet<string> onhFinishedPartners = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> onhShortPartners = new(StringComparer.OrdinalIgnoreCase);
    private XagmanRole? onhLastRole;
    private readonly HashSet<string> onhLocalFinished = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> onhExhaustedCollectors = new(StringComparer.OrdinalIgnoreCase);
    private bool onhScheduledRelog;
    private string onhNextCharacter = string.Empty;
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
                key == next ? "S1FF57A29D7C9D11B" : "S331551B0DE4157C9";
            ImGui.TextUnformatted($"{key}   {UiLocale.Get(status)}");
        }
        ImGui.Separator();
    }

    private void ScheduleOnhRelog(string next)
    {
        plugin.TaskRunner.AddLog($"Xagman ONH: switching from {xagmanActiveCharacter} to {next}; keeping settled trade progress.");
        onhScheduledRelog = true;
        onhNextCharacter = next;
        BeginXagmanOnhReturnHome(false, false, false);
    }

    private static bool IsOnhGiveRule(XagmanItemEntry item)
        => item.SelectorKind == XagmanItemSelectorKind.ExactItem && item.Mode == XagmanItemMode.Give;

    private List<XagmanItemEntry> GetOnhGiveItems(Configuration cfg)
    {
        if (cfg.XagmanOnhGiveItems != null) return cfg.XagmanOnhGiveItems;
        // Copy only groups whose existing policies all have an equivalent give-only meaning.
        var compatible = cfg.XagmanItems.Where(item => item.SelectorKind == XagmanItemSelectorKind.ExactItem)
            .GroupBy(item => (item.ItemId, item.IsHq))
            .Where(group => group.All(item => IsOnhGiveRule(item) || (item.Mode == XagmanItemMode.Balance && item.Quantity == 0)))
            .SelectMany(group => group);
        cfg.XagmanOnhGiveItems = CloneXagmanItems(compatible);
        foreach (var item in cfg.XagmanOnhGiveItems) item.Mode = XagmanItemMode.Give;
        cfg.Save();
        return cfg.XagmanOnhGiveItems;
    }

    private static bool IsValidOnhOwnerPlan(XagmanOnhOwnerPlan? plan)
        => plan != null && IsXagmanOnhFullKey(plan.Character) && plan.Rules is { Count: <= 256 }
            && (plan.EstimatedDeliverySlots == null || (plan.EstimatedDeliverySlots >= 0 && plan.EstimatedDeliverySlots <= (long)plan.Rules.Count * int.MaxValue))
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
        var items = GetOnhGiveItems(plugin.Configuration);
        var snapshots = CaptureOnhSnapshots(names, items);
        var plans = new List<XagmanOnhOwnerPlan>();
        foreach (var name in names)
        {
            var rules = ResolveXagmanItemsForOwner(items, name, out var unknown);
            var plan = new XagmanOnhOwnerPlan
            {
                Character = name, Rules = rules.Where(IsOnhGiveRule).ToList(), UnknownApplicability = unknown,
            };
            if (snapshots.TryGetValue(name, out var stock) && stock.IsKnown)
            {
                plan.FreeBagSlots = stock.FreeSlots;
                plan.ObservedUtc = IsXagmanCurrentLocalCharacter(name) ? DateTime.UtcNow :
                    TryGetXagmanForecastCharacterInfo(name, out var info) ? info.XaDatabaseSnapshotUpdatedUtc : DateTime.MinValue;
                foreach (var r in rules.Where(r => r.SelectorKind == XagmanItemSelectorKind.ExactItem))
                    plan.Holdings[r.ItemId + (r.IsHq ? 1_000_000u : 0)] = (int)Math.Min(int.MaxValue,
                        r.ItemId == 1 ? stock.Gil : stock.GetQuantity(new(r.ItemId, r.IsHq)));
            }
            plan.EstimatedDeliverySlots = EstimateOnhDeliverySlots(plan);
            plans.Add(plan);
        }
        return plans;
    }

}
