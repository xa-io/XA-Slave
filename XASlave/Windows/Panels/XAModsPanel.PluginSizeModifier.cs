using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using XASlave.Localization;
using XASlave.Services;

namespace XASlave.Windows;

public partial class SlaveWindow
{
    private string zoomFilter = string.Empty;
    private (string Id, string Name)[] zoomPlugins = [];
    private long nextZoomListRefresh;
    private bool zoomListUnavailable;

    private void DrawPluginSizeModifierOptions()
    {
        var config = plugin.Configuration;
        var settings = config.PluginZoomPercent;
        var service = plugin.PluginSizeModifier;
        ImGui.TextWrapped(UiLocale.Get("SA9EB8FDCD61ACB42"));
        ImGui.SetNextItemWidth(Scale(260f));
        ImGui.InputTextWithHint("##ZoomFilter", UiLocale.Get("SFC791C78AD23347B"), ref zoomFilter, 128);

        if (Environment.TickCount64 >= nextZoomListRefresh)
        {
            nextZoomListRefresh = Environment.TickCount64 + 2000;
            try
            {
                zoomPlugins = Plugin.PluginInterface.InstalledPlugins
                    .Select(p => (Id: p.InternalName, Name: p.Name))
                    .Concat(settings.Keys.Select(id => (Id: id, Name: id)))
                    .DistinctBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToArray();
                zoomListUnavailable = false;
            }
            catch { zoomListUnavailable = true; }
        }
        if (zoomListUnavailable) ImGui.TextWrapped(UiLocale.Get("SC38F212D3C71CF5A"));

        using var child = ImRaii.Child("##PluginZoomList", new Vector2(0, Scale(300f)), true);
        if (!child) return;
        foreach (var (id, name) in zoomPlugins)
        {
            if (!name.Contains(zoomFilter, StringComparison.OrdinalIgnoreCase) &&
                !id.Contains(zoomFilter, StringComparison.OrdinalIgnoreCase)) continue;
            using var row = ImRaii.PushId(id);
            ImGui.TextUnformatted(name == id ? name : $"{name} ({id})");
            var custom = settings.TryGetValue(id, out var percent);
            if (!custom) percent = (int)MathF.Round(service.DefaultScale * 100);
            if (custom && config.PluginSizeModifierEnabled && !service.IsAttached(id))
            {
                ImGui.SameLine();
                ImGui.TextDisabled(UiLocale.Get("SCA184496974204A0"));
            }
            ImGui.SetNextItemWidth(MathF.Min(Scale(280), ImGui.GetContentRegionAvail().X * .65f));
            if (ImGui.SliderInt("##Zoom", ref percent, PluginSizeModifierService.Minimum,
                PluginSizeModifierService.Maximum, "%d%%", ImGuiSliderFlags.AlwaysClamp))
            {
                settings[id] = percent;
                config.SaveDeferred();
                service.Refresh(true);
            }
            if (ImGui.IsItemDeactivatedAfterEdit()) config.Save();
            ImGui.SameLine();
            using (ImRaii.Disabled(!custom))
            {
                if (UiNative.SmallButton(UiLocale.Native("SDAEE7606B339F3C3")))
                {
                    settings.Remove(id);
                    service.Refresh(true);
                    config.Save();
                }
            }
        }
    }
}
