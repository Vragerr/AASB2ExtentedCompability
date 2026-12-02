# AASB2 Extended Compatibility 0.31.0

This release updates public 0.22.0 for RimWorld 1.7. It improves automatic cross-floor work and repairs, adds glass deck replacement over existing rooftop floors, and restores older Skipdoor Menu portals on load.

## Changes since 0.22.0

- Pawns can find and carry out cross-floor work, hauling and repairs using MigCorp Skipdoors, AASB2 stairs or mixed routes. Reachability checks stop once a valid route is found, while committed paths retain route ranking and access checks.
- Older Skipdoor Menu portals recover a missing transporter container on load. Existing portal cargo and valid transporter state are preserved.
- Glass decks can replace eligible flooring over constructed AASB2 roofs. Cancelling leaves the floor in place, and removing the deck restores the rooftop.
- Glass projects marble gravel, stone slabs and other lower-floor materials with their native transitions. Snow, colored light and lower-floor objects remain visible where appropriate.
- Vertical vents use a 30–250 tick interval and show the temperatures recorded at the last heat exchange.
- Magic Storage risers can connect across floors, Monolyn manual connections use logical floor distances, and pipe placement and riser recovery have additional guards.
- Added on-demand navigation timings and improved glass and routing diagnostics.

## Tested in game

The owner verified mixed MigCorp and stair routes, cross-floor hauling and repairs, reloading migrated portals, the lower-floor view through glass, and light transfer. Earlier checks covered snow, ventilation, deck replacement, Magic Storage, utility networks and manual Monolyn connections.

Combined Skipdoor Pathing Unlimited play still needs an in-game check. The released reachability shortcut reduces redundant queries in autonomous fixtures. There is no release claim of a fixed TPS gain or a one-millisecond total budget.

## Installation

This release requires Harmony and As Above, So Below 2. For manual installation, extract the game archive into RimWorld's `Mods` directory and retain the `mod` folder name. Back up an existing save first and keep one active copy. The source archive includes build instructions and the repository's existing MIT License.
