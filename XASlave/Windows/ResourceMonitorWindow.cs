using System;
using System.Collections.Generic;
using System.Numerics;
using System.Collections.Concurrent;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using XASlave.Localization;
using XASlave.Services;

namespace XASlave.Windows;

internal sealed class ResourceMonitorWindow : Window, IDisposable
{
    private readonly Plugin plugin;
    private readonly RamComparison memory = new();
    private readonly HashSet<string> previous = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Id, string Name, bool Loaded)> rows = [];
    private string filter = string.Empty;
    private long last;
    private readonly ConcurrentQueue<(string Id, bool? Loaded)> changes = new();
    private bool running, failed;
    private double current;
    private static string Title => UiLocale.Get("SD5982D352F46EF81") + "###XAResourceMonitor";
    internal UiMessage Status => UiMessage.Key(failed ? "SCA184496974204A0" :
        running ? "S92C1CDFDF4CB9CF6" : "S75081B593D15CF6E");

    internal ResourceMonitorWindow(Plugin plugin) : base(Title)
    {
        this.plugin = plugin;
        Size = new Vector2(970, 540);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new(530, 330), MaximumSize = new(float.MaxValue) };
    }

    public override void PreDraw() => WindowName = Title;

    internal void Open()
    {
        SetEnabled(true);
        BringToFront();
    }

    internal bool SetEnabled(bool enabled)
    {
        IsOpen = enabled;
        if (running == enabled) return running;
        running = enabled;
        if (enabled)
        {
            Reset(false);
            Plugin.PluginInterface.ActivePluginsChanged += Changed;
            Plugin.Framework.Update += Sample;
        }
        else
        {
            Plugin.Framework.Update -= Sample;
            Plugin.PluginInterface.ActivePluginsChanged -= Changed;
            failed = false;
        }
        return running;
    }

    public void Dispose() => SetEnabled(false);

    private void Reset(bool clear)
    {
        memory.Restart(clear);
        previous.Clear();
        rows.Clear();
        last = 0;
        failed = false;
        changes.Clear();
    }

    // Notifications can arrive outside Framework.Update. Use them to invalidate
    // quick reloads that leave no net change in the sampled roster.
    private void Changed(IActivePluginsChangedEventArgs args)
    {
        bool? state = args.Kind switch
        {
            PluginListInvalidationKind.Loaded => true,
            PluginListInvalidationKind.Unloaded => false,
            _ => null,
        };
        foreach (var item in args.AffectedPlugins) changes.Enqueue((item.InternalName, state));
    }

    private void Sample(IFramework framework)
    {
        var now = Environment.TickCount64;
        if (!running || now - last < 1000) return;
        try
        {
            var events = 0;
            (string Id, bool? Loaded) notice = default;
            while (changes.TryDequeue(out var itemChange))
            {
                events++;
                notice = itemChange;
            }
            current = PrivateRam.ReadMiB();
            var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            rows.Clear();
            string? changed = null;
            var count = 0;
            foreach (var item in Plugin.PluginInterface.InstalledPlugins)
            {
                var id = item.InternalName;
                var loaded = item.IsLoaded;
                if (loaded && next.Add(id) && !previous.Contains(id))
                {
                    changed = id;
                    count++;
                }
                if (loaded || memory.Results.ContainsKey(id) || previous.Contains(id) || memory.Target == id)
                    rows.Add((id, item.Name, loaded));
            }
            foreach (var id in previous)
            {
                if (next.Contains(id)) continue;
                changed = id;
                count++;
            }
            // IsLoaded turns false before disposal finishes. A matching late
            // notification completes the same transition.
            var expected = changed ?? memory.Target;
            var unrelated = events > 1 || (events == 1 && (expected == null ||
                !StringComparer.OrdinalIgnoreCase.Equals(expected, notice.Id) ||
                notice.Loaded != next.Contains(expected)));
            if (last == 0) memory.Observe(now, current, null, false, false);
            else memory.Observe(now, current, changed, changed != null && next.Contains(changed),
                count > 1 || unrelated);
            previous.Clear();
            previous.UnionWith(next);
            rows.Sort((a, b) =>
            {
                var left = memory.Results.GetValueOrDefault(a.Id)?.Difference ?? double.NegativeInfinity;
                var right = memory.Results.GetValueOrDefault(b.Id)?.Difference ?? double.NegativeInfinity;
                return left != right ? right.CompareTo(left) : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            });
            failed = false;
        }
        catch (Exception error)
        {
            if (!failed) Plugin.Log.Warning(error, "Resource Monitor could not sample the process.");
            failed = true;
            memory.Restart(false);
            rows.Clear();
        }
        last = now;
    }

    public override void Draw()
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.TextWrapped(UiLocale.Get("S5C6EC00F3B677274"));
        if (failed) ImGui.TextDisabled(UiLocale.Get("SCA184496974204A0"));
        else
        {
            var progress = memory.Ready ? UiLocale.Get("S5FA7AAC5375C5815") :
                $"{memory.Target ?? UiLocale.Get("SCC9EA7F7C64E772C")}  {memory.Remaining} s";
            ImGui.TextUnformatted($"{UiLocale.Get("S9D5EA257E8191642")}   {current:N1} MiB    ·    {progress}");
            if (memory.Skipped) ImGui.TextDisabled(UiLocale.Get("S48AB7C24E98546B9"));
        }
        ImGui.SetNextItemWidth(Math.Min(250 * scale, ImGui.GetContentRegionAvail().X * .45f));
        ImGui.InputTextWithHint("##ResourceFilter", UiLocale.Get("SFC791C78AD23347B"), ref filter, 128);
        ImGui.SameLine();
        if (UiNative.SmallButton(UiLocale.Native("SDAEE7606B339F3C3"))) Reset(true);
        ImGui.SameLine();
        if (UiNative.SmallButton(UiLocale.Native("SCAE7D57BC067A514")))
        {
            SetEnabled(false);
            plugin.Configuration.ResourceMonitorEnabled = false;
            plugin.Configuration.Save();
        }
        ImGui.SameLine();
        ImGui.TextUnformatted($"{UiLocale.Get("S92340695899BD2D8")}  {previous.Count}");

        if (!ImGui.BeginTable("##PluginRam", 6, ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable |
            ImGuiTableFlags.ScrollY | ImGuiTableFlags.ScrollX | ImGuiTableFlags.BordersInnerV,
            new Vector2(0, Math.Max(90 * scale, ImGui.GetContentRegionAvail().Y)))) return;
        try
        {
            ImGui.TableSetupScrollFreeze(1, 1);
            UiNative.TableSetupColumn(UiLocale.Native("SAB1173EED1D477D9"), ImGuiTableColumnFlags.WidthFixed, 210 * scale);
            UiNative.TableSetupColumn(UiLocale.Native("S920E413C7D411B61"), ImGuiTableColumnFlags.WidthFixed, 105 * scale);
            UiNative.TableSetupColumn(UiLocale.Native("S30A0CDF787DD7816"), ImGuiTableColumnFlags.WidthFixed, 145 * scale);
            UiNative.TableSetupColumn(UiLocale.Native("S92C1CDFDF4CB9CF6"), ImGuiTableColumnFlags.WidthFixed, 130 * scale);
            UiNative.TableSetupColumn(UiLocale.Native("S75081B593D15CF6E"), ImGuiTableColumnFlags.WidthFixed, 130 * scale);
            UiNative.TableSetupColumn(UiLocale.Native("SAD64129F5F507E7F"), ImGuiTableColumnFlags.WidthFixed, 150 * scale);
            ImGui.TableHeadersRow();
            foreach (var row in rows)
            {
                if (!row.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                    !row.Id.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                ImGui.TableNextRow();
                if (!ImGui.TableNextColumn()) continue;
                ImGui.TextUnformatted(row.Name);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(row.Id);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(row.Loaded ? UiLocale.Get("S92C1CDFDF4CB9CF6") : UiLocale.Get("S75081B593D15CF6E"));
                ImGui.TableNextColumn();
                if (!memory.Results.TryGetValue(row.Id, out var result))
                {
                    ImGui.TextDisabled("—");
                    continue;
                }
                ImGui.TextUnformatted($"{result.Difference:+0.0;-0.0;0.0} MiB");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{result.Enabled:N1} MiB");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{result.Disabled:N1} MiB");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{(result.Loaded ? "↑" : "↓")}  {result.At:T}");
            }
        }
        finally { ImGui.EndTable(); }
    }
}
