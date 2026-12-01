# Retainer Repricer

Fully automated Dalamud plugin for Final Fantasy XIV that reprices and lists new items on the marketboard.

---

## Overview

Retainer Repricer handles the tedious work of repricing your retainer sales at the market. It works through each enabled retainer, opens the sell menus, checks current market prices, and lists or reprices items based on your settings. Just stand at a summoning bell, open your retainer list, and hit start—the plugin handles the rest.

---

## Key Features

- Automatically visits every enabled retainer and handles repricing or listing new items.
- Checks live in-game market listings when repricing, with a configurable undercut amount. Universalis can provide price protection, empty-board fallback pricing, and Smart Sort data.
- Smart Sort keeps your Sell List organized by prioritizing items that sell fast and for good prices—you can trigger it manually or let it run on a schedule.
- Maintain separate Sell Lists per character, with optional per-retainer listing caps.
- Use shared Item Blocklists to exclude inventory items from Auto-List across selected characters.
- Create Vendor Item Lists with per-item market-value thresholds, preview eligible inventory, and optionally sell candidates after applying a list.
- Queue eligible inventory stacks with **Quick Vendor** for a temporary, character-specific vendor run.
- Settings apply instantly—no need to reload or restart anything.
- Right-click inventory items to add them to your Sell List, use **Quick List**, or add/remove them from the **Quick Vendor** queue.
- Optionally randomize character, retainer, and world names shown in plugin UI. Aliases last until reload; logs and game UI are unchanged.
- Checks that each game menu is ready before acting, keeping everything running smoothly.
- Built-in log viewer (`/repricer logs`) shows runtime messages for troubleshooting.

---

## Requirements & Setup

- Final Fantasy XIV running through XIVLauncher with Dalamud installed.
- Stand at a summoning bell and open your Retainer List before starting.
- Your retainers must already be unlocked and have available sell slots.
- Optional: enable Universalis in Settings for better pricing decisions and smart sorting.

---

## MB Sell List

The items you want the plugin to list live here.

![MB Sell List with per-retainer listing controls](docs/screenshots/mb_sell_list.png)

- Use the search box to find items by name or ID.
- Sell Lists are configured per character; choose the destination character in the list controls.
- Clear list requires clicking twice so you don't accidentally wipe everything.
- Each row shows priority, item name, how many you need in inventory before listing, and a remove button.
- When Smart Sort is active, priority numbers are just for reference—the plugin reorders them automatically.
- The Smart Sort button reorder your list based on how fast items sell and their average price. If it's disabled, check that Universalis is enabled in Settings.
- With per-retainer caps enabled in Settings, each Sell List item can have different listing limits per retainer, and you can set how many of an item to list in a single transaction.

---

## Characters

![Character selector and retainer settings](docs/screenshots/characters.png)

- Shows all characters registered with AutoRetainer, including offline characters, and their configured retainers.
- Enable **Process after AutoRetainer** to let Retainer Repricer run after AutoRetainer finishes the last available retainer.
- Expand the character row to configure its retainers.
- Each retainer has three checkboxes:
  - **Enabled** – Whether the plugin touches this retainer at all.
  - **Allow reprice** – Whether to reprice existing listings.
  - **Allow sell** – Whether to list new items from your Sell List.
- Hold Ctrl while clicking a trash button to remove an entry. Right-click the button to blacklist it instead.
- Blacklisted characters and retainers are never rediscovered or processed, including manual runs.
- The **Blacklisted** section at the bottom of the tab restores entries with Ctrl-click.
- Your choices save right away.

---

## Item Blocklists

![Item Blocklists tab](docs/screenshots/item_blocklist.png)

- Create shared blocklists and assign them to characters to keep chosen items out of Auto-List.
- Add or remove entries from inventory, search the item catalog, or manage blocks from the inventory context menu.
- Blocklists only affect automatic listing; they do not remove items from your Sell List.

---

## Vendor Item Lists

![Vendor Item List tab and Quick Vendor queue](docs/screenshots/vendor_item_list.png)

- Create reusable item lists and assign them to characters.
- Set a maximum market-value threshold for each item; eligible whole stacks are considered for vendor sale when their market value is at or below the threshold.
- Refreshing a preview does not sell items. Applying a list may sell eligible items when **Automatically sell candidates after applying a list** is enabled.
- Vendor sales are irreversible. Review the preview and protections before enabling automatic sales.
- **Quick Vendor** is a separate temporary queue: add eligible inventory stacks from the inventory context menu, then review or remove queued entries in the Vendor Item List tab.

---

## Settings

- **Plugin enabled** – Master toggle to enable or disable all automation, overlay, and context menu features.
- **Show tooltips** – Turns on helpful tooltips when hovering over settings controls.
- **Randomize character, retainer, and world names** – Replaces names in Retainer Repricer's UI with session-only aliases. The aliases remain stable until plugin reload; saved names, logs, diagnostics, automation, and game UI are not changed.
- **Close RetainerList on finish** – Automatically closes the Retainer List when a run completes.
- **Overlay** – Toggle the overlay that appears near bell menus (Start, Stop, Config buttons).
- **Quick add modifier key** – Lets you hold a configured modifier while right-clicking an inventory item to add it directly to the Sell List.
- **Universalis options** – Enable or disable price floor, Smart Sort, and fallback pricing when the board is empty.
- **Advanced** – Flip on this toggle to see more options if you need them.
- **AutoRetainer handoff timeout** – Maximum time allowed to return to RetainerList before AutoRetainer is released.

---

## Advanced

These are fine-tuning options for users who want more control:

- Move the overlay around more precisely.
- Adjust how quickly the plugin clicks through menus.
- Tweak how Smart Sort calculates priority between sales speed and average price.
- Reset everything back to defaults if things feel off.

---

## Inventory Context Menu

When the plugin is on, right-clicking items in your inventory gives you extra options:

![Inventory context menu with Add to Sell List and Quick Vendor actions](docs/screenshots/context_menu.png)

- Add to Sell List – choose how many you need before listing and optionally set a priority.
- Quick List – list an eligible inventory stack with one action.
- Quick Vendor – add or remove an eligible stack from the temporary vendor queue.
- Hold your configured modifier while right-clicking to add an item directly without selecting the menu entry.
- Quick add supports either-side and left/right-specific variants for `Shift`, `Ctrl`, and `Alt`.
- Items you can't sell (like items bound to your character) show as "Not Sellable."
- Items already in your list show a remove option instead.
- If Smart Sort is enabled, adding a new item can automatically reorganize your list.

---

## How It Works

1. Open the Retainer List at a summoning bell, then hit Start on the overlay or use the chat command.
2. The plugin figures out which retainers you've enabled.
3. For each retainer:
   - Opens the player's inventory and sell list, then reprices any existing listings based on current market data.
   - Checks your Sell List and lists any new items if you have enough in your inventory.
   - Confirms each price change through the game dialogs.
4. Closes all the menus and moves to the next retainer.
5. When done, cleans up and goes back to idle, leaving the Retainer List open or closed based on your preference.
6. Tells you what happened through chat messages.

When AutoRetainer is processing retainers, Retainer Repricer can register for AutoRetainer's retainer post-process callback. After the final available retainer, it returns the UI to RetainerList, runs the configured character's repricing workflow, and releases AutoRetainer to continue its normal close or logout behavior.

---

## Commands

- `/repricer` or `/rr` — show help or prefix a command.
- `/repricer start` — start the automation. Runs both repricing and listing by default.
- `/repricer start price` — only reprice existing listings.
- `/repricer start sell` — only list new items from your Sell List.
- `/repricer stop` — stop and close any open menus.
- `/repricer config` or `/repricer c` — open the settings window.
- `/repricer logs` or `/repricer log` — open the in-game log viewer.
The overlay near the retainer list has the same Start, Stop, and Config buttons.

---

## Safety & Limitations

- Works only inside the game through Dalamud—no external automation.
- Handles high quality and normal quality items completely separately to avoid mistakes.
- Other plugins that mess with the same menus might conflict—finish one before starting another.
- Keep the timing settings as-is unless you know what you're doing; changing them can cause the plugin to act too fast for the game to handle.

---

## Troubleshooting

- **Start button does nothing** – Make sure the plugin is enabled in Settings and you have at least one retainer checked in the Characters tab.
- **Stops partway through** – Open `/repricer logs` and use **Copy Visible** to check the plugin log; messages starting with `[RR]` explain what went wrong (usually a menu didn't open in time or something blocked it).
- **Smart Sort button is grayed out** – Universalis or Smart Sort might be turned off in Settings, or a sort is already running.
- **Prices seem wrong** – Make sure Universalis is enabled in Settings and reachable; otherwise the plugin uses whatever price is currently listed on the marketboard.
- **Items not listing** – Check that you actually have enough of the item in your inventory (your min-count setting), that it's the right quality (HQ vs NQ), and that it is not currently market prohibited or spiritbond-bound.
- **Overlay isn't showing** – Make sure the plugin is enabled and the Retainer List is open.

---

## License

Retainer Repricer is distributed under the AGPL-3.0-or-later license. See `LICENSE.md` for full terms.
