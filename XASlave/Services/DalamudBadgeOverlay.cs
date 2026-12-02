using System;
using System.IO;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using XASlave.Localization;

namespace XASlave.Services;

internal sealed class DalamudBadgeOverlay
{
    internal sealed record Badge(string Key, string LabelKey, string DescriptionKey, int IconIndex, Func<Configuration, bool> IsEnabled, Action<Configuration, bool> SetEnabled)
    {
        internal (Vector2 Start, Vector2 End) IconUvs(IDalamudTextureWrap atlas)
        {
            const float cellSize = 256f;
            return (new Vector2(IconIndex * cellSize / atlas.Width, 0f),
                    new Vector2((IconIndex + 1) * cellSize / atlas.Width, cellSize / atlas.Height));
        }
    }

    internal static readonly Badge[] Badges =
    [
        new("dalamud-badge-test", "S215F67CE33117488", "S0B1321847889713B", 0, c => c.DalamudTestBadgeEnabled, (c, value) => c.DalamudTestBadgeEnabled = value),
        new("dalamud-badge-fundraiser-1", "S59B98DBD3E47495C", "SCC4E44202F40F01F", 1, c => c.DalamudFundraiser1BadgeEnabled, (c, value) => c.DalamudFundraiser1BadgeEnabled = value),
    ];

    private ISharedImmediateTexture? sharedAtlas;

    internal IDalamudTextureWrap? GetAtlas()
    {
        sharedAtlas ??= Plugin.TextureProvider.GetFromFile(Path.Combine(Plugin.PluginInterface.DalamudAssetDirectory.FullName, "UIRes", "badgeAtlas.png"));
        var atlas = sharedAtlas.GetWrapOrDefault();
        return atlas is { Width: >= 512, Height: >= 256 } ? atlas : null;
    }

    internal void Draw(Configuration configuration)
    {
        if ((!configuration.DalamudTestBadgeEnabled && !configuration.DalamudFundraiser1BadgeEnabled) || Plugin.ClientState.IsLoggedIn)
            return;
        if (!Plugin.GameGui.GetAddonByName("_TitleMenu"u8).IsVisible
            || Plugin.GameGui.GetAddonByName("CharaSelect"u8).IsVisible
            || Plugin.GameGui.GetAddonByName("CharaMake"u8).IsVisible
            || Plugin.GameGui.GetAddonByName("TitleDCWorldMap"u8).IsVisible)
            return;
        if (GetAtlas() is not { } atlas)
            return;

        var viewport = ImGui.GetMainViewport();
        var drawList = ImGui.GetBackgroundDrawList(viewport);
        var size = new Vector2(80f * ImGuiHelpers.GlobalScale);
        var step = size.X + 10f * ImGuiHelpers.GlobalScale;
        // Leave the first row for Dalamud's earned badges.
        var position = viewport.Pos + new Vector2(viewport.Size.X - 60f - size.X, 60f + step);
        var mouse = ImGui.GetMousePos();
        foreach (var badge in Badges)
        {
            if (!badge.IsEnabled(configuration))
                continue;

            var (uv0, uv1) = badge.IconUvs(atlas);
            var end = position + size;
            drawList.AddImage(atlas.Handle, position, end, uv0, uv1);
            if (mouse.X >= position.X && mouse.X < end.X && mouse.Y >= position.Y && mouse.Y < end.Y
                && !ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow))
            {
                using var tooltip = ImRaii.Tooltip();
                using var wrap = ImRaii.TextWrapPos(300f * ImGuiHelpers.GlobalScale);
                ImGui.TextUnformatted(UiLocale.Get(badge.LabelKey));
                ImGui.Separator();
                ImGui.TextUnformatted(UiLocale.Get(badge.DescriptionKey));
            }

            position.X -= step;
        }
    }
}
