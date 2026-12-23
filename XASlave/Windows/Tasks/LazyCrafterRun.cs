using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using XASlave.Data;
using XASlave.Localization;
using XASlave.Services;
using XASlave.Services.Tasks;

namespace XASlave.Windows;

public partial class SlaveWindow
{
    private static int CrafterHighestLevel() => Plugin.DataManager.GetExcelSheet<ClassJob>()
        .Where(job => job.RowId > 0 && job.ExpArrayIndex >= 0)
        .Max(job => (int)Plugin.PlayerState.GetClassJobLevel(job));

    private static int BlacksmithLevel() => Plugin.PlayerState.GetClassJobLevel(Plugin.DataManager.GetExcelSheet<ClassJob>().GetRow(LazyCrafterProfile.BlacksmithJobId));
    private static uint CrafterRecipeOutput(ushort recipe) => Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Recipe>().GetRow(recipe).ItemResult.RowId;

    private static unsafe int CrafterCount(uint id)
    {
        var inventory = InventoryManager.Instance();
        if (inventory == null) return 0;
        return inventory->GetInventoryItemCount(id) + (id <= 19 ? 0 : inventory->GetInventoryItemCount(id, true));
    }

    private void StartLazyCrafter()
    {
        var ipc = plugin.IpcClient;
        if (!CanEditXagmanCharacterLists() || crafterSelected.Count == 0) return;
        if (!ipc.IsAutoRetainerAvailable() || !ipc.IsVnavAvailable() || !ipc.IsLifestreamAvailable() || !ipc.IsArtisanAvailable()
            || !ipc.TryGetAutoRetainerMultiModeEnabled(out var multi) || ipc.ArtisanIsBusy() || ipc.ArtisanGetStopRequest()
            || ipc.LifestreamIsBusy() || AddonHelper.IsVnavMovementActive())
        {
            crafterStatus = UiMessage.Authored("Requires idle AutoRetainer, Lifestream, vnavmesh and Artisan.");
            return;
        }
        var steps = new List<TaskStep>();
        var profile = ActiveCrafterProfile;
        if (!TryBuildCrafterShoppingRoute(profile, out var shops, out var issue))
        {
            crafterStatus = issue;
            return;
        }
        var runs = plugin.Configuration.LazyCrafterCharacters.Where(crafterSelected.Contains)
            .Select(name => new LazyCrafterCharacter(this, name, profile, shops)).ToList();
        HashSet<string>? yesAlreadyBlocks = null;
        const string blocker = "XASlave.LazyCrafter";
        var pausedMulti = false;
        steps.Add(new TaskStep
        {
            NameMessage = UiMessage.Authored("Lazy Crafter"),
            OnEnter = () =>
            {
                // The provider honors this shared set even if a user or another plugin also pauses it.
                yesAlreadyBlocks = Plugin.PluginInterface.GetOrCreateData<HashSet<string>>("YesAlready.StopRequests", () => new());
                yesAlreadyBlocks.Add(blocker);
                if (multi && !(pausedMulti = ipc.AutoRetainerSetMultiModeEnabled(false)))
                    plugin.TaskRunner.RequestHalt("Could not pause AutoRetainer multi mode.");
            }
        });
        foreach (var run in runs) run.Append(steps);
        if (!plugin.TaskRunner.Start(UiMessage.Authored("Lazy Crafter"), steps, totalItems: runs.Count,
            suppressLogoutCancel: true, haltOnStepError: true, onTerminal: () =>
            {
                foreach (var run in runs) run.Release();
                if (yesAlreadyBlocks != null)
                {
                    yesAlreadyBlocks.Remove(blocker);
                    Plugin.PluginInterface.RelinquishData("YesAlready.StopRequests");
                }
                if (pausedMulti) ipc.AutoRetainerSetMultiModeEnabled(true);
            })) return;
        crafterStatus = UiMessage.Raw(string.Empty);
        crafterRunId = plugin.TaskRunner.CurrentRunId;
        AutoOpenTaskLogIfVerbose(ref crafterShowLog);
        HaltAutoCollectionForPriorityTask("Lazy Crafter");
    }

    private sealed unsafe class LazyCrafterCharacter(SlaveWindow window, string character, LazyCrafterProfile profile, List<CrafterPurchaseStop> shops)
    {
        private IpcClient Ipc => window.plugin.IpcClient;
        private TaskRunner Runner => window.plugin.TaskRunner;
        private static readonly Dictionary<string, uint> NpcIds = new()
        {
            ["Randwulf"] = 1000995, ["Smydhaemr"] = 1000996, ["Brithael"] = 1000997,
            ["Soemrwyb"] = 1000999, ["Sorcha"] = 1001202, ["Iron Thunder"] = 1001203,
            ["Engerrand"] = 1001204, ["Syneyhil"] = 1003254, ["Syvinmhas"] = 1003255
        };
        private readonly Dictionary<(uint Id, bool Hq), int> produced = new();
        private readonly Dictionary<(uint Id, bool Hq), int> initial = new();
        private bool skip, moving, traveling, crafting;
        private long lastInteraction;
        private ulong owner;
        private static readonly ushort[] ArmouryQuests = [261,288,555,698,314,315,35,143,67,134,91,147,348,349,456,457];

        internal void Release()
        {
            if (moving) Ipc.VnavStop();
            if (traveling) Ipc.LifestreamAbort();
            if (crafting)
            {
                Ipc.ArtisanSetEnduranceStatus(false);
                if (!Ipc.ArtisanGetStopRequest() && Ipc.ArtisanSetStopRequest(true)) Ipc.ArtisanSetStopRequest(false);
            }
            moving = traveling = crafting = false;
        }

        private bool SameCharacter() => Plugin.PlayerState.IsLoaded &&
            string.Equals(MonthlyReloggerTask.GetCurrentCharacterNameWorld(), character, StringComparison.OrdinalIgnoreCase);

        internal void Append(List<TaskStep> steps)
        {
            bool requested = false;
            steps.Add(new TaskStep
            {
                NameMessage = UiMessage.Format("S9758F6F2B7D1B780", character),
                IsComplete = () =>
                {
                    if (SameCharacter() && CharacterSafetyHelper.IsCharacterSafeWaitReady())
                    {
                        owner = Plugin.PlayerState.ContentId;
                        if (window.plugin.Configuration.ReloggerCharacterInfo.TryGetValue(character, out var cached)
                            && cached.CID != 0 && unchecked((ulong)cached.CID) != owner)
                        {
                            Skip("The selected character identity has changed. Refresh the roster.");
                            return true;
                        }
                        Runner.CurrentItemLabel = character;
                        return owner != 0;
                    }
                    if (!requested && !SameCharacter() && Ipc.TryGetAutoRetainerBusy(out var busy) && !busy
                        && (CharacterSafetyHelper.IsCharacterSafeWaitReady() || (!Plugin.PlayerState.IsLoaded && Ipc.AutoRetainerPluginStateCanAutoLogin())))
                        requested = ChatHelper.TrySend($"/ays relog {character}");
                    return false;
                },
                TimeoutSec = 240,
                OnTimeout = () => Skip("AutoRetainer could not load the selected character.")
            });
            Step(steps, "Lazy Crafter", () =>
            {
                if (!CaptureInventory()) return false;
                var snapshot = window.plugin.Configuration.ReloggerCharacterInfo[character];
                if (MeetsFcLevel(snapshot.HighestLevel, snapshot.CrafterLevels))
                {
                    skip = true;
                    window.crafterSelected.Remove(character);
                    Runner.CompletedItems++;
                    return true;
                }
                if (CrafterCount(1) < profile.Gil)
                    Skip($"Requires {profile.Gil:N0} gil.");
                else if (profile.Supplies.FirstOrDefault(item => CrafterCount(item.Key) < item.Value) is { Key: > 0 } missing)
                    Skip($"Requires {missing.Value:N0} {CrafterItemName(missing.Key)}.");
                else if ((snapshot.CrafterLevels?.BattleLevel ?? 0) < 10 || !(BlacksmithLevel() > 0 || ArmouryQuests.Any(id => QuestManager.IsQuestComplete(id))))
                    Skip("Requires a level 10 job and the Armoury System.");
                return true;
            });
            // A returning blacksmith may have discarded the guild's starter hammer.
            var toolShop = profile.Vendors.Find(vendor => vendor.ResidentId == 1003254 && vendor.BuyStarterHammer);
            if (toolShop != null)
            {
                var starterShop = CrafterVendorStop(toolShop, [(2340u, 1)]);
                bool NeedsStarter() => QuestManager.IsQuestComplete(291) && Plugin.PlayerState.ClassJob.RowId != LazyCrafterProfile.BlacksmithJobId
                    && BlacksmithLevel() < 12 && CrafterCount(2340) == 0;
                Travel(steps, starterShop.Territory, NeedsStarter, toolShop.TravelDestination);
                Move(steps, starterShop, NeedsStarter);
                Shop(steps, starterShop, toolShop.ResidentId, new(3276830, 262725), NeedsStarter);
            }
            foreach (var purchase in shops)
            {
                var stop = purchase.Stop;
                bool Needed() => stop.Stock.Any(item => CrafterCount(item.Id) < item.Count);
                Travel(steps, stop.Territory, Needed, purchase.Destination);
                Move(steps, stop, Needed);
                Shop(steps, stop, purchase.ResidentId, purchase.Menu);
            }

            var randwulf = LazyCrafterRoute.Stops[6];
            var brithael = LazyCrafterRoute.Stops[7];
            Travel(steps, 128, () => true);
            bool NeedsGuild() => !QuestManager.IsQuestComplete(291);
            bool NeedsRandwulf() => NeedsGuild() && !QuestManager.Instance()->IsQuestAccepted(291);
            Move(steps, randwulf, NeedsRandwulf);
            Step(steps, randwulf.Name, () => !NeedsRandwulf() || GuildDialog(randwulf), 150);
            Move(steps, brithael, NeedsGuild);
            Step(steps, brithael.Name, () => !NeedsGuild() || GuildDialog(brithael), 150);
            Step(steps, "Item Commands", () =>
            {
                if (Plugin.PlayerState.ClassJob.RowId == LazyCrafterProfile.BlacksmithJobId) return true;
                if (!InteractionReady()) return false;
                var hammer = BlacksmithLevel() >= 12 && CrafterCount(2342) > 0 ? 2342u : 2340u;
                if (!window.plugin.ItemCommands.TryEquipBlacksmithHammer(hammer, out var reason))
                    Fail(reason);
                return false;
            });
            Move(steps, LazyCrafterRoute.Stops[8], () => true);
            Gear(steps);
            Step(steps, "Discard crafted items", () =>
            {
                foreach (var id in window.plugin.Configuration.LazyCrafterDiscardItems)
                    foreach (var hq in new[] { false, true })
                        initial[(id,hq)] = InventoryManager.Instance()->GetInventoryItemCount(id,hq);
                return true;
            });
            Craft(steps, LazyCrafterRoute.Early, 12);
            Gear(steps);
            Craft(steps, LazyCrafterRoute.Late, 25);
            Move(steps, LazyCrafterRoute.Stops[9], () => true);
            Cleanup(steps);
            Step(steps, "Lazy Crafter", () =>
            {
                if (!CaptureInventory()) return false;
                window.crafterSelected.Remove(character);
                Runner.CompletedItems++;
                return true;
            });
        }

        private bool CaptureInventory()
        {
            var inventory = InventoryManager.Instance();
            if (inventory == null) return false;
            var crystals = inventory->GetInventoryContainer(InventoryType.Crystals);
            var currency = inventory->GetInventoryContainer(InventoryType.Currency);
            if (crystals == null || !crystals->IsLoaded || currency == null || !currency->IsLoaded) return false;
            var cfg = window.plugin.Configuration;
            if (!cfg.ReloggerCharacterInfo.TryGetValue(character, out var row))
                cfg.ReloggerCharacterInfo[character] = row = new();
            row.CID = unchecked((long)owner);
            row.Gil = CrafterCount(1);
            row.CrafterFireShards = CrafterCount(2);
            row.CrafterSupplyCounts = profile.Supplies.Keys.ToDictionary(id => id, CrafterCount);
            row.HighestLevel = CrafterHighestLevel();
            row.CrafterLevels = ReadLiveCrafterLevels();
            cfg.SaveDeferred();
            return true;
        }

        private void Fail(UiMessage reason)
        {
            window.crafterStatus = reason;
            Runner.RequestHalt(reason.Original);
        }

        private void Skip(string reason)
        {
            skip = true;
            Runner.RecordIncompleteCharacter(character);
            Runner.AddLog($"{character}: {reason}");
            window.crafterStatus = UiMessage.Authored("Check character requirements and the task log.");
        }

        private void Step(List<TaskStep> steps, string stage, Func<bool> poll, float timeout = 60)
        {
            long next = 0;
            steps.Add(new TaskStep
            {
                NameMessage = StageLabel(stage),
                ShouldSkip = () => skip,
                IsComplete = () =>
                {
                    if (Environment.TickCount64 < next) return false;
                    next = Environment.TickCount64 + 350;
                    if (traveling && (!Plugin.PlayerState.IsLoaded || Plugin.ObjectTable.LocalPlayer == null)) return false;
                    if (!SameCharacter() || Plugin.PlayerState.ContentId != owner)
                    {
                        Fail(UiMessage.Authored("Check character requirements and the task log."));
                        return false;
                    }
                    if (Ipc.IsYesAlreadyAvailable() && Ipc.YesAlreadyIsEnabled())
                    {
                        Runner.RequestHalt("YesAlready is still active.");
                        return false;
                    }
                    return poll();
                },
                TimeoutSec = timeout,
                OnTimeout = () =>
                {
                    window.crafterStatus = UiMessage.Authored("Check character requirements and the task log.");
                    Runner.RequestHalt($"{character}: {stage} timed out.");
                }
            });
        }

        private bool InteractionReady()
        {
            if (Environment.TickCount64 < lastInteraction + 1100) return false;
            lastInteraction = Environment.TickCount64;
            return true;
        }

        private void Travel(List<TaskStep> steps, uint zone, Func<bool> needed, string destination = "")
        {
            uint requestedZone = 0;
            Step(steps, zone == 129 ? "Limsa Lominsa Lower Decks" : zone == 128 ? "Aftcastle" : destination, () =>
            {
                if (!needed()) return true;
                if (Plugin.ClientState.TerritoryType == zone && CharacterSafetyHelper.IsCharacterSafeWaitReady() && !Ipc.LifestreamIsBusy())
                { traveling = false; return true; }
                if (traveling && !Ipc.LifestreamIsBusy() && requestedZone == 129 && Plugin.ClientState.TerritoryType == 129 && zone == 128 && CharacterSafetyHelper.IsCharacterSafeWaitReady())
                    traveling = false;
                if (!traveling && CharacterSafetyHelper.IsCharacterSafeWaitReady() && !Ipc.LifestreamIsBusy())
                {
                    requestedZone = zone == 128 && Plugin.ClientState.TerritoryType != 129 ? 129u : zone;
                    traveling = Ipc.LifestreamExecuteCommand(requestedZone == 129 ? "Limsa Lominsa" : requestedZone == 128 ? "Aftcastle" : destination);
                }
                return false;
            }, 150);
        }

        private void Move(List<TaskStep> steps, CrafterStop stop, Func<bool> needed)
        {
            var destination = window.CrafterPosition(stop);
            Step(steps, stop.Name, () =>
            {
                if (!needed()) return true;
                if (Plugin.ClientState.TerritoryType != stop.Territory || Plugin.ObjectTable.LocalPlayer is not { } player) return false;
                if (AddonHelper.IsAddonReady("RecipeNote")) { AddonHelper.CloseAddon("RecipeNote"); return false; }
                if (Vector3.Distance(player.Position, destination) <= 0.35f)
                {
                    if (moving) Ipc.VnavStop();
                    moving = false;
                    return true;
                }
                if (!moving && Ipc.VnavIsReady() && CharacterSafetyHelper.IsCharacterSafeWaitReady())
                    moving = Ipc.VnavPathfindAndMoveCloseTo(destination, false, 0.20f);
                return false;
            }, 150);
        }

        internal static string NativeNpc(string english) => Plugin.DataManager.GetExcelSheet<ENpcResident>()
            .GetRow(NpcIds[english]).Singular.ToString();

        private bool Interact(string name, uint expectedResident = 0)
        {
            if (!InteractionReady() || !CharacterSafetyHelper.IsCharacterSafeWaitReady()) return false;
            if (!AddonHelper.TryTargetByName(name, true, out _)) return false;
            if (Plugin.TargetManager.Target is not { } npc || (expectedResident != 0 ? npc.BaseId != expectedResident : !NpcIds.ContainsValue(npc.BaseId))) return false;
            var player = Plugin.ObjectTable.LocalPlayer;
            var target = Plugin.TargetManager.Target;
            return player != null && target != null && Vector3.Distance(player.Position, target.Position) < 7
                && AddonHelper.InteractWithTarget();
        }

        private void Shop(List<TaskStep> steps, CrafterStop stop, uint residentId, CrafterShopMenu menu, Func<bool>? needed = null)
        {
            var opened = false;
            var closing = false;
            uint pending = 0;
            int before = 0;
            Step(steps, stop.Name, () =>
            {
                if (!opened && needed != null && !needed()) return true;
                if (pending == 0 && !opened && stop.Stock.All(item => CrafterCount(item.Id) >= item.Count)) return true;
                if (Plugin.ClientState.TerritoryType != stop.Territory) return false;
                var name = CrafterNpcName(residentId);
                if (closing) return !AddonHelper.IsAddonVisible("Shop");
                if (!opened) { opened = Interact(name, residentId); return false; }
                if (!AddonHelper.CurrentTargetMatches(name) || Plugin.TargetManager.Target?.BaseId != residentId) return false;
                if (pending != 0)
                {
                    if (CrafterCount(pending) > before) pending = 0;
                    else
                    {
                        if (AddonHelper.TryGetSelectYesnoText(out var prompt) && InteractionReady()
                            && (prompt.Contains(CrafterItemName(pending), StringComparison.OrdinalIgnoreCase)
                                || MatchesGamePrompt(prompt, 2436)))
                            AddonHelper.ClickYesNo(true);
                        return false;
                    }
                }
                if (!AddonHelper.IsAddonReady("Shop"))
                {
                    if (InteractionReady() && (AddonHelper.IsAddonReady("SelectString") || AddonHelper.IsAddonReady("SelectIconString")))
                    {
                        var addon = AddonHelper.IsAddonReady("SelectString") ? "SelectString" : "SelectIconString";
                        var topic = menu.Topic == 0 ? string.Empty : TopicName(menu.Topic);
                        var title = ShopName(menu.Shop);
                        if (topic.Length > 0 && AddonHelper.GetAddonListTextCallbackIndex(addon, topic) >= 0)
                            AddonHelper.SelectAddonListText(addon, topic);
                        else if (title.Length > 0 && AddonHelper.GetAddonListTextCallbackIndex(addon, title) >= 0)
                            AddonHelper.SelectAddonListText(addon, title);
                    }
                    return false;
                }
                var wanted = stop.Stock.FirstOrDefault(item => CrafterCount(item.Id) < item.Count);
                var agent = AgentShop.Instance();
                if (agent == null || agent->EventReceiver == null || !agent->IsAgentActive()) return false;
                var shop = ((ShopEventHandler.AgentProxy*)agent->EventReceiver)->Handler;
                if (shop == null || shop->WaitingForTransactionToFinish || shop->StartingBuy) return false;
                if (wanted.Id == 0)
                {
                    AddonHelper.FireCallback("Shop", true, -1);
                    closing = true;
                    return false;
                }
                for (var i = 0; i < shop->VisibleItemsCount; i++)
                {
                    var index = shop->VisibleItems[i];
                    if (shop->Items[index].ItemId != wanted.Id) continue;
                    before = CrafterCount(wanted.Id);
                    pending = wanted.Id;
                    shop->BuyItemIndex = index;
                    shop->ExecuteBuy(Math.Min(99, wanted.Count - before));
                    break;
                }
                return false;
            }, 240);
        }

        private static string ShopName(uint id) => Plugin.DataManager.GetExcelSheet<GilShop>().GetRow(id).Name.ToString();
        private static string TopicName(uint id) => Plugin.DataManager.GetExcelSheet<TopicSelect>().GetRow(id).Name.ToString();
        private static bool MatchesGamePrompt(string prompt, uint id)
        {
            var template = Plugin.DataManager.GetExcelSheet<Addon>().GetRow(id).Text;
            var hasText = false;
            foreach (var payload in template)
            {
                if (payload.Type != Lumina.Text.ReadOnly.ReadOnlySePayloadType.Text) continue;
                var part = System.Text.Encoding.UTF8.GetString(payload.Body.Span).Trim();
                if (part.Length == 0) continue;
                if (!prompt.Contains(part, StringComparison.OrdinalIgnoreCase)) return false;
                hasText = true;
            }
            return hasText;
        }

        private readonly HashSet<string> guildPrompts = new(StringComparer.OrdinalIgnoreCase);
        internal static UiMessage StageLabel(string stage) => stage.StartsWith("npc-", StringComparison.Ordinal) && uint.TryParse(stage.AsSpan(4), out var id)
            ? UiMessage.Raw(CrafterNpcName(id)) : NpcIds.ContainsKey(stage)
            ? UiMessage.Raw(NativeNpc(stage))
            : stage is "Lazy Crafter" or "Item Commands" or "Discard crafted items" ? UiMessage.Authored(stage) : UiMessage.Raw(stage);

        private bool guildInteracted;
        private bool GuildDialog(CrafterStop stop)
        {
            var npc = NativeNpc(stop.Name);
            if (!guildInteracted || (Plugin.TargetManager.Target != null && !AddonHelper.CurrentTargetMatches(npc)))
            { guildInteracted = Interact(npc); return false; }
            if (AddonHelper.IsAddonReady("Talk"))
            {
                if (InteractionReady()) KeyInputHelper.PressKey(KeyInputHelper.VK_NUMPAD0);
                return false;
            }
            if (AddonHelper.TryGetSelectYesnoText(out var prompt))
            {
                if (guildPrompts.Count == 0)
                    foreach (var sheet in new[] { "quest/001/ClsBsm001_00185", "quest/002/ClsBsm011_00291" })
                        foreach (var row in Plugin.DataManager.GetExcelSheet<Lumina.Excel.RawRow>(name: sheet))
                            if (row.ReadStringColumn(0).ToString().EndsWith("_Q1_000_1", StringComparison.Ordinal))
                                guildPrompts.Add(row.ReadStringColumn(1).ToString());
                if (InteractionReady() && guildPrompts.Any(line => line.Length > 0 && prompt.Contains(line, StringComparison.OrdinalIgnoreCase)))
                    AddonHelper.ClickYesNo(true);
                return false;
            }
            if ((AddonHelper.IsAddonReady("SelectIconString") || AddonHelper.IsAddonReady("JournalAccept")
                || AddonHelper.IsAddonReady("JournalResult")) && !InteractionReady()) return false;
            foreach (var questId in new uint[] { 65536 + 185, 65536 + 291 })
            {
                var title = Plugin.DataManager.GetExcelSheet<Quest>().GetRow(questId).Name.ToString();
                if (AddonHelper.IsAddonReady("SelectIconString") && AddonHelper.SelectAddonListText("SelectIconString", title)) return false;
                if (AddonHelper.IsAddonReady("JournalAccept") && AddonHelper.AddonHasText("JournalAccept", title, true))
                {
                    var addon = AddonHelper.GetAddon("JournalAccept");
                    AddonHelper.ClickComponent(addon, (AtkComponentBase*)addon->GetComponentButtonById(44));
                    return false;
                }
                if (AddonHelper.IsAddonReady("JournalResult") && AddonHelper.AddonHasText("JournalResult", title, true))
                {
                    var addon = (AddonJournalResult*)AddonHelper.GetAddon("JournalResult");
                    AddonHelper.ClickComponent((AtkUnitBase*)addon, (AtkComponentBase*)addon->CompleteButton);
                    return false;
                }
            }
            if (CharacterSafetyHelper.IsCharacterSafeWaitReady()) Interact(npc);
            return false;
        }

        private void Gear(List<TaskStep> steps)
        {
            var requested = false;
            Step(steps, "Item Commands", () =>
            {
                if (Ipc.ArtisanIsBusy()) return false;
                if (AddonHelper.IsAddonReady("RecipeNote")) { AddonHelper.CloseAddon("RecipeNote"); return false; }
                if (!CharacterSafetyHelper.IsCharacterSafeWaitReady() || Plugin.PlayerState.ClassJob.RowId != LazyCrafterProfile.BlacksmithJobId) return false;
                var module = RecommendEquipModule.Instance();
                if (module == null || module->IsUpdating) return false;
                if (!requested) { requested = module->SetupForClassJob(LazyCrafterProfile.BlacksmithJobId); return false; }
                module->EquipRecommendedGear();
                return true;
            });
        }

        private void Craft(List<TaskStep> steps, (ushort Recipe, int Quantity)[] list, int target)
        {
            var recipeIndex = 0;
            var completed = 0;
            int nq = 0, hq = 0;
            long dispatch = 0;
            var beforeSlots = new Dictionary<(InventoryType, ushort, uint, bool), int>();
            Step(steps, $"BSM {target}", () =>
            {
                if (Plugin.PlayerState.ClassJob.RowId != LazyCrafterProfile.BlacksmithJobId || Plugin.ClientState.TerritoryType != 128) return false;
                if (!crafting && BlacksmithLevel() >= target) return true;

                if (recipeIndex == list.Length)
                {
                    Runner.RequestHalt($"{character}: recipes exhausted before BSM {target}.");
                    return false;
                }
                var entry = list[recipeIndex];
                var output = CrafterRecipeOutput(entry.Recipe);
                var inventory = InventoryManager.Instance();
                if (inventory == null) return false;
                var nowNq = inventory->GetInventoryItemCount(output);
                var nowHq = inventory->GetInventoryItemCount(output, true);
                if (crafting)
                {
                    if (Environment.TickCount64 - dispatch > 180000)
                    {
                        Runner.RequestHalt($"{character}: no completion for recipe {entry.Recipe}.");
                        return false;
                    }
                    if (Ipc.ArtisanIsBusy()) return false;
                    if (nowNq <= nq && nowHq <= hq)
                    {
                        if (Environment.TickCount64 - dispatch > 120000) Runner.RequestHalt($"{character}: recipe {entry.Recipe} produced no item.");
                        return false;
                    }
                    var yieldCount = (int)Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Recipe>().GetRow(entry.Recipe).AmountResult;
                    foreach (var pair in new[] { (Hq: false, Gain: nowNq - nq), (Hq: true, Gain: nowHq - hq) })
                        if (pair.Gain > 0) produced[(output,pair.Hq)] = produced.GetValueOrDefault((output,pair.Hq)) + Math.Min(yieldCount,pair.Gain);
                    foreach (var slot in ReadOutputSlots(output))
                    {
                        var gain = slot.Value - beforeSlots.GetValueOrDefault(slot.Key);
                        if (gain > 0) craftedSlots[slot.Key] = craftedSlots.GetValueOrDefault(slot.Key) + Math.Min(yieldCount, gain);
                    }
                    crafting = false;
                    if (++completed >= entry.Quantity) { completed = 0; recipeIndex++; }
                    return false;
                }
                if (Ipc.ArtisanIsBusy()) return false;
                if ((returningFromRepair || repairing || NeedsRepair()) && !RepairAtMender()) return false;
                beforeSlots = ReadOutputSlots(output);
                nq = nowNq;
                hq = nowHq;
                dispatch = Environment.TickCount64;
                crafting = Ipc.ArtisanCraftItem(entry.Recipe, 1);
                if (!crafting) Runner.RequestHalt("Artisan could not start the requested recipe.");
                return false;
            }, 7200);
        }

        private static bool NeedsRepair()
        {
            var manager = InventoryManager.Instance();
            if (manager == null) return false;
            var gear = manager->GetInventoryContainer(InventoryType.EquippedItems);
            if (gear == null || !gear->IsLoaded) return false;
            for (var i = 0; i < gear->Size; i++)
            {
                var item = gear->GetInventorySlot(i);
                if (item != null && item->ItemId != 0 && item->Condition < 15000) return true;
            }
            return false;
        }

        private bool returningFromRepair;
        private bool repairing;
        private long repairStarted;
        private bool RepairAtMender()
        {
            if (repairStarted == 0) repairStarted = Environment.TickCount64;
            if (Environment.TickCount64 - repairStarted > 90000)
            {
                Runner.RequestHalt("Mender interaction did not complete.");
                return false;
            }
            if (AddonHelper.IsAddonReady("RecipeNote")) { AddonHelper.CloseAddon("RecipeNote"); return false; }
            if (returningFromRepair)
            {
                var point = window.CrafterPosition(LazyCrafterRoute.Stops[8]);
                if (Plugin.ObjectTable.LocalPlayer is not { } player) return false;
                if (Vector3.Distance(point, player.Position) > .35f)
                {
                    if (!moving && Ipc.VnavIsReady()) moving = Ipc.VnavPathfindAndMoveCloseTo(point, false, .2f);
                    return false;
                }
                if (moving) Ipc.VnavStop();
                moving = returningFromRepair = false;
                repairStarted = 0;
                return true;
            }
            if (!repairing)
            {
                var name = NativeNpc("Syvinmhas");
                if (!AddonHelper.TryTargetByName(name, true, out _) || Plugin.TargetManager.Target is not { } target || Plugin.ObjectTable.LocalPlayer is not { } player)
                    return false;
                if (Vector3.Distance(target.Position, player.Position) > 3f)
                {
                    if (!moving) moving = Ipc.VnavPathfindAndMoveCloseTo(target.Position, false, 2f);
                    return false;
                }
                if (moving) { Ipc.VnavStop(); moving = false; }
                repairing = Interact(name);
                return false;
            }
            if (!AddonHelper.CurrentTargetMatches(NativeNpc("Syvinmhas"))) return false;
            if (AddonHelper.TryGetSelectYesnoText(out var prompt))
            {
                if (MatchesGamePrompt(prompt, 861) && InteractionReady()) AddonHelper.ClickYesNo(true);
                return false;
            }
            if (AddonHelper.IsAddonReady("Repair"))
            {
                var addon = (AddonRepair*)AddonHelper.GetAddon("Repair");
                if (NeedsRepair())
                {
                    if (InteractionReady()) AddonHelper.ClickComponent((AtkUnitBase*)addon, (AtkComponentBase*)addon->RepairAllButton);
                    return false;
                }
                AddonHelper.CloseAddon("Repair");
                repairing = false;
                returningFromRepair = true;
                return false;
            }
            return !repairing;
        }

        private readonly Dictionary<(InventoryType, ushort, uint, bool), int> craftedSlots = new();

        private Dictionary<(InventoryType, ushort, uint, bool), int> ReadOutputSlots(uint itemId)
        {
            var slots = new Dictionary<(InventoryType, ushort, uint, bool), int>();
            if (!initial.ContainsKey((itemId, false))) return slots;
            var manager = InventoryManager.Instance();
            if (manager == null) return slots;
            foreach (var bag in ItemCommandsService.PersonalItemContainers)
            {
                var container = manager->GetInventoryContainer(bag);
                if (container == null || !container->IsLoaded) continue;
                for (ushort i = 0; i < container->Size; i++)
                {
                    var slot = container->GetInventorySlot(i);
                    if (slot != null && !slot->IsSymbolic && slot->ItemId == itemId)
                        slots[(bag, i, itemId, slot->IsHighQuality())] = slot->Quantity;
                }
            }
            return slots;
        }

        private void Cleanup(List<TaskStep> steps)
        {
            (uint Id, bool Hq)? pending = null;
            int before = 0, amount = 0;
            (InventoryType Bag, ushort Slot, int Quantity)? splitting = null;
            Dictionary<(InventoryType, ushort, uint, bool), int>? beforeSplit = null;
            (uint Id, bool Hq) splitItem = default;
            int splitAmount = 0;
            Step(steps, "Discard crafted items", () =>
            {
                var manager = InventoryManager.Instance();
                if (manager == null) return false;
                if (splitting is { } split)
                {
                    var source = manager->GetInventoryContainer(split.Bag);
                    if (source == null || source->GetInventorySlot(split.Slot)->Quantity == split.Quantity) return false;
                    if (beforeSplit == null) return false;
                    var newStacks = ReadOutputSlots(splitItem.Id).Where(entry => entry.Key.Item4 == splitItem.Hq
                        && !beforeSplit.ContainsKey(entry.Key) && entry.Value == splitAmount).ToList();
                    if (newStacks.Count != 1) return false;
                    craftedSlots[newStacks[0].Key] = splitAmount;
                    craftedSlots[(split.Bag, split.Slot, splitItem.Id, splitItem.Hq)] = 0;
                    beforeSplit = null;
                    splitting = null;
                }
                if (pending is { } key)
                {
                    var count = manager->GetInventoryItemCount(key.Id,key.Hq);
                    if (count > before - amount)
                    {
                        if (AddonHelper.TryGetSelectYesnoText(out var prompt)
                            && prompt.Contains(CrafterItemName(key.Id), StringComparison.OrdinalIgnoreCase)
                            && (MatchesGamePrompt(prompt, 110) || MatchesGamePrompt(prompt, 153)) && InteractionReady())
                            AddonHelper.ClickYesNo(true);
                        return false;
                    }
                    produced[key] -= amount;
                    pending = null;
                }
                foreach (var type in ItemCommandsService.PersonalItemContainers)
                {
                    var container = manager->GetInventoryContainer(type);
                    if (container == null || !container->IsLoaded) continue;
                    for (ushort i = 0; i < container->Size; i++)
                    {
                        var slot = container->GetInventorySlot(i);
                        if (slot == null || slot->ItemId == 0 || slot->Quantity <= 0
                            || slot->IsSymbolic || slot->SpiritbondOrCollectability != 0 || slot->GlamourId != 0 || HasXagmanGreenMateria(slot)) continue;
                        var item = (slot->ItemId, (slot->Flags & InventoryItem.ItemFlags.HighQuality) != 0);
                        if (!initial.TryGetValue(item, out var floor) || !produced.TryGetValue(item, out var made)) continue;
                        before = manager->GetInventoryItemCount(item.Item1,item.Item2);
                        var origin = (type, i, item.Item1, item.Item2);
                        var removable = Math.Min(craftedSlots.GetValueOrDefault(origin), Math.Min(made, before - floor));
                        if (removable <= 0) continue;
                        if (slot->Quantity > removable)
                        {
                            // Split just the crafted surplus. Wait for the source stack to change before scanning again.
                            beforeSplit = ReadOutputSlots(item.Item1);
                            splitItem = item;
                            splitAmount = removable;
                            splitting = (type, i, slot->Quantity);
                            manager->SplitItem(type, i, removable);
                            return false;
                        }
                        pending = item;
                        amount = slot->Quantity;
                        craftedSlots.Remove(origin);
                        manager->DiscardItem(type, i);
                        return false;
                    }
                }
                return true;
            }, 180);
        }
    }
}
