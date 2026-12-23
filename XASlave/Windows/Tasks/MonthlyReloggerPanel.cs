using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using XASlave.Data;
using XASlave.Services;
using XASlave.Services.Tasks;

namespace XASlave.Windows;

/// <summary>
/// Monthly Relogger task panel - partial class split from SlaveWindow.
/// </summary>
public partial class SlaveWindow
{
    private const int ReloggerStaleSliderMaxValue = 45;

    // -- Monthly Relogger state --
    private MonthlyReloggerTask? reloggerTask;
    private readonly HashSet<int> reloggerSelectedIndices = new();
    private int reloggerStaleSelectDaysInput = -1;
    private string reloggerAddInput = string.Empty;
    private string reloggerSearchFilter = string.Empty;
    private bool reloggerShowLog;
    private List<string> reloggerRunList = new(); // full ordered char list for current run

    // -- Last-run snapshot (kept after the task finishes so failed/incomplete chars stay reviewable) --
    private readonly List<string> reloggerLastRunList = new();
    private readonly List<string> reloggerLastRunFailed = new();
    private readonly List<string> reloggerLastRunIncomplete = new();
    private readonly Dictionary<string, double> reloggerLastRunDurations = new(StringComparer.OrdinalIgnoreCase);
    private int reloggerLastRunCompleted;
    private bool reloggerHasLastRunSnapshot;

    private string arImportStatus = string.Empty;
    private global::XASlave.Localization.UiMessage? arImportStatusUiMessage = global::XASlave.Localization.UiMessage.Raw(string.Empty);
    private DateTime arImportStatusExpiry = DateTime.MinValue;
    private readonly object xaDbPullSync = new();
    private readonly List<Action> xaDbPullCallbacks = new();
    private int xaDbPullRunning;
    private bool xaDbPullHasManualRequest;

    // -----------------------------------------------
    //  Task: Monthly Relogger
    // -----------------------------------------------
    private void DrawMonthlyReloggerTask()
    {
        var cfg = plugin.Configuration;
        var runner = plugin.TaskRunner;
        var chars = cfg.ReloggerCharacters;
        var configuredStaleSelectDays = Math.Clamp(cfg.ReloggerStaleSelectDays, 1, ReloggerStaleSliderMaxValue);
        if (configuredStaleSelectDays != cfg.ReloggerStaleSelectDays)
        {
            cfg.ReloggerStaleSelectDays = configuredStaleSelectDays;
            cfg.Save();
        }

        if (reloggerStaleSelectDaysInput < 1 || reloggerStaleSelectDaysInput > ReloggerStaleSliderMaxValue)
            reloggerStaleSelectDaysInput = configuredStaleSelectDays;

        var staleSelectDays = reloggerStaleSelectDaysInput;

        // -- Title + Description --
        ImGui.TextColored(new Vector4(0.4f, 0.8f, 1.0f, 1.0f), global::XASlave.Localization.UiLocale.Get("S4D398C5A9609297E"));
        ImGui.TextDisabled(global::XASlave.Localization.UiLocale.Get("S9F6CECBFE10D2B12"));
        ImGui.TextDisabled(global::XASlave.Localization.UiLocale.Get("S472C8DACA7891B0C"));
        ImGui.TextDisabled(global::XASlave.Localization.UiLocale.Get("SFB0907B203D8862E"));
        ImGui.Spacing();

        // -- Import / Refresh buttons --
        ImGui.TextDisabled(global::XASlave.Localization.UiLocale.Get("S5D0A9A52986AD069"));
        ImGui.Spacing();

        var arConfigExists = plugin.ArConfigReader.ConfigFileExists();
        using (ImRaii.Disabled(!arConfigExists))
        {
            if (global::XASlave.Localization.UiNative.Button(global::XASlave.Localization.UiLocale.Native("S74BC538828226264")))
                ImportFromAutoRetainer(cfg.ReloggerHonorArExclusions);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(arConfigExists
                ? global::XASlave.Localization.UiLocale.FormatKey("S4F45236F63C59987", plugin.ArConfigReader.GetAutoRetainerConfigPath())
                : global::XASlave.Localization.UiLocale.FormatKey("S7F848B59CF50E7D8", plugin.ArConfigReader.GetAutoRetainerConfigPath()));

        DrawHonorAutoRetainerExclusions("relogger", cfg.ReloggerHonorArExclusions,
            value => cfg.ReloggerHonorArExclusions = value,
            () => PruneAutoRetainerExcludedSelections(chars, reloggerSelectedIndices, cfg.ReloggerHonorArExclusions));
        PruneAutoRetainerExcludedSelections(chars, reloggerSelectedIndices, cfg.ReloggerHonorArExclusions);

        if (global::XASlave.Localization.UiNative.Button(global::XASlave.Localization.UiLocale.Native("S2D11B96CDCB0C642")))
            RefreshArCharacterCache(cfg.ReloggerHonorArExclusions);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(global::XASlave.Localization.UiLocale.Get("SCEB9286E8021F3B7"));

        ImGui.SameLine();
        var xaDbAvailable = plugin.IpcClient.IsXaDatabaseAvailable();
        using (ImRaii.Disabled(!xaDbAvailable))
        {
            if (global::XASlave.Localization.UiNative.Button(global::XASlave.Localization.UiLocale.Native("S658431DD798692FF")))
                PullXaDatabaseInfo();
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(xaDbAvailable
                ? global::XASlave.Localization.UiLocale.Get("SBD37079F51057B5F")
                : global::XASlave.Localization.UiLocale.Get("S2A0686AE2571326E"));

        if (!string.IsNullOrEmpty(arImportStatus) && DateTime.UtcNow < arImportStatusExpiry)
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(0.4f, 1.0f, 0.4f, 1.0f), global::XASlave.Localization.UiMessage.Resolve(ref arImportStatusUiMessage, arImportStatus));
        }


        // -- Plugin Status --
        DrawPluginStatusChecker();

        ImGui.Separator();
        ImGui.Spacing();

        // -- Run controls --
        if (runner.IsRunning && runner.CurrentTaskName == "Monthly Relogger")
        {
            // Continuously snapshot the live run so failed (red) / incomplete (purple) characters
            // remain reviewable after the task finishes, until the user clears results.
            CaptureReloggerSnapshot(runner);

            var progress = runner.TotalItems > 0 ? (float)runner.CompletedItems / runner.TotalItems : 0f;
            ImGui.TextColored(new Vector4(1.0f, 0.8f, 0.3f, 1.0f), global::XASlave.Localization.UiLocale.FormatKey("S8EB69248AA11B2FD", runner.LocalizedStatusText));
            ImGui.ProgressBar(progress, new Vector2(-1, 0), $"{runner.CompletedItems}/{runner.TotalItems}");
            if (!string.IsNullOrEmpty(runner.CurrentItemLabel))
                ImGui.TextDisabled(runner.CurrentItemLabelDisplay);

            DrawProcessingList(runner);

            ImGui.Spacing();
            if (global::XASlave.Localization.UiNative.Button(global::XASlave.Localization.UiLocale.Native("S2FE1B6A0EBF90132")))
                runner.Cancel();
        }
        else
        {
            DrawReloggerLastRunSnapshot();

            var selectedChars = GetSelectedReloggerCharacters();
            var ipc = plugin.IpcClient;
            var requiresXaDb = plugin.Configuration.ReloggerDoCollectPersonalPlotInfo || plugin.Configuration.ReloggerDoParseForXaDatabase;
            var allRequiredPluginsOk = ipc.IsAutoRetainerAvailable()
                && ipc.IsLifestreamAvailable()
                && ipc.IsTextAdvanceAvailable()
                && ipc.IsVnavAvailable()
                && (!requiresXaDb || ipc.IsXaDatabaseAvailable());
            var canStart = selectedChars.Count > 0 && allRequiredPluginsOk;

            var started = DrawPriorityTaskActionButton(
                SlaveTask.MonthlyRelogger,
                string.Format(global::XASlave.Localization.UiLocale.Native("SBDC6E111A6E71B00"), selectedChars.Count),
                canStart,
                () => StartMonthlyRelogger(selectedChars),
                !allRequiredPluginsOk
                    ? global::XASlave.Localization.UiLocale.Get("S16F64611FEB5E5AC")
                    : global::XASlave.Localization.UiLocale.Get("S630BBC121AA0D071"), displayButtonLabel: global::XASlave.Localization.UiLocale.FormatKey("SBDC6E111A6E71B00", selectedChars.Count));
            if (started)
                AutoOpenTaskLogIfVerbose(ref reloggerShowLog);

            ImGui.SameLine();
            if (global::XASlave.Localization.UiNative.Button(global::XASlave.Localization.UiLocale.Native("S8D36DE8ED9DBBB1B")))
                SelectVisibleReloggerCharacters(_ => true);
            ImGui.SameLine();
            if (global::XASlave.Localization.UiNative.Button(global::XASlave.Localization.UiLocale.Native("SDDCEB7ADFDB8816E")))
                reloggerSelectedIndices.Clear();

            if (global::XASlave.Localization.UiNative.Button(global::XASlave.Localization.UiLocale.Native("SFB0DDEC1A540C1F1")))
                SelectVisibleReloggerCharacters(IsFcMasterRank);
            ImGui.SameLine();
            if (global::XASlave.Localization.UiNative.Button(global::XASlave.Localization.UiLocale.Native("S63A4CE12716B40C8")))
                SelectVisibleReloggerCharacters(HasPersonalEstate);

            var staleButtonLabel = string.Format(global::XASlave.Localization.UiLocale.Native("S2F6BE69180B20E36"), staleSelectDays);
            var staleButtonWidth = ImGui.CalcTextSize(global::XASlave.Localization.UiLocale.Get("SB33EB7B7DD95F947")).X + ImGui.GetStyle().FramePadding.X * 2f;
            if (global::XASlave.Localization.UiNative.Button(staleButtonLabel, new Vector2(staleButtonWidth, 0f), display: global::XASlave.Localization.UiLocale.FormatKey("S2F6BE69180B20E36", staleSelectDays)))
                SelectReloggerStaleCharacters(staleSelectDays);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(global::XASlave.Localization.UiLocale.FormatKey("S6ED38D4495F1B29F", GetReloggerStaleTooltipText(staleSelectDays)));

            ImGui.SameLine();
            ImGui.SetNextItemWidth(Scale(170f));
            if (ImGui.SliderInt("##ReloggerStaleDays", ref staleSelectDays, 1, ReloggerStaleSliderMaxValue, "%d", ImGuiSliderFlags.AlwaysClamp))
                reloggerStaleSelectDaysInput = staleSelectDays;
            if (ImGui.IsItemDeactivatedAfterEdit() && cfg.ReloggerStaleSelectDays != reloggerStaleSelectDaysInput)
            {
                cfg.ReloggerStaleSelectDays = reloggerStaleSelectDaysInput;
                cfg.Save();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(global::XASlave.Localization.UiLocale.Get("SC030B14536073327"));
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // -- Character List --
        DrawCharacterListHeader(global::XASlave.Localization.UiLocale.Get("S9127EB7A3D10F5D6"), global::XASlave.Localization.UiLocale.FormatKey("S261FA25B9E69A2B0", chars.Count), "reloggerAnonymize");
        var anonymizeCharacters = IsCharacterListAnonymizationEnabled();
        ImGui.Spacing();

        // Region filter
        var reloggerRegionFilter = cfg.ReloggerRegionFilter;
        if (DrawRegionFilterCombo((global::XASlave.Localization.UiLocale.Native("SD3A008EF1335692D") + "##RelogFilter"), ref reloggerRegionFilter))
        {
            cfg.ReloggerRegionFilter = reloggerRegionFilter;
            cfg.Save();
        }

        // Search filter
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Scale(200f));
        ImGui.InputTextWithHint("##RelogSearch", global::XASlave.Localization.UiLocale.Get("SF62AB4CE4380C1B9"), ref reloggerSearchFilter, 128);

        ImGui.Spacing();

        // Character table - always shows all columns from persistent ReloggerCharacterInfo
        // Columns: checkbox, #, character, region, lv, gil, current rank, fc, in fc, personal, last logged in, remove
        var charInfo = cfg.ReloggerCharacterInfo;

        using (var imguiScope220 = ImRaii.Table("ReloggerCharTable", 12,
            ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Sortable | ImGuiTableFlags.Resizable,
            ScaledVector(0f, 250f)))
        if (imguiScope220)
        {
            global::XASlave.Localization.UiNative.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort, Scale(30f)); // checkbox
            global::XASlave.Localization.UiNative.TableSetupColumn("#", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.DefaultSort, Scale(30f));
            global::XASlave.Localization.UiNative.TableSetupColumn(global::XASlave.Localization.UiLocale.Native("S1405A63E8A78B85C"), ImGuiTableColumnFlags.WidthStretch);
            global::XASlave.Localization.UiNative.TableSetupColumn(global::XASlave.Localization.UiLocale.Native("SFE1780A6B87DF813"), ImGuiTableColumnFlags.WidthFixed, Scale(110f));
            global::XASlave.Localization.UiNative.TableSetupColumn(global::XASlave.Localization.UiLocale.Native("SAB6378F0885BFB60"), ImGuiTableColumnFlags.WidthFixed, Scale(30f));
            global::XASlave.Localization.UiNative.TableSetupColumn(global::XASlave.Localization.UiLocale.Native("S1C41C2A178AA300D"), ImGuiTableColumnFlags.WidthFixed, Scale(80f));
            global::XASlave.Localization.UiNative.TableSetupColumn(global::XASlave.Localization.UiLocale.Native("SD0F463A3915C7232"), ImGuiTableColumnFlags.WidthFixed, Scale(90f));
            global::XASlave.Localization.UiNative.TableSetupColumn(global::XASlave.Localization.UiLocale.Native("SB4777CCC172FB07E"), ImGuiTableColumnFlags.WidthFixed, Scale(110f));
            global::XASlave.Localization.UiNative.TableSetupColumn(global::XASlave.Localization.UiLocale.Native("SCE3AF698202265E0"), ImGuiTableColumnFlags.WidthFixed, Scale(45f));
            global::XASlave.Localization.UiNative.TableSetupColumn(global::XASlave.Localization.UiLocale.Native("S845F9286400F4269"), ImGuiTableColumnFlags.WidthFixed, Scale(55f));
            global::XASlave.Localization.UiNative.TableSetupColumn(global::XASlave.Localization.UiLocale.Native("S497351C18DB9E57E"), ImGuiTableColumnFlags.WidthFixed, Scale(80f));
            global::XASlave.Localization.UiNative.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort, Scale(25f)); // remove
            ImGui.TableSetupScrollFreeze(0, 1);
            global::XASlave.Localization.UiNative.TableHeadersRow();

            // Build filtered list using persistent data
            var filtered = new List<(int OrigIdx, string CharName, string World, string RegionDc, ReloggerCharacterData? Info)>();
            for (int idx = 0; idx < chars.Count; idx++)
            {
                var charName = chars[idx];
                if (!IsAutoRetainerCharacterAllowed(charName, cfg.ReloggerHonorArExclusions))
                    continue;
                var nameParts = charName.Split('@');
                var world = nameParts.Length > 1 ? nameParts[1] : "";
                var regionDc = WorldData.GetRegionDcLabel(world);

                if (!MatchesRegionFilter(world, cfg.ReloggerRegionFilter))
                    continue;
                if (!string.IsNullOrEmpty(reloggerSearchFilter) &&
                    !charName.Contains(reloggerSearchFilter, StringComparison.OrdinalIgnoreCase) &&
                    !regionDc.Contains(reloggerSearchFilter, StringComparison.OrdinalIgnoreCase))
                    continue;

                charInfo.TryGetValue(charName, out var info);
                filtered.Add((idx, charName, world, regionDc, info));
            }

            // Sort based on ImGui sort specs
            var sortSpecs = ImGui.TableGetSortSpecs();
            if (sortSpecs.SpecsDirty)
                sortSpecs.SpecsDirty = false;
            if (sortSpecs.SpecsCount > 0)
            {
                unsafe
                {
                    var spec = sortSpecs.Specs;
                    var colIdx = spec.ColumnIndex;
                    var ascending = spec.SortDirection == ImGuiSortDirection.Ascending;
                    filtered.Sort((a, b) =>
                    {
                        int cmp = 0;
                        // 0=checkbox, 1=#, 2=char, 3=region, 4=lv, 5=gil, 6=current rank, 7=fc, 8=infc, 9=personal, 10=lastloggedin, 11=remove
                        switch (colIdx)
                        {
                            case 1: cmp = a.OrigIdx.CompareTo(b.OrigIdx); break;
                            case 2: cmp = string.Compare(a.CharName, b.CharName, StringComparison.OrdinalIgnoreCase); break;
                            case 3: cmp = string.Compare(WorldData.GetSortKey(a.World), WorldData.GetSortKey(b.World), StringComparison.Ordinal); break;
                            case 4: cmp = (a.Info?.HighestLevel ?? 0).CompareTo(b.Info?.HighestLevel ?? 0); break;
                            case 5: cmp = (a.Info?.Gil ?? 0).CompareTo(b.Info?.Gil ?? 0); break;
                            case 6:
                                cmp = GetCurrentRankSortValue(a.Info).CompareTo(GetCurrentRankSortValue(b.Info));
                                if (cmp == 0)
                                    cmp = string.Compare(GetFcMemberRankLabel(a.Info), GetFcMemberRankLabel(b.Info), StringComparison.OrdinalIgnoreCase);
                                break;
                            case 7: cmp = string.Compare(a.Info?.FcName ?? "", b.Info?.FcName ?? "", StringComparison.OrdinalIgnoreCase); break;
                            case 8:
                                var aFc = a.Info != null && a.Info.FCID != 0;
                                var bFc = b.Info != null && b.Info.FCID != 0;
                                cmp = aFc.CompareTo(bFc); break;
                            case 9:
                                cmp = HasPersonalEstate(a.Info).CompareTo(HasPersonalEstate(b.Info)); break;
                            case 10:
                                var aLi = a.Info?.LastLoggedIn ?? DateTime.MinValue;
                                var bLi = b.Info?.LastLoggedIn ?? DateTime.MinValue;
                                cmp = aLi.CompareTo(bLi); break;
                            default: cmp = a.OrigIdx.CompareTo(b.OrigIdx); break;
                        }

                        if (cmp == 0)
                        {
                            cmp = string.Compare(a.CharName, b.CharName, StringComparison.OrdinalIgnoreCase);
                            if (cmp == 0)
                                cmp = a.OrigIdx.CompareTo(b.OrigIdx);
                        }

                        return ascending ? cmp : -cmp;
                    });
                }
            }

            var displayIndex = 0;
            foreach (var (i, charName, world, regionDc, info) in filtered)
            {
                displayIndex++;
                ImGui.TableNextRow();

                // Checkbox
                ImGui.TableNextColumn();
                var selected = reloggerSelectedIndices.Contains(i);
                if (ImGui.Checkbox($"##sel{i}", ref selected))
                {
                    if (selected) reloggerSelectedIndices.Add(i);
                    else reloggerSelectedIndices.Remove(i);
                }

                // Index
                ImGui.TableNextColumn();
                ImGui.Text(displayIndex.ToString());

                // Name
                ImGui.TableNextColumn();
                var displayCharName = GetDisplayCharacterKey(charName, anonymizeCharacters);
                ImGui.Text(displayCharName);
                if (info != null && ImGui.IsItemHovered())
                {
                    using (ImRaii.Tooltip())
                    {
                        ImGui.Text(displayCharName);
                        ImGui.Separator();
                        ImGui.Text(global::XASlave.Localization.UiLocale.FormatKey("SCF6D4FE7FB495393", info.HighestLevel));
                        ImGui.Text(global::XASlave.Localization.UiLocale.FormatKey("S1362AE4BE63316A7", info.Gil));
                        var rankLabel = GetFcMemberRankLabelMessage(info).Display;
                        if (!string.IsNullOrEmpty(rankLabel))
                            ImGui.Text(global::XASlave.Localization.UiLocale.FormatKey("SEAAE09D72FCA210C", rankLabel));
                        if (!string.IsNullOrEmpty(info.FcName))
                            ImGui.Text(global::XASlave.Localization.UiLocale.FormatKey("S83823F76B1EDDF94", info.FcName));
                        if (!string.IsNullOrWhiteSpace(info.PersonalEstate))
                            ImGui.Text(global::XASlave.Localization.UiLocale.FormatKey("S03CB04B40DCEE607", info.PersonalEstate));
                        if (info.LastLoggedIn != DateTime.MinValue)
                            ImGui.Text(global::XASlave.Localization.UiLocale.FormatKey("S2C0B7ACB3CF2C8C8", info.LastLoggedIn.ToLocalTime()));
                    }
                }

                // Mark characters AutoRetainer has no data for - they cannot be relogged.
                if (info != null && info.FoundInAutoRetainer == false)
                {
                    ImGui.SameLine();
                    ImGui.TextColored(new Vector4(1.0f, 0.4f, 0.4f, 1.0f), global::XASlave.Localization.UiLocale.Get("S029F15BB9567E1F5"));
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(global::XASlave.Localization.UiLocale.Get("S078561B9A82CFD72"));
                }

                // Region / DC
                ImGui.TableNextColumn();
                ImGui.TextDisabled(regionDc);

                // Level
                ImGui.TableNextColumn();
                if (info != null && info.HighestLevel > 0)
                    ImGui.Text(info.HighestLevel.ToString());
                else
                    ImGui.TextDisabled("-");

                // Gil
                ImGui.TableNextColumn();
                if (info != null && info.Gil > 0)
                    ImGui.Text(global::XASlave.Localization.UiLocale.FormatKey("SDB3BB14865C18617", info.Gil));
                else
                    ImGui.TextDisabled("-");

                // Current Rank
                ImGui.TableNextColumn();
                var currentRankLabel = GetFcMemberRankLabelMessage(info).Display;
                if (!string.IsNullOrEmpty(currentRankLabel))
                    ImGui.TextDisabled(currentRankLabel);
                else
                    ImGui.TextDisabled("-");

                // FC
                ImGui.TableNextColumn();
                if (info != null && !string.IsNullOrEmpty(info.FcName))
                    ImGui.TextDisabled(info.FcName);
                else
                    ImGui.TextDisabled("-");

                // In FC
                ImGui.TableNextColumn();
                if (info != null && info.FCID != 0)
                    ImGui.TextColored(new Vector4(0.4f, 1.0f, 0.4f, 1.0f), global::XASlave.Localization.UiLocale.Get("S85A39AB345D672FF"));
                else
                    ImGui.TextDisabled("-");

                // Personal
                ImGui.TableNextColumn();
                if (HasPersonalEstate(info))
                {
                    ImGui.TextColored(new Vector4(0.4f, 1.0f, 0.4f, 1.0f), global::XASlave.Localization.UiLocale.Get("S85A39AB345D672FF"));
                    if (ImGui.IsItemHovered() && info != null)
                        ImGui.SetTooltip(info.PersonalEstate);
                }
                else
                {
                    ImGui.TextDisabled("-");
                }

                // Last Logged In
                ImGui.TableNextColumn();
                if (info != null && info.LastLoggedIn != DateTime.MinValue)
                {
                    var days = (int)(DateTime.UtcNow - info.LastLoggedIn).TotalDays;
                    var label = days == 0 ? "Today" : days == 1 ? "1 day" : $"{days} days";
                    if (days > 30)
                        ImGui.TextColored(new Vector4(1.0f, 0.4f, 0.4f, 1.0f), label);
                    else if (days > 7)
                        ImGui.TextColored(new Vector4(1.0f, 0.8f, 0.3f, 1.0f), label);
                    else
                        ImGui.TextDisabled(label);
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(global::XASlave.Localization.UiLocale.FormatKey("S4F55E7F945A50D21", info.LastLoggedIn.ToLocalTime()));
                }
                else
                    ImGui.TextDisabled("\u2014");

                // Remove button
                ImGui.TableNextColumn();
                using (ImRaii.PushColor(ImGuiCol.Text, new Vector4(1.0f, 0.4f, 0.4f, 1.0f)))
                {
                    if (global::XASlave.Localization.UiNative.SmallButton((global::XASlave.Localization.UiLocale.Native("S4B68AB3847FEDA7D") + $"##rm{i}")))
                    {
                        chars.RemoveAt(i);
                        reloggerSelectedIndices.Remove(i);
                        var newSet = new HashSet<int>();
                        foreach (var idx in reloggerSelectedIndices)
                            newSet.Add(idx > i ? idx - 1 : idx);
                        reloggerSelectedIndices.Clear();
                        foreach (var idx in newSet) reloggerSelectedIndices.Add(idx);
                        cfg.Save();
                        break;
                    }
                }
            }


        }

        ImGui.Spacing();

        // Add character input
        ImGui.SetNextItemWidth(Scale(250f));
        var enterPressed = ImGui.InputTextWithHint("##RelogAdd", global::XASlave.Localization.UiLocale.Get("SF32C73F5DCC35D82"), ref reloggerAddInput, 128, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        if ((global::XASlave.Localization.UiNative.Button(global::XASlave.Localization.UiLocale.Native("S9FD728C66C9A256B")) || enterPressed) && !string.IsNullOrWhiteSpace(reloggerAddInput))
        {
            var trimmed = reloggerAddInput.Trim();
            if (!chars.Contains(trimmed))
            {
                chars.Add(trimmed);
                cfg.Save();
            }
            reloggerAddInput = string.Empty;
        }

        ImGui.SameLine();
        ImGui.TextDisabled(global::XASlave.Localization.UiLocale.Get("S1B7CB3CFDA6217B9"));

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // -- Per-Character Action Config --
        ImGui.TextColored(new Vector4(0.4f, 0.8f, 1.0f, 1.0f), global::XASlave.Localization.UiLocale.Get("SD077709C2945CC78"));
        ImGui.Spacing();

        var changed = false;
        var v1 = cfg.ReloggerDoTextAdvance;
        var v2 = cfg.ReloggerDoRemoveSprout;
        var v3 = cfg.ReloggerDoOpenInventory;
        var v4 = cfg.ReloggerDoOpenArmouryChest;
        var v5 = cfg.ReloggerDoOpenSaddlebags;
        var v6 = cfg.ReloggerDoOpenJournal;
        var v7 = cfg.ReloggerDoReturnToHome;
        var v8 = cfg.ReloggerDoCollectPersonalPlotInfo;
        var v9 = cfg.ReloggerDoReturnToFc;
        var v10 = cfg.ReloggerDoParseForXaDatabase;
        var v11 = cfg.ReloggerDoLogoutOnComplete;
        var v12 = cfg.ReloggerDoKillGameOnComplete;
        var v13 = cfg.ReloggerDoEnableArMultiOnComplete;
        var discardItems = cfg.ReloggerDoDiscardItems;
        var expertDelivery = cfg.ReloggerDoExpertDelivery;

        changed |= global::XASlave.Localization.UiNative.Checkbox(global::XASlave.Localization.UiLocale.Native("S799FDA81A78E3803"), ref v1);
        changed |= global::XASlave.Localization.UiNative.Checkbox(global::XASlave.Localization.UiLocale.Native("S4714B2D36A35833C"), ref v2);
        changed |= global::XASlave.Localization.UiNative.Checkbox(global::XASlave.Localization.UiLocale.Native("S166DBD737506990A"), ref v3);
        changed |= global::XASlave.Localization.UiNative.Checkbox(global::XASlave.Localization.UiLocale.Native("S53649CACF2611F56"), ref v4);
        changed |= global::XASlave.Localization.UiNative.Checkbox(global::XASlave.Localization.UiLocale.Native("S04135E2D90F4F408"), ref v5);
        changed |= global::XASlave.Localization.UiNative.Checkbox(global::XASlave.Localization.UiLocale.Native("SF7B51D61398CF038"), ref v6);
        changed |= global::XASlave.Localization.UiNative.Checkbox(global::XASlave.Localization.UiLocale.Native("S40B6593737459861"), ref discardItems);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(global::XASlave.Localization.UiLocale.Get("SACE9F8F24B44B0A3"));
        changed |= global::XASlave.Localization.UiNative.Checkbox(global::XASlave.Localization.UiLocale.Native("S1919D01E40553981"), ref expertDelivery);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(global::XASlave.Localization.UiLocale.Get("SE71E68B2095938FD"));
        if (discardItems || expertDelivery)
            ImGui.TextDisabled(global::XASlave.Localization.UiLocale.Get("S1C9E329A3A6F81B2"));
        changed |= global::XASlave.Localization.UiNative.Checkbox(global::XASlave.Localization.UiLocale.Native("S621D93AD01358374"), ref v7);
        changed |= global::XASlave.Localization.UiNative.Checkbox(global::XASlave.Localization.UiLocale.Native("SC3068C461A6D4E55"), ref v8);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(global::XASlave.Localization.UiLocale.Get("S42F6E4BE996AE7F4"));
        changed |= global::XASlave.Localization.UiNative.Checkbox(global::XASlave.Localization.UiLocale.Native("S45CB3AAD43EE350D"), ref v9);
        changed |= global::XASlave.Localization.UiNative.Checkbox(global::XASlave.Localization.UiLocale.Native("SD46EE40E0A0D26E7"), ref v10);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(global::XASlave.Localization.UiLocale.Get("S2DF64D3CBE4FDB09"));
        changed |= DrawSharedCompletionAndLogFooter("relogger", "relogger", ref v11, ref v12, ref v13, ref reloggerShowLog, runner);

        if (changed)
        {
            cfg.ReloggerDoTextAdvance = v1;
            cfg.ReloggerDoRemoveSprout = v2;
            cfg.ReloggerDoOpenInventory = v3;
            cfg.ReloggerDoOpenArmouryChest = v4;
            cfg.ReloggerDoOpenSaddlebags = v5;
            cfg.ReloggerDoOpenJournal = v6;
            cfg.ReloggerDoDiscardItems = discardItems;
            cfg.ReloggerDoExpertDelivery = expertDelivery;
            cfg.ReloggerDoReturnToHome = v7;
            cfg.ReloggerDoCollectPersonalPlotInfo = v8;
            cfg.ReloggerDoReturnToFc = v9;
            cfg.ReloggerDoParseForXaDatabase = v10;
            cfg.ReloggerDoLogoutOnComplete = v11;
            cfg.ReloggerDoKillGameOnComplete = v12;
            cfg.ReloggerDoEnableArMultiOnComplete = v13;
            cfg.Save();
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // -- Log output --
        // Status display
        if (runner.CurrentTaskName == "Monthly Relogger" && runner.StatusText == "Complete")
        {
            ImGui.Spacing();
            var failedCount = runner.FailedCharacters.Count;
            var incompleteCount = runner.IncompleteCharacters.Count;
            if (failedCount > 0 || incompleteCount > 0)
                ImGui.TextColored(new Vector4(1.0f, 0.8f, 0.3f, 1.0f),
                    global::XASlave.Localization.UiLocale.FormatKey("S8F45C73568B86076", failedCount, incompleteCount));
            else
                ImGui.TextColored(new Vector4(0.4f, 1.0f, 0.4f, 1.0f), global::XASlave.Localization.UiLocale.Get("S7CC34A2A7E677B64"));
        }
    }

    /// <summary>Snapshot the current relogger run state so it persists after the task finishes.</summary>
    private void CaptureReloggerSnapshot(Services.TaskRunner runner)
    {
        reloggerLastRunList.Clear();
        reloggerLastRunList.AddRange(reloggerRunList);
        reloggerLastRunFailed.Clear();
        reloggerLastRunFailed.AddRange(runner.FailedCharacters);
        reloggerLastRunIncomplete.Clear();
        reloggerLastRunIncomplete.AddRange(runner.IncompleteCharacters);
        reloggerLastRunDurations.Clear();
        foreach (var entry in runner.ItemDurations)
            reloggerLastRunDurations[entry.Key] = entry.Value;
        reloggerLastRunCompleted = runner.CompletedItems;
        reloggerHasLastRunSnapshot = reloggerLastRunList.Count > 0;
    }

    /// <summary>
    /// Draws the last completed relogger run (kept until the user clears results) so failed (red)
    /// and incomplete (purple) characters stay reviewable after logout / completion tasks run.
    /// </summary>
    private void DrawReloggerLastRunSnapshot()
    {
        if (!reloggerHasLastRunSnapshot || reloggerLastRunList.Count == 0)
            return;

        ImGui.Spacing();
        ImGui.TextDisabled(global::XASlave.Localization.UiLocale.Get("S1ACFE83F8AFE17F9"));
        var eta = GetReloggerEtaLabel(reloggerLastRunList, reloggerLastRunDurations);
        if (!string.IsNullOrWhiteSpace(eta))
            ImGui.TextDisabled(eta);
        DrawReloggerProcessingList(reloggerLastRunList, reloggerLastRunCompleted, reloggerLastRunFailed, reloggerLastRunIncomplete, reloggerLastRunDurations);

        var failedCount = reloggerLastRunFailed.Count;
        var incompleteCount = reloggerLastRunIncomplete.Count;
        if (failedCount > 0 || incompleteCount > 0)
            ImGui.TextDisabled(global::XASlave.Localization.UiLocale.FormatKey("S0F3B115C85A29873", failedCount, incompleteCount));

        if (global::XASlave.Localization.UiNative.Button((global::XASlave.Localization.UiLocale.Native("S9D613B6C8ECDCA7D") + "##reloggerClearResults")))
        {
            reloggerHasLastRunSnapshot = false;
            reloggerLastRunList.Clear();
            reloggerLastRunFailed.Clear();
            reloggerLastRunIncomplete.Clear();
            reloggerLastRunDurations.Clear();
            reloggerLastRunCompleted = 0;
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
    }

    /// <summary>Get the selected character names in sorted order.</summary>
    private List<string> GetSelectedReloggerCharacters()
    {
        var chars = plugin.Configuration.ReloggerCharacters;
        return reloggerSelectedIndices
            .Where(i => i >= 0 && i < chars.Count
                && IsAutoRetainerCharacterAllowed(chars[i], plugin.Configuration.ReloggerHonorArExclusions))
            .OrderBy(i =>
            {
                var parts = chars[i].Split('@');
                var world = parts.Length > 1 ? parts[1] : "";
                return WorldData.GetSortKey(world);
            })
            .Select(i => chars[i])
            .ToList();
    }

    private void SelectReloggerStaleCharacters(int staleDays)
    {
        var cfg = plugin.Configuration;
        var chars = cfg.ReloggerCharacters;

        for (int i = 0; i < chars.Count; i++)
        {
            var cn = chars[i];
            if (!IsAutoRetainerCharacterAllowed(cn, cfg.ReloggerHonorArExclusions))
                continue;
            cfg.ReloggerCharacterInfo.TryGetValue(cn, out var info);
            if (info == null || info.LastLoggedIn == default)
            {
                reloggerSelectedIndices.Add(i);
                continue;
            }

            if ((DateTime.UtcNow - info.LastLoggedIn).TotalDays > staleDays)
                reloggerSelectedIndices.Add(i);
        }
    }

    private void SelectVisibleReloggerCharacters(Func<ReloggerCharacterData?, bool> predicate)
    {
        var cfg = plugin.Configuration;
        var chars = cfg.ReloggerCharacters;
        for (int i = 0; i < chars.Count; i++)
        {
            var charName = chars[i];
            if (!IsAutoRetainerCharacterAllowed(charName, cfg.ReloggerHonorArExclusions))
                continue;
            var world = GetWorldFromKey(charName);
            var regionDc = WorldData.GetRegionDcLabel(world);
            if (!MatchesRegionFilter(world, cfg.ReloggerRegionFilter))
                continue;
            if (!string.IsNullOrEmpty(reloggerSearchFilter)
                && !charName.Contains(reloggerSearchFilter, StringComparison.OrdinalIgnoreCase)
                && !regionDc.Contains(reloggerSearchFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            cfg.ReloggerCharacterInfo.TryGetValue(charName, out var info);
            if (predicate(info))
                reloggerSelectedIndices.Add(i);
        }
    }

    private static string GetReloggerStaleTooltipText(int staleDays)
    {
        return global::XASlave.Localization.UiLocale.FormatKey("SAD5DAFFFF1A38040", staleDays);
    }

    /// <summary>Start the Monthly Relogger task with the given character list.</summary>
    private void StartMonthlyRelogger(List<string> characters)
    {
        characters = characters.Where(character =>
            IsAutoRetainerCharacterAllowed(character, plugin.Configuration.ReloggerHonorArExclusions)).ToList();
        if (characters.Count == 0)
            return;

        reloggerTask = new MonthlyReloggerTask(plugin)
        {
            DoEnableTextAdvance = plugin.Configuration.ReloggerDoTextAdvance,
            DoRemoveSprout = plugin.Configuration.ReloggerDoRemoveSprout,
            DoOpenInventory = plugin.Configuration.ReloggerDoOpenInventory,
            DoOpenArmouryChest = plugin.Configuration.ReloggerDoOpenArmouryChest,
            DoOpenSaddlebags = plugin.Configuration.ReloggerDoOpenSaddlebags,
            DoOpenJournal = plugin.Configuration.ReloggerDoOpenJournal,
            DoDiscardItems = plugin.Configuration.ReloggerDoDiscardItems,
            DoExpertDelivery = plugin.Configuration.ReloggerDoExpertDelivery,
            DoReturnToHome = plugin.Configuration.ReloggerDoReturnToHome,
            DoCollectPersonalPlotInfo = plugin.Configuration.ReloggerDoCollectPersonalPlotInfo,
            DoReturnToFc = plugin.Configuration.ReloggerDoReturnToFc,
            DoParseForXaDatabase = plugin.Configuration.ReloggerDoParseForXaDatabase,
            DoLogoutOnComplete = plugin.Configuration.ReloggerDoLogoutOnComplete,
            DoKillGameOnComplete = plugin.Configuration.ReloggerDoKillGameOnComplete,
            DoEnableArMultiOnComplete = plugin.Configuration.ReloggerDoEnableArMultiOnComplete,
        };

        // Store the full ordered list for UI display during the run
        reloggerRunList = new List<string>(characters);

        var runTask = reloggerTask;
        var steps = runTask.BuildSteps(characters, plugin.TaskRunner, onCharacterCompleted: (charName) =>
        {
            // Deselect by finding the index of charName in the full list and removing from selected set
            var allChars = plugin.Configuration.ReloggerCharacters;
            var idx = allChars.IndexOf(charName);
            if (idx >= 0)
                reloggerSelectedIndices.Remove(idx);
        });
        if (plugin.TaskRunner.Start(global::XASlave.Localization.UiMessage.Key("S4D398C5A9609297E"), steps, totalItems: characters.Count, suppressLogoutCancel: true,
            onTerminal: runTask.EndInventoryOperation, haltOnStepError: runTask.DoDiscardItems || runTask.DoExpertDelivery))
        {
            HaltAutoCollectionForPriorityTask("Monthly Relogger");
            AutoOpenTaskLogIfVerbose(ref reloggerShowLog);
        }
    }

    /// <summary>
    /// Import all characters from AutoRetainer's DefaultConfig.json.
    /// Reads OfflineData entries and adds them as "Name@World" to the character list.
    /// Persists AR data (Lv, Gil, FC, FCID) into ReloggerCharacterInfo for permanent display.
    /// </summary>
    private void ImportFromAutoRetainer(bool honorExclusions)
    {
        try
        {
            var arChars = ReadAutoRetainerCharactersForTask(honorExclusions);
            if (arChars.Count == 0)
            {
                arImportStatus = global::XASlave.Localization.UiMessage.Store(ref arImportStatusUiMessage, global::XASlave.Localization.UiMessage.Concat(global::XASlave.Localization.UiMessage.Key("S5F3A3118607810DC"), ((honorExclusions ? plugin.ArConfigReader.ExclusionStatusMessage : global::XASlave.Localization.UiMessage.Value(string.Empty)))));
                arImportStatusExpiry = DateTime.UtcNow.AddSeconds(8);
                return;
            }

            var cfg = plugin.Configuration;
            var added = 0;

            foreach (var c in arChars)
            {
                var key = $"{c.Name}@{c.World}";

                // Add to character list if not already present
                if (!cfg.ReloggerCharacters.Contains(key))
                {
                    cfg.ReloggerCharacters.Add(key);
                    added++;
                }

                // Persist AR data into ReloggerCharacterInfo
                UpdateCharacterInfo(cfg, key, c);
            }

            // Migrate legacy CID-based LastSeen into ReloggerCharacterInfo
            MigrateLegacyLastSeen(cfg, arChars);

            // Flag any list characters AutoRetainer has no data for (manually added / unknown)
            MarkAutoRetainerPresence(cfg, arChars);

            cfg.Save();

            arImportStatus = global::XASlave.Localization.UiMessage.Store(ref arImportStatusUiMessage, (added > 0 ? global::XASlave.Localization.UiMessage.Format("SAFF25205F56B2E82", added, arChars.Count) : global::XASlave.Localization.UiMessage.Format("SECB3F6AE67AFB0B6", arChars.Count)));
            if (honorExclusions)
                arImportStatus = global::XASlave.Localization.UiMessage.Store(ref arImportStatusUiMessage, global::XASlave.Localization.UiMessage.Concat(global::XASlave.Localization.UiMessage.Capture(ref arImportStatusUiMessage, arImportStatus), plugin.ArConfigReader.ExclusionStatusMessage));
            arImportStatusExpiry = DateTime.UtcNow.AddSeconds(8);

            Plugin.Log.Information($"[XASlave] AR Import: {arChars.Count} characters loaded, {added} new added, persistent data updated.");
        }
        catch (Exception ex)
        {
            arImportStatus = global::XASlave.Localization.UiMessage.Store(ref arImportStatusUiMessage, global::XASlave.Localization.UiMessage.Format("S002C95411A310E05", ex.Message));
            arImportStatusExpiry = DateTime.UtcNow.AddSeconds(8);
            Plugin.Log.Error($"[XASlave] AR Import error: {ex.Message}");
        }
    }

    /// <summary>
    /// Refresh AR data for all characters in the list.
    /// Updates persistent Lv/Gil/FC columns without adding/removing characters.
    /// </summary>
    private void RefreshArCharacterCache(bool honorExclusions)
    {
        try
        {
            var arChars = ReadAutoRetainerCharactersForTask(honorExclusions);
            var cfg = plugin.Configuration;
            var updated = 0;

            foreach (var c in arChars)
            {
                var key = $"{c.Name}@{c.World}";
                UpdateCharacterInfo(cfg, key, c);
                updated++;
            }

            MigrateLegacyLastSeen(cfg, arChars);
            MarkAutoRetainerPresence(cfg, arChars);
            cfg.Save();

            var notFound = cfg.ReloggerCharacters.Count(k =>
                cfg.ReloggerCharacterInfo.TryGetValue(k, out var d) && d.FoundInAutoRetainer == false);
            arImportStatus = global::XASlave.Localization.UiMessage.Store(ref arImportStatusUiMessage, (notFound > 0 ? global::XASlave.Localization.UiMessage.Format("S045902FB9A4ADB5F", updated, notFound) : global::XASlave.Localization.UiMessage.Format("S93AEB39B4CBECAB7", updated)));
            if (honorExclusions)
                arImportStatus = global::XASlave.Localization.UiMessage.Store(ref arImportStatusUiMessage, global::XASlave.Localization.UiMessage.Concat(global::XASlave.Localization.UiMessage.Capture(ref arImportStatusUiMessage, arImportStatus), plugin.ArConfigReader.ExclusionStatusMessage));
            arImportStatusExpiry = DateTime.UtcNow.AddSeconds(5);
        }
        catch (Exception ex)
        {
            arImportStatus = global::XASlave.Localization.UiMessage.Store(ref arImportStatusUiMessage, global::XASlave.Localization.UiMessage.Format("SB4FA16D87D7EB0B3", ex.Message));
            arImportStatusExpiry = DateTime.UtcNow.AddSeconds(8);
        }
    }

    /// <summary>
    /// Update or create persistent character data from an ArCharacterInfo entry.
    /// Preserves existing LastLoggedIn timestamp if already set.
    /// </summary>
    private static void UpdateCharacterInfo(Configuration cfg, string key, AutoRetainerConfigReader.ArCharacterInfo ar)
    {
        if (!cfg.ReloggerCharacterInfo.TryGetValue(key, out var data))
            data = new ReloggerCharacterData();

        data.CID = ar.CID;
        data.HighestLevel = ar.HighestLevel;
        if (ar.JobLevels.Length > 0) data.CrafterLevels = ReadArCrafterLevels(ar.JobLevels);
        data.Gil = ar.Gil;
        data.FcName = ar.FcName;
        if (data.FCID != ar.FCID)
            data.FcPoints = null;
        data.FCID = ar.FCID;
        data.CurrentWorld = ar.CurrentWorld;
        data.RetainerCount = ar.RetainerCount;
        data.SubmarineCount = ar.SubmarineCount;
        data.SubmarineBuilds = new List<string>(ar.SubmarineBuilds);
        data.FoundInAutoRetainer = true;
        cfg.ReloggerCharacterInfo[key] = data;
    }

    /// <summary>
    /// Records, for every character in the relogger list, whether AutoRetainer's config
    /// currently has data for it. Characters NOT present in AR cannot be relogged via
    /// /ays relog (they will fail to log in), so they are flagged for a "(not found in AR)"
    /// marker. Must be called after the AR characters have been processed.
    /// </summary>
    private static void MarkAutoRetainerPresence(Configuration cfg, List<AutoRetainerConfigReader.ArCharacterInfo> arChars)
    {
        var arKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in arChars)
            arKeys.Add($"{c.Name}@{c.World}");

        foreach (var key in cfg.ReloggerCharacters)
        {
            if (!cfg.ReloggerCharacterInfo.TryGetValue(key, out var data))
            {
                data = new ReloggerCharacterData();
                cfg.ReloggerCharacterInfo[key] = data;
            }
            data.FoundInAutoRetainer = arKeys.Contains(key);
        }
    }

    /// <summary>
    /// Migrate legacy CID-based ReloggerLastSeen into ReloggerCharacterInfo.
    /// Only runs if there are entries to migrate. Clears legacy dict after migration.
    /// </summary>
    private static void MigrateLegacyLastSeen(Configuration cfg, List<AutoRetainerConfigReader.ArCharacterInfo> arChars)
    {
        if (cfg.ReloggerLastSeen.Count == 0) return;

        foreach (var ar in arChars)
        {
            if (ar.CID == 0) continue;
            if (!cfg.ReloggerLastSeen.TryGetValue(ar.CID, out var lastSeen)) continue;

            var key = $"{ar.Name}@{ar.World}";
            if (cfg.ReloggerCharacterInfo.TryGetValue(key, out var data))
            {
                if (data.LastLoggedIn == DateTime.MinValue || lastSeen > data.LastLoggedIn)
                    data.LastLoggedIn = lastSeen;
            }
        }

        cfg.ReloggerLastSeen.Clear();
    }

    /// <summary>
    /// Shared helper: import characters from AutoRetainer into a target list and update shared data.
    /// Returns (added, total) count.
    /// </summary>
    private (int Added, int Total) ImportCharactersFromArToList(List<string> targetList, bool honorExclusions = false)
    {
        var arChars = ReadAutoRetainerCharactersForTask(honorExclusions);
        var cfg = plugin.Configuration;
        var added = 0;

        foreach (var c in arChars)
        {
            var key = $"{c.Name}@{c.World}";
            if (!targetList.Contains(key))
            {
                targetList.Add(key);
                added++;
            }
            UpdateCharacterInfo(cfg, key, c);
        }

        MigrateLegacyLastSeen(cfg, arChars);
        MarkAutoRetainerPresence(cfg, arChars);
        cfg.Save();
        return (added, arChars.Count);
    }

    /// <summary>
    /// Pull character data from XA Database SQLite file.
    /// Updates ReloggerCharacterInfo with Lv, Gil, FC, Last Logged In, treasure value,
    /// and repair kit / ceruleum tank counts for all known characters.
    /// Uses the DB path from XA.Database.GetDbPath IPC, then reads SQLite directly.
    /// </summary>
    private void PullXaDatabaseInfo(Action? afterApply = null, Func<bool>? shouldApply = null)
    {
        if (isDisposed || workerCts.IsCancellationRequested)
            return;
        if (shouldApply == null)
            xaDbPullHasManualRequest = true;
        if (afterApply != null)
        {
            lock (xaDbPullSync)
                xaDbPullCallbacks.Add(afterApply);
        }

        if (System.Threading.Interlocked.CompareExchange(ref xaDbPullRunning, 1, 0) != 0)
        {
            arImportStatus = global::XASlave.Localization.UiMessage.Store(ref arImportStatusUiMessage, global::XASlave.Localization.UiMessage.Key("S38293A646AB3C960"));
            arImportStatusExpiry = DateTime.UtcNow.AddSeconds(5);
            return;
        }

        arImportStatus = global::XASlave.Localization.UiMessage.Store(ref arImportStatusUiMessage, global::XASlave.Localization.UiMessage.Key("S75BF3F0F2BD463CD"));
        arImportStatusExpiry = DateTime.UtcNow.AddSeconds(30);
        if (!RunWorker("XA Database pull", async token =>
        {
            var finishedOnGameThread = false;
            try
            {
                var pathRequest = await Plugin.RunOnGameThread(() =>
                {
                    token.ThrowIfCancellationRequested();
                    if (isDisposed || (!xaDbPullHasManualRequest && !(shouldApply?.Invoke() ?? true)))
                    {
                        // Release while still on the game thread so a later manual request
                        // starts its own read instead of joining this discarded request.
                        FinishXaDatabasePull();
                        finishedOnGameThread = true;
                        return (ShouldRead: false, Path: string.Empty, Supplies: Array.Empty<uint>());
                    }
                    return (ShouldRead: true, Path: plugin.IpcClient.GetDbPath(), Supplies: ActiveCrafterProfile.Supplies.Keys.ToArray());
                });
                if (!pathRequest.ShouldRead)
                    return;
                var dbPath = pathRequest.Path;
                if (string.IsNullOrWhiteSpace(dbPath) || !System.IO.File.Exists(dbPath))
                    throw new System.IO.FileNotFoundException("XA Database file not found.", dbPath);

                var rows = ReadXaDatabaseRows(dbPath, token, pathRequest.Supplies);
                await Plugin.RunOnGameThread(() =>
                {
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        if (!isDisposed && (xaDbPullHasManualRequest || (shouldApply?.Invoke() ?? true)))
                            ApplyXaDatabaseRows(rows, dbPath);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        if (!isDisposed)
                        {
                            arImportStatus = global::XASlave.Localization.UiMessage.Store(ref arImportStatusUiMessage, global::XASlave.Localization.UiMessage.Format("S7290DDF827F3EF7C", ex.Message));
                            arImportStatusExpiry = DateTime.UtcNow.AddSeconds(8);
                            Plugin.Log.Error(ex, "[XASlave] Applying XA Database rows failed.");
                        }
                    }
                    finally
                    {
                        FinishXaDatabasePull();
                        finishedOnGameThread = true;
                    }
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                await Plugin.RunOnGameThread(() =>
                {
                    try
                    {
                        if (!isDisposed && !token.IsCancellationRequested && (xaDbPullHasManualRequest || (shouldApply?.Invoke() ?? true)))
                        {
                            arImportStatus = global::XASlave.Localization.UiMessage.Store(ref arImportStatusUiMessage, global::XASlave.Localization.UiMessage.Format("S7290DDF827F3EF7C", ex.Message));
                            arImportStatusExpiry = DateTime.UtcNow.AddSeconds(8);
                            Plugin.Log.Error(ex, "[XASlave] PullXaDatabaseInfo failed.");
                        }
                    }
                    finally
                    {
                        FinishXaDatabasePull();
                        finishedOnGameThread = true;
                    }
                });
            }
            finally
            {
                if (!finishedOnGameThread)
                    FinishXaDatabasePull();
            }
        }))
        {
            FinishXaDatabasePull();
        }
    }

    private void FinishXaDatabasePull()
    {
        // Failed, cancelled or rejected reads must not leak callbacks into a later read.
        lock (xaDbPullSync)
            xaDbPullCallbacks.Clear();
        xaDbPullHasManualRequest = false;
        System.Threading.Interlocked.Exchange(ref xaDbPullRunning, 0);
    }

    private static List<XaDatabaseCharacterRow> ReadXaDatabaseRows(
        string dbPath,
        System.Threading.CancellationToken token, uint[] supplies)
    {
        var rows = new List<XaDatabaseCharacterRow>();
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        conn.Open();
        var jobsColumn = HasXaDatabaseColumn(conn, token, "jobs_json") ? "jobs_json" : "NULL";
        var fcPointsColumn = HasXaDatabaseColumn(conn, token, "fc_points") ? "fc_points" : "NULL";
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"
            SELECT content_id, character_name, world, updated_utc,
                   personal_estate, apartment, gil,
                   {jobsColumn} AS jobs_json, highest_job_level AS highest_level,
                   fc_name, fc_id, {fcPointsColumn} AS fc_points, fc_estate, retainer_count,
                   free_company_json, fc_members_json, inventory_summaries_json,
                   snapshot_version, inventory_json, saddlebag_json, crystals_json,
                   armoury_json, equipped_json, items_json, listings_json, retainer_items_json
            FROM xa_characters
            ORDER BY character_name";

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var name = ReadDatabaseString(reader["character_name"]);
            var world = ReadDatabaseString(reader["world"]);
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(world))
                continue;

            var data = new ReloggerCharacterData
            {
                CID = ReadDatabaseInt64(reader["content_id"]),
                HighestLevel = Math.Max(0, ReadDatabaseInt32(reader["highest_level"])),
                CrafterLevels = ReadSnapshotCrafterLevels(ReadDatabaseString(reader["jobs_json"])),
                Gil = Math.Max(0, ReadDatabaseInt32(reader["gil"])),
                FcName = ReadDatabaseString(reader["fc_name"]),
                FCID = ReadDatabaseInt64(reader["fc_id"]),
                PersonalEstate = ReadDatabaseString(reader["personal_estate"]),
                Apartment = ReadDatabaseString(reader["apartment"]),
                FcEstate = ReadDatabaseString(reader["fc_estate"]),
                RetainerCount = Math.Max(0, ReadDatabaseInt32(reader["retainer_count"])),
            };

            data.FcPoints = ReadXaDatabaseFcPoints(data.FCID, reader["fc_points"]);
            UpdateCharacterFcMemberRank(data, name, world, ReadDatabaseString(reader["fc_members_json"]));
            UpdateCharacterFreeCompanyRank(data, ReadDatabaseString(reader["free_company_json"]));
            UpdateCharacterInventorySummary(data, ReadDatabaseString(reader["inventory_summaries_json"]));
            UpdateCharacterItemHoldings(
                data, supplies,
                Math.Max(0, ReadDatabaseInt32(reader["snapshot_version"])),
                ReadDatabaseString(reader["inventory_json"]),
                ReadDatabaseString(reader["saddlebag_json"]),
                ReadDatabaseString(reader["crystals_json"]),
                ReadDatabaseString(reader["armoury_json"]),
                ReadDatabaseString(reader["equipped_json"]),
                ReadDatabaseString(reader["items_json"]),
                ReadDatabaseString(reader["listings_json"]),
                ReadDatabaseString(reader["retainer_items_json"]));

            var lastSeenText = ReadDatabaseString(reader["updated_utc"]);
            if (DateTime.TryParse(lastSeenText, null, System.Globalization.DateTimeStyles.AssumeUniversal, out var lastSeen))
            {
                data.XaDatabaseSnapshotUpdatedUtc = lastSeen.ToUniversalTime();
                data.LastLoggedIn = data.XaDatabaseSnapshotUpdatedUtc;
            }

            rows.Add(new($"{name}@{world}", data));
        }

        return rows;
    }

    private void ApplyXaDatabaseRows(IReadOnlyList<XaDatabaseCharacterRow> rows, string dbPath)
    {
        var cfg = plugin.Configuration;
        foreach (var row in rows)
        {
            if (cfg.ReloggerCharacterInfo.TryGetValue(row.Key, out var existing))
            {
                row.Data.CrafterLevels ??= existing.CrafterLevels;
                if (row.Data.CrafterLevels is { } levels && existing.CrafterLevels is { } cached)
                {
                    if (levels.BattleLevel == null) (levels.BattleLevel, levels.BattleClass) = (cached.BattleLevel, cached.BattleClass);
                    if (levels.CraftingLevel == null) (levels.CraftingLevel, levels.CraftingClass) = (cached.CraftingLevel, cached.CraftingClass);
                    levels.BlacksmithLevel ??= cached.BlacksmithLevel;
                }
                row.Data.CurrentWorld = existing.CurrentWorld;
                row.Data.SubmarineCount = existing.SubmarineCount;
                row.Data.SubmarineBuilds = existing.SubmarineBuilds ?? new List<string>();
                row.Data.FoundInAutoRetainer = existing.FoundInAutoRetainer;
                if (existing.LastLoggedIn > row.Data.LastLoggedIn)
                    row.Data.LastLoggedIn = existing.LastLoggedIn;
            }
            cfg.ReloggerCharacterInfo[row.Key] = row.Data;
        }

        cfg.SaveDeferred();
        arImportStatus = global::XASlave.Localization.UiMessage.Store(ref arImportStatusUiMessage, global::XASlave.Localization.UiMessage.Format("S3941BF2F057C28D0", rows.Count));
        arImportStatusExpiry = DateTime.UtcNow.AddSeconds(5);
        Plugin.Log.Information($"[XASlave] Pulled XA Database info for {rows.Count} characters from {dbPath}");

        Action[] callbacks;
        lock (xaDbPullSync)
        {
            callbacks = xaDbPullCallbacks.ToArray();
            xaDbPullCallbacks.Clear();
        }
        foreach (var callback in callbacks)
        {
            try { callback(); }
            catch (Exception ex) { Plugin.Log.Warning(ex, "[XASlave] XA Database pull callback failed."); }
        }
    }

    private static bool HasXaDatabaseColumn(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        System.Threading.CancellationToken token, string name)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(xa_characters)";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            if (string.Equals(reader.GetString(1), name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static long? ReadXaDatabaseFcPoints(long fcId, object? value)
    {
        if (fcId == 0)
            return null;
        // SQLite INTEGER values arrive as Int64. Do not round REAL values or invent zero on failure.
        if (value is long points)
            return points >= 0 ? points : null;
        return value is string storedText
            && long.TryParse(storedText, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed : null;
    }

    private static string ReadDatabaseString(object? value)
        => DatabaseValueReader.ReadString(value);

    private static long ReadDatabaseInt64(object? value)
        => DatabaseValueReader.ReadInt64(value);

    private static int ReadDatabaseInt32(object? value)
        => DatabaseValueReader.ReadInt32(value);

    private sealed record XaDatabaseCharacterRow(string Key, ReloggerCharacterData Data);

    private static void UpdateCharacterFcMemberRank(ReloggerCharacterData data, string name, string world, string fcMembersJson)
    {
        if (string.IsNullOrWhiteSpace(fcMembersJson))
            return;

        try
        {
            using var doc = JsonDocument.Parse(fcMembersJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return;

            foreach (var member in doc.RootElement.EnumerateArray())
            {
                var matchesContentId = member.TryGetProperty("ContentId", out var memberContentId)
                    && TryGetJsonInt64(memberContentId, out var parsedContentId)
                    && parsedContentId == data.CID;

                var memberName = member.TryGetProperty("Name", out var memberNameElement)
                    ? memberNameElement.GetString() ?? string.Empty
                    : string.Empty;
                var homeWorldName = member.TryGetProperty("HomeWorldName", out var homeWorldElement)
                    ? homeWorldElement.GetString() ?? string.Empty
                    : string.Empty;
                var currentWorldName = member.TryGetProperty("CurrentWorldName", out var currentWorldElement)
                    ? currentWorldElement.GetString() ?? string.Empty
                    : string.Empty;
                var matchesNameWorld = memberName.Equals(name, StringComparison.OrdinalIgnoreCase)
                    && (homeWorldName.Equals(world, StringComparison.OrdinalIgnoreCase)
                        || currentWorldName.Equals(world, StringComparison.OrdinalIgnoreCase));

                if (!matchesContentId && !matchesNameWorld)
                    continue;

                if (member.TryGetProperty("RankName", out var rankNameElement))
                    data.FcMemberRankName = rankNameElement.GetString() ?? string.Empty;

                if (member.TryGetProperty("RankSort", out var rankSortElement)
                    && TryGetJsonInt32(rankSortElement, out var rankSort))
                    data.FcMemberRankSort = rankSort;

                return;
            }
        }
        catch
        {
        }
    }

    private static int GetCurrentRankSortValue(ReloggerCharacterData? info)
    {
        if (info == null || info.FCID == 0)
            return int.MaxValue;

        if (info.FcMemberRankSort != int.MaxValue)
            return info.FcMemberRankSort;

        if (info.FcMemberRankName.Equals("Master", StringComparison.OrdinalIgnoreCase))
            return 0;

        const string rankPrefix = "Rank ";
        if (info.FcMemberRankName.StartsWith(rankPrefix, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(info.FcMemberRankName.Substring(rankPrefix.Length), out var parsedRank)
            && parsedRank > 0)
            return parsedRank - 1;

        return string.IsNullOrWhiteSpace(info.FcMemberRankName)
            ? int.MaxValue
            : int.MaxValue - 1;
    }

    private static void UpdateCharacterFreeCompanyRank(ReloggerCharacterData data, string freeCompanyJson)
    {
        if (string.IsNullOrWhiteSpace(freeCompanyJson))
            return;

        try
        {
            using var doc = JsonDocument.Parse(freeCompanyJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return;

            if (doc.RootElement.TryGetProperty("Rank", out var rankElement)
                && TryGetJsonInt32(rankElement, out var fcRank))
                data.FreeCompanyRank = fcRank;
        }
        catch
        {
        }
    }

    private static void UpdateCharacterInventorySummary(ReloggerCharacterData data, string inventorySummariesJson)
    {
        if (string.IsNullOrWhiteSpace(inventorySummariesJson))
            return;

        try
        {
            using var doc = JsonDocument.Parse(inventorySummariesJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return;

            foreach (var summary in doc.RootElement.EnumerateArray())
            {
                if (!summary.TryGetProperty("Name", out var nameElement))
                    continue;

                var containerName = nameElement.GetString() ?? string.Empty;
                if (!IsMainInventorySummary(containerName))
                    continue;

                if (summary.TryGetProperty("UsedSlots", out var usedElement)
                    && TryGetJsonInt32(usedElement, out var usedSlots))
                    data.MainInventoryUsedSlots += usedSlots;

                if (summary.TryGetProperty("TotalSlots", out var totalElement)
                    && TryGetJsonInt32(totalElement, out var totalSlots))
                    data.MainInventoryTotalSlots += totalSlots;
            }

            data.MainInventoryFreeSlots = Math.Max(0, data.MainInventoryTotalSlots - data.MainInventoryUsedSlots);
        }
        catch
        {
        }
    }

    private const uint CeruleumTankItemId = 10155;
    private const uint MagitekRepairMaterialsItemId = 10373;

    /// <summary>
    /// Update treasure value and submarine consumable counts from XA Database item snapshots.
    /// Treasure value follows the Export Data TRS rules (character items + market listings + retainer items);
    /// Magitek Repair Kits and Ceruleum Tanks count only items the character itself is holding.
    /// Snapshot v3 stores character items in typed JSON sections and leaves items_json for unclassified rows;
    /// older snapshots keep the complete character-item list in items_json.
    /// </summary>
    private static void UpdateCharacterItemHoldings(
        ReloggerCharacterData data, uint[] supplies,
        int snapshotVersion,
        string inventoryJson,
        string saddlebagJson,
        string crystalsJson,
        string armouryJson,
        string equippedJson,
        string itemsJson,
        string listingsJson,
        string retainerItemsJson)
    {
        data.CrafterSupplyCounts = ReadCrafterSupplyCounts(supplies, snapshotVersion, inventoryJson, crystalsJson, armouryJson, equippedJson, itemsJson);
        data.CrafterFireShards = data.CrafterSupplyCounts.TryGetValue(2, out var fire) ? fire : null;
        long treasureValue = 0;
        long repairKits = 0;
        long ceruleumTanks = 0;

        void AccumulateCharacterItem(uint itemId, int quantity)
        {
            if (ExportTreasureValues.TryGetValue(itemId, out var itemValue))
                treasureValue += (long)quantity * itemValue;
            else if (itemId == MagitekRepairMaterialsItemId)
                repairKits += quantity;
            else if (itemId == CeruleumTankItemId)
                ceruleumTanks += quantity;
        }

        if (snapshotVersion >= 3)
        {
            ForEachItemSnapshotEntry(inventoryJson, AccumulateCharacterItem);
            ForEachItemSnapshotEntry(saddlebagJson, AccumulateCharacterItem);
            ForEachItemSnapshotEntry(crystalsJson, AccumulateCharacterItem);
            ForEachItemSnapshotEntry(armouryJson, AccumulateCharacterItem);
            ForEachItemSnapshotEntry(equippedJson, AccumulateCharacterItem);
            ForEachItemSnapshotEntry(itemsJson, AccumulateCharacterItem);
        }
        else if (ForEachItemSnapshotEntry(itemsJson, AccumulateCharacterItem) == 0)
        {
            // Compatibility fallback for migrated rows whose legacy all-items payload is empty.
            ForEachItemSnapshotEntry(inventoryJson, AccumulateCharacterItem);
            ForEachItemSnapshotEntry(saddlebagJson, AccumulateCharacterItem);
            ForEachItemSnapshotEntry(crystalsJson, AccumulateCharacterItem);
            ForEachItemSnapshotEntry(armouryJson, AccumulateCharacterItem);
            ForEachItemSnapshotEntry(equippedJson, AccumulateCharacterItem);
        }

        ForEachItemSnapshotEntry(listingsJson, (itemId, quantity) =>
        {
            if (ExportTreasureValues.TryGetValue(itemId, out var itemValue))
                treasureValue += (long)quantity * itemValue;
        });
        ForEachItemSnapshotEntry(retainerItemsJson, (itemId, quantity) =>
        {
            if (ExportTreasureValues.TryGetValue(itemId, out var itemValue))
                treasureValue += (long)quantity * itemValue;
        });

        data.TreasureValue = treasureValue > int.MaxValue ? int.MaxValue : (int)treasureValue;
        data.MagitekRepairKits = repairKits > int.MaxValue ? int.MaxValue : (int)repairKits;
        data.CeruleumTanks = ceruleumTanks > int.MaxValue ? int.MaxValue : (int)ceruleumTanks;
    }

    private static Dictionary<uint, int> ReadCrafterSupplyCounts(uint[] requested, int version, string bags, string crystals, string armoury, string equipped, string legacy)
    {
        var result = new Dictionary<uint, int>();
        var personalContainers = ItemCommandsService.PersonalItemContainers.ToArray();
        foreach (var group in requested.GroupBy(id => id is >= 2 and <= 19))
        {
            var counts = group.ToDictionary(id => id, _ => 0);
            var split = version >= 3 || (group.Key && !string.IsNullOrWhiteSpace(crystals) && crystals.Trim() is not ("[]" or "null"));
            var sources = split ? (group.Key ? new[] { crystals } : new[] { bags, armoury, equipped }) : new[] { legacy };
            var hasSource = split;
            try
            {
                foreach (var json in sources)
                {
                    using var doc = JsonDocument.Parse(json);
                    foreach (var entry in doc.RootElement.EnumerateArray())
                    {
                        if (!split)
                        {
                            if (!entry.TryGetProperty("ContainerType", out var type) || !type.TryGetInt32(out var container)) continue;
                            var bag = (FFXIVClientStructs.FFXIV.Client.Game.InventoryType)container;
                            if (group.Key ? bag != FFXIVClientStructs.FFXIV.Client.Game.InventoryType.Crystals
                                : bag != FFXIVClientStructs.FFXIV.Client.Game.InventoryType.EquippedItems && Array.IndexOf(personalContainers, bag) < 0) continue;
                            hasSource = true;
                        }
                        var id = entry.GetProperty("ItemId").GetUInt32();
                        if (counts.ContainsKey(id)) counts[id] = checked(counts[id] + entry.GetProperty("Quantity").GetInt32());
                    }
                }
                if (hasSource)
                    foreach (var pair in counts) result[pair.Key] = pair.Value;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
            {
                // Leave this source unknown until a readable snapshot arrives.
            }
        }
        return result;
    }

    private static int ForEachItemSnapshotEntry(string itemSnapshotJson, Action<uint, int> onEntry)
    {
        if (string.IsNullOrWhiteSpace(itemSnapshotJson))
            return 0;

        try
        {
            using var doc = JsonDocument.Parse(itemSnapshotJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return 0;

            var processedEntries = 0;
            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    continue;

                if (!entry.TryGetProperty("ItemId", out var itemIdElement)
                    || !TryGetJsonInt64(itemIdElement, out var itemId)
                    || itemId <= 0 || itemId > uint.MaxValue)
                    continue;

                if (!entry.TryGetProperty("Quantity", out var quantityElement)
                    || !TryGetJsonInt32(quantityElement, out var quantity)
                    || quantity <= 0)
                    continue;

                onEntry((uint)itemId, quantity);
                processedEntries++;
            }

            return processedEntries;
        }
        catch
        {
            return 0;
        }
    }

    private static bool IsMainInventorySummary(string containerName)
    {
        return containerName.StartsWith("Inventory ", StringComparison.OrdinalIgnoreCase)
            && !containerName.Contains("retainer", StringComparison.OrdinalIgnoreCase)
            && !containerName.Contains("buddy", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetJsonInt32(JsonElement element, out int value)
    {
        if (element.ValueKind == JsonValueKind.Number)
            return element.TryGetInt32(out value);

        if (element.ValueKind == JsonValueKind.String)
            return int.TryParse(element.GetString(), out value);

        value = 0;
        return false;
    }

    private static bool TryGetJsonInt64(JsonElement element, out long value)
    {
        if (element.ValueKind == JsonValueKind.Number)
            return element.TryGetInt64(out value);

        if (element.ValueKind == JsonValueKind.String)
            return long.TryParse(element.GetString(), out value);

        value = 0;
        return false;
    }

    // -----------------------------------------------
    //  Plugin Status Checker (equivalent to CheckPluginEnabledXA)
    // -----------------------------------------------
    private void DrawPluginStatusChecker()
    {
        var ipc = plugin.IpcClient;

        // Required plugins (relogger will not function without these)
        var required = new (string Name, bool Available)[]
        {
            ("AutoRetainer", ipc.IsAutoRetainerAvailable()),
            ("Lifestream", ipc.IsLifestreamAvailable()),
            ("TextAdvance", ipc.IsTextAdvanceAvailable()),
            ("vnavmesh", ipc.IsVnavAvailable()),
        };

        // Optional plugins (enhance functionality but not strictly required)
        var optional = new (string Name, bool Available)[]
        {
            ("XA Database", ipc.IsXaDatabaseAvailable()),
            ("YesAlready", ipc.IsYesAlreadyAvailable()),
            ("PandorasBox", ipc.IsPandorasBoxAvailable()),
            ("Deliveroo", ipc.IsDeliverooAvailable()),
            ("Artisan", ipc.IsArtisanAvailable()),
            ("Dropbox", ipc.IsDropboxAvailable()),
        };

        var allRequiredOk = required.All(p => p.Available);
        var green = new Vector4(0.4f, 1.0f, 0.4f, 1.0f);
        var red = new Vector4(1.0f, 0.4f, 0.4f, 1.0f);
        var yellow = new Vector4(1.0f, 0.8f, 0.3f, 1.0f);
        var dim = new Vector4(0.6f, 0.6f, 0.6f, 1.0f);

        // Summary line
        if (allRequiredOk)
            ImGui.TextColored(green, global::XASlave.Localization.UiLocale.Get("SCB98E3ED3C5CB275"));
        else
            ImGui.TextColored(red, global::XASlave.Localization.UiLocale.Get("SBA1869894BA4586D"));

        // Required plugins row
        ImGui.Text(global::XASlave.Localization.UiLocale.Get("S4588EB2A8F8AB239"));
        foreach (var p in required)
        {
            ImGui.SameLine();
            ImGui.TextColored(p.Available ? green : red, p.Available ? $"[{p.Name}]" : $"[{p.Name} \u2717]");
        }

        // Optional plugins row
        ImGui.Text(global::XASlave.Localization.UiLocale.Get("S36B1A941DF5FFC4F"));
        foreach (var p in optional)
        {
            ImGui.SameLine();
            ImGui.TextColored(p.Available ? green : dim, p.Available ? $"[{p.Name}]" : $"[{p.Name} -]");
        }

        ImGui.Spacing();
    }
}
