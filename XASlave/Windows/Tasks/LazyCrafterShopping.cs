using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using XASlave.Data;
using XASlave.Localization;

namespace XASlave.Windows;

public partial class SlaveWindow
{
    private const int CrafterColumnsPerPage = 12;
    private int crafterSupplyPage;
    private const uint CrafterClass = LazyCrafterProfile.BlacksmithJobId;
    private uint crafterVendorTab;
    private bool crafterShoppingOpen;
    private string crafterPickerFilter = "";
    private int crafterPickerLimit;
    private List<CrafterChoice>? crafterSupplyCatalog;
    private List<CrafterChoice>? crafterMerchantCatalog;
    private readonly Dictionary<uint, CrafterShopCatalog> crafterShops = new();

    private sealed record CrafterChoice(uint Id, string Name);
    private readonly record struct CrafterShopMenu(uint Topic, uint Shop);
    private sealed record CrafterPurchaseStop(CrafterStop Stop, uint ResidentId, CrafterShopMenu Menu, string Destination);
    private sealed record CrafterShopCatalog(Dictionary<uint, CrafterShopMenu> Menus, List<CrafterChoice> Items);

    private LazyCrafterProfile ActiveCrafterProfile
    {
        get
        {
            var profiles = plugin.Configuration.LazyCrafterProfiles;
            if (!profiles.ContainsKey(CrafterClass) && profiles.Remove(10, out var legacyBlacksmith))
            {
                profiles[CrafterClass] = legacyBlacksmith;
                plugin.Configuration.SaveDeferred();
            }
            if (!profiles.TryGetValue(CrafterClass, out var profile))
                profiles[CrafterClass] = profile = LazyCrafterProfile.Blacksmith();
            return profile;
        }
    }

    private static string CrafterNpcName(uint id) => Plugin.DataManager.GetExcelSheet<ENpcResident>().TryGetRow(id, out var npc)
        ? npc.Singular.ToString() : id.ToString();

    private static IEnumerable<CrafterShopMenu> CrafterMenus(ENpcBase npc)
    {
        foreach (var data in npc.ENpcData)
        {
            if (data.Is<GilShop>()) yield return new(0, data.RowId);
            else if (data.Is<PreHandler>() && data.TryGetValue(out PreHandler pre) && pre.Target.Is<GilShop>())
                yield return new(0, pre.Target.RowId);
            else if (data.Is<TopicSelect>() && data.TryGetValue(out TopicSelect topic))
                foreach (var shop in topic.Shop)
                    if (shop.Is<GilShop>()) yield return new(topic.RowId, shop.RowId);
        }
    }

    private CrafterShopCatalog CrafterCatalog(uint resident)
    {
        if (crafterShops.TryGetValue(resident, out var catalog)) return catalog;
        var menus = new Dictionary<uint, CrafterShopMenu>();
        var goods = Plugin.DataManager.GetSubrowExcelSheet<GilShopItem>();
        if (Plugin.DataManager.GetExcelSheet<ENpcBase>().TryGetRow(resident, out var npc))
            foreach (var menu in CrafterMenus(npc))
            {
                if (!goods.HasRow(menu.Shop)) continue;
                foreach (var row in goods.GetRow(menu.Shop))
                    if (row.Item.RowId != 0) menus.TryAdd(row.Item.RowId, menu);
            }
        var items = menus.Keys.Select(id => new CrafterChoice(id, CrafterItemName(id))).OrderBy(item => item.Name).ToList();
        return crafterShops[resident] = new(menus, items);
    }

    private static CrafterStop CrafterVendorStop(CrafterVendor vendor, (uint Id, int Count)[] stock)
        => new(vendor.PositionKey, vendor.Territory, vendor.Positions, stock);

    private bool TryBuildCrafterShoppingRoute(LazyCrafterProfile plan, out List<CrafterPurchaseStop> route, out UiMessage issue)
    {
        route = new();
        issue = UiMessage.Raw(string.Empty);
        foreach (var vendor in plan.Vendors.Where(v => v.Items.Count != 0 || v.BuyStarterHammer))
        {
            var catalog = CrafterCatalog(vendor.ResidentId);
            var pos = vendor.Positions.Length == 3 ? CrafterPosition(CrafterVendorStop(vendor, [])) : Vector3.Zero;
            if (vendor.Territory == 0 || pos == Vector3.Zero || !float.IsFinite(pos.X) || !float.IsFinite(pos.Y) || !float.IsFinite(pos.Z) ||
                (vendor.Territory is not (128 or 129) && string.IsNullOrWhiteSpace(vendor.TravelDestination)))
            {
                issue = UiMessage.Format(UiLocale.Key("Set the territory, position and travel destination for {0}."), CrafterNpcName(vendor.ResidentId));
                return false;
            }
            foreach (var item in vendor.Items)
                if (!catalog.Menus.ContainsKey(item.Key))
                {
                    issue = UiMessage.Format(UiLocale.Key("{0} does not sell {1}."), CrafterNpcName(vendor.ResidentId), CrafterItemName(item.Key));
                    return false;
                }
            foreach (var batch in vendor.Items.GroupBy(item => catalog.Menus[item.Key]))
            {
                var stop = CrafterVendorStop(vendor, batch.Select(item => (item.Key, item.Value)).ToArray());
                route.Add(new(stop, vendor.ResidentId, batch.Key, vendor.TravelDestination.Trim()));
            }
        }
        return true;
    }

    internal void DrawCrafterShoppingWindow()
    {
        if (!crafterShoppingOpen) return;
        ImGui.SetNextWindowSize(ScaledVector(810, 530), ImGuiCond.FirstUseEver);
        var visible = ImGui.Begin($"{CrafterText("Required items")}###lazyCrafterShopping", ref crafterShoppingOpen);
        try
        {
            if (!visible) return;
            using var disabled = ImRaii.Disabled(!CanEditXagmanCharacterLists());
            var job = Plugin.DataManager.GetExcelSheet<ClassJob>().GetRow(CrafterClass).Name.ToString();
            ImGui.SetNextItemWidth(Scale(240));
            if (ImGui.BeginCombo(CrafterText("Class"), job))
            {
                ImGui.Selectable(job, true);
                ImGui.EndCombo();
            }
            var plan = ActiveCrafterProfile;
            ImGui.Separator();
            if (ImGui.BeginChild("##crafterShopNav", ScaledVector(196, 0), true))
            {
                if (ImGui.Selectable(CrafterText("Starting supplies"), crafterVendorTab == 0)) crafterVendorTab = 0;
                ImGui.Separator();
                foreach (var vendor in plan.Vendors)
                    if (ImGui.Selectable($"{CrafterNpcName(vendor.ResidentId)}##vendor{vendor.ResidentId}", crafterVendorTab == vendor.ResidentId))
                        crafterVendorTab = vendor.ResidentId;
                DrawCrafterVendorPicker(plan);
            }
            ImGui.EndChild();
            ImGui.SameLine();
            if (ImGui.BeginChild("##crafterShopBody", Vector2.Zero, false))
            {
                var vendor = plan.Vendors.Find(v => v.ResidentId == crafterVendorTab);
                if (vendor == null)
                {
                    ImGui.TextUnformatted(CrafterText("Starting supplies"));
                    var gil = plan.Gil;
                    ImGui.SetNextItemWidth(Scale(165));
                    if (ImGui.InputInt(CrafterText("Gil"), ref gil))
                    {
                        plan.Gil = Math.Clamp(gil, 0, 999999999);
                        plugin.Configuration.SaveDeferred();
                    }
                    DrawCrafterItems(plan.Supplies, null);
                }
                else DrawCrafterVendor(vendor, plan);
            }
            ImGui.EndChild();
        }
        finally { ImGui.End(); }
    }

    private void DrawCrafterVendorPicker(LazyCrafterProfile plan)
    {
        if (!ImGui.BeginCombo("##newCrafterVendor", CrafterText("Add NPC"))) return;
        crafterMerchantCatalog ??= Plugin.DataManager.GetExcelSheet<ENpcBase>()
            .Where(npc => CrafterMenus(npc).Any()).Select(npc => new CrafterChoice(npc.RowId, CrafterNpcName(npc.RowId)))
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Name)).OrderBy(entry => entry.Name).ToList();
        var choice = DrawCrafterPicker(crafterMerchantCatalog, id => plan.Vendors.Any(vendor => vendor.ResidentId == id));
        if (choice != null)
        {
            var atVendor = Plugin.TargetManager.Target?.BaseId == choice.Id && Plugin.ObjectTable.LocalPlayer != null;
            var pos = atVendor ? Plugin.ObjectTable.LocalPlayer!.Position : Vector3.Zero;
            var vendor = new CrafterVendor
            {
                ResidentId = choice.Id, PositionKey = $"npc-{choice.Id}", Territory = atVendor ? Plugin.ClientState.TerritoryType : 0,
                Positions = [pos, pos, pos]
            };
            plan.Vendors.Add(vendor);
            crafterVendorTab = choice.Id;
            plugin.Configuration.SaveDeferred();
        }
        ImGui.EndCombo();
    }

    private void DrawCrafterVendor(CrafterVendor vendor, LazyCrafterProfile plan)
    {
        ImGui.TextUnformatted(CrafterNpcName(vendor.ResidentId));
        var cfg = plugin.Configuration;
        var profile = Math.Clamp(cfg.LazyCrafterLocationSet, 0, 2);
        ImGui.SameLine();
        ImGui.TextDisabled($"{CrafterText("Set Locations")} {profile + 1}");
        var territory = (int)vendor.Territory;
        ImGui.SetNextItemWidth(Scale(140));
        if (ImGui.InputInt(CrafterText("Territory ID"), ref territory))
        {
            vendor.Territory = (uint)Math.Clamp(territory, 0, ushort.MaxValue);
            cfg.SaveDeferred();
        }
        if (vendor.Territory is not (128 or 129))
        {
            var destination = vendor.TravelDestination;
            if (ImGui.InputText(CrafterText("Lifestream destination"), ref destination, 128))
            {
                vendor.TravelDestination = destination;
                cfg.SaveDeferred();
            }
        }
        var pos = CrafterPosition(CrafterVendorStop(vendor, []));
        var key = $"{profile}:{vendor.PositionKey}";
        if (ImGui.InputFloat3("XYZ", ref pos) && float.IsFinite(pos.X) && float.IsFinite(pos.Y) && float.IsFinite(pos.Z))
        {
            cfg.LazyCrafterPositions[key] = pos;
            cfg.SaveDeferred();
        }
        using (ImRaii.Disabled(Plugin.ObjectTable.LocalPlayer == null))
            if (UiNative.SmallButton(UiLocale.Native("S08627A09BF6CFFD7")) && Plugin.ObjectTable.LocalPlayer is { } player)
            {
                vendor.Territory = Plugin.ClientState.TerritoryType;
                cfg.LazyCrafterPositions[key] = player.Position;
                cfg.SaveDeferred();
            }
        ImGui.Separator();
        DrawCrafterItems(vendor.Items, vendor.ResidentId);
        if (vendor.ResidentId == 1003254)
        {
            var starter = vendor.BuyStarterHammer;
            if (ImGui.Checkbox($"{CrafterItemName(2340)} (2340)##starterHammer", ref starter))
            {
                vendor.BuyStarterHammer = starter;
                cfg.SaveDeferred();
            }
            ImGui.TextWrapped(CrafterText("A returning Blacksmith without a usable hammer may also buy one starter hammer."));
        }
        if (CrafterButton("Remove NPC"))
        {
            plan.Vendors.Remove(vendor);
            crafterVendorTab = 0;
            cfg.SaveDeferred();
        }
    }

    private unsafe void DrawCrafterItems(Dictionary<uint, int> items, uint? resident)
    {
        if (ImGui.BeginTable("##crafterNeeds", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.Hideable
            | ImGuiTableFlags.Resizable | ImGuiTableFlags.Reorderable | ImGuiTableFlags.Sortable | ImGuiTableFlags.ContextMenuInBody))
        {
            ImGui.TableSetupColumn(CrafterText("Item"), ImGuiTableColumnFlags.NoHide);
            ImGui.TableSetupColumn(CrafterText("Quantity"));
            ImGui.TableSetupColumn("##remove", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort);
            ImGui.TableHeadersRow();
            uint remove = 0;
            var order = ImGui.TableGetSortSpecs();
            var entries = items.ToArray();
            if (order.SpecsCount > 0)
            {
                var quantitySort = order.Specs.ColumnIndex == 1;
                var ascending = order.Specs.SortDirection == ImGuiSortDirection.Ascending;
                Array.Sort(entries, (a,b) =>
                {
                    var cmp = quantitySort ? a.Value.CompareTo(b.Value)
                        : StringComparer.OrdinalIgnoreCase.Compare(CrafterItemName(a.Key), CrafterItemName(b.Key));
                    return cmp == 0 ? a.Key.CompareTo(b.Key) : ascending ? cmp : -cmp;
                });
                order.SpecsDirty = false;
            }
            foreach (var entry in entries)
            {
                using var id = ImRaii.PushId((int)entry.Key);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{CrafterItemName(entry.Key)} ({entry.Key})");
                var showQuantity = ImGui.TableNextColumn();
                var quantity = entry.Value;
                if (showQuantity) ImGui.SetNextItemWidth(Scale(115));
                if (showQuantity && ImGui.InputInt("##quantity", ref quantity))
                {
                    items[entry.Key] = Math.Max(1, quantity);
                    plugin.Configuration.SaveDeferred();
                }
                if (ImGui.TableNextColumn() && CrafterButton("Remove")) remove = entry.Key;
            }
            ImGui.EndTable();
            if (remove != 0)
            {
                items.Remove(remove);
                crafterSupplyPage = 0;
                plugin.Configuration.SaveDeferred();
            }
        }
        if (!ImGui.BeginCombo("##newCrafterItem", CrafterText("Add Item"))) return;
        var choices = resident.HasValue ? CrafterCatalog(resident.Value).Items
            : (crafterSupplyCatalog ??= Plugin.DataManager.GetExcelSheet<Item>().Where(item => item.RowId > 1)
                .Select(item => new CrafterChoice(item.RowId, item.Name.ToString())).Where(item => item.Name.Length > 0)
                .OrderBy(item => item.Name).ToList());
        var choice = DrawCrafterPicker(choices, items.ContainsKey);
        if (choice != null)
        {
            items[choice.Id] = 1;
            plugin.Configuration.SaveDeferred();
        }
        ImGui.EndCombo();
    }

    private CrafterChoice? DrawCrafterPicker(List<CrafterChoice> choices, Func<uint, bool> used)
    {
        if (ImGui.IsWindowAppearing())
        {
            crafterPickerFilter = string.Empty;
            crafterPickerLimit = 60;
            ImGui.SetKeyboardFocusHere();
        }
        ImGui.SetNextItemWidth(Scale(250));
        if (ImGui.InputTextWithHint("##filter", CrafterText("Search by name or ID"), ref crafterPickerFilter, 100))
            crafterPickerLimit = 60;
        var filter = crafterPickerFilter.Trim();
        var numeric = uint.TryParse(filter, out var exactId);
        var shown = 0;
        foreach (var item in choices)
        {
            if ((numeric ? item.Id != exactId : !item.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)) || used(item.Id)) continue;
            if (shown++ == crafterPickerLimit)
            {
                if (ImGui.SmallButton(CrafterText("Show more"))) crafterPickerLimit += 60;
                break;
            }
            if (ImGui.Selectable($"{item.Name} ({item.Id})##pick{item.Id}")) return item;
        }
        if (shown == 0) ImGui.TextDisabled(CrafterText("No matches"));
        return null;
    }
}
