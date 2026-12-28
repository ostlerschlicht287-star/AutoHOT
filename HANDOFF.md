# AutoExile Handoff — 2026-12-27 14:38

## Current State (Live & Verified)
- **Build:** `Release` (`0` errors, `0` warnings, `38.7s`), deployed `2026-12-27 14:35:44` (`AutoExile.dll` `1,848,832` bytes).
- **Live Status:** `PathOfExile` + `Loader.exe` (PID `8732`) actively farming `Dunes`, `http://localhost:9876/`, `0` new errors in `Error20261227.log` since `14:35`.
- **Golden Backup:** `C:\Users\user\Desktop\ExileApi-Compiled-330.11\Backups\AutoExile\golden_20261227_0330\`

## 1-Hour Run Results (13:36 -> 14:32, previous build)
- **6 maps completed**, **113 items looted**, **1,152 Chaos** (~6+ div), **0 `AutoExile` errors**.
- **`FastLoot`:** `57/57` samples `engine=PostMessage postMsg=70 restore=0 fallback=False bgNav=True | MouseYield=0x(0,0s)`.
- **Mirage (`Wishes`):** **Verified 100% end-to-end** (`Wish for Foreknowledge` -> `ConfirmWish` -> `WaitForPortal` -> `DjinnPortal` -> `SekhemaPortal` -> `Complete`).
- **Faustus:** Verified live earlier (`Chaos Orb -> Orb of Alchemy 4 -> 24`, 2 debounced claims, zero popup, zero `OpenStash` timeout, `Orb of Scouring` protected).

## Active Bug Caught & Fixed (14:32 -> 14:37)
- **Symptom:** Stuck for **19 minutes** (`14:15 -> 14:34`) at `(1036, 793)` attacking a 5-monster pack (`Attacks=659 -> 6501`, `0` deaths, `0` progress).
- **Root Cause:**
  1. `WaveTick.cs` unkillable watchdog only checked `Unique` bosses or `NearbyMonsterCount <= 1` — ignored multi-mob packs.
  2. `CombatSystem.cs` `UpdateAttackConnectivity` reset `_attackConnectivityStart` on ANY HP change (`Math.Abs`, including upward regen!) and could not blacklist an entire unreachable pack near an anchor.
- **Fix (deployed `14:35:44`):**
  1. `CombatSystem.cs`: reset connectivity timer only when target HP **drops** (`targetHp < _lastAttackTargetHp - 1f`); added `BlacklistUnreachableNear(gc, center, radius = 45f)`.
  2. `WaveTick.cs`: added **stuck-in-combat pack watchdog** — after **35s** in `<= 28g` with no kill, logs exact target diagnostics (`name/id/rarity/dist/hp/path`), blacklists the pack (`45g`), and moves on; after **25s** more stuck, exits map cleanly.
- **Verified live (`14:37:44`):** Bot broke free from `(1036, 793)`, reached `(693, 700)` (`47%` cov, `nearbyMonsters=0`), `0` errors in `Error20261227.log`.

## Minor Watch Items (non-blocking)
- Duplicate `Run #` / `MAP COMPLETE` happened once (`13:43:30` / `13:43:32`, 2s apart) — stat-counter debounce candidate if desired.
- Watch next `[Wave] Combat pack stall` log line if a stuck pack happens again to see exact monster path/name.
- `Augury` sometimes retries `Ctrl+Clicking` Fate 2–3x at `~9 FPS` before closing cleanly.
