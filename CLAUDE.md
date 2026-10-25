# AwayMode — notes for working on it

- Single C# 5 file (`src/AwayMode.cs`) compiled by .NET Framework's `csc` via `build.cmd`. No C# 6+ syntax (no `$""`, `?.`, `nameof`).
- This folder is also the live install: the shortcuts run `AwayMode.exe` from here, and it reads `config.json` / writes `state.json`, `away.log`, `layout.bin` next to itself. Run `AwayMode.exe status` before rebuilding; don't rebuild while away.
- Testing: prefer `leave --dry-run` and `leave light` (closes nothing). Don't run full `leave` while the user is at the desk: it closes NVIDIA Broadcast, which can cut their headset mic. Always finish a test with `back`. If the user moves the mouse during a test, Back runs automatically; `away.log` says what triggered it.
- Don't run copies of the exe from paths over ~200 chars (e.g. the Claude scratchpad); .NET Framework mangles args there. Use `%TEMP%\something`.
- Pipe output (`& .\AwayMode.exe status | Out-String`) to see it; it's a GUI-subsystem exe.
- Hardware facts: headset is Arctis Nova Pro Wireless (1038:12E0); HeadsetControl only supports auto-off steps 0/1/5/10/15/30/60 min, no power on/off. Monitors: 2x Samsung U28E (HDMI, 60 Hz) + Odyssey G8 (DP, 240 Hz), no DDC/CI.
- After changing `skill/away-mode/SKILL.md` or the source, re-run `install.ps1`.
