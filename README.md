# BZ Link

Simplified TeamViewer-style remote desktop for **Windows**.

| App | Role |
|---|---|
| **BzLink.Client** | Session UI on the remote PC. Shows a **4-digit pairing code**, streams screen, accepts mouse/keyboard. Also listens on LAN. |
| **BzLink.Master** | Controller UI (Windows WPF). Enter code to connect over the internet (broker relay), or use LAN discovery / direct IP. |
| **Android Master** | Kotlin controller on phone/tablet (`android/Master`). Enter code → broker WebSocket → JPEG frames + touch/keyboard. |
| **BzLink.Broker** | Minimal Fly.io WebSocket relay for pairing + media when NAT blocks direct LAN. |

## Deploy Client to a remote PC (Google Drive)

For an inexperienced helper when you can use their Gmail / Google Drive:

1. Upload **`BzLink.Client.exe`** to **their** Google Drive (from [publish](#build--publish-apps) or your build folder). If Drive blocks `.exe`, zip it first and upload the zip.
2. Right-click the file → **Share** → **Anyone with the link** → **Viewer** → copy the link.
3. They open the link in **Chrome** → **Download**.
4. They run `BzLink.Client.exe`. If Windows SmartScreen appears: **More info** → **Run anyway**.
5. Allow the **firewall / UAC** prompt when asked (needed so Master can reach the Client).
6. Read the **4-digit code** under **CONNECTION CODE** / **КОД ЗА ВРЪЗКА**.
7. On your PC, run **`BzLink.Master.exe`**, enter that code, click **Connect code**.

## Pairing over the internet (recommended)

1. Deploy the broker (see below) so `wss://bz-link.fly.dev/ws` is live — or point both apps at your broker with `--broker` / `BZLINK_BROKER`.
2. Get Client onto the remote PC (see [Deploy Client…](#deploy-client-to-a-remote-pc-google-drive) or copy the exe another way). Run `BzLink.Client.exe`. Accept UAC if prompted for firewall. Note the **4-digit code** (labeled **CONNECTION CODE** / **КОД ЗА ВРЪЗКА**).
3. Tell the Master user the code.
4. On the **controller PC**, run `BzLink.Master.exe`, type the code, click **Connect code**.
5. Screen + mouse/keyboard run through the broker WebSocket relay (works across NATs; no Tailscale required).

Override broker URL:

```powershell
$env:BZLINK_BROKER = "wss://your-app.fly.dev/ws"
# or
.\BzLink.Client.exe --broker wss://your-app.fly.dev/ws
```

Default in builds: `wss://bz-link.fly.dev/ws`.

## LAN / Tailscale direct connect

- Client listens on TCP **19500** (`0.0.0.0`) and shows local / Tailscale IPs in its window. UDP discovery (**19501**) remains for same-subnet LAN only — it does **not** cross Tailscale `/32` links.
- Windows Master: type Tailscale IP, MagicDNS name, or LAN IP in **Host**, port **19500**, click **Connect direct** (no pairing code).
- Android Master: on the home screen, enter host + port → **Connect direct**. Same Tailscale account (or same LAN) required on phone and Client PC.
- Fly **4-digit code** pairing stays available for internet without Tailscale.

## Solution layout

```
BzLink.sln
fly.toml
src/
  BzLink.Protocol/
  BzLink.Client/     WPF session UI + LAN agent
  BzLink.Master/     WPF controller
  BzLink.Broker/     ASP.NET Core WebSocket broker
android/
  Master/            Kotlin / Compose Android Master (see android/Master/README.md)
```

## Build / publish apps

```powershell
cd C:\develop\BZ-Link
dotnet build BzLink.sln -c Release

dotnet publish src\BzLink.Client -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish\Client
dotnet publish src\BzLink.Master -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish\Master
Copy-Item publish\Client\BzLink.Client.exe . -Force
Copy-Item publish\Master\BzLink.Master.exe . -Force
```

## Broker — local run

```powershell
dotnet run --project src\BzLink.Broker --launch-profile http
# WebSocket: ws://127.0.0.1:5080/ws
# Health:    http://127.0.0.1:5080/health
```

Then:

```powershell
$env:BZLINK_BROKER = "ws://127.0.0.1:5080/ws"
.\BzLink.Client.exe
.\BzLink.Master.exe
```

## Broker — Fly.io deploy

`fly` CLI was installed under `%LOCALAPPDATA%\fly\flyctl.exe` on the build machine, but **login is required** before deploy.

```powershell
# Install docs: https://fly.io/docs/hands-on/install-flyctl/
fly auth login
fly apps create bz-link          # once; or change app name in fly.toml
fly deploy                       # from repo root (uses src/BzLink.Broker/Dockerfile)
fly status
curl https://bz-link.fly.dev/health
```

**Required for long sessions:** redeploy after `fly.toml` / broker keepalive changes. `auto_stop_machines` must stay `"off"` — Fly autostop closes open WebSockets (close code 1012) after a few minutes and looks like a random disconnect. Broker + Client/Master also send WebSocket ping/pong every ~20s.

**Fly trial accounts** stop Machines after ~5 minutes even with autostop off (`Trial machine stopping… add a credit card`). Add a payment method at https://fly.io/trial (or billing) before expecting sessions longer than five minutes. `min_machines_running = 1` keeps one Machine warm once the account is paid.

After deploy, Client/Master default `wss://bz-link.fly.dev/ws` should work. If you choose another app name, set `BZLINK_BROKER=wss://<app>.fly.dev/ws` on both PCs.

### How the broker works

1. Client opens WebSocket `/ws`, sends `{"role":"client","machineName":"…"}`.
2. Broker replies with `{"type":"code","code":"1234"}` (valid ~60 minutes until paired).
3. Master opens `/ws`, sends `{"role":"master","code":"1234"}`.
4. Broker pairs both sides and **relays binary session frames** (screen JPEG + input) end-to-end.
5. Existing framed protocol (Hello / Frame / Mouse / Key / Disconnect) runs unchanged over the relay.
6. After a session ends or the broker drops, Client automatically requests a **new** code (no relaunch). Master must enter the new code. Same-code resume of a torn-down relay is not supported.

## Client autostart / firewall

- Firewall inbound TCP 19500 + UDP 19501 is **auto-ensured** on Client start (UAC once if needed).
- `--install-autostart` / `--uninstall-autostart` for HKCU Run (optional; pairing is session-oriented).

## Screen codecs

Master picker (lowest→highest quality): **JPEG**, **VP8** (default), **VP9**, **AV1**. Codec can be changed **during an active session** (Master sends `SetCodec`; Client recreates the encoder; Master decoder follows frame headers).

Client encodes with FFmpeg (`libvpx` / `libvpx-vp9` / `libaom-av1` via Sdcb.FFmpeg) using **realtime** presets (AV1 `usage=realtime`, VP8/VP9 `deadline=realtime`, row-mt/tiles, low-delay). Quality ladder targets **AV1 ≥ VP9 ≥ VP8**: bitrates ~1.8 / 1.4 / 1.0 Mbps, milder resolution/FPS caps (AV1 ~1280px / 7 FPS, VP9 ~1600px / 8 FPS), and less aggressive `cpu-used` on AV1/VP9 (6 / 7 vs VP8’s 8). If AV1/VP9 still overruns the frame budget, Client **auto-falls back to VP8**. Encoder init failure also falls back to VP8, then JPEG.

Typical LAN settings (VP8): ~1600px wide, ~8 FPS. Broker path: ~1280px, ~6 FPS.

Capture/encode: Client uses **StretchBlt** straight to the encode size (not full-res BitBlt + GDI+ rescale), reuses capture buffers, **skips unchanged frames**, and **adapts FPS** when capture/encode overruns the budget (helps when Task Manager / high-motion UI keeps the desktop dirty).

## Privileges notes

- `SendInput` may not control UAC-elevated windows on the Client PC.
- Screen capture is GDI `StretchBlt` (scaled).


## Out of scope

Auth beyond the short-lived code, E2E encryption, TURN/ICE direct peer, file transfer.
