SpireStyleRecorder v2.3.0 - Run & Style Analytics for Slay the Spire 2
Author: BuxiangYaojing | Target Game Version: v0.115.0 | License: MIT
========================================================================

1. INSTALLATION (30 seconds)
----------------------------
1. Open your Slay the Spire 2 game folder (Steam -> Right-click game -> Manage -> Browse local files).
2. Locate the `mods` folder inside the game root (create a folder named `mods` if it does not exist).
3. Extract the `SpireStyleRecorder` folder from this archive into `<GameDir>\mods\`:
   Expected path: `<GameDir>\mods\SpireStyleRecorder\SpireStyleRecorder.dll`
4. Launch the game, enable `SpireStyleRecorder` under Settings -> Mods, and restart the game.

2. HOTKEYS & FEATURES
---------------------
- Toggle Analytics Center: Press `F7`, or click "◆ Run & Style Analytics" on the Main Menu / "◆ Stats" on the in-run Top Bar.
- Toggle Status Badge: Press `F12`.
- Move Status Badge: Left-click and drag anywhere on screen (position is saved automatically).
- Auto EN/ZH Bilingual UI: Automatically matches your game language (English / Simplified Chinese). Click the `⚙` settings icon in the overlay header at any time to switch languages, toggle telemetry, or refresh.
- Five Analytics Tabs (Frosted-Glass Bento UI + Smooth GPU Chart Animations):
  1. This Run (Who Carried): Team & Top-5 damage pie charts, crisp enlarged card portraits, combat output/taken dual line chart, block, healing, kills, block broken, co-op awards, and per-card deck damage.
  2. Overview: 10-run rolling win rate line chart, last-30 floor trend line, character share pie & outcome donut, character icons, ascension win rate curve (A0 -> An), and co-op teammate leaderboard.
  3. Card Picks: Pick/skip donut, splits Class Cards vs. Other Cards (Colorless / Cross-Class / Event / Special), crisp 64x48 card portraits with 224x168 HD hover preview, tiered gradient bars, Fool beta-art & automatic offline mod .pck portrait/icon indexing.
  4. Playstyle: 3+2 Bento layout with independent character filter, campfire/shop donuts, combat mix & map pathing pies with vector room icons, and Top-8 damage cards with portraits.
  5. History: Merges native `.run` history with live mod-recorded runs; character icons and independent filters for Vanilla Only / Include Modded, Solo / Co-op, Outcome, and Character.

3. CO-OP SAFETY & COMPATIBILITY
-------------------------------
- Declared read-only / cosmetic (`affects_gameplay: false`): never alters RNG, cards, combat math, or multiplayer sync.
- Teammates and hosts do NOT need to install this mod for you to track full-party combat stats.
- Supports S/L resume (continues run seed, human step count, and combat stats while rolling back aborted mid-combat saves).
- Automatically yields cleanly if `SpireAdvisor` is enabled simultaneously to avoid duplicate Harmony patches.

4. PRIVACY & OPTIONAL TELEMETRY (OFF BY DEFAULT)
------------------------------------------------
- First launch shows an opt-in dialog (OFF by default). You can toggle Telemetry ON/OFF anytime from the `⚙` settings menu in the overlay header.
- When enabled, uploads a small (~5-15 KB) compressed anonymous run & card-pick summary after finished vanilla runs. Never collects usernames, Steam IDs, friend lists, or local paths.
- Local config & runs directory: `%LOCALAPPDATA%\SpireStyle\` (mod updates never overwrite your settings or badge position).
