# BZ Link Android Master

Kotlin / Jetpack Compose controller app. Enter the Client’s **Tailscale or LAN host** (port **19500**), tap **Connect direct**, view JPEG screen frames full-screen, and send tap / drag / scroll / keyboard input.

Uses the same Master↔Client session protocol as the Windows WPF Master over **TCP** (Hello / HelloAck / Frame / Mouse* / KeyEvent / Clipboard / ClipboardRequest / Disconnect). Default HelloAck codec is **JPEG** (Android decode); codec can be switched from the top bar. Frame decode is isolated behind `FrameDecoder` (`JpegDecoder` now; VP9/AV1 stubs for later).

## Build

```powershell
cd C:\develop\BZ-Link\android\Master
.\gradlew.bat :app:assembleRelease
```

Release APK (debug-keystore signed for sideload):

`app\build\outputs\apk\release\app-release.apk`

## Connect

1. On the remote PC, run **BzLink.Client** and note a **Direct / Tailscale** address (port **19500**).
2. On the phone, join the **same Tailscale account** (or same LAN).
3. Open BZ Link Master → enter host (and port if needed) → **Connect direct**.

## Layout

```
app/src/main/java/com/bzlink/master/
  ui/           # Compose screens + ViewModel
  session/      # TCP RemoteSession, DirectEndpoint
  protocol/     # message types, framing
  codec/        # FrameDecoder
  input/        # Android → Windows VK mapping
```
