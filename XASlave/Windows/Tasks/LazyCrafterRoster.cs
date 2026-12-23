using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Lumina.Excel.Sheets;
using XASlave.Data;
using XASlave.Services.Tasks;

namespace XASlave.Windows;

public partial class SlaveWindow
{
    private static readonly Lazy<ClassJob[]> CrafterJobs = new(() => Plugin.DataManager.GetExcelSheet<ClassJob>()
        .Where(job => job.ExpArrayIndex >= 0 && job.ClassJobCategory.RowId is 30 or 31 or 33)
        .OrderBy(job => job.RowId).ToArray());

    private static CrafterJobLevels ReadArCrafterLevels(int[] levels)
    {
        var result = new CrafterJobLevels();
        foreach (var job in CrafterJobs.Value)
            if (job.ExpArrayIndex < levels.Length)
                result.Observe(job.RowId, job.Abbreviation.ToString(), levels[job.ExpArrayIndex], job.ClassJobCategory.RowId == 33);
        return result;
    }

    private static CrafterJobLevels ReadLiveCrafterLevels()
    {
        var result = new CrafterJobLevels();
        foreach (var job in CrafterJobs.Value)
            result.Observe(job.RowId, job.Abbreviation.ToString(), Plugin.PlayerState.GetClassJobLevel(job), job.ClassJobCategory.RowId == 33);
        return result;
    }

    private static CrafterJobLevels? ReadSnapshotCrafterLevels(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            var result = new CrafterJobLevels();
            foreach (var job in doc.RootElement.EnumerateArray())
            {
                if (!job.TryGetProperty("ClassJobId", out var id) || !id.TryGetUInt32(out var rowId)
                    || !job.TryGetProperty("Level", out var lv) || !lv.TryGetInt32(out var level)
                    || !job.TryGetProperty("Abbreviation", out var abbr)) continue;
                if (rowId == 0 || rowId is >= 16 and <= 18) continue;
                var name = abbr.GetString() ?? string.Empty;
                if (job.TryGetProperty("IsUnlocked", out var unlocked) && unlocked.ValueKind == JsonValueKind.False
                    && job.TryGetProperty("ParentAbbreviation", out var parent) && !string.IsNullOrEmpty(parent.GetString()))
                    name = parent.GetString()!;
                result.Observe(rowId, name, level, rowId is >= 8 and <= 15);
            }
            return result.BattleLevel.HasValue || result.CraftingLevel.HasValue ? result : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    private sealed record CrafterRosterRow(string Key, string Name, string Homeworld, string Region, bool Complete, CrafterJobLevels? Jobs, bool? Fc, int? Gil,
        Dictionary<uint, int?> Items, bool Short, bool Ready)
    {
        internal bool Selectable => Complete || Ready;
        internal Vector4 Color => Complete ? new(.45f,.9f,.52f,1) : Short ? new(1,.40f,.38f,1)
            : Fc == true ? new(.79f,.58f,1,1) : Fc == false && Ready ? new(1,.86f,.35f,1) : new(.75f,.75f,.75f,1);
    }

    private static bool MeetsFcLevel(int? highest, CrafterJobLevels? levels) =>
        highest >= 25 || levels?.BattleLevel >= 25 || levels?.CraftingLevel >= 25 || levels?.BlacksmithLevel >= 25;

    private List<CrafterRosterRow> CrafterRows(string current)
    {
        var cfg = plugin.Configuration;
        var plan = ActiveCrafterProfile;
        var rows = new List<CrafterRosterRow>(cfg.LazyCrafterCharacters.Count);
        var anonymize = IsCharacterListAnonymizationEnabled();
        foreach (var key in cfg.LazyCrafterCharacters)
        {
            cfg.ReloggerCharacterInfo.TryGetValue(key, out var data);
            var live = Plugin.PlayerState.IsLoaded && key.Equals(current, StringComparison.OrdinalIgnoreCase);
            var levels = live ? crafterLiveLevels : data?.CrafterLevels;
            bool? fc = live ? plugin.AutoCollector.IsInFreeCompany() : data == null ? null : data.FCID != 0;
            int? gil = live ? CrafterCount(1) : data?.Gil;
            var items = new Dictionary<uint,int?>();
            var shortage = gil < plan.Gil;
            var supplied = plan.Gil == 0 || gil >= plan.Gil;
            foreach (var item in plan.Supplies)
            {
                int? count = live ? CrafterCount(item.Key) : data != null && data.CrafterSupplyCounts.TryGetValue(item.Key, out var cached)
                    ? cached : item.Key == 2 ? data?.CrafterFireShards : null;
                items.Add(item.Key, count);
                shortage |= count < item.Value;
                supplied &= count >= item.Value;
            }
            var world = GetWorldFromKey(key);
            var row = new CrafterRosterRow(key, GetDisplayCharacterName(key, anonymize), GetDisplayWorldFromKey(key, anonymize),
                WorldData.GetByName(world)?.Region ?? "?", MeetsFcLevel(live ? crafterLiveHighest : data?.HighestLevel, levels),
                levels, fc, gil, items, shortage, supplied && levels?.BattleLevel >= 10);
            var hiddenByFc = cfg.LazyCrafterHideFcs && row.Fc == true;
            var showDespiteLevel = cfg.LazyCrafterShowNonFc && row.Fc == false;
            var hiddenByLevel = cfg.LazyCrafterHideCompleted && row.Complete && !showDespiteLevel;
            if (hiddenByFc || hiddenByLevel)
            {
                crafterSelected.Remove(key);
                continue;
            }
            if (!row.Selectable) crafterSelected.Remove(key);
            rows.Add(row);
        }
        return rows;
    }

    private static string CrafterJobCell(string? name, int? level) =>
        level == null ? "?" : level == 0 ? "0" : $"{name} {level}";

    private unsafe void DrawCrafterRoster(List<CrafterRosterRow> rows, KeyValuePair<uint,int>[] supplies, bool idle)
    {
        var flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.Resizable
            | ImGuiTableFlags.Reorderable | ImGuiTableFlags.Hideable | ImGuiTableFlags.Sortable
            | ImGuiTableFlags.ContextMenuInBody | ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY;
        if (!ImGui.BeginTable("##crafterRosterV2", 8 + supplies.Length, flags, ScaledVector(0, 270))) return;
        ImGui.TableSetupScrollFreeze(1, 1);
        void Column(string name, uint id, float width, ImGuiTableColumnFlags extra = 0) =>
            ImGui.TableSetupColumn(name, ImGuiTableColumnFlags.WidthFixed | extra, Scale(width), id);
        Column(CrafterText("Character"), 1, 205, ImGuiTableColumnFlags.NoHide);
        Column(CrafterText("Homeworld"), 7, 105);
        Column(CrafterText("Region"), 8, 70);
        Column(CrafterText("FC"), 2, 60);
        Column(CrafterText("Battle"), 3, 85);
        Column(CrafterText("Craft"), 4, 85);
        Column("BSM", 5, 55);
        Column(CrafterText("Gil"), 6, 120);
        foreach (var item in supplies) Column(CrafterItemName(item.Key), 100 + item.Key, 160);
        ImGui.TableHeadersRow();
        var specs = ImGui.TableGetSortSpecs();
        if (specs.SpecsCount > 0)
        {
            var column = specs.Specs.ColumnUserID;
            var ascending = specs.Specs.SortDirection == ImGuiSortDirection.Ascending;
            int? Value(CrafterRosterRow row) => column switch
            {
                2 => row.Fc == null ? null : row.Fc == true ? 1 : 0,
                3 => row.Jobs?.BattleLevel, 4 => row.Jobs?.CraftingLevel, 5 => row.Jobs?.BlacksmithLevel,
                6 => row.Gil, >= 100 => row.Items.GetValueOrDefault(column - 100), _ => null
            };
            rows.Sort((a,b) =>
            {
                var cmp = column switch
                {
                    1 => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name),
                    7 => StringComparer.OrdinalIgnoreCase.Compare(a.Homeworld, b.Homeworld),
                    8 => StringComparer.OrdinalIgnoreCase.Compare(a.Region, b.Region),
                    _ => Nullable.Compare(Value(a), Value(b))
                };
                return cmp == 0 ? StringComparer.OrdinalIgnoreCase.Compare(a.Key,b.Key) : ascending ? cmp : -cmp;
            });
            specs.SpecsDirty = false;
        }
        foreach (var row in rows)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            var selected = crafterSelected.Contains(row.Key);
            using (ImRaii.Disabled(!idle || !row.Selectable))
                if (ImGui.Checkbox($"##crafter{row.Key}", ref selected))
                {
                    if (selected) crafterSelected.Add(row.Key); else crafterSelected.Remove(row.Key);
                }
            ImGui.SameLine();
            using (ImRaii.PushColor(ImGuiCol.Text, row.Color))
                DrawXagmanRelogCharacterName(row.Name, row.Key);
            if (ImGui.TableNextColumn()) ImGui.TextUnformatted(string.IsNullOrWhiteSpace(row.Homeworld) ? "?" : row.Homeworld);
            if (ImGui.TableNextColumn()) ImGui.TextUnformatted(row.Region);
            if (ImGui.TableNextColumn()) ImGui.TextUnformatted(row.Fc == null ? "?" : CrafterText(row.Fc.Value ? "Yes" : "No"));
            if (ImGui.TableNextColumn()) ImGui.TextUnformatted(CrafterJobCell(row.Jobs?.BattleClass, row.Jobs?.BattleLevel));
            if (ImGui.TableNextColumn()) ImGui.TextUnformatted(CrafterJobCell(row.Jobs?.CraftingClass, row.Jobs?.CraftingLevel));
            DrawCrafterAmount(row.Jobs?.BlacksmithLevel, 25);
            DrawCrafterAmount(row.Gil, ActiveCrafterProfile.Gil);
            foreach (var supply in supplies) DrawCrafterAmount(row.Items[supply.Key], supply.Value);
        }
        ImGui.EndTable();
    }
}
