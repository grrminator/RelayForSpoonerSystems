# Spooner Relay

$${\color{red}\LARGE\textbf{This program was not made, nor endorsed}}$$

$${\color{red}\LARGE\textbf{by Citizen Spooner, he cannot assist you}}$$

$${\color{red}\LARGE\textbf{in troubleshooting the relay, or the}}$$

$${\color{red}\LARGE\textbf{android port. Do not contact him, or join}}$$

$${\color{red}\LARGE\textbf{his discord asking for help, he will NOT}}$$

$${\color{red}\LARGE\textbf{help you with them as he did not make them}}$$

$${\color{red}\LARGE\textbf{or assist in their creation. If you have an}}$$

$${\color{red}\LARGE\textbf{issue, please submit the issue to this}}$$

$${\color{red}\LARGE\textbf{github repo for each respective program.}}$$

$${\color{red}\LARGE\textbf{Citizen Spooner inspired me to make these,}}$$

$${\color{red}\LARGE\textbf{and he has full authority over whether}}$$

$${\color{red}\LARGE\textbf{these projects stay up or not.}}$$

> [!CAUTION]
> **This program was not made, nor endorsed by Citizen Spooner, he cannot assist you in troubleshooting the relay, or the android port. Do not contact him, or join his discord asking for help, he will NOT help you with them as he did not make them or assist in their creation. If you have an issue, please submit the issue to this github repo for each respective program.**
>
> **Citizen Spooner inspired me to make these, and he has full authority over whether these projects stay up or not.**

---

A small Windows system-tray app that lets the Spooner telemetry app run on a **different PC** from Star Citizen.
The same `SpoonerRelay.exe` runs on both PCs, in one of two modes:

| PC | Mode | What it does |
|---|---|---|
| Game PC | `source` | Watches `Game.log` / `game.log` and `USER.cfg` in your game folder, and forwards the game's local telemetry ports (127.0.0.1:2942 for Star Citizen 5.0, and the old 127.0.0.1:50051). Listens on the LAN, port 50600. |
| Spooner PC | `sink` | Keeps a live **mirror folder** (`Game.log` + `USER.cfg`) and opens `127.0.0.1:2942` and `127.0.0.1:50051` locally, tunnelled to the game PC. |

Spooner on the second PC should point at the **mirror folder**, not `D:\RSI\StarCitizen\LIVE`.
To Spooner, it looks like the game is installed locally:

- **Game.log**: streamed live (new lines arrive within about 50 ms). A new game session starts a fresh mirror log automatically.
- **USER.cfg** and **keybinds** (`user\client\0\Profiles\default\actionmaps.xml`): mirrored from the game PC, which is always the master. See *Which copy wins* below. When Spooner backs up the mirror copy and appends its telemetry block, the relay copies the change to the real `USER.cfg` on the game PC. Before every overwrite it saves a `USER.cfg.relay-bak-<date>` backup and keeps the last 5. **Restart Star Citizen afterwards**, because the game only reads `USER.cfg` at launch.
- **The game's Options** (`user\client\0\Profiles\default\attributes.xml`): copied from the game PC only, never back. Spooner 0.1.63+ reads the game's telemetry passphrase from it, so the Spooner side connects without you typing the passphrase in. It travels over your network like everything else the relay sends.
- **Saved control profiles** (`user\client\0\Controls\Mappings\*.xml`, the profiles Spooner's KEYBINDS tab saves, shares and loads): synced both ways, the game PC wins. See *Which copy wins* below.
- **gRPC**: Spooner connects to `127.0.0.1:2942` (Star Citizen 5.0) or `127.0.0.1:50051` (older) on its own PC, and the relay passes the traffic through to the game.

## Switching telemetry on (game PC)

**Star Citizen 5.0:** in the game, open **Options › Comms, FoIP, VR & Head Tracking**, turn **Game Telemetry** on,
turn on the game telemetry **actions** setting (trigger actions, so the dash's buttons can ask the game itself to do
things), and set a **passphrase**. Leave **Local Services Access** on local: the relay connects on the game PC itself.
The game then
serves it on its own port (2942). The relay copies the game's Options to the Spooner side, so Spooner finds the
passphrase by itself.

The old 4.x "port lines" (`grpc.client.server.enabled / address / port`) force the old port instead. Spooner 0.2+
takes them out of `USER.cfg` by itself, and the relay no longer adds them (and lets Spooner's removal through).

Every time the relay starts in Game PC mode, it still checks `USER.cfg` for these two lines and appends any that are missing:

```
; --- Spooner Systems: the game's local telemetry feed. Remove these lines to switch it off. ---
server.game.telemetry.enabled = 1
server.game.telemetry.debug.displayinfo = 1
```

- It takes a backup (`USER.cfg.relay-bak-<date>`, last 5 kept) before changing anything, and creates `USER.cfg` if there isn't one.
- It never removes lines, and changes only one: `server.game.telemetry.enabled` set to anything but 1 is switched back to 1.
- If Star Citizen is running when lines are added, the tray tells you to restart the game.
- Turn this off with the checkbox in Settings if you'd rather manage `USER.cfg` yourself. Otherwise removing the lines only lasts until the relay next starts.
- To check manually, right-click the tray icon and choose **Check USER.cfg telemetry lines now**.

## Build

You need the .NET 8 SDK on any Windows PC, then run:

```
dotnet publish -c Release -o out
```

That gives you one self-contained `out\SpoonerRelay.exe` (no .NET install needed on the target PCs).
You can also push the folder to GitHub, where `.github/workflows/build.yml` builds the exe and attaches it as a workflow artifact.

## Setup

1. **Game PC:** run `SpoonerRelay.exe`. The Settings window opens on first run.
   - Choose **This is the GAME PC**.
   - Click **Browse...** and pick your Star Citizen folder (e.g. `D:\RSI\StarCitizen\LIVE`), or click **Auto-detect**. A green tick confirms it found the game.
   - Click **Copy** next to the token and note the LAN address shown in the window.
   - Click **Save & Start**.
2. **Game PC firewall:** run once in an admin prompt:
   ```
   netsh advfirewall firewall add rule name="Spooner Relay" dir=in action=allow protocol=TCP localport=50600 remoteip=localsubnet
   ```
3. **Spooner PC:** run `SpoonerRelay.exe`.
   - Choose **This is the SPOONER PC**.
   - Enter the game PC's address, paste the same token, and pick a mirror folder.
   - Click **Test connection**, then **Save & Start**.
4. In Spooner, set the Star Citizen folder to the mirror folder. Let it add its telemetry block to `USER.cfg`, then restart the game.

To change settings later, double-click the tray icon or right-click it and choose **Settings...**. The tray menu also has Open folder, View log (`%APPDATA%\SpoonerRelay\relay.log`) and Start with Windows. Settings are stored in `%APPDATA%\SpoonerRelay\relay.json`.

## Which copy wins (USER.cfg and keybinds)

The **game PC's files always win**. Every time the two relays connect, including after you switch game folders or builds, the game PC sends its `USER.cfg` and `actionmaps.xml`, and the mirror is replaced to match. The Spooner PC sends nothing until it has received them, so an old or wrong-build mirror can never overwrite your real files.

Changes made on the Spooner PC afterwards (Spooner's SWITCH ON TELEMETRY or ADD KEYBOARD KEYS) are offered to the game PC, which checks them:

- **USER.cfg**: refused if it would remove any of your existing settings lines.
- **actionmaps.xml**: refused while Star Citizen is running (the game rewrites this file when it closes), and refused if it isn't valid XML.

When a copy is refused, the game PC keeps its own and sends it back to the mirror. Both PCs save a `.relay-bak-<date>` backup before every overwrite and keep the last 5.

**Saved control profiles** (`Controls\Mappings`) follow the same rule:

- On every connect the game PC sends all its profiles. A mirror profile with the same name is replaced, and profiles you deleted on the game PC are removed from the mirror.
- After that, a profile saved on the Spooner side (new or changed) is copied to the game PC if it is valid XML. If it replaces one there, the old one is backed up first in `Mappings\.relay-backups` (last 5 per profile).
- Deleting a profile on the Spooner side is **not** passed on; the game PC keeps it. Deleting one on the game PC removes it from the mirror.
- Both relays need this version for profiles to sync. With an older relay on either PC, everything else keeps working.

## Spooner's keybind buttons

Spooner only presses a key when Star Citizen is the window in front on its own PC. On the Spooner PC that's the relay's stand-in:

1. While the game runs on the game PC, the stand-in `StarCitizen.exe` shows a small **"Spooner Relay keys"** window on the Spooner PC. **Keep it in front.** Tapping Spooner doesn't take focus away from it.
2. Spooner sees Star Citizen in front and presses the key for that action, using your real binds from the mirrored `actionmaps.xml`. The key lands on the stand-in window.
3. The stand-in passes it to the relay, which sends it to the game PC. Key-down and key-up are sent separately, so holds work.
4. The game PC presses the same key, **only while Star Citizen is the window in front there**, at most 30 presses a second. It lets go of every held key if the link drops, the game loses focus, or a key has been held for 10 seconds.

The window turns orange and says so when it's not in front. Click it, or use the tray menu's **Bring the key window to the front**. Anything typed into that window goes to the game too, but only while the game is in front on the game PC. To turn key forwarding off, untick **Press keys sent from the Spooner PC** in the game PC's Settings.

Things to know:
- The mirror folder must end in `\LIVE` (or `\PTU`), because Spooner reads the build name from the stand-in's path.
- Spooner's **cockpit lock** treats the stand-in as the game and fences the mouse off the dash screen. Leave it off on the Spooner PC.
- If Star Citizen runs as administrator, run the relay on the game PC as administrator too, or Windows will block the keys.

## Making Spooner accept the mirror folder

Spooner (Spooner Systems) only ticks a game folder that has `Bin64\StarCitizen.exe` in it. The relay puts an **empty, 0-byte placeholder** there in the mirror (it is never run).

- In Spooner: Settings > Game Folders > **ADD FOLDER**, and pick the folder that **holds** `LIVE`. With the default mirror that's `%USERPROFILE%\SpoonerMirror`, not `...\SpoonerMirror\LIVE`.
- Spooner decides whether the game is running by looking for a `StarCitizen.exe` process **on its own PC**, and decides which folder it belongs to from that process's path. The game runs on the other PC, so the relay handles this:
  - The game PC's relay reports every 2 seconds whether Star Citizen is running.
  - On the Spooner PC, `<mirror>\Bin64\StarCitizen.exe` is a copy of the relay (a hard link if the mirror is on the same drive, so it takes no extra space). While the real game runs, the relay starts it as an **idle stand-in** with no window, no network and no files. When the game closes, or the connection drops, it's stopped.
  - Spooner then sees the game start and stop and matches it to the mirror folder. You don't need `SC_ASSUME_GAME`. If you set it earlier, remove it with `reg delete HKCU\Environment /v SC_ASSUME_GAME /f` and restart Spooner.
  - The stand-in carries no data. Telemetry still comes through the relay on `127.0.0.1:2942` / `127.0.0.1:50051`, and the log through the mirrored `Game.log`.
  - Turn it off in Settings (Spooner PC section) if you don't want it. A 0-byte placeholder is left so Spooner still accepts the folder.
- Spooner's **SWITCH ON TELEMETRY** isn't needed: the relay adds those lines on the game PC. **ADD KEYBOARD KEYS** works from the Spooner PC with the game closed, and the result is sent to the game PC.
- Things Spooner measures from the game process itself (FPS, the game's memory use) can't work from another PC. With the stand-in running, memory shows the stand-in's small figure, not the game's.

## Security

- The token is checked with a constant-time compare. Connections without the right token are dropped.
- The game PC only accepts connections from private LAN addresses (10.x, 172.16–31.x, 192.168.x, link-local and loopback). Even if port 50600 were exposed to the internet, those connections would be refused.
- The peer can only ever write `USER.cfg` in your configured game folder (the file name is fixed, not sent over the wire), and the file is capped at 256 KB.
- Traffic is **not encrypted**. Anyone sniffing your LAN could read the log and cfg. That's fine for a home network, but don't run it over untrusted Wi-Fi.
- The game's gRPC port is still bound to 127.0.0.1 on the game PC. Only the relay (after the token check) can reach it.

## Protocol (for reference)

Each TCP connection starts with three lines: `SPOONER-RELAY/1`, `TOKEN <token>`, `CHAN log|cfg|binds|keys|grpc|state|ping`. The server replies `OK`.
After that, `log` and `cfg` use frames of `[1-byte type][4-byte big-endian length][payload]`, and `grpc` is a raw byte pipe.

- `log`: sink sends `R` (mirror length + file creation ticks). Source sends `X` (new file, reset the mirror) or `D` (appended bytes).
- `state`: source sends `S` with 1 byte (1 = Star Citizen running) on every change and every 2 s.
- `cfg`, `binds`: `F` (file contents) or `N` (no file). The game PC sends first and its copy wins on connect. Later changes from the Spooner PC go through the game PC's checks.
- `keys`: Spooner PC sends `K` = [1 down / 0 up][scan code, 2 bytes little-endian; 0x100 = extended].
