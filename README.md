# BZ Link

Simplified TeamViewer-style remote desktop for **Windows**, with an Android controller.

| App | Role |
|---|---|
| **BzLink.Client** | Session UI on the remote PC. Listens on LAN / Tailscale (TCP **19500**), streams screen, accepts mouse/keyboard. |
| **BzLink.Master** | Controller UI (Windows WPF). LAN discovery and **Connect direct** by host + port. |
| **Android Master** | Kotlin controller on phone/tablet (`android/Master`). **Connect direct** to Client host:19500 over Tailscale or LAN. |

Connect over the **same LAN** or **Tailscale** (same account / tailnet). There is no internet pairing-code / Fly broker path in the apps.

## Deploy Client to a remote PC (Google Drive)

For an inexperienced helper when you can use their Gmail / Google Drive:

1. Upload **`BzLink.Client.exe`** to **their** Google Drive (from [publish](#build--publish-apps) or your build folder). If Drive blocks `.exe`, zip it first and upload the zip.
2. Right-click the file → **Share** → **Anyone with the link** → **Viewer** → copy the link.
3. They open the link in **Chrome** → **Download**.
4. They run `BzLink.Client.exe`. If Windows SmartScreen appears: **More info** → **Run anyway**.
5. Allow the **firewall / UAC** prompt when asked (needed so Master can reach the Client).
6. Note a **Direct / Tailscale** address shown in the Client window (e.g. `100.x.y.z` on port **19500**).
7. On your PC (or phone), run Master → enter that host → **Connect direct**.

## LAN / Tailscale direct connect

- Client listens on TCP **19500** (`0.0.0.0`) and shows local / Tailscale IPs in its window. UDP discovery (**19501**) remains for same-subnet LAN only — it does **not** cross Tailscale `/32` links.
- Windows Master: type Tailscale IP, MagicDNS name, or LAN IP in **Host**, port **19500**, click **Connect direct**.
- Android Master: on the home screen, enter host + port → **Connect direct**. Same Tailscale account (or same LAN) required on phone and Client PC.
- See Project doc `docs/tailscale-bz-link.md` for the UU PC Tailscale checklist.

## Solution layout

```
BzLink.sln
src/
  BzLink.Protocol/
  BzLink.Client/     WPF session UI + LAN agent
  BzLink.Master/     WPF controller
android/
  Master/            Kotlin / Compose Android Master (see android/Master/README.md)
```

(`BzLink.Broker` / `fly.toml` may still exist in the tree for historical reference; apps do not use them.)

## Build / publish apps

```powershell
cd C:\develop\BZ-Link
dotnet build BzLink.sln -c Release

dotnet publish src\BzLink.Client -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish\Client
dotnet publish src\BzLink.Master -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish\Master
Copy-Item publish\Client\BzLink.Client.exe . -Force
Copy-Item publish\Master\BzLink.Master.exe . -Force
```

Android:

```powershell
cd android\Master
.\gradlew.bat :app:assembleRelease
# APK: app\build\outputs\apk\release\app-release.apk
```

## Client autostart / firewall

- Firewall inbound TCP 19500 + UDP 19501 is **auto-ensured** on Client start (UAC once if needed).
- `--install-autostart` / `--uninstall-autostart` for HKCU Run (optional).

## Screen codecs

Master picker (lowest→highest quality): **JPEG**, **VP8** (default), **VP9**, **AV1**. Codec can be changed **during an active session** (Master sends `SetCodec`; Client recreates the encoder; Master decoder follows frame headers).

Client encodes with FFmpeg (`libvpx` / `libvpx-vp9` / `libaom-av1` via Sdcb.FFmpeg) using **realtime** presets (AV1 `usage=realtime`, VP8/VP9 `deadline=realtime`, row-mt/tiles, low-delay). Quality ladder targets **AV1 ≥ VP9 ≥ VP8**: bitrates ~1.8 / 1.4 / 1.0 Mbps, milder resolution/FPS caps (AV1 ~1280px / 7 FPS, VP9 ~1600px / 8 FPS), and less aggressive `cpu-used` on AV1/VP9 (6 / 7 vs VP8’s 8). If AV1/VP9 still overruns the frame budget, Client **auto-falls back to VP8**. Encoder init failure also falls back to VP8, then JPEG.

Typical LAN settings (VP8): ~1600px wide, ~8 FPS.

Capture/encode: Client uses **StretchBlt** straight to the encode size (not full-res BitBlt + GDI+ rescale), reuses capture buffers, **skips unchanged frames**, and **adapts FPS** when capture/encode overruns the budget (helps when Task Manager / high-motion UI keeps the desktop dirty).

## Privileges notes

- `SendInput` may not control UAC-elevated windows on the Client PC.
- Screen capture is GDI `StretchBlt` (scaled).

## Out of scope

Auth, E2E encryption, TURN/ICE direct peer, file transfer, internet relay without Tailscale/LAN.
