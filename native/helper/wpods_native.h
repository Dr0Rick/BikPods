#ifndef WPODS_NATIVE_H
#define WPODS_NATIVE_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef void (__stdcall *wpn_adv_cb)(void* ctx, uint64_t address, uint8_t addressType,
                                     int16_t rssi, const uint8_t* data, uint32_t length);
int32_t __stdcall wpn_ble_start(wpn_adv_cb callback, void* ctx);
void __stdcall wpn_ble_stop(void);
int32_t __stdcall wpn_bt_connect_audio(uint64_t btAddress);
int32_t __stdcall wpn_bt_disconnect_audio(uint64_t btAddress);
int32_t __stdcall wpn_bt_disconnect_handsfree(uint64_t btAddress);

int32_t __stdcall wpn_media_pause_all(void);
int32_t __stdcall wpn_media_resume_paused(void);
int32_t __stdcall wpn_media_playing(void);
void __stdcall wpn_media_forget(void);
int32_t __stdcall wpn_audio_is_default_output(uint64_t btAddress);
int32_t __stdcall wpn_bt_handsfree_mic_in_use(uint64_t btAddress);
void __stdcall wpn_fp_set_ftz_daz(void);

typedef void (__stdcall *wpn_jitter_log_cb)(void* ctx, const wchar_t* line);
typedef struct wpn_jitter_stats {
    int64_t received;
    int64_t sent;
    int64_t concealed;
    int64_t dropouts;
    int64_t trimmed;
    int32_t delayMs;
} wpn_jitter_stats;
void* __stdcall wpn_jitter_create(wpn_jitter_log_cb log, void* ctx);
void __stdcall wpn_jitter_reset(void* jitter);
void __stdcall wpn_jitter_push(void* jitter, const int16_t* pcm, uint32_t count, int64_t pos);
void __stdcall wpn_jitter_pull(void* jitter, float* out, uint32_t count);
void __stdcall wpn_jitter_get_stats(void* jitter, wpn_jitter_stats* stats);

typedef void (__stdcall *wpn_mixer_event_cb)(void* ctx, int32_t kind, const wchar_t* id);
int32_t __stdcall wpn_mixer_init(wpn_mixer_event_cb callback, void* ctx);
void __stdcall wpn_mixer_shutdown(void);
typedef void (__stdcall *wpn_mixer_device_cb)(void* ctx, const wchar_t* id, const wchar_t* name, int32_t flow,
                                              uint32_t state, uint64_t pair, uint32_t flags);
int32_t __stdcall wpn_mixer_enum_devices(const uint64_t* pairs, uint32_t pairCount, wpn_mixer_device_cb cb,
                                         void* ctx);
int32_t __stdcall wpn_mixer_set_target(uint64_t btAddress);
int32_t __stdcall wpn_mixer_set_source(const wchar_t* id, float gain);
int32_t __stdcall wpn_mixer_remove_source(const wchar_t* id);
void __stdcall wpn_mixer_push_mic(const int16_t* pcm, uint32_t count, int64_t pos);

int32_t __stdcall wpn_loopback_open(uint64_t btAddress, void** capture, uint32_t* period);
int32_t __stdcall wpn_loopback_read(void* capture, float* out, uint32_t capacity, uint32_t timeoutMs);
void __stdcall wpn_loopback_close(void* capture);

void* __cdecl wpn_lc3_decoder_create(int frame_us, int sample_rate, int pcm_rate);
int __cdecl wpn_lc3_decode(void* decoder, const unsigned char* frame, int nbytes, float* pcm);
void __cdecl wpn_lc3_decoder_free(void* decoder);
void* __cdecl wpn_lc3_encoder_create(int frame_us, int sample_rate, int pcm_rate);
int __cdecl wpn_lc3_encode(void* encoder, const float* pcm, int nbytes, unsigned char* frame);
void __cdecl wpn_lc3_encoder_free(void* encoder);

#ifdef __cplusplus
}
#endif

#endif
