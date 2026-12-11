# PhoneMic — use an Android phone as a Windows microphone

PhoneMic turns an Android phone into a microphone for a Windows PC, over Wi-Fi, USB, Wi-Fi Direct or Bluetooth. The phone records, encrypts and streams its microphone; the PC plays the sound into a virtual audio cable, which other programs (Discord, Zoom, OBS, ...) use as a microphone. Both apps must be the same version.

<table>
  <tr>
    <td><img src="pc_example.gif" alt="PhoneMic on Windows" height="420"></td>
    <td><img src="phone_example.gif" alt="PhoneMic on Android" height="420"></td>
  </tr>
</table>

## Repository

| Folder | What |
|---|---|
| `PhoneMicAndroid/` | Android app (Kotlin, Jetpack Compose), Android 8.0 or newer. Open it in Android Studio. |
| `PhoneMicWindows/` | Windows app (C#, WPF, .NET 8), Windows 10/11 x64. Includes the virtual cable driver (`drivers/cable`) and the echo canceller DLL (`native/`). |
| `PhoneMicTests/` | Tests of the Windows app (xUnit), and `dsp-vectors.py`, which writes the equalizer vectors both apps are tested against. |
| `docs/DEVELOPMENT.md` | Notes for developers: building, testing, architecture, rules, open ideas. |

## Building

**Windows:** install the .NET SDK 8 or newer (and Android Studio or the Android SDK Platform-Tools, for adb), then double-click `PhoneMicWindows/build.bat`. It runs the tests, builds `dist/PhoneMic.exe`, copies it as the installer `dist/PhoneMicSetup.exe` and installs it for the current user. The app needs the .NET Desktop Runtime 8 or newer (x64) on the PC; when it is missing, Windows offers the download at start. The installer is about 40 MB (13 MB zipped).

**Android:** open `PhoneMicAndroid/` in Android Studio and run it, or `gradlew assembleDebug` in that folder. Release builds need your own signing key, see "Signing the Android app" below.

**Tests:** `dotnet test` in `PhoneMicTests/`; `gradlew test` in `PhoneMicAndroid/`.

## How it works

The phone is the server: it captures the microphone and streams it to the PC, which connects to it. The PC plays the audio into a virtual audio cable, and other programs record from the cable's other end.

Windows only gets a new microphone from a driver. PhoneMic carries the Microsoft-signed open-source **Unitra virtual audio cable** (`drivers\cable`, MIT) and installs it on request with one administrator prompt: PhoneMic plays into "Unitra Speaker", Discord/Zoom/OBS record from "Unitra Microphone". VB-CABLE and VoiceMeeter are used instead when they are already installed.

| Mode         | Transport                                                   | Audio                        |
|--------------|-------------------------------------------------------------|------------------------------|
| Wi-Fi        | TCP (default port 28282) + UDP for the audio; found by UDP broadcast/multicast on 28283 | Opus, 48 kHz |
| USB          | `adb forward` to the phone's port, then TCP on localhost     | uncompressed PCM, 48 kHz     |
| Wi-Fi Direct | Phone hosts a group; the PC joins it, TCP to 192.168.49.1 (+ UDP for the audio) | Opus, 48 kHz |
| Bluetooth    | RFCOMM, service b6f3c1a2-7d4e-4f8a-9c21-5e0a1d2b3c4d          | Opus, mono; a fallback       |

`drivers\adb` holds adb from Android SDK Platform-Tools (unmodified) for USB mode on PCs without Android tools; `build.bat` copies it from the Android SDK on the build machine.

## Protocol (PMX2, version 3)

1. Hello, both ways: `PMX2`, a 16-byte nonce and an ECDH P-256 public key (the PC adds its name). The phone's flags byte carries "a key or approval is needed" (bit 0, always set) and the protocol version (upper four bits).
2. Session key = SHA-256 (shared secret ‖ phone nonce ‖ PC nonce). Every frame after that is
   `uint16 length` + AES-256-GCM ciphertext; the plaintext is a type byte plus payload.
3. Version: the PC's first frame is `VERSION` (3). Both apps must speak the same version; a mismatch is reported on both screens with the app to update (`DENIED` 3 + the phone's version).
4. Admission, the same for Wi-Fi, USB and Bluetooth: the PC proves it knows the pairing key (HMAC over everything sent in the clear), or asks for approval. The phone then shows "Allow this PC?" with where the PC connects from and a six-digit code; the PC shows the same code (SHA-256 of the session key). Different codes mean someone is in the middle. At most four questions a minute are shown, and one on screen is never replaced by another PC's (both answered with `DENIED` 4, "busy"); a question whose PC has gone away is taken off the screen. Every phone has a key of its own; the PC keeps up to eight and sends one proof for each, and remembers each phone (id, name, last address, which key) in a list where one phone can be forgotten.
5. `OK`: codec, rate, channels, the key (after approval), which proof matched, the phone's own proof (HMAC with the label "PMX3 phone"), the phone's id and model name. The PC refuses a phone that cannot prove the key, so nobody else can stream into its microphone.
6. Frames: `AUDIO` (sequence number + sound), `MUTE`, `CALL` (paused for a call on the phone),
   `STATUS` (battery, gain, the Opus bitrate in use; every 30 s and on change, during calls too), `GAIN`, `PING`/`PONG`, `DELAY`, `LINK` (packets lost in short holes, in 1/1000, every 2 s), `AUDIO_SETTINGS` (the advanced audio settings as JSON, both ways), `PROFILE` (load/save a profile on the PC), `UDP` (see below).
7. Audio as datagrams (Wi-Fi, Opus): the PC sends `UDP`, the phone answers with a UDP port. The PC then sends `UDP_HELLO` datagrams to that port (ten a second at first, then four a second) carrying the number of audio datagrams it has received; the phone sends each Opus packet to where the hellos come from. A datagram is an 8-byte counter (= the packet's sequence number) + AES-256-GCM ciphertext under the session key, with nonce directions of its own (3 phone→PC, 4 PC→phone). Until the PC's count moves (and again when it has not moved for 0.7 s, or after a pause of over a second) the phone sends every packet on the TCP connection as well. The PC plays the first copy of every sequence number and drops the second and anything older (`AudioSequencer`). A packet that comes early waits up to 15 ms (at most
   two packets) for one that is only late, since datagrams can overtake each other; then holes of up to five packets are patched from the spare copy in the next packet (Opus in-band FEC) or by Opus loss concealment, longer ones are stalls.

Discovery: the PC sends `PHONEMIC_DISCOVER` (broadcast and to 239.255.42.99); the phone answers
`PHONEMIC_HERE:<port>:<id>:<model>`. The phone also registers `_phonemic._tcp` by mDNS / DNS-SD (TXT `id`, `model`), which Windows finds through its own DNS-SD discovery. The PC prefers the phone it connected to before (by id); when several answer a search started by hand, it asks which one.

Quick connect by QR code: the PC shows `phonemic://pc?h=<its addresses>&p=<udp port>&t=<token>`; the phone scans it (Google's code scanner, or the camera app opening the link) and sends `PHONEMIC_ANNOUNCE:<token>:<tcp port>:<id>:<model>` there; the PC answers `PHONEMIC_ANNOUNCED:<token>` and connects as usual. For networks where searching finds nothing.

Opus is encoded in the app (Concentus) in 10 ms packets, 20 ms over Bluetooth; USB sends 5 ms PCM blocks. Over Wi-Fi the phone follows the PC's `LINK` reports: with more loss it lowers the bitrate (to 75 % and 50 %) and carries more spare copies; it recovers one step per ten seconds ("Adapt to the network"). The volume slider and all effects are applied on the PC, ahead of the limiter; the phone applies them itself only when the connected PC does not, so never on both sides.

The muted state of the virtual microphone in Windows (Sound settings, a microphone key) and the phone's mute follow each other, if wanted.

The playback queue on the PC has three presets ("Delay or steadiness": low delay, balanced, steady) that set its margin, how far the margin may grow after gaps, and when a pile-up after a stall is jumped over.

## Audio processing

On the PC ("Advanced audio settings"): echo cancellation, reverb reduction, RNNoise noise suppression, rumble filter, noise gate, automatic volume, parametric equalizer, de-esser, compressor with limiter, three profiles. While connected the phone shows the same settings and changes them remotely; the PC applies them once.

Echo cancellation uses WebRTC's AEC3 (the canceller in Chrome and most video-call apps) by default: it removes the PC's sound that the phone's microphone picks up from the speakers, also while you talk, and finds the echo's delay itself (up to about 1.8 s), adding about 10 ms of delay. It comes from `PhoneMicAec.dll`, which is built into `PhoneMic.exe` and unpacked next to the log on first use. Switching off "Use WebRTC's echo canceller", or a DLL that cannot load, falls back to PhoneMic's simpler built-in one. To rebuild the DLL: `PhoneMicWindows/native/build-aec.sh` (Linux or WSL; see the comments in it). While echo cancellation listens, PhoneMic plays silence on the PC's playback device, so Windows keeps reporting its sound without breaks (nothing is heard).

Settings also has "Mute indicator on top of other windows": a small pill that shows whether the phone's microphone is on, muted or held for a call, also over games in borderless full screen. Click it to mute or unmute, drag it to move it, right-click to hide it. In the known-phones list, "Connect to this phone" switches to that phone over Wi-Fi.

## Signing the Android app

The release key (`*.jks`) and `app/keystore.properties` (key file name, alias, passwords) are not part of the repository (see `.gitignore`); `docs/DEVELOPMENT.md` shows the file's format. Keep your own copies and back them up: without them updates cannot be signed.

## Licence

PhoneMic is released under the MIT licence (`LICENSE`). Bundled and linked third-party software keeps its own licence: see `THIRD_PARTY_NOTICES.md`.
