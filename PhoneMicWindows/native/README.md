# PhoneMicAec.dll

WebRTC's echo canceller (AEC3) for PhoneMic, as a small DLL with a plain C interface (`aec_bridge.cpp`,
interface version 1). `PhoneMic.csproj` embeds the DLL; `WebRtcAec.cs` unpacks it to
`%LOCALAPPDATA%\PhoneMic\native\<hash>\` and calls it.

- Source: webrtc-audio-processing 2.1 (freedesktop's copy of Google's WebRTC audio processing, BSD
  licence), taken from the Rust crate `webrtc-audio-processing-sys` 2.1.0; abseil-cpp 20240722.0 with
  meson wrapdb patch 20240722.0-3. `build-aec.sh` downloads them and checks their SHA-256.
- Build: on Linux or WSL, `pip install ziglang==0.17.1 meson ninja`, then `sh build-aec.sh`. It
  cross-compiles for 64-bit Windows (x86_64-windows-gnu) and writes `PhoneMicAec.dll` here. The DLL needs
  only Windows 10's own C runtime (UCRT), KERNEL32 and WINMM.
- Only echo cancellation is on; noise suppression, gain control and the high-pass filter stay off
  (PhoneMic has its own). The delay search uses 30 matched filters (`PM_AEC_FILTERS`) so echoes up to
  about 1.8 s away are found; WebRTC's default reaches about 0.4 s.
