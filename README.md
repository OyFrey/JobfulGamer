# JobfulGamer

A wall between you and the games you can't stop playing. Pick an app, give it a daily limit, and when the time is up JobfulGamer closes it and won't let it open again until the morning reset.

Made by a gamer who needed it. JobfulGamer is not unbreakable: someone with admin rights who works at it can still get rid of it. The point is friction that lasts longer than the urge.

## What it does

- **Any app, its own limit.** Pick a game from the apps that are open, or find its `.exe`. Each app gets its own daily limit.
- **Closes the app at the limit**, then stops Windows from opening it again until the reset. If an app refuses to close, its internet is cut.
- **Warnings** at 30, 10, 5 and 1 minutes left, shown on every screen and read out loud.
- **Lower a limit right away, raise it only from tomorrow,** so it can't be talked up in the moment.
- **Changing the PC clock doesn't help.** Time comes from the internet.
- **Catches renamed copies.** It can match any program in the game's own folder.
- **Repairs itself.** If a forced uninstaller deletes its service, files or settings, it puts them back. The normal removal always works.

## Tokens

- **+1 token** for each day the wall didn't have to stop you, and **+5** for every 7-day streak.
- **5 tokens:** +15 minutes of one app, once a day.
- **50 tokens:** take an app off the wall in 24 hours. Without the tokens it takes 72 hours. The limit still counts during the wait.
- **Removing JobfulGamer** from the PC takes 72 hours and can be cancelled.

Tokens can only be earned. They are never sold.

## Install

Download `JobfulGamer.exe`, double-click it and press **Install**. Windows asks for permission once. Running a newer copy the same way updates it and keeps your games, limits, play time and tokens.

To remove it, use **Installed apps** in Windows Settings, or the link in the JobfulGamer window. It removes itself after a 72-hour wait, which you can cancel.

## Build

Needs Windows 10 or 11. The C# compiler comes with Windows (.NET Framework 4), so nothing else needs installing.

```
build.cmd                                  builds bin\JobfulGamer.exe
powershell -File assets\make-icon.ps1      redraws assets\JobfulGamer.ico (only when the icon changes)
```

The website is `docs/index.html`, ready for GitHub Pages.

## Licence

GPL-3.0. See [LICENSE](LICENSE).

## How it's built

One program, `JobfulGamer.exe`, that runs in several roles:

| Role | Started by | Does |
|---|---|---|
| Service (`JobfulGamer`) | Windows, at boot | Counts time, closes apps, keeps tokens. It is the only part that decides anything. |
| Tray icon (`--tray`) | Sign-in | Shows time left and opens the window. |
| Window (`--window`) | You | Sends requests to the service through the named pipe `\\.\pipe\JobfulGamer`. |
| Guard task (`JobfulGamerGuard`, `--guard`) | Every minute | Brings the service back if it was stopped, disabled or deleted. |
| Setup (no arguments, before installing) | You | The setup window. It runs `--install` as administrator, which also moves over an older GameWall install. |

The data lives in `C:\Program Files\JobfulGamer`: `config.txt`, `played.txt`, `state.txt` and `log.txt`. Copies are also kept in the registry, and the strictest copy of the play time and tokens counts.

### Self-repair

Every 30 seconds the service checks its own installation (`src/Repair.cs`) and puts back what is missing: the program file, the settings and saved data, its entry in Windows' app list, the tray icon's startup entry and the guard task. It also takes its own files, and only those, out of Windows' list of files to delete at the next restart. If the service itself was deleted, it saves everything and a helper creates it again. Each repair is written to `log.txt` and shown on screen.

It hides nothing, and it never works against the 72-hour removal, which removes all of the above.

### Testing without installing

```
set JOBFULGAMER_QUIET=1
bin\JobfulGamer.exe --console C:\some\test\folder          (the wall, on pipe JobfulGamer-test)
bin\JobfulGamer.exe --ask JobfulGamer-test status
bin\JobfulGamer.exe --window JobfulGamer-test
```

### Testing the self-repair

This installs a second copy called `JobfulGamerTest`, attacks it the way forced uninstallers do, checks that it comes back, then removes it. An installed JobfulGamer is left alone. Run it as administrator:

```
build.cmd test
powershell -ExecutionPolicy Bypass -File test\self-repair.ps1
```
