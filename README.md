# CraftMeThis

A Dalamud plugin that turns a Teamcraft list into crafted items. It coordinates two other plugins:

- **GatherBuddy Reborn**: its **Vulcan** module buys from vendors, gathers what is missing and crafts.
- **Auto FATE Grind** (AFG): farms Bicolor Gemstones when the cart needs items from a Gemstone Trader.

CraftMeThis plans the run, picks the farm zone and job, keeps track of everything and puts the other plugins' settings back afterwards.

## How a run goes

1. **Cart.** Import a Teamcraft list (list link, import link or text). The cart is mirrored into Vulcan's crafting
   list "CraftMeThis".
2. **Plan.** CraftMeThis walks the recipe tree against your bags and decides, for every missing raw material, how to
   get it:
   - *gather/fish*: Vulcan's queue gathers it;
   - *Bicolor*: Gemstone Trader, paid with gemstones that AFG farms;
   - *vendor*: Vulcan's vendor buy list (gil, Grand Company seals, beast tribe currencies, scrips…);
   - *scrip farm*: items sold for crafter/gatherer scrips when the scrips are short — collectables first, then Vulcan buys;
   - *tomestones*: items sold for tomestones are marked separately; Vulcan buys them if there are enough tomestones,
     otherwise they go to the "will not do" panel (tomestones are not farmed);
   - *GC seal farm*: for Grand Company items when the seals are short — AutoDuty runs dungeons and turns the loot in;
   - *mob farm*: drops that **Hunter** (HunterV2) has in its mob database — it flies to the spawns and kills;
   - *by hand*: market board or mob drops.

   "Auto" picks gather → gemstones → vendor → GC seal farm → mob farm → by hand. A vendor whose currency is short (no beast
   tribe currency, not enough GC seals…) is skipped; for GC items the seal farm is chosen instead. Each material can be switched by hand on the **Materials** tab.
3. **Farm** (only if gemstones are short). Equip the first suitable job from the priority list, set the farm zone (the
   zone whose Gemstone Trader sells the materials) in AFG, and turn off AFG's level filter and its own purchases.
   Then `/afg start`, and `/afg stop soft` once there are enough gemstones.
4. **GC seals** (only if a GC purchase is short of seals and AutoDuty is loaded). Equip the highest job from the
   priority list, `/autoduty run <Support|Trust> <territory> 1` in the dungeon chosen in the settings (or the highest
   one AutoDuty's own `CanRun` allows at the job's level — its leveling mode refuses level 100), wait for the duty to
   end, `/autoduty gcturnin` (AutoRetainer's expert delivery; needs GC rank 6+) and wait for that helper to finish.
   No auto-equip. Repeat until the seals cover the GC purchases, the run limit is reached, or two turn-ins in a row
   give no seals.
5. **Buy.** Vulcan runs the "CraftMeThis" vendor buy list. If it fails to buy a gemstone item (seen with the
   Tuliyollal trader: "Timed out opening … special shop"), AFG's own trader hand-off buys it instead.
6. **Mob drops** (if any material is on the mob-farm route). A "CraftMeThis" hunt list in Hunter becomes the only
   enabled list (item, target count); Auto-Hunt is switched on and runs until the items are in the bags (Hunter
   then turns itself off and goes home) or the time limit (default 60 min) is reached. Your own hunt lists are
   enabled again afterwards.
7. **Craft.** Turn Artisan off (Vulcan does not craft while it is loaded), run Vulcan's gather + craft queue on the
   "CraftMeThis" list ("Skip if Already Have Enough" on), then turn Artisan back on.
8. **Report.** List what was crafted and what was not, with the ingredients that were missing. After a run with gaps,
   **resume mode** turns on: Vulcan's "Include Final Crafts" is set, so the next run only crafts what is still missing.

**Batches.** Before the run CraftMeThis estimates the bag slots the cart needs (raw materials still to get,
precrafts, finished items, by stack; crystals excluded) and what it costs in capped currencies (Bicolor Gemstones
1500, Grand Company seals by rank — GrandCompanyRank.MaxSeals, scrips 4000 each). If the cart does not fit the free
slots minus a reserve, or any currency would go over its cap, it is split into batches in cart order — one finished
item with all its precrafts, then the next; a single huge line is cut to the crafts that fit. Every batch runs the
whole pipeline (gemstones → GC seals → scrips → vendors → mob drops → craft), so currencies are farmed per batch and
never above their caps.

All changes to AFG settings (zones, class queue, level filter, shopping list, trade settings) are restored when the
run ends or is stopped.

## Window (`/craftme`, `/cmt`)

The header has buttons for Teamcraft (opens the imported list, or the cart as a Teamcraft import), Vulcan and AFG.

- **Farm**: gemstones (have / need), farm zone (auto or manual) and the job that will be used, gemstone materials,
  vendor purchases, the start button and status. Resume mode is shown here when it is on.
- **Cart**: Teamcraft import, craft counts, "Materials in Vulcan" (opens Vulcan's own Materials window for the cart).
- **Materials**: every missing raw material, grouped by route, with Vulcan's vendor price and currency. Materials
  whose currency is short are shown in red. The route can be changed per material.
- **Tree**: the cart as a craft tree (cart recipe → precrafts → raw materials, crystals hidden). Each line has bag
  counts and a status: done, crafting now, ready, waiting for materials, gather, buy for gemstones,
  farm gemstones and buy, vendor, by hand, not crafted. At the bottom, a live strip shows the pipeline steps,
  what is happening right now (the item being bought, the recipe and count being crafted, GatherBuddy's
  auto-gather status) and what comes next.
- **Auto-leveling (beta)**: a port of the job-leveling SND script. It levels the current combat job: 1–14 with FATEs
  (Auto FATE Grind, until the next quest level), then one AutoDuty leveling dungeon at a time (Trust from 71, Support as
  fallback; autoequip and retry if no dungeon lets the job in), autoequip after each dungeon and GC turn-in when the
  bags run low. At each class/job quest level it hands over to Questionable (`/qst start`) until the character idles.
  A stall watchdog restarts a dungeon in which nothing happens. Job quests are the fragile part, hence beta.
- **Dependencies**: every plugin CraftMeThis works with, with its status (running / disabled / missing). Buttons add
  the plugin's repository to Dalamud and install it, and the (!) icon lists what to set up in that plugin. This uses
  Dalamud's own installer internals (`ThirdRepoList`, `SetPluginReposFromConfigAsync`, `InstallPluginAsync`) through
  reflection, and only runs when you click.
- **Scrips**: scrip balances (orange/purple, crafter/gatherer) and what the cart needs; farm one kind up to a target
  with GatherBuddy collectables: crafter scrips through an ephemeral Vulcan list with the best collectable recipe your
  crafters can make, gatherer scrips through GatherBuddy auto-gather (fish allowed optionally). GatherBuddy's own
  "Auto turn in collectables" is switched on for the run and a final turn-in follows each batch.
- **History**: the last 30 runs: start, duration, result (done / failed / stopped), the cart, the final summary and a
  time-stamped log of every step.
- Saved carts (top of the **Cart** tab): save the current cart under a name, then load it instead of the current one,
  add it to the current one, or delete it.
- **Jobs**: job priority for FATE farming: up/down arrows, on/off, level and gearset.
- **Settings**: extra gemstones, AFG zone on/off, vendor purchases on/off, craft after buying, retainers,
  Artisan off/on, resume mode, idle wait, AFG soft-stop timeout.

A panel at the bottom lists what the plugin will not do by itself: market/drop materials, missing vendor currency,
Gemstone Trader stock that needs a higher shared FATE rank, carts over 1500 gemstones, and Free Company workshop
phases.

Commands: `/craftme plan`, `/craftme start`, `/craftme stop`.

## Teamcraft import

- List link `https://ffxivteamcraft.com/list/<id>`. It is read from Teamcraft's public data, so the list must be
  shared by link. Free Company workshop items (`fc…` recipes) are built in the workshop, so their craftable
  components go into the cart instead.
- Import link `https://ffxivteamcraft.com/import/...`.
- "Copy as text" (only the *Final items* section is used), or plain lines like `5x Boiled Alpaca Steak`.

Teamcraft amounts are items, so they are converted to crafts using the recipe yield.


## Retainers first and the watchdog

- **Retainers first** (on by default): before any farming or buying, CraftMeThis asks Vulcan what the retainers hold
  of the cart's materials and precrafts. If anything is there and no summoning bell is in reach, it sends the
  character to an inn room with Lifestream (`/li inn`), then runs Vulcan's own retainer withdrawal on just those
  items. Vulcan by itself only finds a bell that is already near the character. Retainer contents come from Allagan Tools.
- **Watchdog** on every phase: if nothing changes (bags, gemstones, position, zone, the phase's status and the other
  plugin's status) for the limit (default 8 min; FATE farm 25, GC seals 20, mob farm 15), the phase is restarted once
  and then skipped. A stuck craft is only stopped (never restarted, which could craft the cart twice); resume mode
  then finishes the rest.

## Requirements and limits

- Combat inside AFG and AutoDuty needs **BossMod (Veyn) or BossMod Reborn** — either works (same `BossMod.*` IPC). Keep only one enabled; if Reborn crashes the game, use Veyn's BossMod.

- GatherBuddy Reborn (tested with 7.5.6.1); Auto FATE Grind (2.24) when gemstones are needed; AutoDuty (0.0.0.399) for GC seals; Hunter (HunterV2 1.4.5.3, needs vnavmesh, Rotation Solver Reborn, Lifestream) for mob drops.
- Neither of them has IPC for this. CraftMeThis calls Vulcan's `VendorBuyListManager`, `CraftingListManager` and
  `CraftingGatherBridge`, and edits AFG's `Plugin.Cfg`, all through reflection. An update of either plugin can break
  that part; the plugin then reports which part failed.
- Crafting uses Vulcan's solver (Raphael), not Artisan.
- Bicolor Gemstones are capped at 1500. Farm zones: Endwalker and Dawntrail field zones.

## Install

In `/xlsettings` → Experimental → Custom Plugin Repositories, add:

```
https://github.com/Amletick/CraftMeThis/releases/latest/download/repo.json
```

## Release

```
python publish.py 0.15.0
```

This builds the plugin, bumps the version, pushes and creates a GitHub release with `latest.zip` and `repo.json`.
The `releases/latest/download/...` link is not cached, so Dalamud sees the new version at once.
