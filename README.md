# BZ Link

Simplified TeamViewer-style remote desktop for **Windows** (LAN / direct TCP). No relay server or cloud account in v1.

| App | Role |
|---|---|
| **BzLink.Client** | Headless process on the remote PC. Advertises `Environment.MachineName`, streams the screen, accepts mouse/keyboard when a Master is connected. |
| **BzLink.Master** | WPF UI. Discovers Clients on the LAN, connects, shows the remote screen, sends input, disconnects. |

Requires **.NET 8 SDK** to build. Published single-file exes are self-contained (no runtime install needed on targets).

## Solution layout

```
BzLink.sln
src/
  BzLink.Protocol/   Shared framing, discovery, message types
  BzLink.Client/     Headless remote agent
  BzLink.Master/     WPF controller UI
publish/             Self-contained single-file outputs (gitignored)
```

## How discovery works

Discovery is **UDP broadcast**, not multicast.

1. Client listens on UDP **19501** (`0.0.0.0`) and TCP session **19500** (`0.0.0.0`).
2. Master sends `BZLINK_DISCOVER` to:
   - limited broadcast `255.255.255.255`
   - each local NIC’s **directed subnet broadcast** (e.g. `10.5.207.255`)
   - `127.0.0.1` (loopback demos)
3. Each Client replies with `BZLINK_CLIENT|<MachineName>|<SessionPort>|1`.
4. Master lists replies by Windows PC name + the IP that answered.
5. Session traffic is TCP **19500**.

**Limits:** Broadcasts do **not** cross routers/VLANs. Master and Client must be on the same L2/L3 subnet (or use VPN **unicast** Connect by IP — Tailscale has no broadcast). Guest Wi‑Fi / AP isolation also blocks discovery.

### If Master shows no Clients

Client **auto-ensures** inbound firewall rules (TCP 19500, UDP 19501) on normal start. If rules are missing and the process is not elevated, Windows may show **one UAC prompt** — accept it. You do **not** need `--install-firewall` for normal use (that flag remains as an optional manual alias).

Then on **Master**, either **Refresh LAN** again, or skip discovery:

1. On Client console, note a printed address (e.g. `10.5.196.255:19500` or Tailscale `100.x.x.x:19500`).
2. In Master, set **Host** = that IP, **Port** = `19500`, click **Connect**.


## Build / publish

```powershell
cd C:\develop\BZ-Link
dotnet build BzLink.sln -c Release

dotnet publish src\BzLink.Client -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish\Client
dotnet publish src\BzLink.Master -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish\Master
Copy-Item publish\Client\BzLink.Client.exe . -Force
Copy-Item publish\Master\BzLink.Master.exe . -Force
```

Ready-to-copy single files:

- `C:\develop\BZ-Link\BzLink.Client.exe`
- `C:\develop\BZ-Link\BzLink.Master.exe`

## Run

**Client (remote PC):**

```powershell
C:\develop\BZ-Link\BzLink.Client.exe
```

**Master (controller PC):**

```powershell
C:\develop\BZ-Link\BzLink.Master.exe
```

Refresh LAN, or Connect by IP:port as above.

## Client Windows autostart

```powershell
.\BzLink.Client.exe --install-autostart
.\BzLink.Client.exe --uninstall-autostart
```

HKCU `Run` value `BzLinkClient` → absolute path of that exe.

## Firewall / privileges

- Inbound **TCP 19500** (session) and **UDP 19501** (discovery) are ensured automatically when Client starts (idempotent). Accept the UAC prompt if shown once.
- Optional: `BzLink.Client.exe --install-firewall` or `scripts\open-firewall.ps1`.
- **Input injection** (`SendInput`) may not control UAC-elevated windows (UIPI).
- Screen capture is GDI `BitBlt`; some DRM/fullscreen content may not capture.

## Protocol (v1 sketch)

TCP frames: `[int32 LE length][byte type][payload]`

| Type | Name | Direction |
|---:|---|---|
| 1 | Hello | Client → Master |
| 2 | HelloAck | Master → Client |
| 3 | Frame | Client → Master (JPEG) |
| 10–12 | Mouse* | Master → Client |
| 20 | KeyEvent | Master → Client |
| 90 | Disconnect | either |

One Master session at a time per Client.

## Out of scope for v1

Relay/cloud, authentication, encryption, clipboard, file transfer, multi-monitor picker UI, tray icon, unattended access PIN.
