# Extended 0.44.53

- Fixed BD565957. With Development Mode enabled and Vanilla Expanded Framework absent, game startup could skip context-menu initialization. Move and item interaction menus now initialize with only Harmony and AASB2, with or without DLC.
- Fixed a VEF type reference in the explosion callback shared with CeleTech. Vanilla Expanded Framework remains optional.

# Extended 0.44.52 — changes since public 0.31.0 (Fixes)

## Combat

- Supported projectiles now travel physically through open shafts and collide on both floors. Automatic turret targeting and manual attack orders share the same route. Shots start at the native firing cell, and accuracy and forced misses use the physical travel distance.
- Supported weapons keep their native fire modes, cover and misses, shields, interception and impact effects. Compatible guided rounds resume native tracking, piercing rounds retain their contacts, and early split projectiles can inherit the parent's opening. Unfinished supported flights resume after loading, including with new physical flights disabled.
- Improved aiming previews, muzzle direction and projection of beams, sprays, grenades and growing projectiles. Terminal effects follow the receiving-floor contact. Includes fixes for supported vanilla, VEF, Eccentric Tech, Milira and Rimatomics weapons, and optional CeleTech Arsenal MKIII integration.
- Kept the native initial hit of instantaneous beams, including the GravTech beam repeater and CeleTech prism tower. Improved Rimatomics Marauder targeting and supported Incinerator previews, ignition and terminal effects.
- Added optional VFESecurity searchlights that illuminate and apply Dazzled through openings and detach when the route closes. Optional Damage Indicators render native damage text across visible floors.

## Psycasts and targeting

- Added optional cross-floor targeting and execution for supported Royalty, Vanilla Psycasts Expanded and VEF abilities. Coverage includes direct and area effects, jumps and teleportation, supported placements and contact abilities, sustained and growing effects, eligible beams, chains, projectiles and skyfaller strikes.
- Native range, line of sight, target filters, costs and cooldowns govern the cast. Closing an opening can stop a cast before spending resources. Aim previews follow visible floors, and effects stay on their intended floors.
- Added support for eligible Psycasts² and ExtraHediffs combinations, Better Autocast VPE cast-position choice and reviewed add-on abilities. Repeated and distinct target roles are preserved, including supported extra targets from synergies. Standard Royalty jump packs and compatible Milira flights can cross floors through eligible routes.

## Construction and rendering

- Eligible glass decks and vertical vents work on supported mountain floor pairs. Optional artificial light transfer uses lamps above while natural roofs retain daylight protection.
- Improved projection of supported gas, native terrain meshes, motes and pawn effects through openings, including Flourish weapon swings.
- Added compact weather cover for supported stairs and ladders and an optional indoor weather mask for fully roofed stairs. Improved placement and clipping of projected graphics around openings.
- Open air can optionally reveal terrain, snow and sand from the fogged floor below. Fog is shown by default and concealed objects keep their normal visibility rules.
- Dubs Mint Minimap refreshes on first use and after changing floor. Extended's retired experimental Endless Horizon adapter has been removed. Current Endless Horizon builds have their own AASB2 support.

## Navigation, performance and maps

- Reduced redundant reachability, reservation and path searches for stairs, cross-floor work, hauling, repairs and mixed Skipdoor routes. Reused native choices within the current search and skipped legs that cannot improve the route.
- Improved logical edge handling for wildlife, visitor arrivals and exits, caravan trading and departure, and outdoor colony districts. Traders and carriers stop following members who already left. RimMarket recognizes reachable logical edges when checking for trapped pawns.
- Native destructive path searches can use suitable stairs. Improved selected-floor generation and landing checks. Geological Landforms rock generation restores the original map state after a failed generation step, and invalid scatter results are rejected under the affected ReGrowth and Lumen Stones combination.

## Settings and saves

- Grouped settings for graphics, combat, psycasts, integrations, diagnostics and maintenance. Optional integrations check active dependencies and supported game methods. Saved choices, including explicit opt-outs, are retained.
- Added compatibility reports and tools to inspect and prepare a separate save copy for removing supported Extended content, including cancelling eligible empty blueprints and clearing inactive Magic Storage links where safe. Existing save migration and recovery are preserved. Removed temporary navigation timing and incident-test controls.

## Partial and experimental compatibility

- CeleTech Arsenal MKIII support is partial. Automatic and manual turret targeting and the HPJ-L01M particle lance passed acceptance. HPJ-EM430 CIWS, A/EMAC30 and A/QS-SG remain limited. See the [weapon limitations](KNOWN-WEAPON-LIMITATIONS.md).
- Psycast coverage is ability-specific. Unsupported sustained effects such as Frost Ray stay local. Advanced homing, artillery modes, vehicle weapons and other specialist attacks have limited or unverified coverage.
- Glass views and vertical VFE Factory ports retain their experimental status in the settings.
- The optional lower-floor terrain preview and indoor stair weather mask depend on the map and active rendering mods for their appearance.
