# AwayMode

A one-click "I'm leaving / I'm back" routine for my Windows desktop. It keeps the PC reachable for remote work (Claude Remote Control) while cutting as much heat and noise as possible, then puts everything back when I return.

## Use it

| How | Leave | Leave, keep all apps open | Back |
|---|---|---|---|
| Desktop / Start menu | **Away** | **Away Light** | **Back** |
| Claude (incl. from my phone via Remote Control) | "I'm leaving" | "leaving, keep everything open" | "I'm back" |
| Command line | `AwayMode.exe leave` | `AwayMode.exe leave light` | `AwayMode.exe back` |

Also available: `AwayMode.exe status`, `AwayMode.exe leave --dry-run` (shows what would happen), and `AwayMode.exe input-test 30` (logs which physical devices send input for 30 s).

**Back also happens automatically**, like waking from sleep. A physical key press, mouse click or scroll, a deliberate mouse move, or unlocking Windows all trigger it. Input sent by Claude, remote desktop or dictation tools is ignored. There's an 8 s grace period after leaving.

## What Away does (Back undoes all of it)

1. **Power plan:** switches to the "Away (auto)" plan, which is Balanced with turbo off (CPU max 99%), displays off after 60 s and sleep disabled. Back re-activates the previous plan (High performance).
2. **Headset** (Arctis Nova Pro Wireless): sets auto-off to 1 minute, the shortest the device supports. Back sets it to never. Software can't power the headset on or off, so use its button. If it's off when you come back, AwayMode re-applies "never" once it reconnects.
3. **Apps** (Away only, not Away Light): closes the `CloseApps` list: Steam, Epic, EA, Lunar Client, Discord, NVIDIA Broadcast, NZXT CAM, Logitech G HUB and Armoury Crate. Back reopens the ones that were running.
4. **Throttling:** applies Windows Efficiency mode and below-normal priority to other background apps (Chrome, ChatGPT, Notion and so on). It never touches Claude and everything it runs, Codex, RStudio, PyCharm, terminals, Python/R/node, SteelSeries GG, Handy, Wispr Flow or Windows components.
5. **Displays:** detaches all but one display from Windows and saves the layout and window positions. With 3 displays attached, the RTX 4090's memory clock never idles (about 49 W); with 1 it drops to about 6 W. Back re-attaches all displays and returns every window to its place.
6. **Keep-awake:** keeps the PC awake for remote access and puts the remaining monitor in standby.

## Install / update

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

This fetches a pinned [HeadsetControl](https://github.com/Sapd/HeadsetControl) release (checked against its SHA-256 hash), builds `AwayMode.exe` with the C# compiler built into Windows, creates the Desktop, Start menu and Startup shortcuts, and installs the Claude skill to `~/.claude/skills/away-mode`. No admin rights are needed. Re-run it after changing the source or the skill.

## Layout

| Path | What |
|---|---|
| `src/AwayMode.cs` | The whole program |
| `config.json` | Settings and app lists. Edits take effect next run; no rebuild needed |
| `skill/away-mode/SKILL.md` | Claude Code skill (copied into `~/.claude/skills` by the installer) |
| `build.cmd` | Compiles `src/AwayMode.cs` to `AwayMode.exe` |
| `install.ps1` | Build, dependencies, shortcuts and skill |

These are created at runtime and git-ignored: `AwayMode.exe`, `bin/headsetcontrol.exe`, `state.json` (only while away), `layout.bin` (only while displays are detached) and `away.log`.

## Limits worth knowing

- **Monitors:** they can't be truly powered off from software. None of these Samsungs answer DDC/CI, and standby is only about 0.5 W each anyway; the real saving is the GPU (item 5).
- **Sleep:** sleep would save the most heat but would end remote access. The PC is on dorm Wi-Fi with no control of the router, so it can't be woken over the network.
- **Display layout:** if it doesn't come back (for example after a reboot while away), press **Win+P → Extend**.

## Uninstall

Run Back. Delete the shortcuts (Desktop, Start menu\AwayMode, Startup\AwayMode resume), `~/.claude/skills/away-mode` and this folder. Then run `powercfg /delete 4a7a7a00-a11a-4c0d-9e00-a3a7f0e1b001`.
