using System.Collections.Generic;
using System.Numerics;
using System;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;

namespace XASlave.Windows;

/// <summary>
/// Standalone version-history window - displays changelog entries as collapsible tree nodes.
/// Opened via <c>/xa updates</c> or the ⬆ Show Updates toggle in Plugin Operations.
/// </summary>
public sealed class UpdatesWindow : Window
{
    private static string UpdatesWindowTitle => global::XASlave.Localization.UiLocale.Native("S4BB4AE05F054DA77");
    private static float UiScale => ImGuiHelpers.GlobalScale;
    private static float UiScaleSafe => ImGuiHelpers.GlobalScale;

    private readonly SlaveWindow slaveWindow;
    private bool firstDraw = true;

    private readonly List<VersionEntry> versions = new()
    {
        new VersionEntry
        {
            Header = "v0.0.0.81 - 2026-12-26",
            Lines =
            [
                "- Fixed Xagman > Trade Capacity Forecast: Older snapshots and variable visit order no longer turn capacity warnings yellow. Each Tony now shows whether they are full, rotating, receiving items or available.",
                "- Updated Xagman > Trade Capacity Forecast: Last Logged In highlights Tonys in red after 45 days. Hover for the exact login time. Older inventory records still count toward regional forecasts.",
                "- Fixed Xagman > Show Peers: Connected Franchise Owners could flicker between Idle and Unavailable. Idle clients now report every 2 seconds, and Tony allows 10 seconds between updates. Duplicate peer updates are combined. Active trade checks still use 5 seconds.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.80 - 2026-12-25",
            Lines =
            [
                "- Added XA Mods > Plugin Mods > Saucy Assist: Use /saucy to target the nearest Cuff-a-Cur or open Saucy when targeting one. Enable either or both options. Requires Saucy.",
                "- Added XA Mods > Plugin Mods > Resource Monitor: Compare plugin draw times, memory allocations and stack errors. Stack errors require Dalamud draw tracking.",
                "- Resource Monitor: Estimate idle RAM by enabling or disabling one plugin at a time. Sampling continues with the monitor closed. Other game activity can affect estimates.",
                "- Added XA Mods > Plugin Mods > Plugin Size Modifyer: Search by plugin name or ID and set UI scale from 50% to 300%. Reset restores Dalamud's scale. Fixed-size elements may stay unchanged.",
                "- Updated XA Mods presets: Restore all three Plugin Mods and save Saucy Assist options and individual plugin scales.",
                "- Updated Dalamud 15.0.5.0 support for Auto Sort Items, Better Inventory Mover, Auto Restore Furniture and Inspect Outfit Try-on.",
                "- Updated View Single Item for Dalamud 15.0.5.0. Saved previews open only with a compatible game and layout.",
                "- Fixed Update History: Hide empty version entries when debug mode is off.",
            ],
            DebugLines =
            [
                "- Moved Test Pull Repo to Debug > XA Abuse > Repo Testing. Expand it to test aethertek.io and repo.aethertek.io separately and copy either report.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.79 - 2026-12-23",
            DebugLines =
            [
                "- Added Debug > Test Pull Repo: Check the Aethertek repository response and manifest, then copy the diagnostic report.",
                "- Added FC Relations > Lazy Crafter (untested): Hidden unless you enable debug mode with /xa debug. Unlock and level Blacksmith to 25 with automatic shopping, tool changes and crafting.",
                "- Added eligibility checks: Requires a level 10 battle class, the Armoury System, gil and supplies. Skips characters with any class or job at 25+.",
                "- Added Lazy Crafter settings: Choose from three location sets. Use Check all or Clear all to manage discards. Only items crafted during the run qualify.",
                "- Added Required items: Edit starting gil, supplies, vendor quantities and NPC positions. Search stock by name or ID. Both settings windows work with the main window collapsed.",
                "- Added Lazy Crafter roster: Sort, hide or reorder columns, compare Homeworld, Region, Battle and Craft, and Ctrl+click names to log in.",
                "- Added roster filters: Colors flag shortages, FC members, readiness and level 25+. Hide FCs covers all levels. Show Non-FC overrides Hide Lv 25+ for nonmembers.",
                "- Added Xagman import: Export Lazy Crafter selections or shortages. Import as a Franchise Owner to add missing characters and select matches.",
            ],
            Lines =
            [
                "- Updated Xagman > Show Peers: Track free slots, gil capacity, region, Dropbox activity, pending entries, trade window status, last progress and recovery status.",
                "- Fixed connected trade stalls: Verified deliveries reset the timer. Both clients confirm readiness before retrying outstanding items. Three retries without progress stop the trade. Stale or uncertain data stops retries. A full Tony can rotate out. Update Tony and all FOs.",
                "- Fixed Server Matching: Tony waits up to five minutes for regional handoffs. Logs show the character, process ID, current region and remaining regions.",
                "- Updated Window Renamer: Append @HomeWorld or hide FINAL FANTASY XIV while displaying a character name.",
                "- Updated Dalamud 15.0.4.3 support: Auto Sort Items, Better Inventory Mover, Auto Restore Furniture, Inspect Outfit Try-on and View Single Item.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.78 - 2026-12-06",
            Lines =
            [
                "- Updated Prep Logistics to retry relogs that never start, verify the destination world and zone before unchecking a character, and continue through the roster. Right-click the character table to show or hide Xagman columns.",
                "- Updated ONH trading with custom meeting coordinates. Once Tony is within 6 yalms, the Franchise Owner checks Tony's position once per second and waits for three stationary checks before trading. Movement or leaving range resets the count.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.77 - 2026-12-06",
            Lines =
            [
                "- Fixed Return to FC: ONH honors the setting before switching characters and at final completion. With it off, ONH skips the FC trip and proceeds to the next character or the saved completion actions. Connected Xagman also honors the setting when another client requests a failure recall.",
                "- Updated ONH relogs: Each character uses the configured meeting world for the run, or its region's meeting world when regional matching is enabled.",
                "- Fixed Xagman meeting-world travel: Connected Xagman and ONH wait for Lifestream to go idle, complete three safety checks, then confirm the meeting world. If the character is on the wrong world, Xagman requests the correct world once per attempt and repeats the checks there before traveling to the meetup zone.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.76 - 2026-12-06",
            Lines =
            [
                "- Fixed ONH Dropbox auto-accept: Without meeting coordinates, each Tony enables auto-accept after the third login safety check. With coordinates set, Tony enables it upon reaching the meeting point and stopping, ready for an approved FO's first trade.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.75 - 2026-12-06",
            Lines =
            [
                "- Updated Xagman > Outside Network Helper: Franchise Owners (FOs) only give items, and Tonys only receive from approved FOs. ONH sends no chat messages or gil handshakes.",
                "- Updated ONH partner detection: FO detects approved Tonys within 100 yalms, waits 5 seconds for loading, then checks movement and distance every second.",
                "- Updated ONH meeting coordinates: With coordinates set, FO waits for Tony to come within 6 yalms. Without coordinates, FO approaches a stationary Tony.",
                "- Updated ONH trade recovery: After a rejected delivery, FO skips that Tony for the rest of the run and carries the remaining items to the next approved Tony.",
                "- Updated ONH completion: Tony marks an FO complete after 15 seconds without further trading. Each new trade window resets the timer.",
                "- Updated ONH Shared Item List: FOs have a separate Give-only list. Existing Give rules and compatible Balance-at-zero rules carry over. Connected Xagman keeps its own settings.",
                "- Updated ONH roster exports: Each FO exports its estimated delivery slots, and each Tony exports its free bag slots. Update both clients and exchange fresh rosters.",
                "- Updated Trade Capacity Forecast: Both clients warn when the selected Tonys have too few free slots for the FOs' planned deliveries. Regional matching checks each region separately. Missing inventory data stays visible alongside measured totals.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.74 - 2026-12-06",
            Lines =
            [
                "- Updated Xagman trading in connected mode and ONH. Dropbox queues the entire transfer once and works through successive five-slot trade windows.",
                "- Updated inventory-space recovery. Connected clients retry outstanding items using the receiver's reported free slots. In ONH collection, owners carry undelivered items to the next eligible Tony.",
                "- Reduced ONH tells. The owner sends one arrival request and Tony replies when ready with inventory details. Both sides confirm completion after trading, with a separate supply exchange when needed. Update both clients.",
                "- Fixed ONH character selection. Completed owners clear after returning home. Selected Tonys clear when their region's owners have confirmed completion. Unfinished characters remain checked for retry.",
                "- Fixed ONH completion for both roles. After the final return home, each client follows its saved Logout, Kill Game and Enable AR Multi Mode settings.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.73 - 2026-12-05",
            Lines =
            [
                "- Tony waits up to 60 seconds for a missing Franchise Owner client to report back. If it stays offline, Tony skips it for the rest of the run and uses the remaining owners' timing reports for the ETA. The skipped client's unfinished work stays incomplete.",
                "- Updated Xagman so you can change Logout, Kill Game or Enable AR Multi Mode while a connected run is in progress. Each client uses its latest selection when completion actions begin.",
                "- Fixed connected Xagman supply handoffs. Tony gives the called owner time to confirm the trade pairing again after restarting its visit and keeps unfinished requests when the handoff expires.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.72 - 2026-12-02",
            Lines =
            [
                "- Added Dalamud Badges to UI Mods. Toggle Test Badge and Fundraiser #1 Donor independently for a local title-screen display.",
                "- Renamed Display Actual Queue Position to World Transfer Queue in Game Mods. It shows your position in World Visit and Duty Finder.",
                "- Added Xagman Outside Network Helper forecasts. Re-export both rosters. The Franchise Owner list includes each owner's item rules and holdings. Tony can preview supply, collection capacity and shortages before starting.",
                "- Updated ONH reservations. Tony reports free slots and gil room once. Matching owner requests use a short confirmation, and ordinary item trades reuse the available slot count.",
                "- Updated the Tony forecast to show remaining bag slots after each owner and the exact deficit in red, such as -17 slots needed. After adding Tonys, re-export the Tony list and have the Franchise Owner import it.",
                "- Updated the ONH forecast tables to show item counts, new slots, remaining space and gil needs. Matching partial stacks carry across owner visits, and Tony roster exports include measured stack space.",
                "- Fixed ONH handoffs after a full wallet or a lost goodbye. Owners retry missing request rows. Wrong-role imports preserve the current roster, and runs require a usable partner. Gil forecasts carry deposits forward to later owners.",
                "- Added free slots, partial-stack space, total gil and spendable gil after reserves to Tony roster exports. Owners forecast shortages before travel and check spendable gil on arrival. Owners skip unfunded gil, finish any item trades and return home. Gil-only visits end after Tony acknowledges the shortage.",
                "- Updated ONH supply passes. Owners retain outstanding quantities across relogs. Tony can serve other owners before switching suppliers, then return to collection when needed.",
                "- Updated ONH queues. Both clients show local progress and pending partners. Verified goodbyes remove finished owners, and partial visits keep outstanding work visible.",
                "- Fixed ONH version mismatches. Both partners stop on a confirmed mismatch and show the loaded XA Slave and Dropbox versions in chat.",
                "- Updated Auto Sort Items, Better Inventory Mover, Auto Restore Furniture and Inspect Outfit Try-on for Dalamud 15.0.4.2.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.71 - 2026-11-27",
            Lines =
            [
                "- Bundled the fonts XA Slave needs to open its windows on Linux and Wine when Windows fonts are missing.",
                "- Updated Clean Chat to catch gil-seller ads that put the website after the offer or disguise its address with a comma.",
                "- Fixed Xagman: An owner who cannot teleport due to insufficient gil is recorded as failed. Processing continues with the next owner or finishes the pass with a warning.",
                "- Updated Xagman: Franchise Owners and Tonys automatically pull XA Database info at completion to update their roster totals.",
                "- Added Close Mini Window On Completion to Xagman Mini. Enable it to close the mini window after a fully successful run.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.70 - 2026-11-27",
            Lines =
            [
                "- Fixed Xagman trade monitoring. When XA Database cannot supply a snapshot, Xagman checks live gil and item counts. Failed reads now respect the configured grace period.",
                "- Added the default-off franchise owner option: Stay logged in between deliveries (not recommended).",
                "- Fixed Auto Sort Items: Restored automatic and manual sorting with Dalamud 15.0.4.1.",
                "- Fixed Auto Sort Completion Feedback: /xa sort now confirms completion in chat; automatic completion chat and notifications work as configured.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.69 - 2026-11-21",
            Lines =
            [
                "- Added Hotbar Maintainer Output Options: Toggle detailed /xllog diagnostics and system chat messages independently; both default off.",
                "- Updated Xagman Trade Timeouts: Monitor inventory, armoury, crystals and gil. After a configurable grace period, defaulting to 10 minutes, five unchanged 30-second scans trigger timeout.",
                "- Fixed Xagman Queue Waiting: Pause active trade timing while Tony serves another owner and extend queue waits when trades progress.",
                "- Fixed Xagman Timeout Cleanup: Reconcile late deliveries before failing a stalled transfer, preserving unfinished work.",
                "- Updated Xagman ONH: Increased the transfer timeout to one hour.",
                "- Updated Xagman Requirements: Update XA Slave and XA Database on every participating connected client.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.68 - 2026-11-15",
            Lines =
            [
                "- Updated Hotbar Maintainer: Renamed PVP Hotbar Disabler to reflect support for both PvE and PvP bars.",
                "- Fixed Hotbar Commands: /xa hotbar works in every zone and remembers separate PvE and PvP visibility settings.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.67 - 2026-11-15",
            Lines =
            [
                "- Fixed PvP Hotbar Visibility: Show/hide commands now update the game's hotbar display setting while preserving unrelated bars and later HUD changes.",
                "- Fixed Inventory Search Shortcuts: Turning Ctrl+F off releases shortcut-acquired focus. Toggling the mod preserves your Ctrl+F choice, and click-to-type stays available.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.66 - 2026-11-13",
            Lines =
            [
                "- Fixed PvP Hotbars: Commands work with the main bar hidden, wait briefly for loading and report specific readiness failures.",
                "- Fixed Xagman Forecasts: Prevent JSON metadata errors when refreshing trade capacity and Tony selections in protected builds.",
                "- Fixed City Chat Flooder: Renew temporary Busy protection between trips without carrying a previous status-change block into the next teleport.",
                "- Added Xagman Login Recovery: Detect stalled Tony and owner logins, retain progress and retry after verified recovery. Automatic connection reset requires administrator access.",
                "- Added Debug > XA Abuse > FFXIV > Loading Screen Ejection: Manually disconnect a stuck client, with Windows administrator approval when needed and title-screen confirmation.",
                "- Fixed Xagman Handoffs: Normal owner departures no longer stop Tony; genuine version mismatches and cleanup failures still stop trading.",
                "- Fixed Xagman Capacity Handoffs: Tony can rotate after a finished owner starts returning home, with clearer timeout diagnostics.",
                "- Fixed Xagman Meetup Travel: Wait for a ready regional Tony, then verify the world and reach the meetup zone before trading.",
                "- Fixed Xagman Readiness Waiting: Readiness timeouts retain unfinished owner work instead of marking an unsent teleport as failed.",
                "- Fixed Xagman Travel Pauses: Local safety waits respect task pauses and recovery suspension.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.65 - 2026-11-12",
            Lines =
            [
                "- Updated Inventory Search Options: Adjust nonmatching-item opacity, enable Ctrl+F focus and toggle hover help. Ctrl+F starts off; instructions remain in Options. Settings support all 14 languages and Toon Mods presets.",
                "- Updated Xagman Regional Matching: Choose one meeting world per region for connected and ONH runs. Process NA, EU, JP and OCE without separate data-center stops. Select your regional worlds and update every participating client.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.64 - 2026-11-11",
            Lines =
            [
                "- Fixed Xagman ONH Collection: Owners initiate collection with any available eligible Tony, without the initial 1-gil invitation.",
                "- Fixed ONH Partner Matching: Busy Tonys no longer block other candidates; partners are matched by name and home world.",
                "- Fixed ONH Collection Recovery: Cancelled collection trades retire Tony for the run after cleanup, preserving remaining collection and restocking goals.",
                "- Fixed ONH Trade Safety: Uncertain cleanup pauses the run with goals retained before another partner is selected.",
                "- Fixed ONH Waiting: Available Tonys keep waiting for owners instead of advancing after five minutes.",
                "- Fixed ONH Selling: Sale returns require acknowledgment and fresh pairing; retired Tonys remain excluded for the current run.",
                "- Updated ONH Languages: Help and status messages support all 14 interface languages. Update every participating client together.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.63 - 2026-11-11",
            Lines =
            [
                "- Updated Dalamud 15.0.4.0 Compatibility: Updated support for Auto Sort Items, Better Inventory Mover, Auto Restore Furniture, Inspect Outfit Try-on and View Single Item.",
                "- Added Xagman Forecast Controls: While stopped, exclude Tonys or select by an exact NQ/HQ item's minimum saved stock; unknown or stale stock is skipped.",
                "- Fixed Xagman Forecast Refresh: Preserve totals and status when scans are unchanged, preventing orange/green flickering.",
                "- Added Ignore Gil Shortfalls: Toggle below forecast Refresh to exclude gil shortages from forecasts and final outstanding results while preserving item requirements and actual trades.",
                "- Fixed Startup Status Messages: Normal ready and waiting states are informational; warnings remain for unavailable features and failures.",
                "- Fixed Instant Teleport Startup: Handle fully unloaded peer copies, retry temporary peer readiness checks, and identify the peer and reason when activation is blocked.",
                "- Fixed Interface Translations: Inventory search errors, PvP hotbar controls and Xagman trade-version and Instant Teleport status messages use the selected interface language.",
                "- Updated Xagman Trades: Fit batches to free receiver slots, recheck space and retain unfinished quantities. Clients must match Tony's XA Slave and Dropbox versions.",
                "- Added XA Mods > Game Mods > Inventory Search Bar: Search player and retainer inventories, saddlebags and FC chests by item name or ID.",
                "- Added Inventory Filters: Combine search with T tradable, NT untradable, B bound and U unique filters. Show or hide each button in Options to give search more room.",
                "- Inventory Search Shortcuts: Ctrl+F focuses search; Escape clears the search and all selected filters.",
                "- Fixed Inventory Search Controls: Improved typing focus, filter visibility and highlighting across inventory layouts, retainer pages and moved items.",
                "- Fixed XA Mod Hotkeys: Repeated presses toggle features on and off while the hotkey's Enabled setting remains checked.",
                "- Fixed PvP Hotbar Visibility: Correct show/hide commands and restore controlled bars when disabled, while respecting later HUD Layout changes.",
                "- Fixed View Single Item Captures: Preserve FC crests in new captures. November captures remain compatible; October captures remain saved but require recapture for November previews.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.62 - 2026-11-05",
            Lines =
            [
                "- Fixed Xagman Completion: Unavailable gil no longer leaves owners pending or triggers extra Tony passes when the Shared Item List includes other items. Gil-only lists still require completion.",
                "- Updated Teleport Helper: Echo accepted or rejected after answering an aetheryte-ticket prompt, including Xagman's automatic rejection.",
                "- Added Xagman FO FC Points: Show an optional, sortable column with saved XA Database points for each character's FC.",
                "- Fixed Xagman Selling: Rotate Tony or run final cleanup when a completed AutoRetainer or XA NPC sell attempt leaves gil unchanged.",
                "- Fixed AutoRetainer Processing: Wait for safe readiness and stop pending menus and saves when the logged-in character changes.",
                "- Added Dalamud Log Export: Save this client's active log with /xa devlogs and open the export folder with /xa devlogs folder.",
                "- Added Xagman Character Lists: Save and load named Tony or Franchise Owner selections, with clipboard export and import.",
                "- Added Startup Window Position: Capture a monitor and position in Plugin Operations, then restore it with the optional startup resolution when the game window is ready.",
                "- Added Auto Food Consume: Keep your selected food buff active, with quality selection and optional sanctuary or duty restrictions in Player Mods.",
                "- Added Auto Busy Status: Block incoming player trades from Player Mods, preserve existing Busy status, and pause automatic Busy during Xagman runs.",
                "- Added City Teleport Protection: City Chat Flooder confirms Busy before city teleports and verifies the selected destination before announcing.",
                "- Added City Chat Flooder Pause: Pause and resume your route with remaining waits and looping progress preserved. Travel already underway finishes before pausing.",
                "- Added XA Mod Hotkeys: Assign shortcuts in Plugin Operations or beside each mod, with clear shortcut and enabled columns, duplicate checks, and protection while typing or using another window. Assignment captures keyboard focus, and valid shortcuts activate without the extra delay that could cancel them.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.61 - 2026-11-02",
            Lines =
            [
                "- Added PVP Hotbar Disabler: Handle blocked /hotbar display commands in PvP or use /xa hotbar <1-10> [on|off] directly. Omit on/off to toggle. Enable the mod with /xa hotbar on.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.60 - 2026-10-29",
            Lines =
            [
                "- Added Xagman Recovery: Resume unfinished work after 90002, with a five-minute delay, three-failure limit and manual retry.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.59 - 2026-10-27",
            Lines =
            [
                "- Fixed Xagman Tony Rotation: Full collectors switch to the next Tony while item collection remains, even when they still hold gil. Top-ups use only the current Tony's gil above the configured minimum.",
                "- Fixed City Chat Flooder: Continue through cross-data-center travel, allow longer transfers, and verify safe arrival before sending announcements. Stop when travel or arrival checks fail.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.58 - 2026-10-24",
            Lines =
            [
                "- Fixed Language Fonts: Removed the misleading multiple-font warning while preserving the existing appearance and language characters.",
                "- Fixed Debug / Test: Restored /xa debug in Release builds, including the full menu, Plugin Inspector and JSON exports. Visibility is saved across reloads; repeat the command to hide it.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.57 - 2026-10-23",
            Lines =
            [
                "- Fixed Monthly Relogger: Skip characters missing from AutoRetainer's data without relog attempts or retries, then continue to the next character.",
                "- Fixed Developer Integration: Activity and dependency reports remain readable in protected builds, preserving task progress and unavailable-provider results.",
                "- Updated XA Database Integration: Support current all-character aetheryte summaries for developer testing.",
                "- Fixed Plugin Builder Commands: Toggle saved windows through IPC with /xa win <name>, matching chat command behavior.",
                "- Fixed Commands and XA Mods: Explicitly opening either panel expands and focuses a collapsed main window; later manual collapse remains available.",
                "- Added Developer Panel Observations: Report completed panel draws separately from selection so command checks can distinguish opening from drawing.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.56 - 2026-10-23",
            Lines =
            [
                "- Added Languages: Choose English, German, French, Spanish, Italian, Russian, Japanese, Korean, Chinese, Vietnamese, Brazilian Portuguese, Indonesian, Polish or Turkish after Update History on the splash screen or at the top of Plugin Operations. Both selectors share your saved choice; English is the default and the existing theme is retained.",
                "- Updated Interface Text: Language selection applies to built-in controls, task progress, service status and validation messages. Archived Update History and game-native chat, toasts and the top status bar remain English.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.55 - 2026-10-22",
            Lines =
            [
                "- Updated Dalamud 15.0.3.9 Compatibility: Updated October 16 game support for XA Nearby, Auto Sort Items, Better Inventory Mover, Auto Restore Furniture, Inspect Outfit Try-on and View Single Item. Recapture saved item previews from older game builds.",
                "- Added Xagman > Submarine Build Rates: Save custom builds and daily tank/material rates, with reset and removal controls while Xagman is stopped.",
                "- Updated Xagman Restocking: Estimates and Restock Sub Farmers use saved rates; reapply the preset to update existing Shared Item List quantities.",
                "- Updated Submarine Defaults: Use rank-90 OJ upkeep rates from Mammet's Fleet with 24- or 36-hour resend intervals.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.54 - 2026-10-18",
            Lines =
            [
                "- Updated Dalamud 15.0.3.8 Compatibility: Updated support for Auto Sort Items, Better Inventory Mover, Auto Restore Furniture, Inspect Outfit Try-on and View Single Item.",
                "- Fixed View Single Item: Restored compatibility with updated TitleEdit builds without requiring an exact plugin version.",
                "- Added Utility > Plugin Builder: Combine information and action buttons from multiple plugins in saved custom windows. Arrange controls beside each other, organize left-side pages, choose timestamps and toggle windows with /xa win <name>. Prefer IPC, with commands and selected reflection sources also available.",
                "- Added Debug / Test > XA Abuse > Plugin Inspector: Browse registered IPC channels and export IPC, commands and member metadata to JSON, with ownership and discovery limits shown; available in Debug builds.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.53 - 2026-10-16",
            Lines =
            [
                "- Updated Dalamud 15.0.3.7 Compatibility: Updated support for XA Nearby, Auto Sort Items, Better Inventory Mover, Auto Restore Furniture, Inspect Outfit Try-on and View Single Item.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.52 - 2026-10-13",
            Lines =
            [
                "- Fixed Xagman > Sell When Inventory Is Full: Full Tonys sell loot in supported areas and resume trades when enabled.",
                "- Fixed Xagman Completion: When the last Tony reaches capacity, return to FC and log out when enabled; otherwise use normal completion settings.",
                "- Updated XA Mods > Plugin Mods > Plugin Guard: Choose additional installed plugins to protect and save selections in feature presets.",
                "- Added Debug / Test > XA Abuse > Notification tests: Inspect and manually open game notifications, with copyable results; available in Debug builds.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.51 - 2026-10-10",
            Lines =
            [
                "- Added Xagman > Restock: Show stock days using AutoRetainer submarine builds, marked fallback estimates, and an optional Builds column hidden by default.",
                "- Added Xagman > Restock Sub Farmers: Choose a build and days as Franchise Owner to replace Shared Items with four-submarine tank and repair-material Balance targets.",
                "- Updated Xagman Restocking: Rotate depleted Tonys and revisit partially supplied owners before leaving each Server Matching server; update all clients together.",
                "- Added Xagman > Ping Aethertek Server Status: Select available meet worlds across all Server Matching data centers, with marked fallback choices when none qualify.",
                "- Updated Xagman Progress: Regional waits, account-based estimates, and a stable names-only list of unfinished owners.",
                "- Fixed Xagman Relogs: Detect travel failures during login and retry owner disconnects before marking failure; successful recovery resumes remaining owners.",
                "- Fixed Xagman Tony Results: Keep completed capacity/standby handoffs green while preserving outstanding owner work and previous travel failures.",
                "- Updated Xagman Teleport Helper: Decline aetheryte ticket prompts and keep message logging active during runs without changing saved settings.",
                "- Added XA Mods > Plugin Mods > Plugin Guard: Block protected disable/toggle commands and other plugins' direct unload requests; allow normal installer actions, updates, and authorized Aethertek IPC/API operations.",
                "- Added XA Mods > Game Mods > Custom Mouse: Adjustable size, colors, smooth movement, optional trails, and saved appearance presets.",
                "- Added Custom Mouse Artwork: Per-role .ani/.cur/.png artwork, reusable favorites, and Normal artwork fallback for unassigned roles.",
                "- Added Debug / Test > XA Abuse > Dalamud > Dalamud Branch: View detected tracks and loaded Dalamud/FFXIVClientStructs details.",
                "- Updated Debug / Test > XA Abuse > XA Database: Run All IPC Tests and Copy Last Report cover 26 channels, including full Armoire/Glamour Dresser JSON and recorded/unknown status.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.50 - 2026-10-04",
            Lines =
            [
                "- Added XA Mods > Player Mods > View Single Item: Default-off previews for gear, hair, facewear, accessories, minions, mounts, static furniture and Framer's Kit artwork through supported right-click menus or item search. Use /xa viewitem to open the search window directly. Examine gear context menus now support the clicked equipment or displayed glamour item.",
                "- Added View Single Item Controls: Rotate, tilt, roll, pan and zoom; sheathe/unsheathe weapons, play/pause recorded animation, select individual frames and reopen the latest 100 captures.",
                "- Updated View Single Item: Use the full preview width with proportional item framing, apply camera changes after resizing settles, and reduce repeated native-check allocations.",
                "- Updated XA Mods > Player Mods > XA Nearby: Added optional Use XA Peep Integration to show current targeters above friends in red, with customizable friend and targeter colors. Restores normal colors and sorting when targeting stops; requires XA Peep enabled and respects its filters.",
                "- Added /xa db subsupplies <days>: Clear the Dropbox item queue, then queue available supplies for four submarines, rounding up; 30 days requests 1,080 Ceruleum Tanks and 160 Magitek Repair Kits.",
                "- Updated Dropbox Commands: Use /xa db subgil <gil-value> for subaquatic-loot value trades; previous /xa dbsub will still work but won't be shown in the command list anymore.",
                "- Fixed Dropbox Queuing: Initialize missing item entries after clearing the queue so new trade items can be added.",
                "- Updated Debug / Test > XA Abuse > XA Database: Expanded clipboard reports to 25 channels, including configurable aetheryte checks, capture details and failure results.",
                "- Updated XA Mods > UI Mods > Better Duty Finder: Added a Simple Tweaks conflict check and a button to disable its Improved Duty Finder Settings while leaving other tweaks enabled.",
                "- Fixed XA Mods > UI Mods > Auto Display IDs: Corrected item-tooltip compatibility with current game interfaces.",
                "- Fixed XA Mods > UI Mods > Inspect Outfit Try-on: Updated compatibility checks that blocked the feature on current Dalamud.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.49 - 2026-09-30",
            Lines =
            [
                "- Updated Xagman Tables: Resize and toggle optional columns in Shared Items, Tony Search, Queue and Peers.",
                "- Updated Xagman Character Lists: Separate sortable Region, Datacenter and Homeworld columns; Homeworld supports Anonymize.",
                "- Updated Xagman Relogs: Reload saved XA Database character and inventory data during relogs.",
                "- Added Xagman Compact Progress: Local progress and available owner ETA through /xa xagman mini or /xa xagman m.",
                "- Updated Xagman Waiting Status: Show Tony’s location, the owner’s next destination and remaining work.",
                "- Added Xagman Partial Results: Keep missing items and quantities visible in amber results and logs.",
                "- Added Xagman Meeting Coordinates: Optional XYZ/territory settings; match across clients. NPC-selling locations take priority.",
                "- Added Xagman Tony Auto: Select by supported forecasts, supplies and space; requires connected idle clients, known inventory and 5,000 gil.",
                "- Fixed Xagman Startup: Keep owners linked to Tony across character and server changes.",
                "- Updated Xagman Supply: Serve other owners during shortages, then revisit unfinished requests.",
                "- Updated Xagman Owner Cycling: Preserve Give/Take progress, finish each character and wait at the menu between suppliers.",
                "- Updated Xagman Capacity Recovery: Redistribute useful stock and resume collection when space becomes available.",
                "- Fixed Xagman Give-only Rotation: Keep unfinished owners waiting while another Tony replaces a full collector.",
                "- Fixed Xagman Tony Results: Prevent replacement Tonys from being incorrectly skipped or failed.",
                "- Fixed Xagman Take All: Prevent false quantity shortages for open-ended requests.",
                "- Updated Xagman Tony Completion: Skip unnecessary relogs when complete forecasts show no remaining useful work.",
                "- Fixed Xagman Client Completion: Fully completed owner clients disconnect and run Task Completion after Tony confirms.",
                "- Added Task Import > Honor Exclusions: Default-off, per-task hiding and deselection; disabling reveals characters without selecting them.",
                "- Updated Task Import Controls: Move refresh/database buttons below imports in Monthly Relogger, Return Alts, Prep Logistics and FC Permissions.",
                "- Added Monthly Relogger Actions: Default-off Discard Items and Expert Delivery using AutoRetainer’s rules.",
                "- Fixed NPC Selling: Retry the English inventory-retrieval error twice; stop after three consecutive rejected sales.",
                "- Added Auto-Glam Future Weather: Show six upcoming normal weather periods with local and Eorzea times.",
                "- Added XA Mods > Player Mods > Hide Nameplate Status Icons: Hide individually selected status icons; defaults off.",
                "- Added XA Mods > Player Mods > Remove FC Tag: Hide FC and visitor tags; defaults off.",
                "- Updated XA Mods > Graphic Mods > Hide Game Objects: Optional Max/Sanctuary distances; Honor Sanctuary Minimums switches ranges, otherwise Max applies everywhere.",
                "- Added XA Mods > Game Mods > Clean Chat: Default-off English announcement/RMT filters and optional regex rules with channel selection.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.48 - 2026-09-27",
            Lines =
            [
                "- Added XA Mods > Game Mods > Dalamud Log Cleaner: Archive and Clear Log keeps up to 10 MiB of recent output in the old log and clears the active file while logging continues. Also available through /xa clearlog and XASlave.ExecuteCommand(\"clearlog\").",
                "- Added optional automatic log cleanup, off by default: Check the active log every configurable number of minutes (15 by default) and archive/clear it at 90 MiB. Settings save with presets; manual cleanup remains available.",
                "- Added Check Log Size to Dalamud Log Cleaner: Show the active log's size in MiB and bytes with the check time, without clearing it or changing the automatic schedule.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.47 - 2026-09-25",
            Lines =
            [
                "- Updated Automate Expert Delivery: Improved Deliver handling, scans beyond 40 items, seal-cap selection and localized confirmations.",
                "- Added Expert Delivery Controls: Normal, Fast and Conservative pacing, inventory/armoury scope, configurable gear-set protection, protected IDs and optional AutoRetainer checks; all saved in presets.",
                "- Added Expert Delivery Results: Live counts, run duration and separate completion, protected-only, seal-cap, cancellation and failure outcomes, with optional local-chat messages.",
                "- Added Expert Delivery Completion Controls: Optional closing and commands on successful completion; Start new run restarts delivery without reopening the window.",
                "- Updated Expert Delivery Compatibility: Waits while AutoRetainer GC delivery runs; includes status and results in activity reporting.",
                "- Added Debug / Test > XA Abuse > Input Windows: Manual injection with editable targets, field detection, optional second field and FC name/tag preset.",
                "- Added Input Windows > Max Characters: Adjustable per-field limits default to 20/5, with live counters; typing and paste limits include spaces.",
                "- Added Input Windows > Test OK / Cancel: Submit or close the English FC name/tag dialog; disabled game buttons remain blocked.",
                "- Added Debug / Test > XA Abuse > Free Company: Gray dropdown with Open/Close controls, tab tests and Leave Company; tests require matching English controls, respect disabled buttons and leave confirmation manual.",
                "- Updated Xagman Pre-flight: Disables and verifies AutoRetainer Multi before and during runs; blocks busy/unverifiable starts and preserves optional Multi-on-completion.",
                "- Fixed Xagman Results: Tonys with confirmed full inventories finish green; login and meetup failures remain red.",
                "- Added Xagman > Auto clean queue list: Optional cleanup at normal completion clears successful/unused results, retaining failures, unresolved skips, saved rosters and logs.",
                "- Updated Close Lobby Errors: Recognizes Data Center Travel error 505 and more supported popup formats.",
                "- Added Xagman Travel Recovery: Retries supported lobby failures after 30 seconds without activity and verified Lifestream cancellation; restores the original character when needed.",
                "- Added Debug / Test > XA Abuse > Lifestream: Cancel Task button and live busy status in a matching gray dropdown.",
                "- Updated Inspect Outfit Try-on: Locally saves up to 500 recent outfits, including gear appearances, dyes and ring slots, for later try-on.",
                "- Added Outfit History: Compact window with player/world filters, gear/dye details and Try On/Stop/Remove; open from mod options or /xa outfits [player].",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.46 - 2026-09-18",
            Lines =
            [
                "- Estate Teleportation Context Menu: Added an optional Player Mods toggle that opens eligible friends' estate teleportation windows from party and other player context menus. Requires a loaded friend list and the friend's home world to be your current world; estate access remains controlled by the game.",
                "- Auto Restore Furniture: Added batch moves from placed furniture to the storeroom/inventory and storeroom to inventory, with destination checks, Stop controls and individual results. Stacked all five toolbar buttons above the furnishings menu with status text on top, corrected input routing, and fixed an indoor-territory layout validation error. Removal warnings remain manual.",
                "- Inspect Outfit Try-on: Added Try On All for gear appearances, both dyes and duplicate rings, plus inspected facewear when unlocked. Added Clear in the fitting-room title bar, reset on close and unavailable-inspection diagnostics. Fixed restarting Try On All after Clear with the room open. Fixed preview updates interrupting the outfit after one item and extra readiness checks blocking loaded inspections.",
                "- Auto Sort Items: Added inventory/armoury sorting by ID, item level, category and HQ, with tab settings and manual, on-enable or after-zoning triggers. Added /xa sort for Sort now. Waits for active sorts and clears idle pending rules before applying settings.",
                "- XA Nearby: Added a compact searchable player list with optional sortable columns, camera-relative directions, map links, player actions, friend highlighting/sorting, saved visibility, resize lock, optional lines and server-bar counts. Shows the total player count in the window title instead of a footer, leaving more room for names. Shares loaded-player tracking with XA Peep without an XA 99-player cap.",
                "- Player Notifications: Added name/regex matching, world/territory/status filters, appearance/periodic triggers, selectable outputs, optional EdgeTTS speech, opt-in command templates and presets.",
                "- Better Inventory Mover: Added quantity-limited, paced inventory/retainer/saddlebag transfers with improved destination checks and progress reporting.",
                "- Xagman Login: Switched to Lifestream for login/world travel, with readiness checks, bounded retries and recovery that skips failed owners after successful cleanup. Added camera resets before trades.",
                "- Xagman ONH: Added queued Tony invitations, tell-based resupply, partner-only trades, verified 1/2-gil signals and rotation/failure handling. Tony keeps at least 5,000 gil; FOs reserve 2 gil. Update all participating clients together.",
                "- XA Treasure Selling: Added optional Xagman selling and /xa npcsell for IDs 22500-22507, with subloot as a shortcut for all eight IDs, independent of AutoRetainer sell rules. Includes gil/error/no-progress checks, verified inventory recovery, Tony rotation and owner return-home/logout handling on failure.",
                "- Export Data: Improved shared FC matching and older/newer XA Database snapshot support for FC, housing, submarine and inventory details.",
                "- Field Operations: Updated server-instance identification and display for Eureka, Bozja and Occult Crescent.",
                "- XA Mods: Load List now shows X, mod count, Load, Export and name. Export copies a saved list and its settings without loading it. Preset results identify unavailable mods and unknown keys. Disabled mods collapse their additional information and settings; checkboxes retain the requested state while changes are queued.",
                "- Instant Teleport: Added optional cast skipping with proximity checks, cancellation and recovery handling. Falls back to ordinary teleport when unavailable; enabling requires Ctrl+Shift.",
                "- Compatibility: Updated native bindings for Dalamud 15.0.3.5 and the September 15 game patch. Consolidated overlapping normal/general cutscene handling while retaining category settings and zone exclusions.",
                "- Logging: Added saved message-category controls, lobby-popup text logging before dismissal and a collapsible plugin list in Dalamud Log Disabler.",
                "- Reliability: Improved combat window locking, task-scoped dialogue advancement and Better Cast Bar cleanup during shutdown; corrected Moogle Mail button states.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.45 - 2026-09-11",
            Lines =
            [
                "XA Mods",
                "- Fixed Expert Delivery reporting a selection timeout after a successful hand-in or reporting no eligible items during a list refresh. Hand-ins now retain confirmation context, check inventory progress and button readiness, and use shorter action delays while preserving HQ, materia, and seal-cap settings.",
                "- Added Hide Friends and Hide Party & Alliance Members under Hide Game Objects, both off by default. Hide Players is now Hide Non-Friends and retains your saved setting. All three save with presets; party/alliance membership takes priority over friend status. Occult Crescent rules now honor these choices while retaining their existing player safeguards.",
                "- Added Hide Beasts and Hide own Beast under XA Mods > Hide Game Objects to control other players' Beastmaster companions and your own independently. Both default off, save with XA Mod presets, and follow existing duty and territory guards. Turn off Hide pets to hide only beasts; beasts with unknown owners remain visible under these options.",
                "- Added Hide Fashion Accessories under XA Mods > Hide Game Objects as a separate, default-off option that saves with presets and hides fashion accessories, including your own.",
                "- Hide pets now targets pets/minions and no longer hides fashion accessories. Accessories use their own setting, including with Occult Crescent rules enabled.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.44 - 2026-09-08",
            Lines =
            [
                "Dropbox Queue / Treasure",
                "- `/xa db subgil <gil>` queues the lowest reachable treasure value at or above the target. Shortages queue all available treasure and report the missing amount; empty inventory does not start a trade.",
                "- Treasure selection uses local NQ and HQ subaquatic salvage. Results show queue entries, item count, selected value, and any overflow or shortfall.",
                "- Gil targets accept plain numbers, commas, or underscores. Invalid, zero, and negative targets show usage without changing the queue.",
                "- Negative `/xa db` quantities queue local stock above the requested reserve. For example, `/xa db 1234:-500` queues stock above 500. NQ and HQ stock are combined, with NQ queued first; a reserve at or above local stock queues nothing. Positive and negative quantities can be mixed.",
                "- Queue entries remain additive. A negative quantity assumes that item was not already queued. A current player target can start trading automatically; otherwise the queue waits for `/xa db begin`.",
                "",
                "Commands / Window Compatibility",
                "- `XASlave.ExecuteCommand` now supports the full `/xa` command surface with accurate `OK:` or `ERROR:` results, including opening the main window, Update History, and treasure queueing.",
                "- `/xa res` accepts spaced dimensions such as `720 300` alongside `720x300`. While Custom Resolutions is enabled, `/xa res reset` restores the client size captured when it was enabled, preserving the toggle and saved presets.",
                "- Window Renamer preserves custom titles, PID prefixes, and character suffixes while supporting XIVWindowResizer. Compatibility problems are shown in the panel, with up to three automatic retries and an Apply Now retry.",
                "- Restore Default temporarily restores the original game-window title.",
                "",
                "Debug / XA Abuse - AutoRetainer",
                "- Added Expand All Retainers, Collapse All Retainers, Expand All Deployables, and Collapse All Deployables. Open AutoRetainer and the relevant tab once before using these controls.",
                "- Added Show Alert Deployables Only for unused submarine slots, unchecked submarines on characters enabled for automation, enabled submarines not on voyages, and suboptimal submarine builds.",
                "- Added Show Only Enabled and Show Only Disabled for characters on both tabs. Disabled also includes characters with an unchecked retainer or submarine, so partially selected characters can appear in either view.",
                "- Added Show Missing FC Address for Deployables characters without an FC-house registration in Lifestream. A private-house registration alone still counts as missing an FC address.",
                "- Alert and Missing FC Address filters offer refresh controls; Show All Characters restores the full list. Filters affect the display only and preserve character settings and automation.",
                "",
                "Xagman Recovery / Results",
                "- Relog retries now run preflight before another attempt. Standby rotation signals apply only to the interrupted Tony, preventing delayed signals from rotating its replacement.",
                "- Update all participating Tony and Franchise Owner clients together; older clients cannot use the revised standby-rotation coordination.",
                "- Logs and character results survive internal sequences, region changes, Tony rotations, and standby resumes. Notices explain when history is cleared or older entries are omitted.",
                "- Added regional roster logging, login attempts, confirmed successful logins, and specific character failure reasons.",
                "- Insufficient teleport gil and unattuned destinations are detected immediately, recorded, and sent through failure recovery. Missing FC housing remains normal behavior.",
                "- Live AutoRetainer roster checks promptly reject confirmed missing login targets. Unavailable or unreadable roster data retains normal retry handling.",
                "- Improved Tony failure recovery and replacement selection within the active Server Matching region, with visible errors when safe recovery or an eligible replacement is unavailable.",
                "- Improved Xagman reconciliation and Outside Network Helper (ONH) cancellation handling so cancelled or halted subtasks are recorded as unsuccessful. Recovery may still encounter issues; monitor character results.",
                "",
                "Database / Export Data",
                "- Corrected Treasure, Repair Kits, and Ceruleum Tanks totals from XA Database inventories. Manual database pulls now wait for a fresh, confirmed save before reloading.",
                "- Export Data produces proper JSON and extension-appropriate delimited output, rejects unsupported extensions, and asks before overwriting an existing file.",
                "",
                "Tasks / Saved Settings",
                "- Monthly Relogger stops or marks characters incomplete when required duty-exit or homeworld-return steps fail.",
                "- Refresh Sub/Bell/Chest options and FC Floater timing settings persist across reloads.",
                "- Improved Dropbox queueing, failed trade-start reporting, IPC handling, disconnected-client handling, and task cancellation.",
                "- Task starts are rejected when another task is running or there are no steps to perform, preserving current work and auto-collection.",
                "",
                "Reference / Debug Diagnostics",
                "- Debug builds now show the Debug / Test menu automatically, without first using `/xa debug`.",
                "- Added Reference > IPC Calls > Dalamud Client State diagnostics for login/zone flags and logout type/code.",
                "- Added Debug > XA Abuse > Dalamud DLL Bypass Checker as a read-only local diagnostic.",
                "- Added optional logging of delivered chat, system/error messages, and emotes to `/xllog`, including message type, sender, text, and handled state. Enable Log Chat, Messages and Emotes to /xllog in Plugin Operations; it defaults off, applies immediately, and saves across reloads. Xagman error detection remains active when logging is off.",
                "",
                "Reliability / Bundled Data",
                "- Improved configuration upgrades, handling of invalid or newer configurations, saving settings, plugin startup, shutdown, and cleanup.",
                "- Improved stability when accessing game data and windows, reduced work that can stall the interface, and contained panel errors within the affected panel.",
                "- Eureka Instance Hunter's Use Current Zone reads the instance ID in the background and reports progress or failure.",
                "- Fixed Eureka Instance Hunter duty exits getting stuck at the duty menu or confirmation. It now uses the same Leave action as Player State Checker (D), waits for the confirmation, and continues only after leaving the duty.",
                "- Auto Refuse Trade reports partial availability and retries unavailable functionality when re-enabled.",
                "- Preserved the bundled Eureka Logogram Creator catalogs for Logograms, item contents, and Logos Actions.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.43 - 2026-08-01",
            Lines =
            [
                "XA Mods",
                "- Disable All Mods is now locked and grayed out until Ctrl is held. Its tooltip explains that Ctrl+click is required before clearing every enabled XA Mod.",
                "",
                "Player Mods & Debug",
                "- Added Leave Duty Quick beside the existing Debug control, with controller support and confirmation of the leave-duty prompt.",
                "- Auto Leave Duty now supports controller input while retaining its saved settings, selected delay, safety checks, and status.",
                "",
                "Window & Plugin Compatibility",
                "- Window Renamer now keeps the exact native FINAL FANTASY XIV title while XIVWindowResizer is loaded, visibly pauses only the live rename, and reapplies the user's unchanged custom/PID/character title after XIVWindowResizer unloads.",
                "",
                "Moogle Mail & IPC",
                "- IPC Calls live pulls now show the same XASlave.IsBusy state exposed to other plugins, including the full pending Auto Open Moogle Mail operation.",
                "- The Letter List overlay's Take all action now honors the saved Delete all when finished option, matching Claim Attachments in XA Mods.",
                "",
                "Xagman",
                "- Added Select Current Character to both Xagman role tables. It selects the logged-in character without clearing other selections or changing filters.",
                "- Prioritize Characters Giving Items First now applies only to Franchise Owners with submarine- or retainer-specific item policies. Standard policies retain the normal combined trade flow.",
                "- HQ selection is available only for items that support HQ. Invalid HQ selections in saved or shared orders are rejected.",
                "- Elemental shards, crystals, and clusters now use the player's dedicated Crystals inventory for live counts, XA Database matching, forecasts, Dropbox supply, finite-Take baselines, and post-trade reconciliation. Every non-crystal exact item remains limited to Inventory 1-4.",
                "- Crystal capacity uses each element's dedicated 9,999-unit pouch slot and does not consume or advertise main-bag slots.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.42 - 2026-07-28",
            Lines =
            [
                "Eureka Logogram Creator",
                "- Eureka Logogram Creator includes its required catalogs in stable and testing packages and reports missing, invalid, or empty catalog data.",
                "- Added separate Static Catalog readiness and load-error reporting. Recipes and Logos Actions no longer look silently empty after a catalog failure, and Refresh All Pages or Retry Catalog Load can retry without restarting XA Slave.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.41 - 2026-07-28",
            Lines =
            [
                "Patch 7.55 Beta",
                "- Eureka Logogram Creator handles unavailable game data safely when reading Logogram and Logos Action stock.",
                "",
                "Game & Player Mods",
                "- Added Replace Unowned Mount Hotbars, disabled by default. Unowned mount shortcuts use Mount Roulette without changing saved hotbars or owned mount shortcuts.",
                "- Added opt-in Alert When Typing In Combat for the focused ChatLog: local multi-beep and toast alerts with 30-second/exact cooldown controls, 16 pitches, volume, 1-10 beeps, preview, saved-list/startup restore, and `/xa typingcombat on|off`; it sends no chat.",
                "- Improved combat window locking, object hiding, and shop overlays. Fixed dialogue skipping after toggles, Sit/Doze options, and leave-duty confirmation; reduced background work when chat rendering is disabled.",
                "",
                "Xagman Policies & Coordination",
                "- Shared Item policies support Give, Take, Balance, and TopUp with default, submarine, or retainer conditions. Submarine rules take priority over retainer rules, then defaults. Unknown AutoRetainer registration blocks those conditional policies; available stock is limited to Inventory 1-4.",
                "- Added Green Item GC Seals and Green Item FC Credits / Rank Progress targets. Safe green gear must pass trade, binding, collectability, glamour, materia, gearset, AutoRetainer, container, and peer checks; seals use expert-delivery rewards, while FC value is item level x1.5 NQ or x3 HQ.",
                "- Green-item targets share Tony supply, reserve exact-item requests first, and can contribute to both value targets. Saved exact-item requests are preserved when upgrading, and participating clients must use compatible versions. Green-item targets do not yet work reliably and are not supported by Outside Network Helper.",
                "- Prioritize Characters Giving Items First collects surplus items before distributing requested items. All participating Franchise Owners must enable the option; disabling it retains the normal trade flow.",
                "- Collection and restocking stop when participating clients are unavailable, incompatible, cancelled, or have conflicting settings. Peer status and forecasts show collection priority and expected stock after collection.",
                "- Ctrl+click either character table relogs the exact saved character through `/ays relog` only while Xagman and the shared task runner are safe and idle; anonymization never changes the command key.",
                "- Select Matching Items uses Inventory 1-4 only. Retainers Only, Subs Only, Without Retainers, and Without Subs refresh AutoRetainer registration and preserve the established item-need, Region, Search, and Tony visibility rules without counting retainer stock.",
                "- Added Refuse Trades When Idle, disabled by default. It allows Xagman trades while preserving the user's trade-refusal preference when a run ends, stops, or fails.",
                "",
                "Xagman Inventory, Forecasts & Results",
                "- Stop All Clients and Results stops local and connected clients and clears retained orders; Stop All Peers remains stop-only. Add Item searches tradable items and uses each row's HQ selection.",
                "- Tony and Franchise Owner tables gained saved optional columns with clear chooser labels plus sortable Treasure, Kits, Tanks, Retainers, and Submarines values; hiding columns is presentation-only.",
                "- Pull XA Database Info performs logged-in Refresh + Save before rereading committed snapshots, while logged-out pulls use saved data. Unavailable, skipped, failed, pending, malformed, or wrong-character saves are reported and never labeled fresh.",
                "- Connected capacity forecasts separate Server Matching regions or use one fixed-world pool, calculate stack size/partial-stack headroom, distinguish single-item exact capacity from multi-item shared slots, retain low-incoming and unknown/stale warnings, and require real snapshots no more than 45 days old.",
                "- Improved Give, Balance, and Take forecasts, including shared supply, each owner's remaining need, receive capacity, and cached information before connecting or using ONH.",
                "- Finite Take requests track partial deliveries across Tony rotations and complete only after the requested quantity is received. Take 0, Balance, TopUp, and green-item targets retain their existing behavior.",
                "- Tony supply is labeled Need from Tony Pool and shows availability per Tony. Normal completion reports to peers, returns to the FC if configured, and disconnects before logout, game-close, or AutoRetainer actions. Collection-first runs stay connected until all participating owners acknowledge completion.",
                "",
                "Xagman Travel & Server Matching",
                "- Server Matching adds per-data-center meet worlds and a shared location, sweeps Aether/Crystal/Dynamis/Primal then NA/EU/JP/OCE, rotates multiple Tonys within a region, keeps owners on world travel only, marks exhausted-region owners skipped, retains results, and requires the same XA Slave version.",
                "- Collection and resupply handoffs stay within the active data center. Empty replacements rotate immediately; stocked replacements publish their location and wait up to 600 seconds for the owner.",
                "- Server Matching waits for a confirmed destination and verifies the character, world, and aetheryte before advancing. Owners can wait up to 600 seconds for a destination to become available.",
                "- Compound World-plus-aetheryte commands remain in flight through early idle, casting, loading, zoning, and missing player state: Tony gets up to 600 seconds for the world followed by a fresh 60-second local-teleport window without overlapping retries.",
                "- Travel eligibility uses each character's home world. NA/EU/JP characters can travel within their region or to OCE; OCE characters remain within OCE. Unknown or unreachable routes are rejected.",
                "- Expected logouts during cross-data-center travel and FC returns no longer trigger incorrect disconnect recovery.",
                "- Unresolved owners now finish with accurate skipped summaries instead of misleading Tony-finished lines; same-Tony return after selling can be accepted once the old call clears.",
                "",
                "Monthly Relogger, Tasks & Diagnostics",
                "- Monthly Relogger adds a 300-second login timeout, safe pre-flight recovery, red login failures, purple incomplete processing, persistent results with Clear results, AutoRetainer not-found markers, per-character duration, rolling average, remaining count, and ETA.",
                "- Refresh Sub/Bell/Chest and FC Permissions verify the intended character after relog, preventing tasks from running on the wrong character. Progress reporting and reload cleanup are more reliable.",
                "- Xagman rejects oversized or malformed peer messages. LAN hub connections do not authenticate peers.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.40 - 2026-06-27",
            Lines =
            [
                "Plugin Operations",
                "- New `Custom Resolution on Plugin Load` option (under `Open Plugin on Load`) force-resizes the game window to a saved width and height each time the plugin loads.",
                "- The width, height, and the `Ignore Minimum Window Size` sub-option stay greyed out until the feature is enabled; the sub-option lowers the client minimum so sizes below 1024x720 hold instead of snapping back.",
                "- Resize on plugin load works without separately enabling Custom Resolutions in XA Mods.",
                "",
                "Game Mods",
                "- Skip Dialogue also skips Craft Leve turn-in dialogue.",
                "- `Close Lobby Errors` now catches lobby error `2021` (`World data could not be obtained. Please try logging in later.`).",
                "- `Auto Open Moogle Mail` now reports busy through `XASlave.IsBusy` while it claims attachments, so external automation can wait for mail collection to finish.",
                "- `Auto Open Moogle Mail` adds a `Delete all when finished` sub-option that automatically deletes all opened letters once Claim Attachments finishes collecting everything.",
                "",
                "Xagman",
                "- Franchise Owners now begin relogging and travelling to the meet location as soon as Tony advertises it, instead of waiting for Tony to reach the spot first, so they are already standing nearby when Tony calls ready.",
                "- When every Franchise Owner is relogging and none are ready to trade, Tony now uses the idle window to sell its inventory (when `Sell When Inventory Is Full` is enabled). If Tony hits the gil cap during idle selling, it runs the normal full-inventory rotation: return home (if selected), relog the next Tony, travel back to the meet location, and resume.",
                "- `Select Matching Items` now accounts for gil: Balance selects characters above or below the target, Give selects characters holding at least 1 gil when a give amount is set, Take selects characters when a non-zero amount is set, and TopUp selects only characters below the target. Gil is no longer ignored by default.",
                "- Connected Xagman clients now share which XA Slave version they are running as part of their peer presence.",
                "- If a connected, active Xagman client is running a different XA Slave version, the local Xagman run now halts automatically so out-of-sync clients do not trade against each other.",
                "",
                "Dalamud 15.0.2.2 Compatibility",
                "- Updated bundled SQLite dependencies to address a known vulnerability.",
                "- Eureka Logogram Creator overlay buttons no longer click through to the game controls behind them.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.39 - 2026-06-04",
            Lines =
            [
                "Movement Commands",
                "- `/xa movingcheatersmart`, `/xa movingcheaterfly`, and `/xa movingcheaterwalk` now check whether the player is already mounted before sending Mount Roulette.",
                "- Already-mounted players now path directly to the current map flag instead of being dismounted before `/vnav flyflag` or `/vnav moveflag` runs.",
                "- Debug MovingCheater buttons behave consistently with the matching chat commands.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.38 - 2026-06-03",
            Lines =
            [
                "Player Mods",
                "- Added optional Honorific support to `Show Titles As Playernames`.",
                "- The new `Support Honorific` sub-option is enabled by default and reads Honorific's resolved custom title through IPC before falling back to the native title line.",
                "- Empty Honorific titles stay empty, so XA does not re-add the default game title when Honorific is hiding or overriding the title.",
                "- Turning off XA Peep now also hides the compact XA Peep window if it is open.",
                "- IPC Calls Available and Debug `Check All IPC` now include Honorific availability.",
                "",
                "Dalamud API 15.0.2",
                "- Updated Eureka Logogram Creator for current Dalamud compatibility.",
                "- Automatic Export Data writes run in the background to reduce game stutters.",
                "- Improved startup of saved XA Mods, including chat timestamps, UI fades, queue position, cutscene skipping, sight distance, multiple game instances, and lobby-error controls.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.37 - 2026-05-15",
            Lines =
            [
                "Xagman",
                "- Added `Sell When Inventory Is Full` for Tony runs.",
                "- When Tony's inventory fills in a supported meet zone, XA travels to the local vendor, waits for AutoRetainer to finish selling, and resumes Xagman.",
                "- After Tony sells items, resumed Franchise Owners path to Tony's vendor coordinate with vnav stop distance `2` before targeting Tony and starting the normal trade path.",
                "- Standby owners stay visible in Tony's queue while moving to that vendor coordinate, so Tony can call the first owner that reaches the sell location.",
                "- Owners now enter Queue Wait as soon as they reach Tony's sell coordinate, so they do not stay stuck as generic Traveling peers before Tony can call them.",
                "- Owner-side Tony lookup now accepts Tony's active sell-location peer and includes queued Paused owners in Tony's first-come queue.",
                "- Owners now publish their queue request before the pre-position approach finishes, so target/pathing delays do not keep ready clients out of Tony's normal first-come queue.",
                "- Peer presence now publishes live coordinates, the peer list shows them, and owners path to randomized coordinates near Tony before targeting him and closing the final trade gap.",
                "- After Tony calls an owner, the final live-coordinate approach tightens to `0.5` yalm and can repath by Tony's visible object if the current target is missing or stale.",
                "- Tony's NPC sell route now randomizes the destination within `0.5` yalm of the configured vendor coordinate instead of stacking every run on the exact same point.",
                "- Xagman peer connections now retry local hub listener startup while disconnected, so same-PC clients can recover from a transient listener gap instead of staying on `hub connection unavailable`.",
                "- If selling reaches the gil cap, XA closes the shop and follows the normal Tony rotation or completion settings.",
                "- Supported vendor meet locations are listed one per line in the tooltip and shown in green in the meet-location dropdown.",
                "- Selling is skipped at `990,000,000` gil or higher so Tony does not risk the `999,999,999` gil cap.",
                "- Unsupported zones, unavailable AutoRetainer/vnav IPC, or sell-cleanup failures fall back to the normal full-inventory behavior: return home, relog the next Tony, or finish with warnings if no Tony remains.",
                "",
                "AutoRetainer IPC",
                "- IPC Calls > AutoRetainer now shows the `AutoRetainer.PluginState.*` status-pull channels for busy state, retainer readiness, Multi Mode status, auto-login availability, RetainerSense, protected-item checks, and deployable readiness.",
                "- Debug / Test > Punish > AutoRetainer now has matching PluginState status buttons.",
                "- Added an `AR ItemSell` debug command button that sends `/ays itemsell`.",
                "",
                "Game Mods",
                "- `Close Lobby Errors` now closes NoKillPlugin's `No Kill Plugin Panel` if that plugin opens its auth-error settings panel during a monitored lobby Dialogue flow.",
                "- Close Lobby Errors monitors supported lobby dialogs for 10 seconds, allowing it to close related popups and a NoKill panel that appears shortly afterward.",
                "- Debug / Test > XA Abuse > Lobby Test shows lobby-dialog readiness, detected error text, title-menu visibility, the 10-second monitoring period, and NoKill panel state, with a manual close test button.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.36 - 2026-05-13",
            Lines =
            [
                "Player Mods",
                "- Added `Show Blacklisted Playername In Party` under XA Mods > Player Mods.",
                "- Blacklisted party-list `Unknown ##` rows can now show the matched blacklist name in red local text.",
                "- Added `/xa blacklistedparty on|off`",
                "- `Show Traveler World Names` now has an `Add spacer` suboption.",
                "- Default output stays `Name@HomeWorld`; enabling `Add spacer` renders remote visitor names as `Name @ HomeWorld`.",
                "- Saved XA Mods presets now preserve both `Disable in duties` and `Add spacer` for this feature.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.35 - 2026-05-13",
            Lines =
            [
                "Dalamud Notifications Suck",
                "- Fixed `Hide Penumbra/Glamourer/mod alerts` so hidden Penumbra import notifications no longer cancel active mod imports.",
                "- Matching Penumbra/Glamourer/mod-manager notifications remain visually suppressed.",
                "- Updated notification suppression and its help text so hiding alerts does not interrupt the originating plugin's operation.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.34 - 2026-05-11",
            Lines =
            [
                "Player Mods",
                "- `Show Traveler World Names` now explicitly covers Wanderer, Traveler, and Voyager visitor labels.",
                "- Voyager visitors follow the same local Name@HomeWorld presentation as existing Wanderer and Traveler labels.",
                "- Visitor labels continue to use the player's home world and respect Disable in duties.",
                "",
                "XA Mods",
                "- Added a dedicated `UI Mods` section for UI overlays, context-menu helpers, nameplate presentation, DTR display helpers, and UI text tweaks.",
                "- Renamed `Live Anonymous Mode` to `Anonymous Mode` in visible UI and command/help surfaces while preserving the existing saved setting and preset key.",
                "- Added `/xa uirestore` for disabling the current UI Mods section.",
                "- Moved `Bailout ESC Menu` into UI Mods.",
                "- XA Mods now shows a pinned current-section bar when a category header has scrolled out of view, so the open category can be collapsed without scrolling back to its original header.",
                "",
                "Game Mods",
                "- Moved `Notify When Friend Is Near` from Game Mods to Player Mods.",
                "- Moved `Auto Open Moogle Mail`, `Better Company Chest`, and `Better Inventory Mover` from Game Mods to Player Mods.",
                "- `Skip Cutscenes` options are now grouped into collapsible Territory Gates, Cutscene Categories, Gold Saucer, and Detectable Skips sections.",
                "",
                "Graphic Mods",
                "- Added `No UI Fade` under XA Mods > Graphic Mods.",
                "- Moved `Disable Title Screen Movie` and `Hide Unnecessary Popups` into Graphic Mods.",
                "- No UI Fade suppresses common UI and event fade transitions.",
                "- Saved No UI Fade settings restore more reliably after plugin load.",
                "- Added `/xa nouifade on|off`, saved startup settings, titlebar favourites, and preset support.",

            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.33 - 2026-05-09",
            Lines =
            [
                "Player Mods",
                "- Added `Show Titles As Playernames` to move visible player titles into the name line without title brackets.",
                "- Prefix titles now render before the player name; suffix titles render after the player name.",
                "- `Show Traveler World Names` composes after title placement, so traveler labels append `@HomeWorld` to the title-adjusted name.",
                "- Added `/xa titlesasplayernames on|off` and saved startup settings.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.32 - 2026-05-08",
            Lines =
            [
                "Release Highlights",
                "- Added Better Highlight Potential Targets with selectable highlight colors for hovered targets.",
                "- Added `Show Traveler World Names` so visible travelers and wanderers can show locally as Name@HomeWorld while home-world FC tags stay unchanged.",
                "- Expanded `Skip Cutscenes` with category gates, territory whitelist/blacklist controls, MSQ light-party auto-enable, Gold Saucer, PvP, Ocean Fishing, Inn, and buddy-feed options.",
                "- Added public support access to Debug / Test through `/xa debug`, while keeping the menu hidden until support asks a user to toggle it.",
                "- Added direct XA movement/support commands for selected Debug / Test actions.",
                "",
                "Cutscene, Camera, And Duty Fixes",
                "- Improved Auto Skip Cutscenes compatibility with current cutscenes, credits, continuation screens, and selection menus.",
                "- Custom Sight Distance follows camera changes while preserving distance and collision settings.",
                "- Better Duty Finder controls remain visible and usable when Contents Finder or Raid Finder opens or refreshes.",
                "",
                "Debug / Test And Movement Commands",
                "- `/xa debug` toggles the hidden Debug / Test menu in public builds and stays persistent across plugin reloads until toggled off again.",
                "- Removed the placeholder `Braindead Functions` section from Debug / Test.",
                "- Added `/xa movingcheatersmart`, `/xa movingcheaterfly`, `/xa movingcheaterwalk`, `/xa interact`, `/xa leaveduty`, `/xa recommendedgear`, `/xa stopmovement`, `/xa pathtotargetinteract`, and `/xa pathsmartinteract`.",
                "- `/xa leaveduty` with no arguments runs the direct leave-duty action; `/xa leaveduty on|off` still controls the existing Auto Leave Duty XA Mod toggle.",
                "",
                "Startup, Reload, And Cleanup",
                "- Reduced plugin startup delays from Xagman, local data initialization, Eureka catalogs, and saved Instant Return settings.",
                "- Plugin unload now restores live Low Resolution scale, Special Rendering Modes UI/world visibility, and nameplate privacy state before teardown.",
                "- Updated public wording and links to the Aethertek website.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.31 - 2026-05-04",
            Lines =
            [
                "New XA Mods",
                "- Added `Display Network Latency`, `Lock Game Window In Combat`, `Notify When Friend Is Near`, `Better Cast Bar`, and `Better Duty Finder` to XA Mods > Game Mods.",
                "- Added `Dalamud Notifications Suck` to XA Mods > Game Mods for hiding selected Dalamud toast categories, including update alerts, plugin lifecycle chatter, plugin error/load alerts, mod-manager alerts, success/info notices, and warning/error notices.",
                "- The new Game Mods can be saved in XA Mod lists, restored on startup, used as titlebar favourites, and toggled from chat commands.",
                "",
                "Smoother Startup",
                "- Saved XA Mods activate gradually after plugin load, reducing startup delays and showing clearer activation status.",
                "",
                "Game Mod Polish",
                "- `Display Network Latency` now starts safely even when the DTR bar entry has to be reacquired after reload.",
                "- Display Network Latency updates more reliably and indicates when its server-bar entry is hidden in /xlsettings.",
                "- `Notify When Friend Is Near` keeps the toast simple: Friend nearby plus the player's name. It does not send in-game chat messages.",
                "- `Better Cast Bar` adds the local cast-bar restyle and slidecast marker controls.",
                "- `Better Duty Finder` now shows its inline Contents Finder and Raid Finder buttons in two compact rows above the normal duty window controls.",
                "- `Special Rendering Modes` now reports UI visibility and world fade support separately, and only disables world fade buttons when that helper is unavailable.",
                "- Debug / Test > XA Abuse now includes `Dalamud Test Notifications`, with three-per-row buttons that create real Dalamud toasts for each notification suppression category.",
                "",
                "Shop Icons And Xagman",
                "- Fixed item icons in the current FreeShop window layout.",
                "- Xagman targeting now uses built-in target and focus handling, including direct focus assignment and target recovery while Xagman is running.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.30 - 2026-05-02",
            Lines =
            [
                "Dalamud API 15",
                "- Updated task handling and Infinite Sprint for Dalamud API 15 compatibility.",
                "",
                "Game Mods",
                "- Added `Disable Title Screen Movie` with `/xa titlemovie on|off`",
                "- `Disable Title Screen Movie` keeps the title-screen lobby idle timer reset so the idle intro movie does not start",
                "- Added `Auto Display IDs` with `/xa displayids on|off` for item, action, target, weather, zone, and map IDs",
                "- Auto Display IDs supports tooltip, action, target, weather, zone, and map IDs; its master toggle disables all ID displays.",
                "- Added `Custom Timestamp Format` with `/xa timestampseconds on|off`",
                "- Custom Timestamp Format uses `[HH:mm:ss]` by default and reduces unnecessary preview work.",
                "- Added `Better Inventory Mover` with a configurable Shift/Ctrl/Alt quick-move modifier and destination-aware context-menu moves",
                "- Added `Better Company Chest` with default-page, right-click store/recover, quantity prompt confirmation, and exchangeable-item gil-value display support",
                "- `Better Company Chest` now handles Free Company Chest context-menu withdrawals and prompt confirmation more reliably",
                "- Added `Auto Open Moogle Mail` with Letter List Take all, Delete all, Delete NPC, Request delivery, and Stop overlay actions",
                "- `Auto Open Moogle Mail` handles letter opening, attachment claiming, confirmation handling, viewer close, and cleanup deletes more safely.",
                "- Added `Enable Item Icon In Shops` with `/xa shopicons on|off`",
                "- Added `Field Operations Entry Command` with `/xa fe <entry>` for Eureka entries through Pier #1 and Rodney routing",
                "",
                "Player Mods",
                "- Added `Auto Duty Commence` with `/xa dutycommence on|off`",
                "",
                "Plugin Mods",
                "- Added `Teleport Helper` with `/xa teleporthelper on|off`",
                "- Teleport Helper answers the aetheryte-ticket confirmation, defaults to No, and can be configured to choose Yes.",
                "- Teleport Helper handles ticket prompts while other plugin tasks are busy.",
                "",
                "Commands",
                "- `/xa lowres on` now restores the saved Low Resolution slider value and `/xa lowres <scale>` sets and enables the feature from chat",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.29 - 2026-05-01",
            Lines =
            [
                "XA Mods",
                "- Disabling Low Resolution restores full 3D rendering resolution.",
                "- The saved Low Resolution slider value is preserved, so your chosen scale is still ready for the next enable",
                "- The full-scale disable pass is shared by the XA Mods toggle, `/xa lowres off`, presets, section restore, disable-all, and plugin unload",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.28 - 2026-05-01",
            Lines =
            [
                "XA Peep",
                "- Added `Log while in duty` so XA Peep can pause duty targeter alerts and history writes unless explicitly enabled",
                "- XA Peep History columns now sort by Count, Player, Last Seen, or Total, and the window reopens on Last Seen by default",
                "",
                "API 15 Compatibility",
                "- Updated Refuse Trade Request, Display Queue Position, and camera-related features for Dalamud API 15.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.27 - 2026-04-29",
            Lines =
            [
                "Dalamud API 15",
                "- Updated XA Slave for Dalamud API 15 compatibility.",
                "",
                "XA Mods / Fixes",
                "- `Close Lobby Errors` now catches lobby error `5006` and visiting-character congestion error `3088`",
                "- Added `Fix /target Command` and `/xa targetfix on|off` to recover failed native `/target` lookups through closest matching game objects",
                "- Display MSQ Progress reports more accurate completion percentages.",
                "- Eureka Instance Hunter accepts the duty-entry confirmation after talking to Rodney.",
                "- `Refuse Trade Request` and Xagman Dropbox handoff paths are more reliable around requester names, local feedback, and trade timeouts",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.26 - 2026-04-23",
            Lines =
            [
                "Field Operations",
                "- Added `Eureka Instance Hunter` to auto-rejoin Rodney entries until XA finds a new public instance, with per-zone baselines, alert sounds, and optional DTR output",
                "- Added `Eureka Logogram Creator` to automate Logos action crafting with favorites, reorderable favorite buttons, overlay shortcuts, and live cancel controls",
                "",
                "XA Mods / Alerts",
                "- `Anti-AFK` now refreshes the local AFK timer every 2 minutes",
                "- `Skip Cutscenes` no longer sends repeated `Esc` input during normal zone transitions",
                "- `Unlock Expert Delivery` again has a configurable Grand Company rank-floor dropdown",
                "- XA Peep can now optionally print chat log notifications when a new player starts targeting you",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.25 - 2026-04-20",
            Lines =
            [
                "XA Mods",
                "- `Hide Unnecessary Popups` now has an opt-in `Also hide HowToNotice` subsetting",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.24 - 2026-04-19",
            Lines =
            [
                "Fixes",
                "- Reduced stutters while restoring saved XA Mods and windows after plugin updates.",
                "- Xagman owner sendoff now waits for a final two-step give/request check before the owner leaves",
                "- Xagman partial Tony resupply trades now keep the owner in the wait loop with the reduced remaining request",
                "- Improved Xagman task and log handling for peer start, stop, recall, and completion commands.",
                "- `Close Lobby Errors` now catches supported numeric error codes even when those codes appear inside longer dialog text",
                "",
                "Quality Of Life",
                "- `/xa lowres <scale>` now requires `Low Resolution` to already be enabled",
                "- Titlebar resolution favourites now stay dim and print the same enable-first error unless `Custom Resolutions` is enabled",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.23 - 2026-04-19",
            Lines =
            [
                "Fixes",
                "- Fixed the update-time reload hang path so Dalamud is less likely to stall when XA Slave reloads during plugin updates",
                "- Fixed the `Kill Game` titlebar favourite highlight so it refreshes correctly even while the main XA Slave window is collapsed",
                "- Xagman trading conflicts were hardened with owner-collection and queue-flow fixes so empty or already-satisfied owner passes are less likely to stall follow-up trading work",
                "- Xagman partial Tony resupply trades now keep the owner waiting with the reduced remaining request instead of yielding too early and missing Tony's immediate follow-up trade request",
                "- Xagman checks both outgoing items and outstanding requests before sending a Franchise Owner home after trading.",
                "",
                "New XA Mods / QoL",
                "- Added `Bailout ESC Menu` to close a stuck `SystemMenu` after the selected timeout",
                "- Added `Auto Leave Duty` to exit completed duties after a configurable delay once combat and blockers clear",
                "- Added `Instant Return` to skip the Return cast/cooldown path while leaving the in-game confirmation to the user",
                "- Added `Anti-AFK` with a local timer refresh cadence",
                "- Added `Auto Merge` to combine incomplete inventory stacks when the inventory window opens",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.22 - 2026-04-17",
            Lines =
            [
                "Fixes",
                "- Minimum window size enforcement now restores and keeps the normal game floor correctly when the XA override is turned off",
                "- Plugin unload now tears down more safely so update-time cleanup is less likely to freeze the client",
                "- `Anonymize Character Lists` now stays in sync between XA Mods and the shared task-list checkbox flow",
                "",
                "UI / Quality Of Life",
                "- XA Slave now follows Dalamud interface zoom across the main UI, update history, task tables, and XA Peep overlays",
                "- Mass-character task tables support resizable columns with saved widths.",
                "- The splash screen no longer duplicates a `What's New` section; use `Update History` for release notes instead",
                "",
                "XA Mods",
                "- XA Mods preset save/load and export/import now restore supported per-mod subsettings, not just the top-level toggle list",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.21 - 2026-04-16",
            Lines =
            [
                "XA Peep",
                "- XA Peep adds a compact target tracker, a separate history window, cumulative per-player counts, logout-safe cached history, and saved local history.",
                "- Live rows now support hover focus preview, left/right click actions, Ctrl+Left Click examine, Ctrl+Right Click adventurer plate, center-screen alerts, and configurable targeter cards/lines/dots",
                "- XA Peep alert sounds now play even when the game's own sound channel is muted, include selectable sound slots plus volume control, and the tracker now supports party/alliance/in-combat filters, auto-open on load, resize lock, and reload-safe startup",
                "",
                "Plugin Operations",
                "- Show Version in Window Title now defaults on until you turn it off",
                "- Kill Game titlebar selection now auto-enables XA Mods > Instant Logout, and custom titlebar favourites can now open panels, toggle any XA Mod, drive Special Rendering Modes UI presets, fire Sit / Doze actions, run All XA Mods Off, trigger Stop All Automated Tasks, and be added or removed as needed",
                "",
                "XA Mods / Other",
                "- Special Rendering Modes now uses stored toggle switches for the hide-chat, action-bar, target-info, nameplate, and keep-chat/keep-nameplate visibility presets, plus Restore All clears those saved toggles",
                "- Doze & Sit Anywhere keeps the simple master toggle flow with Sit now / Doze now buttons, those same actions can now be added as titlebar favourites, fixed Export Data paths can now overwrite the same TSV/CSV file, and the anonymize-character flows now use shared deterministic aliases across XA Slave",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.20 - 2026-04-15",
            Lines =
            [
                "Plugin Operations: Titlebar Favourite Buttons",
                "- Configurable quick-action buttons on the window title bar",
                "- Fixed actions: Kill Game (Ctrl+Shift gate), Disable All Mods, Load Mod List, AR Pre/Post toggles, Glam Weather toggle",
                "- Custom slots: up to 4 menu-nav favourites and 4 resolution shortcuts",
                "",
                "Other Changes",
                "- Lobby error auto-close now covers codes 90000, 90003\u201390005, 2002, 3050",
                "- Xagman TopUp item mode added (top quantity up to a threshold)",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.19 - 2026-04-14",
            Lines =
            [
                "FC Chest Gil Capture",
                "- AR post-processing can now capture FC chest gil - Check FC Chest For Gil targets, paths, interacts, saves, and closes the chest automatically",
                "- Workshop-only guard: chest capture only runs inside the company workshop when XA Database and vnav are both available",
                "- Refresh Sub/Bell/Chest workshop runs now also refresh FC chest gil in one pass",
                "",
                "Shared Task Completion",
                "- Task Options on Complete footer now consistent across all relogger-style task panels",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.18 - 2026-04-13",
            Lines =
            [
                "Xagman Networking",
                "- Xagman now supports a configurable hub address + port for same-PC or LAN peer setups",
                "- Keep 127.0.0.1 for one machine, or point clients at the host PC's LAN IP/name for cross-PC runs",
                "",
                "Dropbox Queue",
                "- XA Slave now owns the Dropbox queue flow with /xa db ..., /xa db clear, and the crystal request shortcuts",
                "- Xagman now uses the XA Dropbox flow directly; Dropbox itself is still required",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.17 - 2026-04-09",
            Lines =
            [
                "XA Mods",
                "- One grouped utility panel for game/graphics/player/plugin toggles",
                "- Presets + clipboard import/export: build a known-good mod set and reuse it across clients",
                "- Mass reset/restore tools are included (Disable All Mods + section restores) for quick recovery",
                "- XA Mods remain experimental; disable or reset a mod if it causes problems.",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.16 - 2026-04-06",
            Lines =
            [
                "- Xagman is now live in normal XA Slave releases",
                "- New splash screen, splash shortcut, repo list, and tidier menu layout",
                "- Window Renamer can append your current character name to the title bar",
                "- /journal task flows now save leve allowances for XA Database exports",
                "- Task logs only auto-open when Verbose Task Logging is enabled",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.15 - 2026-03-19",
            Lines =
            [
                "- Fixed: ESC (used in bailout) and other key presses now go only to the FFXIV game client, not your active Windows app",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.14 - 2026-03-18",
            Lines =
            [
                "- Window can be resized smaller",
                "- Automated Export Data is now a built-in Reference panel",
                "- Manual writes and Always On scheduling both support {timestamp} paths",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.13 - 2026-03-17",
            Lines =
            [
                "- Auto-Glam now uses per-weather plate lists",
                "- Monthly Relogger now shows current rank + personal plot and can check masters/personal only",
                "- Prep Logistics, Refresh Subs, and FC Permissions now share region filters and richer table data",
                "- XA Database rank + inventory data is now reused across the main FC task panels",
                "- Sidebar sections now collapse, persist, reopen on your last task, keep a cleaner center gap, and highlight both Save to XA + AutoRetainer activity; sidebar width is also adjustable",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.12 - 2026-03-15",
            Lines =
            [
                "- Auto-Glam now uses persisted class/job and plate lists with random picks",
                "- Refresh AR Subs/Bell now supports prep actions, bell-only mode, and safer recovery",
                "- Save to XA Database now has built-in logs and yields to FC relation tasks",
                "- Shared Check Every presets now extend up through 90 days",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.11 - 2026-03-09",
            Lines =
            [
                "- Added Open Journal support and improved personal/shared estate logging for XA Database task flows",
                "- AutoRetainer Tasks now include bailout options for stuck result windows",
                "- Added logout-on-completion support for mass-character task flows",
                "- New Prep Logistics task for moving selected characters to a target world and optional location through Lifestream",
                "- Monthly Relogger stale selection now uses a configurable slider instead of a fixed >20-day threshold",
                "- Added Verbose Task Logging for easier task debugging",
                "- Public builds no longer show the Debug / Test section",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.10 - 2026-03-08",
            Lines =
            [
                "- Added local tracking of the last XA Database save time.",
                "- AR Pre/Post and login collection now support 6\u201372hr cadence gates",
                "- Login collection now pauses and safely resumes AR when needed",
                "- Show Live Pulls now defaults off on every plugin load",
                "- Optional open-on-load setting can reopen XA Slave on load/login",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.9 - 2026-03-08",
            Lines =
            [
                "- Critical Fix: Resolved Post-AR Processing errors causing AR to get stuck in Post process when using Pre-AR Processing",
                "- Disabled logging by default; settings changes persist across loads",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.8 - 2026-03-05",
            Lines =
            [
                "AR Pre/Post Processing",
                "- Added data collection before and after AutoRetainer Multi Mode processing.",
                "- Pre-processing: suppress AR \u2192 collect data \u2192 un-suppress before retainers",
                "- Post-processing: collect data after retainers, before AR relogs",
                "",
                "New Features",
                "- Menu reorganized into colored sections: Tasks, FC, Reference",
                "- Refresh AR Subs/Bell \u2014 rotate chars, refresh sub console + bell",
                "- FC Permissions Updater \u2014 bulk-update FC rank permissions",
                "- Auto-Accept FC Invites \u2014 accept, wait, leave (FC floater assist)",
                "- Auto-Glam Weather \u2014 glamour plates based on weather conditions",
            ],
        },
        new VersionEntry
        {
            Header = "v0.0.0.6 - 2026-03-01",
            Lines =
            [
                "- Pre-flight: detects movie / char select / main menu before processing",
                "- Saddlebag/FC guards: graceful skip for missing features",
                "- Duty recovery uses bounded waits and retries to avoid getting stuck.",
                "- Movement: 0.5y stop distance, 1.0y interact, mount at >20y",
                "- Mount+path simultaneous, 2s dismount safety delay",
                "- IPC: XASlave.IsBusy + XASlave.RunTask + /xa run command",
                "- DTR bar always visible, debug header pinned while scrolling",
                "",
                "New Features",
                "- Check Duplicate Plots \u2014 detect & fix stale housing data",
                "- Return Alts To Homeworlds \u2014 relog & return world-visitors",
                "- City Chat Flooder \u2014 travel worlds/cities sending announcements",
            ],
        },
    };

    public UpdatesWindow(SlaveWindow slaveWindow)
        : base(UpdatesWindowTitle, ImGuiWindowFlags.None)
    {
        this.slaveWindow = slaveWindow;
        UpdateSizeConstraints(UiScaleSafe);
    }

    public override void PreDraw()
    {
        UpdateSizeConstraints(UiScale);
    }

    public override void Draw()
    {
        if (versions.Count == 0)
        {
            ImGui.TextDisabled(global::XASlave.Localization.UiLocale.Get("S3B788EC818D426C8"));
            return;
        }

        var currentVersionIndex = versions.FindIndex(entry => HeaderMatchesRunningVersion(entry.Header));
        if (currentVersionIndex < 0)
            currentVersionIndex = 0;
        var currentVersionHeader = versions[currentVersionIndex].Header;

        ImGui.TextColored(new Vector4(0.4f, 0.8f, 1.0f, 1.0f), global::XASlave.Localization.UiLocale.Get("S2EBA52C01705B144"));
        ImGui.TextDisabled(global::XASlave.Localization.UiLocale.FormatKey("S2A2DF8F0D412B9FA", BuildInfo.Version));
        ImGui.TextDisabled(global::XASlave.Localization.UiLocale.FormatKey("SBB428FD99F281CCF", currentVersionHeader));
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        for (var i = 0; i < versions.Count; i++)
        {
            var entry = versions[i];
            if (entry.Lines.Count == 0 && !slaveWindow.DebugMenuVisible)
                continue;
            var isCurrentVersion = i == currentVersionIndex;

            using (ImRaii.PushId(i))
            {
                bool open;
                using (ImRaii.PushColor(
                           ImGuiCol.Text,
                           new Vector4(0.4f, 1.0f, 0.4f, 1.0f),
                           isCurrentVersion))
                {
                    if (firstDraw)
                        ImGui.SetNextItemOpen(isCurrentVersion, ImGuiCond.Always);
                    open = ImGui.CollapsingHeader(entry.Header);
                }

                if (open)
                {
                    ImGui.Indent(Scale(12f));
                    using (ImRaii.TextWrapPos(ImGui.GetContentRegionAvail().X + ImGui.GetCursorPosX() - Scale(12f)))
                    {
                        foreach (var line in entry.VisibleLines(slaveWindow.DebugMenuVisible))
                        {
                            if (string.IsNullOrWhiteSpace(line))
                            {
                                ImGui.Spacing();
                                continue;
                            }

                            var trimmed = line.TrimStart();

                            // Sub-header lines (no leading dash)
                            if (!trimmed.StartsWith("-"))
                            {
                                ImGui.TextColored(new Vector4(0.7f, 0.85f, 1.0f, 1.0f), trimmed);
                                continue;
                            }

                            // Bullet lines
                            var bulletText = trimmed.Length > 1 ? trimmed[1..].TrimStart() : string.Empty;
                            ImGui.TextUnformatted($"• {bulletText}");
                        }
                    }

                    ImGui.Unindent(Scale(12f));
                    ImGui.Spacing();
                }
            }
        }

        firstDraw = false;
    }

    public override void OnClose()
    {
        firstDraw = true;
    }

    private void UpdateSizeConstraints(float scale)
    {
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(480f * scale, 320f * scale),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    private static float Scale(float value)
        => value * UiScale;

    private static bool HeaderMatchesRunningVersion(string header)
    {
        return string.Equals(GetVersionToken(header), $"v{BuildInfo.Version}", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetVersionToken(string header)
    {
        var trimmed = header?.Trim() ?? string.Empty;
        var separatorIndex = trimmed.IndexOf(" - ", StringComparison.Ordinal);
        if (separatorIndex > 0)
            return trimmed[..separatorIndex].Trim();

        var firstSpaceIndex = trimmed.IndexOf(' ');
        return firstSpaceIndex > 0
            ? trimmed[..firstSpaceIndex].Trim()
            : trimmed;
    }

    private sealed class VersionEntry
    {
        public string Header { get; init; } = string.Empty;
        public List<string> Lines { get; init; } = [];
        public List<string>? DebugLines { get; init; }

        public IEnumerable<string> VisibleLines(bool debug) =>
            debug && DebugLines != null ? System.Linq.Enumerable.Concat(DebugLines, Lines) : Lines;
    }
}
