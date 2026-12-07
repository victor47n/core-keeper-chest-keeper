# Changelog

## 1.2 - 2026-12-07 (Core Keeper 1.3.1) - first public release as Chest Keeper
- Renamed from Crafting Range to Chest Keeper. Config folder: `mods/ChestKeeper/`.
- Crafting stations look at every chest in range and use chests holding materials for their recipes first, then the closest others. A chest with the missing material is no longer skipped just because 20 (or 50) closer chests filled the list.
- Default chest limit for crafting raised to 100.
- While a crafting station's menu is open, a small gem (like the map markers) marks each chest it uses: gold = holds materials for this station, blue-gray = in range.
- Menus recompute the chest list at most twice a second instead of every frame.
- Settings in the game: Options > Interface > Chest Keeper.

## 1.1 (not released)
- In-game options menu.
- Quick stack (Q) chest limit raised to 200: with 50, a big storage room filled the list with the closest chests and farther ones were never reached.
- Fixed: settings were ignored (one file per setting now).

## 1.0 (not released)
- Crafting stations use chests up to 25 tiles away (game: 10) and up to 50 chests (game: 20).
- Quick stack (Q) reaches chests up to 25 tiles away, with the game's own flying-item animation.
