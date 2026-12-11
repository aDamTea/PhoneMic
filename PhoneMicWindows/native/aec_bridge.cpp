// PhoneMic's bridge to WebRTC's audio processing (AEC3 echo cancellation only), with a plain C interface
// that C# can call. Built from webrtc-audio-processing 2.1 (freedesktop's copy of Google's WebRTC APM).
// Frames are exactly 10 ms. The PC's playback (render) is mono; the phone's sound (capture) may be stereo
// and is processed in place, interleaved, as floats from -1 to 1. The int functions return 0 on success,
// WebRTC's error code otherwise, and -1 for a null argument. See WebRtcAec.cs for the C# side.

#include <cstring>
#include <memory>
#include <vector>

#include "api/audio/audio_processing.h"
#include "api/audio/echo_canceller3_config.h"
#include "api/audio/echo_control.h"
#include "api/scoped_refptr.h"
#include "modules/audio_processing/aec3/echo_canceller3.h"

#if defined(_WIN32)
#define PM_EXPORT extern "C" __declspec(dllexport)
#else
#define PM_EXPORT extern "C" __attribute__((visibility("default")))
#endif

namespace {

// AEC3's delay search reaches about 0.4 s by default, enough for a phone's own speaker but not for
// PhoneMic, where the echo also crosses the network and the jitter buffer. More matched filters let it
// look further back: the 30 used here reach about 1.8 s (some 60 ms each); the cost is small on a PC.
#ifndef PM_AEC_FILTERS
#define PM_AEC_FILTERS 30
#endif

// Makes the AEC3 instances APM uses, with the longer delay search above (for one and for several channels).
class LongDelayFactory : public webrtc::EchoControlFactory {
 public:
  std::unique_ptr<webrtc::EchoControl> Create(int sample_rate_hz, int num_render_channels,
                                              int num_capture_channels) override {
    webrtc::EchoCanceller3Config config;
    config.delay.num_filters = PM_AEC_FILTERS;
    webrtc::EchoCanceller3Config multichannel = webrtc::EchoCanceller3::CreateDefaultMultichannelConfig();
    multichannel.delay.num_filters = PM_AEC_FILTERS;
    return std::make_unique<webrtc::EchoCanceller3>(config, multichannel, sample_rate_hz,
                                                    static_cast<size_t>(num_render_channels),
                                                    static_cast<size_t>(num_capture_channels));
  }
};

// One echo canceller: what the opaque handle of the C interface points to.
struct Aec {
  webrtc::scoped_refptr<webrtc::AudioProcessing> apm;  // WebRTC's audio processing, AEC3 only
  webrtc::StreamConfig render;         // the PC's playback: the stream's rate, mono
  webrtc::StreamConfig capture;        // the phone's sound: the stream's rate and channels
  int frames = 0;                      // samples per channel in 10 ms
  int channels = 1;
  std::vector<float> planes;           // capture, one plane per channel (APM wants planar data)
  std::vector<float*> pointers;        // start of each plane
  std::vector<float> render_plane;     // a copy of the playback frame (APM may change it)
};

}  // namespace

// Version of this interface, so PhoneMic can refuse a DLL it does not understand.
PM_EXPORT int pm_aec_version() { return 1; }

// A new echo canceller for the phone's stream: 8 to 192 kHz, mono or stereo. Only echo cancellation is
// on; everything else WebRTC could do is off, because PhoneMic does it itself. Null when the rate or the
// layout is not supported.
PM_EXPORT void* pm_aec_create(int sample_rate, int channels) {
  if (sample_rate < 8000 || sample_rate > 192000 || channels < 1 || channels > 2) return nullptr;
  auto aec = std::make_unique<Aec>();
  webrtc::AudioProcessing::Config config;
  config.echo_canceller.enabled = true;
  config.echo_canceller.mobile_mode = false;  // the full AEC3
  config.noise_suppression.enabled = false;   // PhoneMic has RNNoise
  config.gain_controller1.enabled = false;    // and its own gain control
  config.gain_controller2.enabled = false;
  config.high_pass_filter.enabled = false;    // AEC3 still applies the light filter it needs
  aec->apm = webrtc::AudioProcessingBuilder()
                 .SetConfig(config)
                 .SetEchoControlFactory(std::make_unique<LongDelayFactory>())
                 .Create();
  if (!aec->apm) return nullptr;
  aec->render = webrtc::StreamConfig(sample_rate, 1);
  aec->capture = webrtc::StreamConfig(sample_rate, static_cast<size_t>(channels));
  aec->frames = static_cast<int>(aec->capture.num_frames());
  aec->channels = channels;
  aec->planes.assign(static_cast<size_t>(aec->frames) * channels, 0.f);
  aec->pointers.resize(channels);
  for (int c = 0; c < channels; c++) aec->pointers[c] = aec->planes.data() + static_cast<size_t>(c) * aec->frames;
  aec->render_plane.assign(aec->frames, 0.f);
  if (aec->apm->Initialize() != 0) return nullptr;
  return aec.release();
}

// Samples per channel in one 10 ms frame.
PM_EXPORT int pm_aec_frame_size(void* handle) {
  return handle ? static_cast<Aec*>(handle)->frames : 0;
}

// 10 ms of what the PC plays (mono). Call before the capture frame it belongs with.
PM_EXPORT int pm_aec_render(void* handle, const float* mono) {
  auto* aec = static_cast<Aec*>(handle);
  if (!aec || !mono) return -1;
  std::memcpy(aec->render_plane.data(), mono, sizeof(float) * aec->frames);
  float* plane = aec->render_plane.data();
  return aec->apm->ProcessReverseStream(&plane, aec->render, aec->render, &plane);
}

// 10 ms of the phone's sound, interleaved, cleaned in place. delay_ms: a rough idea of the echo's delay
// (playback to capture), or -1 for none. AEC3 still finds the delay itself; it only starts from the hint
// after a reset. (Passing 0 would tell it the delay is 0, so -1 really sends nothing.)
PM_EXPORT int pm_aec_capture(void* handle, float* interleaved, int delay_ms) {
  auto* aec = static_cast<Aec*>(handle);
  if (!aec || !interleaved) return -1;
  const int n = aec->frames, channels = aec->channels;
  for (int i = 0; i < n; i++)
    for (int c = 0; c < channels; c++) aec->pointers[c][i] = interleaved[i * channels + c];
  if (delay_ms >= 0) aec->apm->set_stream_delay_ms(delay_ms);
  int result = aec->apm->ProcessStream(aec->pointers.data(), aec->capture, aec->capture, aec->pointers.data());
  for (int i = 0; i < n; i++)
    for (int c = 0; c < channels; c++) interleaved[i * channels + c] = aec->pointers[c][i];
  return result;
}

// Forgets what was learned (the echo path changed a lot).
PM_EXPORT void pm_aec_reset(void* handle) {
  if (handle) static_cast<Aec*>(handle)->apm->Initialize();
}

// Frees an echo canceller (null is fine).
PM_EXPORT void pm_aec_destroy(void* handle) { delete static_cast<Aec*>(handle); }
