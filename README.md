<p align="center"><img src="assets/logo.svg" width="112" alt="VR Performance Logger logo"></p>

# VR Performance Logger (VRPL)

A small Windows app that records PC VR sessions so they can be analysed afterwards: which streaming settings hold
up best, and what happens right before a freeze, a stutter or a crash. It works with the common PC VR streamers
(NewLink, PICO Connect, ALVR, Virtual Desktop, Steam Link) and with wired headsets, and adds SteamVR's own frame timing,
the GPU, CPU, memory, network and VRChat context to every session.

- No administrator rights and no extra software: it is built with the C# compiler that ships with Windows
  (.NET Framework 4.8).
- Nothing to install on the headset. Headset statistics come from the streamer when it reports them, or over adb for
  developers.
- Everything stays on the PC. The session viewer is a local, read-only web page.

<p align="center">
  <img src="docs/window.png" width="520" alt="The VR Performance Logger window: recording state, live frame rate, GPU load, encode time and ping, and the recent sessions with their crashes, freezes and incidents">
</p>

![The session viewer: frame rates, encode time, ping and GPU load over a 48-minute session; the headset frame rate drops while the GPU is at its peak, and the markers above the chart show world changes, a freeze alert, a user mark and a VRChat crash with its suspected avatar](docs/viewer.png)

<sub>Screenshots made with sample data.</sub>

## Use

- [Download the latest release](https://github.com/ImRyuma/VRPL/releases/latest). Install it with
  `VRPerformanceLogger-<version>-setup.exe` (no administrator rights), or unzip the portable zip anywhere and run
  `VRPerformanceLogger.exe`.
- Starting it opens its window. Closing the window keeps the logger running in the notification area, where a dot
  shows its state: grey = waiting for SteamVR, green = recording, orange = an incident was captured in the last
  10 minutes. Click the dot to open the window again; **Quit** (window or tray menu) stops it.
- By default it starts with Windows, hidden in the notification area (`--background`). It does nothing until SteamVR
  runs, so it costs almost nothing in between.
- A session is recorded from the moment `vrserver.exe` (SteamVR) starts until it has been closed for 20 seconds.
  Starting the logger while SteamVR already runs records from that point.
- **Ctrl+Alt+M** (or the tray menu) marks "something went wrong now". A short sound confirms it in the headset.
  Use it right after a freeze, a stutter or a visual glitch: the analysis starts from these marks.
- **Open session viewer** (window or tray menu) opens the viewer in the browser; double-click a session in the window
  to open that one.

### Window

Dark or light like Windows, in NewLink's style, drawn with Windows' own graphics (no browser engine). Closing it frees
it; the logger keeps recording from the notification area.

- **Live**: the state (waiting for SteamVR, or recording with its duration, the streamer, SteamVR's connection, the
  VRChat world and the incidents so far), **Mark an issue**, the live frame rate, GPU load, encode time
  and ping, the last freeze alert with its cause, and the recent sessions (from `sessions.csv`) with what matters most
  in each: crashes, freeze alerts, incidents, or none. Double-click a session to open it in the viewer.
- The side bar also opens the viewer and the session folder, and quits the logger.
- **Settings**, applied at once without cutting the session: streaming program (automatic or a fixed one), collected
  data (essential, standard, full, or a custom list ticked one by one or by category), measure interval (`sample_sec`), language (Windows' language or English, French, German, Spanish, Italian, Brazilian
  Portuguese, Russian, Japanese, Korean, Simplified Chinese), start with Windows, and the data folder.
  They are saved to `user.ini` in the data folder and win over `config.ini`.
- When another program starts the logger (`managed_by` in `config.ini`, set by NewLink's bundle), the window does not
  open at start and the "start with Windows" option is left to that program.

### Session viewer

A time chart of a session with several curves (frame rates, latency, ping, bitrate, GPU, CPU, memory, headset
temperature and battery, players in the world...), each on its own scale, and a time cursor that shows every value and
the events around that moment. The summary line shows the streamer and its stream settings.

- Tick curves on the left; click a curve name to show its scale on the axis.
- Wheel: zoom, drag: move, double-click: whole session, buttons: whole / 30 / 5 / 1 min around the cursor.
- Move the mouse to read values; click to pin the cursor, Esc to release it; arrow keys move it by one row (Shift: 10 s).
- Triangles above the chart mark your Ctrl+Alt+M marks, crashes, freeze alerts, incidents, settings, streamer and
  world changes; hover for details, click to jump there.
- Curves with no value in the session are greyed out: the streamer or the hardware does not give that measure (hover
  for the reason).
- A session being recorded is followed live. Texts in English, French, German, Spanish, Italian, Brazilian Portuguese, Russian, Japanese, Korean and Simplified Chinese.

Nothing runs until the viewer is opened: the logger then starts a small read-only web server on 127.0.0.1 (random
port, random key in the URL, Host header checked) that stops 15 minutes after the page is closed.
`VRPerformanceLogger.exe --viewer` opens the viewer without recording (`--no-browser` writes the URL to
`viewer-standalone.url` in the data folder instead). `--open-viewer` asks the running logger to open its viewer. The
viewer URL takes `lang=` (en, fr, de, es, it, pt-BR, ru, ja, ko, zh-CN) and `s=<session id>`.

## Install, build, check

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
powershell -ExecutionPolicy Bypass -File install.ps1            # add -Autostart to start it at logon
bin\VRPerformanceLogger.exe --selftest | more
powershell -ExecutionPolicy Bypass -File tools\package.ps1      # dist\: installer (Inno Setup 6) and portable zip
```

The installer (`installer\vrpl.iss`) installs for the current user in `%LOCALAPPDATA%\Programs\VRPerformanceLogger`
(the folder `install.ps1` uses, so it updates a script install), in every language above but Chinese (Inno Setup has
no official Chinese translation). It adds a Start menu shortcut, optionally a desktop one, and the "start with Windows" value
(`HKCU\Software\Microsoft\Windows\CurrentVersion\Run\VRPerformanceLogger`, the one the window's checkbox sets). Before it
replaces the files, and before uninstalling, it asks a running logger to close its session and quit (named event
`Local\VRPerformanceLogger.Stop`, any version). `config.ini` is kept on update. Uninstalling keeps the recorded sessions.
`package.ps1` prints the SHA-256 of both files.

Command line: `--background` (no window at start), `--stop` (ask the running logger and standalone viewers to quit and wait up to 30 s),
`--shot <png>` (pictures of the window 5 s after start, `<png>` and `<name>-settings.png`, then quit; for docs and checks). Starting the program again while
it runs opens the running logger's window.

`tools\make-icon.ps1` draws the logo: `assets\vrpl.ico` (program, window and installer icon) and `assets\logo.png`.
`assets\logo.svg` is the same drawing for the web.

`install.ps1` copies the program, `viewer\`, `locales\` and a default `config.ini` (kept if one exists) to
`%LOCALAPPDATA%\Programs\VRPerformanceLogger`, adds a Start menu shortcut and starts the logger through Explorer, so it
does not belong to the terminal's process tree. An already running logger is asked to stop first, so it closes its
session cleanly.

`--selftest` prints what every data source gives on this PC right now (GPU, processes, SteamVR frame timing, the
streamer it would pick, the headset IP, logs found) and then feeds known samples to every parser and streamer source.
Its exit code is the number of failed checks (0 = all passed).

For a test recording next to an installed logger, give it its own data folder (each data folder has its own instance
lock): `VRPerformanceLogger.exe --console --duration 60 --test-mark 20 --data C:\temp\vrpl-test`.

## Streamers

`config.ini` `streamer = auto | newlink | pico | alvr | vd | steamlink | none` chooses the source of the stream
values. With `auto` (the default) the logger checks every 5 seconds:

1. NewLink's driver or headset app wrote their live file in the last 10 s (NewLink's driver names the headset family,
   `pico`, `oculus` or `vive`, not itself);
2. the name of the headset's SteamVR driver (`Prop_TrackingSystemName_String`, read through OpenVR): `newlink` (older
   NewLink drivers), `pico`, `alvr`, `vrlink` (Steam Link), `virtualdesktop`;
3. else the running programs: `PICO Connect.exe` / `ps_server.exe`, `ALVR Dashboard.exe` / `alvr_dashboard.exe`,
   `VirtualDesktop.Streamer.exe`;
4. else `none`.

A change is recorded as a `logger/streamer` event. While SteamVR runs, `auto` does not fall back to `none` because a
streamer process restarted, and once SteamVR has closed the session keeps its streamer. Set the streamer explicitly when several are installed and the wrong one is picked (for
example PICO's Streaming Service often keeps running in the background).

| Streamer | Where its values come from | Status |
|---|---|---|
| **NewLink** (`newlink`) | `%LOCALAPPDATA%\NewLink\driver-live.json`, replaced once a second by NewLink's SteamVR driver, and `runtime-live.json` (same format plus `game`) by its OpenXR runtime server, for games started from NewLink's Library without SteamVR: a session is recorded while such a game runs; `live\newlink-headset.json` in the default data folder, written by the NewLink PC app with the NewLink headset app's values; the stream's settings from `%LOCALAPPDATA%\NewLink\driver-settings.txt` at the start of the session (older versions: `driver_newlink.*` in SteamVR's settings); `sample_sec` from the default data folder's `settings.ini` | complete |
| **PICO Connect** (`pico`) | PICO Connect's own log files only: `C:\Program Files\Streaming Service\ps_server.log`, `%APPDATA%\PICO Connect\openvr_driver\driver_pico.log`, `logs\pico_connect*.log`, `logs\pico_connect_sdk.log`, `openvr_app\PICOConnect.log`; `settings.json`, `version.txt`; over adb, PICO's headset app `TryToSendStatics` lines. Formats of PICO Connect 10.6.6 / Streaming Service 2.2.4.4 | complete (nothing of PICO is shipped or loaded) |
| **ALVR** (`alvr`) | The dashboard's local WebSocket `ws://127.0.0.1:8082/api/events` (port: `alvr_port`), read only, with the `X-ALVR` header ALVR requires: `GraphStatistics` (per frame) and `StatisticsSummary` (each second) events, and its warning and error log events | statistics complete; TODO: ALVR's `session.json` settings for `sessions.csv`, headset IP over UDP |
| **Virtual Desktop** (`vd`) | Detection, `VirtualDesktop.Streamer.exe` CPU / memory / encoder use, its crashes, headset IP from its TCP connection. Its statistics are only shown in the headset's overlay: no documented log or local API was found | partial; TODO: stream statistics if VD ever exposes them, crash dump folder; VDXR (its OpenXR runtime) bypasses SteamVR, so such sessions are not recorded |
| **Steam Link** (`steamlink`) | `Steam\logs\driver_vrlink.txt` (SteamVR's log format): warnings and errors become events, errors count in `drv_err`. Detected from the headset's driver name `vrlink` only, since this driver loads with every SteamVR start | partial; TODO: its stream statistics if the driver logs them during a stream (no sample was available) |
| none (`none`) | Wired headsets and other streamers | SteamVR frame timing and everything else below |

Whatever the streamer, every session also gets **SteamVR's frame timing** (`vr_*` columns, `openvr = auto`): the
logger connects to the running SteamVR as an OpenVR *background* application. That never starts SteamVR, shows nothing,
needs no scene application of its own and closes the connection as soon as SteamVR asks applications to quit.
`openvr_api.dll` is loaded from the installed SteamVR runtime, so nothing of OpenVR is shipped. SteamVR lists the logger
among its connected applications (`vrclient_VRPerformanceLogger.txt` in Steam's log folder).

### Columns per source

`metrics.csv` keeps one set of columns for every session, so sessions of different streamers and of older versions read
the same. A column a source does not provide stays empty. The columns of version 1.3 come first, in the same order.

| Columns | NewLink | PICO Connect | ALVR | VD | Steam Link | Any |
|---|---|---|---|---|---|---|
| `streaming` | driver streams or headset shows pictures | driver frame rate in the last 3 s | statistics in the last 3 s | SteamVR shows frames | SteamVR shows frames | SteamVR shows frames |
| `drv_fps` | presented to the driver | driver `PostPresent` | `server_fps` | | | |
| `drv_fps_avg` | | driver history average | | | | |
| `drv_enc_fps`, `enc_wait`, `enc_skip_busy`, `enc_skip_net`, `net_queue_ms`, `drv_rtt_ms` | yes | | | | | |
| `drv_kbps` | sent | | `bitrate_bps` | | | |
| `enc_avg100_ms` | average encode time | 100-frame average | | | | |
| `enc_lat_ms` | slowest encode | frame in to encoded | | | | |
| `frame_kb` | yes | yes | | | | |
| `enc_cfg_w`, `enc_cfg_kbps`, `enc_cfg_fps`, `enc_cfg_codec` | yes | yes (`SetEncoderParam`) | | | | |
| `pose_rec`, `pose_gap_ms`, `dashboard`, `dash_open`, `sync_fail` | | yes | | | | |
| `getframe_slow`, `task_delay_ms`, `audio_ovf`, `svc_err` | | yes | | | | |
| `drv_err` | driver errors in `vrserver.txt` | driver errors | error log events | | `driver_vrlink.txt` errors | |
| `hmd_fps`, `hmd_decode_ms`, `hmd_kbps` | headset app | adb | `client_fps`, `decoder_s` | | | adb (NewLink app) |
| `hmd_total_ms`, `hmd_render_ms`, `hmd_encode_ms`, `hmd_transport_ms` | | adb | pipeline latency, `game_time_s`, `encoder_s`, `network_s` | | | |
| `hmd_slack_ms`, `hmd_replaced` | headset app | | | | | |
| `hmd_batt`, `hmd_charging` | headset app | | `battery_hmd`, `hmd_plugged` | | | adb |
| `hmd_rssi`, `hmd_tx_link`, `hmd_rx_link`, `hmd_freq`, `hmd_batt_temp_c`, `hmd_thermal` | headset app | | | | | adb |
| `batt_hmd`, `batt_left`, `batt_right` | | PICO Connect app | | | | |
| `streamer_cpu`, `streamer_mb`, `streamer_enc` | `NewLink.exe` | `ps_server.exe` | (in vrserver) | `VirtualDesktop.Streamer.exe` | (in vrserver) | |
| `vr_*` | | | | | | SteamVR frame timing |
| everything else | | | | | | yes |

The other columns are the same for every streamer:

| Columns | Meaning |
|---|---|
| `time`, `ms`, `span_s` | local time, Unix epoch in ms (middle of the row), seconds the row covers (`sample_sec`; more when a blocked PC held up the recording, with a `logger/late_tick` event naming the slowest step) |
| `vr_fps`, `vr_app_fps` | frames SteamVR's compositor timed in the second, frames the VR application submitted (empty while SteamVR shows its own scene, without a game) |
| `vr_dropped`, `vr_mispresent`, `vr_reproj`, `vr_motion` | frames the application missed, frames presented late, frames reprojected because the application was late (CPU or GPU), frames shown with motion smoothing |
| `vr_app_gpu_ms`, `vr_app_gpu_ms_max` | application GPU time per frame, mean and slowest frame (up to 2.3.0 it also counted SteamVR's compositor) |
| `vr_cmp_gpu_ms`, `vr_cmp_cpu_ms`, `vr_frame_ms`, `vr_hz` | compositor GPU and CPU time, application frame interval, display refresh rate; `vr_frame_ms_max` is the longest frame of the game |
| `hmd_temp_c`, `hmd_load`, `hmd_app_fps`, `hmd_stale`, `hmd_tear`, `hmd_cpu_lvl`, `hmd_gpu_lvl`, `hmd_cpu_pct`, `hmd_gpu_pct`, `hmd_ctl_left`, `hmd_ctl_right` | over adb only: Android thermal zones and load; Meta's `VrApi` line (Quest) and VIVE's `VRMetric` frame rate; controller batteries |
| `ping_avg`, `ping_max`, `ping_loss` | ping to the headset while it streams, `ping_hz` per second |
| `net_tx_mbps`, `net_rx_mbps`, `net_err`, `tcp_retrans`, `udp_tx_pps`, `udp_rx_err` | network adapter that reaches the headset, machine-wide TCP and UDP counters |
| `gpu_util` ... `gpu_vendor` | GPU load, encoder and decoder load, NVENC sessions / fps / latency, temperature, power, clocks, VRAM, P-state, throttle reasons, fan, shared memory: NVML on NVIDIA, Windows (WDDM) for every vendor |
| `cpu`, `cpu_mhz`, `ram_free_mb`, `commit_pct`, `ac_power` | CPU %, actual CPU clock, free RAM, commit charge, mains power |
| `vrchat_*`, `vrserver_*`, `vrcomp_*`, `other_enc` | per process CPU %, private MB, GPU %, encoder %; encoder use of programs other than the streamer's encoder |
| `vrc_players`, `vrc_err`, `vrs_spam` | players in the VRChat instance, VRChat errors, "update pose without activate" spam in `vrserver.txt` |
| `other_cpu`, `game_thread` | processor time of every program but VRChat, SteamVR and the streamer (% of the PC); busiest thread of the game (% of one processor) |
| `vrc_avatar_loads`, `vrc_avatar_dl_mb` | avatars VRChat loaded (each can make a frame hitch) and avatar MB it downloaded |

With `sample_sec` above 1, a row combines its seconds: counters are summed, peaks keep the highest value, free memory
and batteries the lowest, settings the last one, the rest is averaged. Freeze detection, incidents and the session
statistics always use every second.

## Configuration (`config.ini`)

| Key | Default | Meaning |
|---|---|---|
| `streamer` | `auto` | `auto`, `newlink`, `pico`, `alvr`, `vd`, `steamlink`, `none` (see above) |
| `collect` | `full` | what is collected, also in the window: `essential` (what the freeze alerts and their causes need, no copy of the logs), `standard` (adds the programs, VRChat, the headset's battery and Wi-Fi, the logs), `full`, or `custom` with the items of `collect_items`. What is left out is not measured, its columns stay empty, and an alert that needs it does not come: the processor alerts start at `standard`. A session's `session.json` tells its mode. The window writes `collect` in `user.ini` (data folder) and follows it: another program may change that line while the logger runs, it applies within 5 seconds. It should keep the file's other lines |
| `openvr` | `auto` | `off` disables SteamVR's frame timing (`vr_*` columns, headset driver name for `auto`) |
| `alvr_port` | `8082` | ALVR's `connection.web_server_port` |
| `data_dir` | `%LOCALAPPDATA%\VRPerformanceLogger` | where sessions are stored |
| `headset_ip` | `auto` | read from the streamer's TCP connection to the headset; set it for UDP-only streamers (Steam Link, ALVR without TCP) to get ping and adb over Wi-Fi |
| `ping_hz` | `1` | pings per second to the headset while it streams (0 disables, 4 finds shorter Wi-Fi drops) |
| `hotkey` | `Ctrl+Alt+M` | "mark an issue now" |
| `retention_days`, `max_total_mb` | `120`, `8000` | disk budget: older sessions are deleted first (0 = no limit) |
| `adb`, `adb_path`, `adb_wifi` | `auto`, platform-tools path, `true` | optional headset statistics over adb (developers), every 30 seconds. `auto` leaves adb alone with NewLink, which reports them itself; `on` uses it there too |
| `session_end_grace_sec` | `20` | seconds without `vrserver.exe` before a session closes |
| `sample_sec` | `1` | seconds per `metrics.csv` row, 1 to 30 |
| `watch` | SteamVR, VRChat, VR tools, the streamers | processes whose start and exit are recorded |

Restart the logger after a change. The window changes `streamer`, `sample_sec` and `language` (Windows' language when
`auto`) without a restart and saves them to `user.ini` in the data folder, which wins over `config.ini` for these
keys. `managed_by` (empty by default) names the program that starts and stops the logger, such as NewLink.

## What is recorded

```
sessions.csv                      one row per session: streamer, its settings, key results
sessions\<yyyy-MM-dd>\             one folder per day
  <HH-mm-ss>\                     one folder per session, by start time (its id in sessions.csv: yyyyMMdd_HHmmss)
  session.json                    machine, versions, streamer (static.streamer), settings, counts, statistics
  metrics.csv                     one row every sample_sec seconds (columns above)
  events.jsonl                    one JSON object per line: what happened, when, from which source
  snapshots\                      SteamVR settings and the streamer's settings at start and after each change, process lists
  raw\*.log.gz                    log lines written during the session (spam, other players' names and device ids removed)
  incidents\<time>_<kind>\        info.json, the last 3 minutes of metrics, the last 200 events (the logs are in raw\)
background\events_<date>.jsonl    events outside sessions
background\incidents\             incidents outside sessions (the newest 100), with 300 KB of every log
sessions.pending.csv              rows waiting while sessions.csv is locked by another program (Excel), added at the next session end
logger.log                        the logger's own log
```

Sessions recorded by older versions (`sessions\<yyyyMMdd_HHmmss>\`) move into their day folder when the logger or the viewer
starts. One still held open by an older logger stays where it is, is read there, and moves at the next start.

A session cut by a crash, a power loss or a killed logger is closed at the next start of the logger (or, if it starts in the middle of a session, after that session):
its `session.json` says `"status": "interrupted"`, with the end taken from its last metrics row or event, and
`sessions.csv` gets a row with what its files tell (length, streamer, frame rates, freezes, incidents, crashes).

An incident folder is written a few seconds after: a crash exit code of a VR or streamer process, a new crash dump, a
display driver reset or WHEA error, a crash or hang reported by Windows, a VR or streamer process killed or closed
abnormally, a suspected freeze, or a user mark. Once a session has 40 of them, freezes no longer add one, and nothing but
your marks does after 80.

A freeze alert compares each second with the 10 seconds before and names the most likely cause first, then what
followed from it (`cause` field: `gpu`, `encoder`, `headset`, `network`, `memory`, `game`). It needs a picture that slows down (the
lower of the streamer's and SteamVR's frame rates, against its usual level) or a headset that stops answering pings it answered before; a game that
starts, loads or closes is no freeze. One freeze makes one alert: freeze seconds up to 5 s apart belong to the same freeze.

- **GPU overload**: with under 60 % of the usual pictures, the game's GPU time per frame triples to 50 ms or more, the GPU
  load jumps to 98 % or more, or the encoder slows down on a GPU at 95 % or more; with under 50 %, a GPU at 98 % is enough; with
  under 80 %, one frame that takes 250 ms or more on the GPU. The encoder then waits for the GPU and the stream throughput
  falls: these are listed as consequences, and the next 5 seconds stay part of the same freeze.
- **Encoder stall**: under 60 % of the usual pictures and the encode time triples to 40 ms or more while the GPU is under 95 %.
- **Wi-Fi or headset**: no ping answered for a whole second (two pings or more), or pose updates stalled for 250 ms or more.
- **Network**: under 60 % of the usual pictures, the stream throughput halves, and the network itself shows trouble: a lost
  ping, a ping of 60 ms or more, pictures held back, or 50 ms of video waiting.
- **Game or PC**: under 25 % of the usual pictures with none of the above (loading, processor, SteamVR). Told about 5 s
  later, once it is sure that the game did not just close.

Two causes come before all of these: **Display driver failed** (its error is in Windows' event log within 20 s of the freeze)
and **PC memory full** (programs reserved 95 % or more of the RAM and page file).

GPU temperature, memory and video memory alerts are given when the state begins, at most once every 10 minutes.

A **Limited by the processor** alert (`cpu_limited`, with SteamVR) comes once per session, when for 80 % of the last 3 minutes
pictures were lost and the game's busiest thread needed more time per picture than the GPU, and over 80 % of what the headset's
rate leaves. It names the programs that share the processor when they matter. **Processor held back** (`cpu_held`)
comes when it runs 20 % or more under the best speed this PC had in VR (`usual_cpu_mhz` in `state.ini`) for as long, with
pictures lost for a quarter of it. A `cpu_shared` event
names the other programs when they use 30 % or more of the processor.

A **GPU held back** alert (`gpu_held`, NVIDIA with SteamVR only) comes once per session, when over the last 3 minutes the
driver reported a limit for 80 % of the time and the GPU was too slow for the headset's rate for a quarter of it. The limits:
temperature, hardware protection, or a power limit under 60 % of what the GPU accepts (a laptop left in a balanced or quiet
mode, a weak charger). It uses no clock speed, which differs per GPU. A GPU at its normal power limit gives no alert.

When VRChat crashes, or closes without writing its quit line (killed after a freeze), an `avatar_suspect` event (viewer
marker "Avatar suspected of a crash") names the avatars VRChat loaded in the 2 minutes before: first the one it was still
building when it stopped, then the most recent. Each comes with its author, the player wearing it, its download size and
what VRChat counted in it (particle systems, audio sources, colliders; VRChat does not log triangles). The event also
lists the avatar changes of the last 30 s, since an avatar already in memory is not unpacked again. It is a lead, not a
proof: the figures are matched to avatars by the order of VRChat's log lines, which was right about 9 times in 10 on
real logs.

`sessions.csv` written by version 1.x gets the new columns added to its header the first time 2.0 appends a session.
Sessions recorded by 1.x open in the viewer as before (their summary reads NewLink's settings from SteamVR's).

## Privacy

Everything stays in the data folder. VRChat lines that carry other players' names or IDs, and the headset serial, are
kept out of the raw logs and events, and so are the PICO Connect lines that carry account, PC or device ids or tokens. World
names are kept as they are. The one
exception is the avatar report after a VRChat crash, which names the avatars' authors and the players who wore them, so
that you can block or report a crasher. A name is recognised once VRChat's log has announced the player. The viewer only listens on 127.0.0.1 with a random key. The ALVR source only reads ALVR's local events;
nothing is ever sent to a streamer.

This program will not transfer any information to other networked systems unless specifically requested by the user or
the person installing or operating it.

## Repository layout

```
src\                  the logger (C#, .NET Framework 4.8)
src\Streamers\        one source per streamer (StreamerSource.cs: the interface and the auto choice)
src\OpenVrBaseline.cs SteamVR's frame timing through OpenVR
viewer\               session viewer page, served by the logger
locales\              viewer, window and tray texts (10 languages)
installer\vrpl.iss    installer (Inno Setup 6)
tools\                package.ps1 (release files in dist\), make-icon.ps1
assets\               logo (vrpl.ico, logo.svg, logo.png)
docs\                 screenshots for this README (sample data)
signpath\             SignPath artifact configurations (program.xml, installer.xml)
.github\workflows\    release.yml: builds, self-tests and signs the release files
build.ps1, install.ps1, config.ini
```

Adding a streamer: derive from `StreamerSource` (detection, logs, `Fill`, `IsStreaming`, settings for
`sessions.csv`), add it to `StreamerRegistry.All()` and `StreamerRegistry.Ids`, fill existing columns where the meaning
matches, and add samples to the self-test.

## Bundling with NewLink

VRPL started inside NewLink and is the logger NewLink ships. NewLink does not keep a copy of the code: its build
(`tools/build-app.ps1` in the NewLink repository) takes the portable zip of a VRPL release, pinned by version and
SHA-256 in NewLink's `tools/vrpl.json`, puts it next to `NewLink.exe` (`logger\`) and sets `streamer = newlink`,
`managed_by = NewLink` and `adb_wifi = false` in its `config.ini`.

- NewLink writes `driver-live.json`, `runtime-live.json`, `live\newlink-headset.json` `driver-settings.txt` and `settings.ini` (`sample_sec`); the NewLink source
  (`src/Streamers/NewLink*.cs`) reads them. A change to one of these formats is made in both repositories together,
  and the NewLink source keeps reading the previous format until every NewLink release in use writes the new one.
- NewLink starts the logger without arguments, stops it through `Local\VRPerformanceLogger.Stop`, and opens the viewer
  with `--viewer` / `--open-viewer`. The data folder, the executable name and the named events
  (`Local\VRPerformanceLogger.*`) stay the same, so a standalone install and NewLink's bundle are the same program and
  share sessions.
- To ship a VRPL change in NewLink: release VRPL (`tools/package.ps1`, then a GitHub release `v<version>` with the
  installer and the portable zip, or the `Build and sign` workflow's `release-<version>` artifact), then bump `tools/vrpl.json` in NewLink (version and the zip's SHA-256) in a NewLink
  pull request.

## License

VR Performance Logger is free software under the GNU General Public License v3.0 (`LICENSE`). It reads the logs,
settings and local interfaces of the streaming programs it supports and ships none of their code. SteamVR's
`openvr_api.dll` is loaded from the SteamVR installed on the PC, not shipped.
