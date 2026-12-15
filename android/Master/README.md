# BZ Link — Android Master

Kotlin / Jetpack Compose controller app. Enter the Client’s **4-digit pairing code**, connect through the Fly.io broker (`wss://bz-link.fly.dev/ws`), view JPEG screen frames full-screen, and send tap / drag / scroll / keyboard input.

Uses the same Master↔Client session protocol as the Windows WPF Master (broker JSON hello → framed binary Hello / HelloAck / Frame / Mouse* / KeyEvent / Disconnect). MVP requests **JPEG** in `HelloAck`. Frame decode is isolated behind `FrameDecoder` (`JpegDecoder` now; VP9/AV1 stubs for later).

## Requirements

- Android Studio Ladybug+ **or** JDK 17+ and Android SDK (API 35 / build-tools)
- `ANDROID_HOME` (or `sdk.dir` in `local.properties`) pointing at the SDK

## Build (debug APK)

From this folder (`android/Master`):

```bash
# Once: create local.properties if Android Studio did not
# echo "sdk.dir=/path/to/Android/Sdk" > local.properties

./gradlew :app:assembleDebug
```

APK output:

```text
app/build/outputs/apk/debug/app-debug.apk
```

Install on a device/emulator:

```bash
adb install -r app/build/outputs/apk/debug/app-debug.apk
```

Release (unsigned, for local testing):

```bash
./gradlew :app:assembleRelease
```

## Use

1. On the remote PC, run **BzLink.Client** and note the **4-digit** code.
2. Open **BZ Link Master** on Android, enter the code, tap **Connect / Свържи**.
3. Local cursor follows your finger. Tap = left click; free move = cursor only (no mouse button — won’t select text); long-press then release = right click; long-press then move = left-button drag. Pinch to zoom / two-finger pan when zoomed; edge auto-pan while zoomed; double-tap resets zoom. Keyboard icon opens the soft keyboard for typing.
4. **Disconnect / Прекрати** sends a clean `Disconnect` and closes the WebSocket.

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

Play Store listing, VP9/AV1 decode, LAN discovery, rewriting Windows Client/Master.
