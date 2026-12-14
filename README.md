# BZ Link

Simplified TeamViewer-style remote desktop for **Windows** (LAN / direct TCP). No relay server or cloud account in v1.

| App | Role |
|---|---|
| **BzLink.Client** | Headless process on the remote PC. Advertises `Environment.MachineName`, streams the screen, accepts mouse/keyboard when a Master is connected. |
| **BzLink.Master** | WPF UI. Discovers Clients on the LAN, connects, shows the remote screen, sends input, disconnects. |

Requires **.NET 8 SDK** (Windows Desktop workload).

## Solution layout

```
BzLink.sln
src/
  BzLink.Protocol/   Shared framing, discovery, message types
  BzLink.Client/     Headless remote agent
  BzLink.Master/     WPF controller UI
```

## How discovery works

1. Client listens for UDP packets on port **19501**.
2. Master broadcasts `BZLINK_DISCOVER` to the LAN broadcast address (and localhost).
3. Each Client replies with:
   `BZLINK_CLIENT|<MachineName>|<SessionPort>|1`
4. Master lists replies by **Windows PC name** (`Environment.MachineName`) and IP.
5. Session traffic uses TCP on port **19500** (override with Client `--port`).

You can skip discovery and connect Master directly to a host/IP + port (useful for loopback demos and firewall-restricted networks).

## Build

```powershell
cd C:\develop\BZ-Link
dotnet build BzLink.sln -c Release
```

Built executables (Release):

- Client: `src\BzLink.Client\bin\Release\net8.0-windows\BzLink.Client.exe`
- Master: `src\BzLink.Master\bin\Release\net8.0-windows\BzLink.Master.exe`

## Run (loopback demo)

**1. Start Client** (remote PC / same PC for local test):

```powershell
dotnet run --project src\BzLink.Client -c Release
```

**2. Start Master**:

```powershell
dotnet run --project src\BzLink.Master -c Release
```

In Master: click **Refresh LAN** (should show this PC’s name) or leave host `127.0.0.1` / port `19500` and click **Connect**. Remote desktop appears; mouse/keyboard over the image are forwarded. **Disconnect** ends the session; Client keeps listening for another Master.

## Client Windows autostart

Uses the current-user Run key (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run\BzLinkClient`).

```powershell
# After building Release once:
.\src\BzLink.Client\bin\Release\net8.0-windows\BzLink.Client.exe --install-autostart
.\src\BzLink.Client\bin\Release\net8.0-windows\BzLink.Client.exe --uninstall-autostart
```

The stored command is the absolute path of the executable you ran with `--install-autostart`. Re-install after moving the binary.

## Firewall / privileges notes

- **Windows Firewall** may prompt (or silently block) inbound TCP **19500** and UDP **19501**. Allow **BzLink.Client** on private networks for LAN discovery and remote Masters.
- **Input injection** uses `SendInput` / `SetCursorPos`. It works for normal desktop apps. UAC-elevated / secure-desktop windows may ignore injected input (UIPI). Run Client elevated only if you need to control elevated apps.
- Screen capture uses GDI `BitBlt` of the virtual screen. Protected content (some DRM/fullscreen games) may not capture.

## Protocol (v1 sketch)

TCP frames: `[int32 LE length][byte type][payload]`

| Type | Name | Direction |
|---:|---|---|
| 1 | Hello | Client → Master (machine name, screen size) |
| 2 | HelloAck | Master → Client |
| 3 | Frame | Client → Master (JPEG) |
| 10–12 | Mouse* | Master → Client |
| 20 | KeyEvent | Master → Client |
| 90 | Disconnect | either |

One Master session at a time per Client; additional connects are rejected until disconnect.

## Out of scope for v1

Relay/cloud, authentication, encryption, clipboard, file transfer, multi-monitor picker UI, tray icon, unattended access PIN.
