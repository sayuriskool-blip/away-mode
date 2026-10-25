---
name: away-mode
description: Run the user's AwayMode PC automation. Use when the user says they are leaving / heading out / going to class / going to sleep / "away mode" (run leave), says they are back / returning / "back mode" (run back), or asks whether the PC is in away mode (run status). Light or "keep everything open" means leave light.
---

# AwayMode

A prebuilt local program does all the work. Do not inspect or close apps yourself, do not research, and do not modify its files unless the user asks to change its behavior.

Run exactly one command with the PowerShell tool and pipe it to `Out-String` so the output is captured:

| User intent | Command |
|---|---|
| Leaving (default) | `& 'C:\Users\PC\AwayMode\AwayMode.exe' leave \| Out-String` |
| Leaving, keep all apps open ("light") | `& 'C:\Users\PC\AwayMode\AwayMode.exe' leave light \| Out-String` |
| Back / returning | `& 'C:\Users\PC\AwayMode\AwayMode.exe' back \| Out-String` |
| Status | `& 'C:\Users\PC\AwayMode\AwayMode.exe' status \| Out-String` |
| Preview without changing anything | `& 'C:\Users\PC\AwayMode\AwayMode.exe' leave --dry-run \| Out-String` |

Then reply in one or two short sentences summarizing the printed result (for example which apps were closed, or anything that failed). Nothing else is needed.

Notes for answering questions:
- Behavior is configured in `C:\Users\PC\AwayMode\config.json`; history is in `C:\Users\PC\AwayMode\away.log`; details in `C:\Users\PC\AwayMode\README.txt`.
- Away keeps the PC awake for Remote Control; physical keyboard/mouse input or unlocking runs Back automatically. Input injected by Claude or remote desktop does not.
- While away only one display is attached (saves ~40 W of GPU power); Back restores the layout and window positions, which takes about 7 seconds.
- The headset cannot be powered on or off by software; Away sets its auto-off to 1 minute and Back sets it to never.
