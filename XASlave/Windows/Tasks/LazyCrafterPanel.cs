using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Lumina.Excel.Sheets;
using XASlave.Data;
using XASlave.Localization;
using XASlave.Services;
using XASlave.Services.Tasks;

namespace XASlave.Windows;

public partial class SlaveWindow
{
    private const string LazyCrafterClipboardPrefix = "XASlave.LazyCrafter.SupplyList/1\n";
    private readonly HashSet<string> crafterSelected = new(StringComparer.OrdinalIgnoreCase);
    private UiMessage crafterStatus = UiMessage.Raw(string.Empty);
    private bool crafterShowSettings;
    private bool crafterShowLog;
    private long crafterRunId;
    private long crafterSampleTime;
    private ulong crafterSampleCid;
    private int crafterLiveHighest;
    private CrafterJobLevels? crafterLiveLevels;
    private static string CrafterText(string original) => UiLocale.Get(UiLocale.Key(original));
    private static bool CrafterButton(string original) => UiNative.Button(UiLocale.Native(UiLocale.Key(original)));

    private void DrawLazyCrafter()
    {
        var cfg = plugin.Configuration;
        var idle = CanEditXagmanCharacterLists();
        var current = MonthlyReloggerTask.GetCurrentCharacterNameWorld();
        if (Plugin.PlayerState.IsLoaded && (crafterSampleCid != Plugin.PlayerState.ContentId || Environment.TickCount64 >= crafterSampleTime))
        {
            crafterSampleCid = Plugin.PlayerState.ContentId;
            crafterLiveLevels = ReadLiveCrafterLevels();
            crafterLiveHighest = CrafterHighestLevel();
            crafterSampleTime = Environment.TickCount64 + 1500;
        }
        var hideCompleted = cfg.LazyCrafterHideCompleted;
        if (ImGui.Checkbox(CrafterText("Hide Lv 25+"), ref hideCompleted))
        {
            cfg.LazyCrafterHideCompleted = hideCompleted;
            cfg.SaveDeferred();
        }
        ImGui.SameLine();
        var hideFcs = cfg.LazyCrafterHideFcs;
        if (ImGui.Checkbox(CrafterText("Hide FCs"), ref hideFcs))
        {
            cfg.LazyCrafterHideFcs = hideFcs;
            cfg.SaveDeferred();
        }
        ImGui.SameLine();
        var showNonFc = cfg.LazyCrafterShowNonFc;
        if (ImGui.Checkbox(CrafterText("Show Non-FC"), ref showNonFc))
        {
            cfg.LazyCrafterShowNonFc = showNonFc;
            cfg.SaveDeferred();
        }
        var rows = CrafterRows(current);
        using (ImRaii.Disabled(!idle))
        {
            if (CrafterButton("Import from AutoRetainer"))
            {
                try { ImportCharactersFromArToList(cfg.LazyCrafterCharacters); }
                catch (Exception ex) { crafterStatus = UiMessage.Format("S002C95411A310E05", UiMessage.FromException(ex)); }
            }
            ImGui.SameLine();
            if (CrafterButton("Update inventory from XA Database"))
            {
                void IncludeSnapshots()
                {
                    foreach (var pair in cfg.ReloggerCharacterInfo)
                        if (pair.Value.XaDatabaseSnapshotUpdatedUtc != DateTime.MinValue && !cfg.LazyCrafterCharacters.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
                            cfg.LazyCrafterCharacters.Add(pair.Key);
                    cfg.SaveDeferred();
                }
                if (Plugin.PlayerState.IsLoaded) BeginXagmanXaDatabaseRefreshAndPull(IncludeSnapshots);
                else PullXaDatabaseInfo(IncludeSnapshots);
            }
            var profile = Math.Clamp(cfg.LazyCrafterLocationSet, 0, 2);
            for (var i = 0; i < 3; i++)
            {
                if (i > 0) ImGui.SameLine();
                if (ImGui.RadioButton($"{CrafterText("Set Locations")} {i + 1}##crafterSet{i}", profile == i))
                {
                    cfg.LazyCrafterLocationSet = i;
                    cfg.Save();
                }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(CrafterText("Use a different set on each client to keep characters from standing on top of each other."));
            }
            ImGui.SameLine();
            using (ImRaii.PushFont(UiBuilder.IconFont))
                if (ImGui.Button($"{(char)FontAwesomeIcon.Cog}##crafterSettings")) crafterShowSettings = !crafterShowSettings;
            ImGui.SameLine();
            if (CrafterButton("Required items")) crafterShoppingOpen = true;
            if (CrafterButton("Select All")) crafterSelected.UnionWith(rows.Where(row => row.Selectable).Select(row => row.Key));
            ImGui.SameLine();
            if (CrafterButton("Clear Selection")) crafterSelected.Clear();
            ImGui.SameLine();
            using (ImRaii.Disabled(crafterSelected.Count == 0))
            {
                if (CrafterButton("Export character list")) ExportCrafterSupplyList(rows.Where(row => crafterSelected.Contains(row.Key)).Select(row => row.Key));
                ImGui.SameLine();
                if (CrafterButton("Start")) StartLazyCrafter();
            }
            var shortages = rows.Where(row => row.Short && !row.Complete).Select(row => row.Key).ToList();
            using (ImRaii.Disabled(shortages.Count == 0))
                if (CrafterButton("Export supply shortages")) ExportCrafterSupplyList(shortages);
        }
        if (plugin.TaskRunner.IsRunning && plugin.TaskRunner.CurrentRunId == crafterRunId)
        {
            if (CrafterButton("Stop")) plugin.TaskRunner.Cancel();
            ImGui.SameLine();
            ImGui.TextUnformatted(plugin.TaskRunner.LocalizedStatusText);
        }
        if (DateTime.UtcNow < arImportStatusExpiry) ImGui.TextWrapped(UiMessage.Resolve(ref arImportStatusUiMessage, arImportStatus));
        if (crafterStatus.Original.Length > 0) ImGui.TextWrapped(crafterStatus.Display);
        var plan = ActiveCrafterProfile;
        crafterSupplyPage = Math.Clamp(crafterSupplyPage, 0, Math.Max(0, (plan.Supplies.Count - 1) / CrafterColumnsPerPage));
        var supplies = plan.Supplies.Skip(crafterSupplyPage * CrafterColumnsPerPage).Take(CrafterColumnsPerPage).ToArray();
        if (plan.Supplies.Count > CrafterColumnsPerPage)
        {
            if (ImGui.ArrowButton("##crafterPrev", ImGuiDir.Left)) crafterSupplyPage = Math.Max(0, crafterSupplyPage - 1);
            ImGui.SameLine();
            ImGui.TextUnformatted($"{crafterSupplyPage + 1} / {(plan.Supplies.Count - 1) / CrafterColumnsPerPage + 1}");
            ImGui.SameLine();
            if (ImGui.ArrowButton("##crafterNext", ImGuiDir.Right)) crafterSupplyPage = Math.Min((plan.Supplies.Count - 1) / CrafterColumnsPerPage, crafterSupplyPage + 1);
        }
        DrawCrafterRoster(rows, supplies, idle);
        DrawTaskLog("lazyCrafter", ref crafterShowLog, plugin.TaskRunner);
    }

    private static void DrawCrafterAmount(int? count, int required)
    {
        if (!ImGui.TableNextColumn()) return;
        if (!count.HasValue) ImGui.TextDisabled("?");
        else ImGui.TextColored(count >= required ? new Vector4(.45f,.85f,.5f,1) : new Vector4(1,.53f,.35f,1), count.Value.ToString("N0"));
    }

    private static string CrafterItemName(uint id) => Plugin.DataManager.GetExcelSheet<Item>().TryGetRow(id, out var row) ? row.Name.ToString() : id.ToString();

    private Vector3 CrafterPosition(CrafterStop stop)
    {
        var profile = Math.Clamp(plugin.Configuration.LazyCrafterLocationSet, 0, 2);
        return plugin.Configuration.LazyCrafterPositions.GetValueOrDefault($"{profile}:{stop.Name}", stop.Positions[profile]);
    }

    internal void DrawCrafterSettingsWindow()
    {
        if (!crafterShowSettings) return;
        ImGui.SetNextWindowSize(ScaledVector(570, 500), ImGuiCond.FirstUseEver);
        var visible = ImGui.Begin($"{CrafterText("Lazy Crafter")} - {CrafterText("Settings")}###crafterLocations", ref crafterShowSettings, ImGuiWindowFlags.NoFocusOnAppearing);
        try
        {
            if (!visible) return;
            using var disabled = ImRaii.Disabled(!CanEditXagmanCharacterLists());
            DrawCrafterSettings();
        }
        finally
        {
            ImGui.End();
        }
    }

    private void DrawCrafterSettings()
    {
        var cfg = plugin.Configuration;
        ImGui.TextUnformatted($"{CrafterText("Set Locations")} {cfg.LazyCrafterLocationSet + 1}");
        var stops = ActiveCrafterProfile.Vendors.Select(vendor => CrafterVendorStop(vendor, []))
            .Concat(LazyCrafterRoute.Stops.Where(stop => stop.Stock.Length == 0));
        foreach (var stop in stops)
        {
            using var id = ImRaii.PushId(stop.Name);
            var pos = CrafterPosition(stop);
            ImGui.TextUnformatted($"{LazyCrafterCharacter.StageLabel(stop.Name).Display}   {pos.X:F1}, {pos.Y:F1}, {pos.Z:F1}");
            ImGui.SameLine();
            using var disabled = ImRaii.Disabled(Plugin.ObjectTable.LocalPlayer == null || Plugin.ClientState.TerritoryType != stop.Territory);
            if (UiNative.SmallButton(UiLocale.Native("S08627A09BF6CFFD7")) && Plugin.ObjectTable.LocalPlayer is { } player)
            {
                cfg.LazyCrafterPositions[$"{cfg.LazyCrafterLocationSet}:{stop.Name}"] = player.Position;
                cfg.Save();
            }
        }
        if (!ImGui.CollapsingHeader(CrafterText("Discard crafted items"))) return;
        var outputs = LazyCrafterRoute.Early.Concat(LazyCrafterRoute.Late)
            .Select(entry => CrafterRecipeOutput(entry.Recipe)).Where(id => id != 0).Distinct().ToArray();
        if (CrafterButton("Check all"))
        {
            cfg.LazyCrafterDiscardItems.UnionWith(outputs);
            cfg.SaveDeferred();
        }
        ImGui.SameLine();
        if (CrafterButton("Clear all"))
        {
            cfg.LazyCrafterDiscardItems.ExceptWith(outputs);
            cfg.SaveDeferred();
        }
        foreach (var itemId in outputs)
        {
            var discard = cfg.LazyCrafterDiscardItems.Contains(itemId);
            if (!ImGui.Checkbox($"{CrafterItemName(itemId)}##discard{itemId}", ref discard)) continue;
            if (discard) cfg.LazyCrafterDiscardItems.Add(itemId); else cfg.LazyCrafterDiscardItems.Remove(itemId);
            cfg.Save();
        }
    }

    private void ImportCrafterSupplyOwners(XagmanCharacterSelection saved, XagmanCharacterListUiState state)
    {
        const XagmanRole role = XagmanRole.FranchiseOwner;
        if (!CheckXagmanCharacterListIdle(state)) return;
        var cfg = plugin.Configuration;
        if (!TryGetXagmanSelectionRoster(role, true, out var candidates, out var error, saved.Characters)
            || !XagmanCharacterSelectionService.TryMatch(saved, role, candidates, out var match, out error))
        {
            SetXagmanCharacterListStatus(state, error, true);
            return;
        }
        var original = cfg.XagmanFranchiseCharacters;
        var additions = match.Indices.Where(index => index >= original.Count).OrderBy(index => index)
            .Select(index => candidates[index].CharacterNameWorld).ToList();
        if (additions.Count != 0)
        {
            try
            {
                cfg.XagmanFranchiseCharacters = original.Concat(additions).ToList();
                cfg.Save();
            }
            catch (Exception ex)
            {
                cfg.XagmanFranchiseCharacters = original;
                SetXagmanCharacterListStatus(state, UiMessage.Format("S002C95411A310E05", UiMessage.FromException(ex)), true);
                return;
            }
        }
        LoadXagmanCharacterSelection(role, saved, state, supplyHandoff: true);
    }

    private void ExportCrafterSupplyList(IEnumerable<string> characters)
    {
        var saved = new XagmanCharacterSelection { Name = "Lazy Crafter", Role = XagmanRole.FranchiseOwner };
        foreach (var key in characters)
        {
            plugin.Configuration.ReloggerCharacterInfo.TryGetValue(key, out var row);
            saved.Characters.Add(new() { CharacterNameWorld = key, ContentId = unchecked((ulong)(row?.CID ?? 0)) });
        }
        if (!XagmanCharacterSelectionService.TrySerialize(saved, out var json, out crafterStatus)) return;
        try
        {
            ImGui.SetClipboardText(LazyCrafterClipboardPrefix + json);
            crafterStatus = XagmanCharacterListText("Exported '{0}' to the clipboard.", saved.Name);
        }
        catch (Exception ex) { crafterStatus = XagmanCharacterListText("Could not access the clipboard: {0}", UiMessage.FromException(ex)); }
    }
}
