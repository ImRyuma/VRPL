# VRPL: notes for Claude Code

VR Performance Logger records PC VR sessions (SteamVR, the streamer, the headset, VRChat). C# on .NET Framework 4.8,
built with the csc that ships with Windows. Everything committed here is in English.

## Commands

```
powershell -ExecutionPolicy Bypass -File build.ps1           # bin\VRPerformanceLogger.exe
bin\VRPerformanceLogger.exe --selftest                        # exit code = failed checks
powershell -ExecutionPolicy Bypass -File tools\package.ps1   # dist\: installer + portable zip, with SHA-256
```

Test runs next to an installed logger need their own data folder (`--data <dir>`); `--shot <png>` saves a picture of
the window. A running logger locks `bin\VRPerformanceLogger.exe`: rename it before rebuilding.

## Rules

- **NewLink bundles VRPL.** NewLink pins a VRPL release in its `tools/vrpl.json` (version + SHA-256 of the portable
  zip) and its build puts it in `logger\`. To ship a change to NewLink users: bump `Core.Version`, run
  `tools\package.ps1`, publish a GitHub release `v<version>` with both files, then open a NewLink pull request that
  bumps `tools/vrpl.json`. README: "Bundling with NewLink".
- **Shared formats.** NewLink writes `driver-live.json`, `live\newlink-headset.json` and `settings.ini`, read by
  `src/Streamers/NewLink*.cs`. Change them in both repositories together and keep reading the previous format.
- **Same program everywhere.** Keep the exe name, the data folder and the named events (`Local\VRPerformanceLogger.*`):
  NewLink and older installers use them.
- **Columns.** Never rename or reorder existing `metrics.csv` / `sessions.csv` columns; add new ones at the end.
- **No vendor code.** Streamer sources only read logs, settings files and local APIs the streamer offers; never ship
  or load a streamer's binaries.
- **Privacy.** No serials, IPs, PC names, MAC addresses or tokens in the repository or in samples.
- **Texts.** Window, tray and viewer texts live in `locales/*.json` (en, fr, de, es, it, pt-BR, ru, ja, ko, zh-CN: the languages NewLink has); add a key to all ten.
