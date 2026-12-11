# PhoneMic — development notes

What a developer needs beyond the README: how the code is laid out, how to build and test it, the rules the code follows, what has been tested and what has not, and the ideas that were put aside. The protocol itself is described in the README.

## The two apps

PhoneMic makes an Android phone a Windows microphone. Both apps must be the same version (protocol version `Frame.PROTOCOL` on the phone, `Frame.Protocol` on the PC).

- **Android app** (`PhoneMicAndroid/`, Kotlin, Jetpack Compose, a foreground service) is the server: it records the microphone and streams it.
- **Windows app** (`PhoneMicWindows/`, C#, WPF, .NET 8, NAudio) is the client: it connects to the phone and plays the sound into a virtual audio cable; other programs record from the cable's other end.

Connections: Wi-Fi, USB (through `adb forward`), Wi-Fi Direct, Bluetooth (a fallback).

## Building

### Windows app

Needs the .NET SDK 8 or newer and, for USB mode, the Android SDK Platform-Tools on the build machine (the Android Studio install provides them).

Double-click `PhoneMicWindows/build.bat`. It:

1. checks the .NET SDK and copies `adb.exe`, `AdbWinApi.dll`, `AdbWinUsbApi.dll` and `NOTICE.txt` from the Android SDK (`%LOCALAPPDATA%\Android\Sdk\platform-tools`, or `%ANDROID_HOME%`) into `drivers\adb` (kept out of git);
2. runs the tests in `PhoneMicTests` — nothing is published if one fails;
3. publishes `dist\PhoneMic.exe` (single file, framework-dependent: needs the .NET Desktop Runtime 8+ x64; `RollForward` LatestMajor lets 9 or 10 run it), copies it as `dist\PhoneMicSetup.exe` (the same program is its own installer) and zips that;
4. installs it for the current user (a silent update when PhoneMic is already installed).

Everything goes to `build.log`. `PhoneMic.exe` embeds the virtual cable driver (`drivers\cable`), adb and `native\PhoneMicAec.dll`.

The exe is about 40 MB (13 MB zipped). Of that, 25 MB is `Microsoft.Windows.SDK.NET.dll`, the Windows API projection, used only for Bluetooth listing/RFCOMM and the DNS-SD watcher in `Transports.cs`. Replacing those few WinRT calls with Win32 ones (Winsock `AF_BTH`, the Bluetooth APIs, `DnsServiceBrowse`) and targeting plain `net8.0-windows` would bring it to about 15 MB.

### Echo canceller DLL

`PhoneMicWindows/native/PhoneMicAec.dll` is committed, so it only needs rebuilding when `aec_bridge.cpp` changes: on Linux or WSL, `pip install ziglang==0.17.1 meson ninja`, then `sh build-aec.sh`. It downloads webrtc-audio-processing 2.1 (from the crate `webrtc-audio-processing-sys` 2.1.0) and abseil 20240722.0 with meson wrapdb patch -3, checks their SHA-256, and cross-compiles for x86_64-windows-gnu. See `native/README.md`.

### Android app

Open `PhoneMicAndroid/` in Android Studio, or run `gradlew assembleDebug` there. The build uses AGP 9.2.1, Kotlin 2.2.10 and Gradle 9.4.1; the JDK toolchain (JetBrains 21) is downloaded by the foojay plugin when it is missing. `gradle.properties` keeps a few earlier AGP defaults the build still relies on.

Release builds are shrunk with R8 and signed with your own key. Create `app/keystore.properties` (never committed):

```
storeFile=phonemic-release.jks
storePassword=...
keyAlias=phonemic-key
keyPassword=...
```

and put the key file next to it. Keep both backed up: without them an installed app cannot be updated. Raise `versionCode` and `versionName` in `app/build.gradle.kts` with every release, together with the Windows app's version in `PhoneMic.csproj`.

## Tests

- `PhoneMicTests` (xUnit, 41 tests): jitter queue, compressor/limiter/gate, equalizer, encryption of
  frames and datagrams, pairing code and proof, audio sequencer, latency presets, the WebRTC echo canceller DLL, the echo reference timeline, effect switching. `dotnet test` in that folder (also run by `build.bat`).
- Android unit tests (`app/src/test`): `EqualizerVectorsTest` and `PairingVectorsTest`. Run with `gradlew test` or from Android Studio.
- Shared vectors keep the two apps in step: `dsp-vectors.json` (equalizer curves) is in both
  `PhoneMicTests/` and `PhoneMicAndroid/app/src/test/resources/`, written by `PhoneMicTests/dsp-vectors.py` from the textbook (RBJ) formulas; the pairing values in `PairingTests` and `PairingVectorsTest` are the same and were checked with Python's `hmac`/`hashlib`.

Without the Android SDK or Windows at hand, the code can still be checked partly: the non-Compose Kotlin files compile with `kotlinc` against an `android.jar` and small stubs (R, coroutines StateFlow, Concentus, `androidx.core.content.edit`), and tree-sitter parses C#, Kotlin and C++ for syntax.

## Rules the code follows

- **Sound effects are applied once.** With a PC connected, the PC applies the volume and every effect (in float, ahead of its limiter) and the phone sends the sound as recorded; the phone applies them itself only when no such PC is connected. Never both.
- **Push-to-talk is local.** With push-to-talk on, the phone stays unmuted and keeps sending; `PhoneMicEngine` silences the sound itself (5 ms ramps) while the shortcut is not held, so pressing and releasing act at once. After release, sound still on its way from the phone (about half the ping) is let through. The phone's own mute is separate and still goes through `Frame.Mute`.
- **Pairing keys are secrets.** They are never logged or printed; on the PC they are DPAPI-protected in `settings.json` (`%LOCALAPPDATA%\PhoneMic`).
- **Protocol changes go to both apps** (`Protocol.kt` / `Protocol.cs`, `MicService.kt` /
  `PhoneMicEngine.cs`), with `Frame.PROTOCOL` raised when old and new cannot talk to each other.
- **Line endings:** LF everywhere except `*.bat` (see `.gitattributes`). The driver package in
  `drivers/cable` is signed and must stay byte for byte as it is.
- **Comments** explain why, in plain words; every file starts with a short header saying what it holds.

## Architecture in brief

### Protocol (PMX2, version 3)

- TCP, default port 28282. Discovery: UDP 28283, broadcast and multicast group 239.255.42.99, plus mDNS / DNS-SD `_phonemic._tcp`. Quick connect by QR code for networks where searching finds nothing.
- Hello both ways (`PMX2`, nonce, ECDH P-256 key); session key = SHA-256 (shared ‖ phone nonce ‖ PC nonce). The version is in the phone's flags byte (upper four bits); the PC's first frame is `VERSION`.
- Frames: `uint16 length` + AES-256-GCM; plaintext = type byte + payload. Types: AUTH 0x01,
  REQUEST_APPROVAL 0x02, VERSION 0x03, MUTE 0x10, STATUS 0x11, GAIN 0x12, PING 0x13, PONG 0x14, DELAY 0x15, AUDIO_SETTINGS 0x16 (JSON, both ways), PROFILE 0x17, UDP 0x18, UDP_HELLO 0x19, LINK 0x1A, CALL 0x1B, OK 0x20, DENIED 0x21 (1 key, 2 declined, 3 version, 4 busy), AUDIO 0x30 (uint64 sequence + sound).
- Pairing: every phone has its own key; the PC keeps up to eight and sends one HMAC proof per key. The phone answers with its own proof (label "PMX3 phone") in OK; during approval both screens show a six-digit code (label "PMX3 code"). Bluetooth needs the key or approval too.
- Audio as datagrams (Wi-Fi and Wi-Fi Direct, Opus only): the PC sends `UDP`, the phone answers with a port, the PC sends `UDP_HELLO` datagrams carrying how many audio datagrams it has received. A datagram is an 8-byte counter + AES-GCM under the session key, nonce directions 3 (phone→PC) and 4 (PC→phone). The phone also sends each packet on TCP until the PC's count moves, when it has not moved for 0.7 s, and after pauses over 1 s. The PC's `AudioSequencer` plays the first copy of each sequence number, patches holes of up to five packets (FEC from the next packet, else concealment) and treats longer holes as stalls.
- Opus is encoded on the phone with Concentus, 10 ms packets (20 ms over Bluetooth); FEC for mono under 96 kbit/s, and for everything when the network is bad. `OpusEncoder.adapt` follows the PC's LINK reports (Wi-Fi only). USB sends 5 ms PCM blocks.

### Windows app (`PhoneMicWindows/`)

- `PhoneMicEngine.cs` — no WPF: connect loop, `RunSessionAsync` (session, datagram and flush tasks, `Deliver` pipeline, stats), player hot-swap, "hear myself" monitor, commands, events.
- `MainWindow.xaml(.cs)` — UI only: shows the engine's state; tray, hotkey, test loop, known phones, QR window, Windows mute sync, connection details.
- `Protocol.cs` — frames, `SecureChannel`, `DatagramCipher`, `Handshake`, `AudioDecoder`, noise filters.
- `AudioPlayer.cs` — `AudioPlayer` and `JitterQueue` (adaptive margin, gentle re-timing, cross-faded jumps after stalls); `LatencyPresets` (low / balanced / steady).
- `AudioSequencer.cs` — one order for the audio packets from TCP and UDP.
- `AudioEffects.cs` — rumble filter, expander gate, automatic gain, equalizer, de-esser, compressor with look-ahead limiter, spectral echo/reverb stage, the loopback echo reference and its timeline.
- `WebRtcAec.cs` — WebRTC AEC3 through `native/PhoneMicAec.dll`, fed in 10 ms lockstep.
- `Transports.cs` — TCP, USB/adb, Bluetooth, discovery, QR announce. `Log.cs` — log, `Settings`, `AudioState`, known phones.
- `MuteOverlay.cs` (mute indicator on top), `TakeLoop.cs` (record 5 s and tune by ear),
  `WifiStreamingMode.cs`, `WindowsMicMute.cs`, `DriverSetup.cs` / `AppSetup.cs` / `SetupWindow` (driver and installer), `Theme.cs`, `Glass.cs`, `EqGraph.cs`, `QrWindow.cs`, `Strings.cs` (English, Russian).

### Android app (`app/src/main/java/com/phonemic/app/`)

- `MicService.kt` — listeners, handshake and approval, the streaming loop, datagram link, call pause.
- `Protocol.kt` — frames, `SecureChannel`, `OpusEncoder`, `Pairing`.
- `VoiceEffects.kt` — the same effects as on the PC, used only when no PC applies them.
- `MicState.kt` — shared state and saved settings. `MainActivity.kt` — the Compose UI.
- `MicTileService.kt`, `WifiDirectHost.kt`, `MicDevices.kt`, `QuickConnect.kt`, `Palette.kt`.

## Testing by hand

Areas that have no automatic test and are worth checking before a release:

- first pairing (both screens show the same code), and a second phone on the same PC;
- Wi-Fi with datagrams (log lines "packets missing", "second copies"); the phone's Wi-Fi switched off mid-stream (the PC should reconnect);
- Bluetooth switched off and on while the phone app runs; PC sleep and wake;
- a normal call and an app voice call while streaming (the PC shows "paused: call on the phone");
- the three delay presets; "hear myself" with echo cancellation on;
- WebRTC echo cancellation in a real room (PC speakers playing, phone near them, talking over it), compared with its switch off (log line "WebRTC (AEC3): sound lowered by … dB lately");
- Wi-Fi Direct, which has had the least testing.

## Ideas put aside

- Native phone audio (Oboe/AAudio + libopus through JNI): only worth it for delays under about 50 ms.
- A dedicated virtual capture driver instead of the loopback cable (needs EV / WHQL signing).
- One key per PC on the phone, so a single PC can be revoked there.
- CI pipeline and automatic packaging.
- Automatic choice of connection.
- Smaller: low-period WASAPI output, headset-button mute, saving the test clip.

## Pitfalls met before

- `java.util.Properties` inside the Gradle `android {}` block does not resolve; it is imported at the top of `app/build.gradle.kts`.
- The code scanner (`play-services-code-scanner`) pulls in androidx.fragment 1.0, and lint then stops the release build (`InvalidFragmentVersionForActivityResult`); `androidx.fragment:fragment-ktx` is declared to replace it.
- A new PC app with an old phone app (or the other way round) misbehaves in odd ways; that is why both sides check the protocol version and say so on screen.
- Stopping a WASAPI capture waits for its thread (up to about 300 ms when nothing plays). Opening and closing the echo reference on the thread that receives the phone's sound caused half-second gaps, so it is done on worker threads; the log is written by a thread of its own for the same reason.
- AEC3's own metrics are not useful through this API (the delay is a remainder inside its filter), so
  the log reports the measured level drop instead.
