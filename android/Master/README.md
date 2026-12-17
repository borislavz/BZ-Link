# BZ Link — Android Master

Kotlin / Jetpack Compose controller app. Enter the Client’s **4-digit pairing code**, connect through the Fly.io broker (`wss://bz-link.fly.dev/ws`), view JPEG screen frames full-screen, and send tap / drag / scroll / keyboard input.

Uses the same Master↔Client session protocol as the Windows WPF Master (broker JSON hello → framed binary Hello / HelloAck / Frame / Mouse* / KeyEvent / Clipboard / ClipboardRequest / Disconnect). Default HelloAck codec is **JPEG** (Android decode); codec can be switched from the top bar. Frame decode is isolated behind `FrameDecoder` (`JpegDecoder` now; VP9/AV1 stubs for later).

## Requirements

- Android Studio Ladybug+ **or** JDK 17+ and Android SDK (API 35 / build-tools)
- `ANDROID_HOME` (or `sdk.dir` in `local.properties`) pointing at the SDK

## Build (release APK)

From this folder (`android/Master`):

```bash
# Once: create local.properties if Android Studio did not
# echo "sdk.dir=/path/to/Android/Sdk" > local.properties

./gradlew :app:assembleRelease
```

APK output:

```text
app/build/outputs/apk/release/app-release.apk
```

**Signing:** the `release` build type is signed with the standard Android **debug keystore** (`~/.android/debug.keystore`, alias `androiddebugkey`) via `signingConfigs.releaseDev` in `app/build.gradle.kts`. That makes the APK installable for local/dev sideload. It is **not** a Play Store upload key — replace `releaseDev` with your own keystore before wider distribution.

Install:

```bash
adb install -r app/build/outputs/apk/release/app-release.apk
```

### Debug APK (optional)

```bash
./gradlew :app:assembleDebug
# → app/build/outputs/apk/debug/app-debug.apk
# versionName is 1.0.11-debug; applicationId ends with .debug
```

## Use

1. On the remote PC, run **BzLink.Client** and note the **4-digit** code (or the Tailscale/LAN address shown under the code).
2. Open **BZ Link Master** on Android.
   - **Internet:** top bar **Code** → **Enter** (Fly broker).
   - **LAN / Tailscale:** on the home screen enter host (Tailscale IP or MagicDNS) + port **19500** → **Connect direct** (no code). Phone and Client must share a Tailscale account or LAN.
3. Virtual cursor starts centered. Finger drag moves it **relatively** (never jumps under the finger). Tap anywhere = left click at the cursor; long-press = right click at the cursor. Free drag never holds a mouse button. Pinch to zoom / two-finger pan when zoomed; edge auto-pan while zoomed; double-tap resets zoom.
4. Text copy: **Select** toggle — drag a rectangle on the remote view; on release the Client gets a left-drag select, then Ctrl+C, then clipboard is pulled to the phone. **Copy** sends Ctrl+C on the Client (for an existing selection) and pulls Client clipboard → Android. **Paste** sends Android clipboard → Client.
5. **Disconnect** sends a clean `Disconnect`; **Exit** closes the app.

Override broker URL at build time by editing `DEFAULT_BROKER_WS` in `app/build.gradle.kts` (or set the constant used by `RemoteSession`).

## Layout

```text
android/Master/
  app/src/main/java/com/bzlink/master/
    protocol/     # message types, framing, broker JSON
    session/      # OkHttp WebSocket RemoteSession
    codec/        # FrameDecoder + JpegDecoder (+ VP9/AV1 stubs)
    input/        # Android keyCode → Windows VK
    ui/           # Compose screens + pinch-zoom surface
```

## Out of scope (this MVP)

Play Store listing, VP9/AV1 decode, UDP LAN discovery on Android, rewriting Windows Client/Master.
