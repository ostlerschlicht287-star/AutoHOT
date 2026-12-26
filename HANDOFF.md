# AutoExile HANDOFF (2026-12-26 14:40)

## Build & Profile
- **Build:** `Viper Strike of the Mamba` Pathfinder (`ArcZTRAgain`, PoE 3.30, `Covens`), 3x evasion + `Grace`, `Blood and Sand` (replaced `Petrified Blood`), utility flasks automated in-game (`autoUseUtilityFlasks: false`, slot 1 Life Flask via `Master Surgeon`).
- **Profile:** `Plugins/Temp/AutoExile/Profiles/Mamba_PF_Melee.json` (`minMapTier=14`, `autoBuyMapsWhenEmpty=true`, `minCoverage=0.55`, `strongboxes="Ignore"`, `harvest="Required"` + `enableSacredSpecimen=true`, `redAltars=true`, `augury="Required"`, `wishes="Skip"`, `backgroundMode=false`).
- **Golden Backup:** `Backups/AutoExile/golden_20261226_0245/` (never store backups inside `Plugins/Source/`).
- **Latest Release build:** `0 Error(s), 0 Warning(s)` (`AutoExile.dll`).
- **Live state:** `PathOfExile PID 9344` + `Loader.exe PID 5432` running in `Skeletal Hideout` (`hp=1`, paused cleanly, `http://localhost:9876/api/status`).

## Latest Verified Fixes (since 02:39)
1. **New Mechanics + `Blood and Sand` (`Mamba_PF_Melee.json`, `EldritchAltarMechanic.cs`, `CombatSystem.cs`, `BotCore.cs`):**
   - Enabled `Sacred Specimen` (Harvest Boss), `Red Altars` (with `-250/-200/-120` flask-charge-loss penalties — live-verified rejecting `-200`), and `Augury` (`Required`).
   - Added `_seenMasterSurgeon` in `CombatSystem.cs` so Life Flask slot 1 stays proactive without `Petrified Blood`.
2. **8-Fix Stability Batch (built `0 Error(s)`, live-verified on Run #953 & #956):**
   - `BotInput.cs` + `HarvestMechanic.cs`: `strictCorrection: true` **only** on the 2 Harvest quick-use icon clicks (`<= 3px` stability, `>= 16x16px`, tighter `IsPlayerStationaryForCraft`). Live-verified: `0` accidental tree activations, `Alchemy/Chaos` in `0.30–0.60s`, normal loot clicks restored.
   - `HarvestMechanic.cs`: Capped `HasDormantHarvestMonstersNearChest` waiting to `8.0s`, `Fighting` timeout `120f -> 65f`.
   - `AuguryMechanic.cs`: Require `IsTargetable` when no visible label; boss invocation clicks capped `10 -> 5` (live-verified `6.6–6.7s`).
   - `WaveTick.cs` + `WishesMechanic.cs`: `FailedTargetExpirySeconds 30f -> 300f` + global unreachable-loop watchdog (`>=20` streak or `>=90s` → clean exit); boss stasis wait `18s -> 8s` with `1.5s` hysteresis; auto-dismiss accidental `Wishes` popup when `Skip`.
   - `HideoutFlow.cs`: `120s` pause watchdog if all dump tabs full & `0` maps ready.
   - `WaveFarmMode.cs`: Standard `WaveFarm` abandons map after `2` deaths (was `6`).
   - `LootTracker.cs` + `BotCore.cs`: Per-`AreaHash` entity dedup (`_recordedByAreaHash`, last 4 hashes) — fixed 99% loot duplication on death re-entry (`6/6` and `2/2` unique verified).
3. **Unkillable Boss Watchdog (`WaveTick.cs`, built `0 Error(s)`, pending live trigger):**
   - Tracks single-target `Unique` (or solo `w >= 7`) fight; exits map cleanly if `elapsed >= 45s` OR HP fails to drop `>= 5%` for `22s`.

## Background Input Findings (2026-12-26 14:15–14:38)
- Empirically tested `PostMessage` / `SendMessage` (`WM_ACTIVATEAPP`, `WM_SETFOCUS`, `WM_MOUSEACTIVATE`, `WM_SETCURSOR`, `WM_MOUSEMOVE`, `WM_LBUTTONDOWN/UP`, `WM_KEYDOWN`) on live unfocused PoE 1 (3.30):
  - UI hotkey `I` (Inventory) works in background.
  - **All mouse clicks (UI `X`, ground walk) and gameplay keys (`T`, `W`, `Q`, `R`, `1`) are ignored by PoE when unfocused** (engine reads `GetCursorPos` + `GetForegroundWindow`/`GetAsyncKeyState`).
- **Safe no-VM solution for this PC (2 monitors detected, `i5-4460`, `16 GB RAM`, `GTX 1660 SUPER`):** **ASTER** multiseat (official Windows multiseat software, 14-day trial) assigning Monitor 2 to a separate Windows session for PoE + AutoExile.
- **Note:** `Loader.exe` can freeze area/entity updates after PoE window `Resize` events — restart `Loader.exe` via WMI `Win32_Process.Create` if `/api/status` goes stale.

## Next Steps
1. Optionally install **ASTER** (user action, requires kernel driver + reboot) for true background farming on Monitor 2.
2. Run 3–5 consecutive T16 `Dunes` maps to verify the `22s/45s` unkillable boss watchdog and multi-map `Div/h` stability.
