#include <webrtc/modules/audio_processing/include/audio_processing.h>

namespace {
const webrtc::StreamConfig kStream(48000, 1);

void initialize(webrtc::AudioProcessing& apm) {
  apm.Initialize(webrtc::ProcessingConfig{{kStream, kStream, kStream, kStream}});
}

}

extern "C" __declspec(dllexport) void* wapm_create(int noise_level, int high_pass) {
  if (noise_level < -1 || noise_level > 3) {
    return nullptr;
  }
  rtc::scoped_refptr<webrtc::AudioProcessing> apm = webrtc::AudioProcessingBuilder().Create();
  if (!apm) {
    return nullptr;
  }
  webrtc::AudioProcessing::Config config;
  config.high_pass_filter.enabled = high_pass != 0;
  config.noise_suppression.enabled = noise_level >= 0;
  if (noise_level >= 0) {
    config.noise_suppression.level = static_cast<webrtc::AudioProcessing::Config::NoiseSuppression::Level>(noise_level);
  }
  apm->ApplyConfig(config);
  initialize(*apm);
  return apm.release();
}

extern "C" __declspec(dllexport) void* wapm_create_agc2(int high_pass, int adaptive, float headroom_db, float max_gain_db,
                                                        float initial_gain_db, float max_gain_change_db_per_second,
                                                        float max_output_noise_level_dbfs, float fixed_gain_db) {
  webrtc::AudioProcessing::Config config;
  config.high_pass_filter.enabled = high_pass != 0;
  config.gain_controller2.enabled = true;
  config.gain_controller2.adaptive_digital.enabled = adaptive != 0;
  config.gain_controller2.adaptive_digital.headroom_db = headroom_db;
  config.gain_controller2.adaptive_digital.max_gain_db = max_gain_db;
  config.gain_controller2.adaptive_digital.initial_gain_db = initial_gain_db;
  config.gain_controller2.adaptive_digital.max_gain_change_db_per_second = max_gain_change_db_per_second;
  config.gain_controller2.adaptive_digital.max_output_noise_level_dbfs = max_output_noise_level_dbfs;
  config.gain_controller2.fixed_digital.gain_db = fixed_gain_db;
  rtc::scoped_refptr<webrtc::AudioProcessing> apm = webrtc::AudioProcessingBuilder().Create();
  if (!apm) {
    return nullptr;
  }
  apm->ApplyConfig(config);
  if (apm->GetConfig().gain_controller2 != config.gain_controller2) {
    return nullptr;
  }
  initialize(*apm);
  return apm.release();
}

extern "C" __declspec(dllexport) int wapm_process(void* state, float* frame) {
  float* channels[1] = {frame};
  return static_cast<webrtc::AudioProcessing*>(state)->ProcessStream(channels, kStream, kStream, channels);
}

extern "C" __declspec(dllexport) void wapm_destroy(void* state) {
  if (state) {
    static_cast<webrtc::AudioProcessing*>(state)->Release();
  }
}
