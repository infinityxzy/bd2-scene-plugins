# BD2 Scene Plugins

Two small BepInEx 5 plugins for **Brown Dust 2** that let you browse and switch scene content **without restarting the game**.

| Plugin | What it does |
|---|---|
| **Variant Switcher** | Cycle through animations of the same skeleton: dating stages, standing-art variants, lobby cutscene variations |
| **Mod Switcher** | When several mods replace the same asset, switch which one is active at runtime |

They are independent — install only the one you need.

> Chinese documentation: [README.md](README.md)

---

## Install

The archive contains **only the two plugin DLLs** — it does not include or overwrite BepInEx, BrownDustX, or anything else.

Extract the `BepInEx` folder into your game root, so that you end up with:

```
<game>\BepInEx\plugins\BDXVariantProbe\BDXVariantProbe.dll
<game>\BepInEx\plugins\BDXModSwap\BDXModSwap.dll
```

No configuration needed. Requires **BepInEx 5 (x64)** and **BrownDustX**.


---

# 1. Variant Switcher

## Controls

| Key | Action |
|---|---|
| `Ctrl + ←` | Previous animation / variant |
| `Ctrl + →` | Next animation / variant |
| `Ctrl + ↑` | Previous stage (dating scenes only) |
| `Ctrl + ↓` | Next stage (dating scenes only) |
| `Ctrl + Space` | Pause / resume playback |
| `Ctrl + 1~5` | Speed up, digit is the multiplier (1x to 5x) |
| `Shift + 1~5` | Slow down, digit is the divisor (1/1 to 1/5) |
| `Ctrl + Tab` | Dump every spine and animation name in the scene to the log |
| Left mouse click | Hand control back to the game immediately |

A toast appears near the bottom of the screen for ~1.2 s:

```
mix2_3_1  (once)   [9/52  stage 2]
```

`animation name` / `loop|once` / `index in group` / `group`.

## Standing art (no stages)

Standing illustrations usually contain idle / click / expression animations and have no stage concept:

1. Open the illustration
2. Press `Ctrl + →` repeatedly to walk through every animation in name order
3. `Ctrl + ←` to go back

The toast shows a global index such as `[3/24  all]`.

## Dating scenes (staged)

Dating scenes are organised in stages. Each stage has an idle, several story actions and a transition, grouped like this:

```
idle1_…       stage 1 idle (first)
mix1_1_1      stage 1 actions
mix1_1_2
…
motion_1_…    stage 1 transition (last)
```

- `Ctrl + →` walks **within the current stage**: `idle1` → `mix1_1_1` → … → `motion` → back to `idle1`
- `Ctrl + ↓` jumps to the **first entry of the next stage** (usually `idle2`)
- `Ctrl + ↑` jumps back to the previous stage

Stages are only detected when the skeleton contains numbered actions such as `mix1`, `mix2`. Otherwise `Ctrl + ↑/↓` reports `Not a dating scene`.
>
> When the game switches scenes by itself, static layers from the previous scene (pure-digit animations such as `00`) can stay on screen. The plugin detects that change and clears the leftovers; the log shows `cleanup <previous> -> <current>`.

## Lobby

Lobby cutscenes that share one skeleton can be switched with `Ctrl + ←/→`.

**The lobby choice is remembered** in `BepInEx\BDXVariantProbe.state.txt` and re-applied the next time the same wallpaper loads. Dating and standing-art switches are not saved. Delete the file to reset.

## Troubleshooting

Press `Ctrl + Tab`, then check `BepInEx\LogOutput.log` — it lists every spine in the scene, its path, all animation names, and which one the plugin picked.

The rolling log `BepInEx\BDXVariantProbe.log` keeps the last 10 switch records.

---

# 2. Mod Switcher

> Designed to be used together with **[BD2Mod Manager](https://github.com/ZedDing6/BD2ModManager)**.
> The manager is for inspecting conflicts and enabling/disabling mods; this plugin swaps the active mod **while the game is running**. Any mod the manager reports as a duplicate/conflict is exactly what you can cycle here.

## Requirements

- Enabled mods in `BepInEx\plugins\BrownDustX\mods\`
- Disabled mods in `BepInEx\plugins\BrownDustX\mods_disabled\`
- Mods are matched by **`.modfile` name** (same rule BrownDustX uses), so a mod whose asset files are named differently from its modfile still groups correctly

## Controls

| Key | Action |
|---|---|
| `Ctrl + Shift + ↓` | Switch to the next mod for the current asset |
| `Ctrl + Shift + ↑` | Switch to the previous mod |
| `Ctrl + Shift + Tab` | Dump the candidate list and the full conflict list to the log |

Toast example:

```
char061392  ->  Dalvi_Dream_Standing   (1/2)
```

`asset name` → `active folder` / `index (of total)`.

## Workflow

1. Stop on the content you want to inspect (standing art, cutscene, dating, lobby)
2. Press `Ctrl + Shift + ↓`
3. The plugin will:
   - collect every mod that provides the same asset
   - move the currently enabled one to `mods_disabled`, move the chosen one to `mods`
   - clear BrownDustX internal caches, re-register the folder, rebuild the skeleton data (best-effort hot reload)
   - remember the choice
4. Check the toast to confirm which folder is now active

**If the picture does not change immediately**, leave and re-enter the current screen. Hot reload relies on BrownDustX internals and may not always succeed; the folder move and the remembered choice always do.

## State and blocklist

```
BepInEx\BDXModSwap.state.txt        asset <TAB> chosen folder
BepInEx\BDXModSwap.blocklist.txt    one folder name per line, never auto-switched
BepInEx\BDXModSwap.log              last 10 operations
```

If a mod is paired incorrectly (e.g. the author packed assets under a different asset name), add its folder name to the blocklist and it will never be moved into `mods`.

At startup, the remembered folder is restored only when no mod is active for that asset. If a mod is already enabled there (for example after you install or enable a newer version), the plugin leaves it alone.

## Notes

- Only first-level folders under `mods` / `mods_disabled` are moved; nested subfolders are scanned but the outer folder is the unit
- If several mods for the same asset are enabled at once, switching moves the extras back to `mods_disabled`
- The index is built at startup; mods added afterwards require a game restart

---

## Building

Windows ships `csc.exe`; a game install provides the assemblies. Run `build.cmd`, enter your game root, and the DLLs are written to `dist\`.

## Disclaimer

- Contains no game assets, character art, or mod content
- It moves files in your mod folders — back up `mods` first. Use at your own risk
- Follow the game's terms of service and your local laws

## License

MIT
