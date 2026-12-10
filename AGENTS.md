# CraftMeThis (ex Bicolor Bridge) — Dalamud plugin

Build: `DOTNET_ROOT=%LOCALAPPDATA%\Microsoft\dotnet10`, `dotnet build -c Release`.
Release: bump `<Version>` in the csproj, then `python publish.py <version>` — builds, pushes, creates a GitHub release with latest.zip + repo.json. Repo URL `github.com/Amletick/CraftMeThis/releases/latest/download/repo.json` (raw.githubusercontent is cached ~5 min). Token from `git credential fill`; Python TLS fails behind VPN → curl. publish.py refuses a version not above the latest release (`--force` overrides).

Pipeline (0.22.x): Teamcraft link/text → own `Config.Cart` → AFG farms bicolor FATEs in the zone that sells the most of the cart → Vulcan buys and crafts; gemstone items Vulcan misses are bought via AFG trade (Phase.AfgBuying) before crafting. Optional routes: GC seals, mob drops (Hunter), scrips, tomestones. Reflection links: AfgLink, VulcanLink (GatherBuddy Reborn 7.5.6.1 differs from GitHub HEAD), HunterLink, RsrEngage; LazyCrafter was dropped in 0.8.0. `Watchdog.cs` = generic no-progress stall per phase (one retry, then skip; crafting only stopped).

Pitfalls:
- AutoDuty leveling mode returns no duty at level 100 → `/autoduty run Support <territoryId> <loops>`.
- `/autoduty run` ignores its arguments while AutoDuty's leveling mode is on → send `/autoduty cfg leveling None` first; variant dungeons are `run Variant <territoryId> 1` (leveler only, GC farm keeps its own dungeon list).
- Recipes needing an unlearned master book never open RecipeNote → checked via `IsSecretRecipeBookUnlocked`; books are routed to the scrip farm.
- Vulcan crafts collectables only for `Item.AlwaysCollectable`; GBR turn-ins need Allagan Tools.
- Atr/plugin configs can't be written while the game runs.

Details: `.commandcode/memory/ffxiv-bicolor-bridge-plugin.md`; hang lessons: `.commandcode/memory/craftmethis-hang-fatigue.md`.
