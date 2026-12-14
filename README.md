# AASB2 Extended Compatibility

An unofficial extension for **As Above, So Below 2**, expanding multi-floor gameplay in RimWorld with cross-floor combat, psycasts, construction, engineering networks, navigation, mod compatibility, performance improvements and bug fixes.

**RimWorld:** 1.7 · **Languages:** English and Russian · **Status:** Public beta

AI-assisted coding was used during development.

## Download

- [Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3847365218)
- [GitHub Releases](https://github.com/Vragerr/AASB2ExtentedCompability/releases)

## Features

### Cross-floor combat and ballistics

- Physical projectile travel and collisions through open spaces between floors.
- Automatic turret targeting and manual cross-floor attack orders.
- Native accuracy, misses, fire modes, piercing, shields, homing and projectile splitting for supported weapons.
- Improved cross-floor beams, flamethrowers, grenades, aiming previews and impact effects.
- Cross-floor searchlights with illumination and dazzling effects (VFE Security).
- Cross-floor damage text with Damage Indicators.
- Recovery of supported unfinished projectile flights after loading a save.

### Psycasts, abilities and flight

- Cross-floor targeting and execution for supported Royalty, Vanilla Psycasts Expanded and VEF abilities.
- Direct and area effects, projectiles, beams, teleportation, jumps and other supported ability types.
- Native costs, cooldowns, range and targeting restrictions for supported abilities.
- Compatibility with selected psycast add-ons, additional targets and synergies.
- Cross-floor Royalty jump packs and compatible Milira flight abilities.

### Glass floors and lighting

- Transparent glass floors displaying terrain, buildings, furniture, pawns, animals, stored items and supported visual effects below.
- Replacement of existing floor coverings without manual removal.
- Vanilla and modded terrain textures, dynamic snow coverage and transparency.
- Natural and colored artificial light transfer, including gameplay lighting for plants and hydroponics.
- Support for eligible mountain floor configurations.
- Integration with Dubs Skylights, Adaptive Storage Framework and VFE Factory.

Glass rendering and gameplay lighting are independently configurable. Enable the relevant options in Mod Settings.

### Vertical engineering and logistics

- Cross-floor water, sewage, heating, oil and chemfuel networks using vertical utility risers.
- Improved network restoration after loading, connection rendering and placement safeguards.
- Openable vertical ventilation grilles with configurable heat exchange between supported adjacent floors, without electricity.
- Vertical Factory conveyors with configurable destinations and intermediate shaft sections.
- Cross-floor Magic Storage networks and access from connected terminals.
- Cross-floor connections for supported Monolyn network structures.

### Navigation and Skipdoors

- Automatic use of MigCorp Skipdoors for movement, work, hauling and rescue.
- Mixed stair and Skipdoor routes.
- Support for compatible cargo drones and direct cross-floor Skipdoor travel with Giddy-up mounts.
- Improved Pick Up And Haul compatibility, reachability, work selection and building repairs.
- Reduced redundant pathfinding calculations and memory allocations.

### AI, map generation and environment

- Improved cross-floor behavior of caravans, visitors, wildlife and raiders.
- Improved logical map edges, arrivals, departures and caravan trading.
- Native destructive pathfinding through suitable inter-floor connections.
- Map generation fixes for affected mountain layouts and Geological Landforms configurations.
- Improved skyfaller placement on selected floors.
- Weather protection for supported stairs and ladders.
- Optional preview of terrain, snow and sand on the fogged floor below, without revealing concealed objects.
- Configurable anima tree limits and optional main-floor-only natural spawning.
- Dubs Mint Minimap refresh fixes when first opened or changing floors.

### Performance, settings and saves

- Optimizations for rendering, lighting, navigation, reachability and utility networks.
- Configurable graphics, combat, psycasts and optional integrations.
- Compatibility reports and runtime safeguards.
- Save migration and recovery support.
- Maintenance tools to prepare a separate save copy for removing supported Extended content.

## Mod compatibility

The following mods have dedicated integrations or compatibility improvements. Coverage varies by feature, weapon, ability and mod version.

| Engineering and storage | Combat and abilities | Navigation and other |
| --- | --- | --- |
| Dubs Bad Hygiene | Vanilla Expanded Framework | MigCorp - Skiptech |
| Dubs Central Heating | Vanilla Psycasts Expanded | Giddy-Up 2 - Continued |
| Dubs Skylights | Psycasts² | Pick Up And Haul |
| Rimefeller | Better Autocast VPE | Skipdoor Menu |
| Rimatomics | ExtraHediffs | Skipdoor Pathing (Unlimited) |
| Vanilla Furniture Expanded - Factory | Vanilla Furniture Expanded - Security | Geological Landforms |
| Adaptive Storage Framework | Eccentric Tech | Dubs Mint Minimap |
| Magic Storage | Milira | RimMarket |
| Monolyn Race | CeleTech Arsenal MKIII | |
| | Damage Indicators | |

Optional integrations are activated only when the corresponding mods and supported game methods are available. Explicitly disabled options are preserved.

The mod is primarily tested with the Progression modpack on existing colonies and dedicated test saves. Compatibility with every possible mod combination is not guaranteed.

The former experimental Endless Horizon adapter has been removed. Current Endless Horizon builds provide their own AASB2 support.

## Known issues and limitations

- Not all weapons, turrets, psycasts and abilities support cross-floor use. Some specialist projectiles, firing modes, homing behavior and terminal effects remain partially supported or unverified.
- Vehicle-mounted weapons and advanced artillery require further testing and development.
- Some smoke, spark and other visual effects may not project correctly between floors. UI overlays remain on the active floor.
- Glass floor construction requires supported AASB2 foundations and suitable map geometry.
- Glass rendering, vertical Factory connections and Skipdoor Pathing (Unlimited) compatibility remain experimental or require further verification.
- Performance and compatibility may vary with colony size, floor layout and active mods.

See the dedicated weapon compatibility discussion on the [Steam Workshop page](https://steamcommunity.com/sharedfiles/filedetails/?id=3847365218) for known limitations and unverified weapons. Untested weapons are not necessarily incompatible.

## Requirements and installation

### Required

- RimWorld 1.7
- [Harmony](https://steamcommunity.com/sharedfiles/filedetails/?id=2009463077)
- [As Above, So Below 2](https://steamcommunity.com/sharedfiles/filedetails/?id=3776015553)

Progression Integration and the Progression modpack are **not required**.

### Steam installation

Subscribe to the mod and its required dependencies on the Steam Workshop. Enable Extended after its required dependencies and follow the declared load-order requirements for installed optional mods.

### Manual installation

1. Download the playable mod ZIP from [GitHub Releases](https://github.com/Vragerr/AASB2ExtentedCompability/releases), rather than GitHub's automatic source archive.
2. Extract the mod folder into RimWorld's `Mods` directory. Ensure `About/About.xml` is located inside the mod's root folder.
3. Enable the mod and its required dependencies.

When updating a local installation, preserve its existing folder name and avoid keeping multiple copies with the same package ID.

## Save compatibility

The mod is designed to work with existing colonies. Back up your save before installing, updating or changing dependencies.

Existing settings and custom content are intended to be preserved when updating. First-time installation on an existing save may initialize supported utility connections through native network updates.

Removing the mod from a save containing its custom buildings, terrain or other persistent content is not recommended without preparation. Maintenance tools can assist with supported Extended content, but do not guarantee safe removal in every mod configuration. Use a separate save copy.

## Reporting issues

Open **Mod Settings → AASB2 Extended Compatibility → Diagnostics**.

The general compatibility report is available from the main menu. Open a colony map for map-specific reports, and select a pawn or building when an object-specific report is needed.

Reports are written under `Diagnostics/AASB2Extended/` in the RimWorld user data folder.

When reporting an issue, include the game and mod versions, relevant mods, affected floors, reproduction steps and relevant log or diagnostic excerpts. Review files for personal information before sharing them.

Bug reports and compatibility suggestions are welcome through [GitHub Issues](https://github.com/Vragerr/AASB2ExtentedCompability/issues) or the Steam Workshop discussions.

## Future plans

1. Fix known issues and improve existing features.
2. Expand and improve mod compatibility.
3. Vehicle Framework integration, vehicle lifts and inter-floor transport.
4. Engineering shafts.
5. Floor management and security.
6. Expanded floor management UI.

## Updates, credits and license

See [GitHub Releases](https://github.com/Vragerr/AASB2ExtentedCompability/releases) for version-specific downloads and changelogs.

Developed by **Vragerr**.

Thanks to the developers of As Above, So Below 2, ZadesSC and the developers of all supported mods.

See the repository's license and attribution notices for licensing and third-party credits.
