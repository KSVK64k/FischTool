# Fisch Auto Fisher

A Windows app that fishes for you in the Roblox game Fisch. It casts, shakes, reels, and repeats.

It works from the outside: it reads the screen and sends ordinary mouse and keyboard input. It does not inject anything into Roblox or change the game.

> **Warning:** this is a macro. Roblox or Fisch may take action against accounts that use automation, including bans. Use it at your own risk. It makes no attempt to hide itself.

This is an unofficial fan project. It is not connected to Roblox or the makers of Fisch.

## What it does

- Times each cast to let go in the green zone of the power meter
- Handles shake prompts by clicking them, or by pressing Enter in UI navigation mode
- Follows the fish during the reel
- Shows throws, time, last catch, highest rarity and highest weight for the session
- Has a small "mini mode" panel that stays on top of the game

## What you need

- 64-bit Windows 10. Windows 11 has not been tested.
- Roblox on your main screen. It has been used at 1920x1080 with 100% display scaling; other sizes may not work.
- A rod with the standard white reel bar. It was tuned for the Olympian Godbreaker. Rods and skins with a custom reel design may not work.

## Getting started

1. Download `Fisch Auto Fisher.exe` from this repository's Releases page and put it in its own folder. If there is no release yet, build it yourself (see below).
2. Open it. The app is not signed, so Windows may show a warning first. If you would rather not trust the download, build it from the source.
3. In Roblox, hold your rod and face the water.
4. Press **F6** to start.

| Key | Action |
|---|---|
| F6 | Start or pause |
| F7 | Save a picture of the Roblox window |
| F8 | Stop and close |

Roblox has to stay the active window, and the macro uses your mouse, so you can't do other things on the PC while it runs.

## Shaking

Choose one in the app's settings:

- **Click the buttons** (standard): finds the SHAKE button on screen and clicks it.
- **UI navigation**: presses Enter 4 times a second. Turn on UI navigation in Roblox's settings, then press `\` once in the game so a selection outline shows before you start. The app does not press `\` for you.

## Settings

| Setting | When to change it |
|---|---|
| Let go early by | Raise it if casts go past the green, lower it if they fall short |
| Pause after casting | The line needs longer to land |
| Pause after a catch | The next cast starts too soon |
| Recast if nothing bites for | You want to wait longer or shorter for a bite |
| Steadiness | Raise it if the bar swings past the fish |
| Look ahead | Raise it if the bar lags behind a fast fish |

Settings are saved in `config.json` next to the app. It also holds options the app does not show, such as the screen areas, colours and `BarWidths`. Close the app before editing it.

`BarWidths` lists the reel bar widths to expect, as shares of the reel. For another rod, use 0.30 plus its Control stat. For example, 0.18 Control gives 0.48.

## Known problems

- A reel sometimes does not end, and the app stays on "Reeling". Pausing and starting again may not clear it.
- The first cast after opening the app may be reported as "not in the water" when it is. It corrects itself after a few seconds.
- Some casts take several seconds, or miss the power meter.

When reporting a problem, include the last lines of `fisher-log.txt`. Look through the log and any pictures before sharing them: they can show your Windows username, your Roblox name and other players' chat.

## Building it yourself

No extra tools are needed; it uses the compiler that comes with Windows. In PowerShell, from this folder:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

This creates `Fisch Auto Fisher.exe` in the same folder.

`Start Fisher.bat` runs the same fishing code in a plain command window, without the app. It needs `fisher.ps1`, `Fisher.cs` and `config.json` beside it.

## Files

| File | Purpose |
|---|---|
| `App.cs` | The app window |
| `Fisher.cs` | Casting, shaking and reeling |
| `CatchReader.cs` | Reads catches from the screen |
| `build.ps1` | Builds the app |
| `config.json` | Standard settings |
