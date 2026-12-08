// The real-time half of AudioBalance for macOS.
//
// WHY C. On Windows the audio never passed through the program: every feature ended as a
// volume written to Windows' per-application mixer, or a line in Equalizer APO's config.
// macOS has neither a per-application mixer nor a system effect slot an unsigned program
// can use, so here each application's audio is taken with a Core Audio process tap
// (muted at the source) and played again by us, with its gain, its own limiter, the mix
// limiter and the output trim applied on the way. That puts this code on Core Audio's
// real-time I/O thread, where nothing may allocate, lock or wait. Plain C with C11
// atomics guarantees that; Swift's runtime (reference counting, exclusivity checks) does
// not, and a stall here is a click in every application at once.
//
// Everything in this header is portable C so it can be unit-tested anywhere. Only
// ab_ioproc, the adapter between Core Audio's buffer lists and ab_mixer_process, is
// macOS-specific.
//
// THREADING. Two kinds of caller:
//   - the I/O thread, which calls ab_mixer_process (through ab_ioproc) and nothing else;
//   - the control thread (the engine's serial queue), which calls everything else.
// They share only _Atomic fields and the single-producer/single-consumer rings. The
// input map and the sources' buffers are changed only while I/O is stopped.

#ifndef ABDSP_H
#define ABDSP_H

#include <stdint.h>
#include <stdbool.h>

#ifdef __APPLE__
#include <CoreAudio/CoreAudio.h>
#endif

#ifdef __cplusplus
extern "C" {
#endif

/// Most applications tapped at once. Each slot holds a one-second meter ring (about
/// 0.5 MB) only while it is in use.
#define AB_MAX_SOURCES 64

/// Most input streams the aggregate device may present (the output device's own inputs,
/// if any, plus one per tap).
#define AB_MAX_STREAMS 96

/// Frames processed per inner block. Core Audio buffers are normally 512 or smaller;
/// anything larger is processed in blocks of this size.
#define AB_BLOCK_FRAMES 1024

/// Longest look-ahead a limiter may have, in frames (about 10 ms at 96 kHz).
#define AB_MAX_LOOKAHEAD 1024

// ---- Public API (what Swift sees) -------------------------------------------------------
//
// The mixer is opaque here: Swift cannot import C11 _Atomic fields, and has no business
// touching the audio thread's state directly anyway. The structures are in ab_internal.h.

typedef struct ab_mixer ab_mixer;

ab_mixer *ab_mixer_create(double sample_rate);
void ab_mixer_destroy(ab_mixer *mixer);
double ab_mixer_sample_rate(const ab_mixer *mixer);

/// Readies a slot for a new application: buffers allocated, state cleared, gain starting
/// at target_gain so a new application does not fade in. Call while I/O is stopped.
bool ab_mixer_activate_source(ab_mixer *mixer, uint32_t slot, float target_gain);
/// Frees a slot. Call while I/O is stopped.
void ab_mixer_deactivate_source(ab_mixer *mixer, uint32_t slot);

/// Which source each input stream belongs to, in stream order; -1 ignores a stream. Call
/// while I/O is stopped.
void ab_mixer_set_input_map(ab_mixer *mixer, const int32_t *slots, uint32_t count);

/// Per application, control side.
void ab_mixer_set_source_gain(ab_mixer *mixer, uint32_t slot, float linear_gain);
/// The application's own limiter, linear. 0 switches it off.
void ab_mixer_set_source_ceiling(ab_mixer *mixer, uint32_t slot, float linear_ceiling);
/// Largest raw (pre-gain) sample since the last call.
float ab_mixer_take_source_peak(ab_mixer *mixer, uint32_t slot);
/// Share of the application's loud audio that is on its own ceiling, 0 to 1.
float ab_mixer_source_ceiling_fraction(ab_mixer *mixer, uint32_t slot);
/// Raw (pre-gain) stereo interleaved samples for the loudness meter. Returns samples read.
uint32_t ab_mixer_read_source_meter(ab_mixer *mixer, uint32_t slot, float *samples, uint32_t max_samples);
/// Drops anything waiting in a source's meter ring.
void ab_mixer_discard_source_meter(ab_mixer *mixer, uint32_t slot);

/// The mix stage. While levelling, the mix is multiplied by drive and held under ceiling by
/// the mix limiter; otherwise only the safety limiter acts.
void ab_mixer_set_levelling(ab_mixer *mixer, bool levelling, float drive, float ceiling);
/// The trim after the mix limiter, linear.
void ab_mixer_set_output_gain(ab_mixer *mixer, float linear_gain);
/// The finished output, stereo interleaved, for the output loudness meter.
uint32_t ab_mixer_read_output_meter(ab_mixer *mixer, float *samples, uint32_t max_samples);
float ab_mixer_take_output_peak(ab_mixer *mixer);

/// Sets the calibration phrase (copied); NULL clears it. Call while not calibrating.
bool ab_mixer_set_phrase(ab_mixer *mixer, const float *interleaved_stereo, uint32_t frames);
/// Calibration: applications follow their gains (the engine sets them to 0), mix processing
/// is off, and the phrase plays.
void ab_mixer_set_calibrating(ab_mixer *mixer, bool calibrating);

/// I/O cycles run so far; the engine logs it to show whether audio is flowing.
uint64_t ab_mixer_cycles(const ab_mixer *mixer);
/// Cycles where the aggregate presented more input streams than the map describes.
uint32_t ab_mixer_layout_mismatches(const ab_mixer *mixer);

/// The audio callback, without Core Audio types.
///   inputs[i] / input_channels[i]: one interleaved buffer per input stream, in stream order
///   outputs[i] / output_channels[i]: one interleaved buffer per output stream
/// The mix goes to the first two output channels; any others are silenced.
void ab_mixer_process(ab_mixer *mixer,
                      const float *const *inputs, const uint32_t *input_channels, uint32_t input_count,
                      float *const *outputs, const uint32_t *output_channels, uint32_t output_count,
                      uint32_t frames);

#ifdef __APPLE__
/// AudioDeviceIOProc for the aggregate device. client_data is the ab_mixer.
OSStatus ab_ioproc(AudioObjectID device,
                   const AudioTimeStamp *now,
                   const AudioBufferList *input_data,
                   const AudioTimeStamp *input_time,
                   AudioBufferList *output_data,
                   const AudioTimeStamp *output_time,
                   void *client_data);

/// ab_ioproc, typed as Core Audio's AudioDeviceIOProc, so Swift can hand it to
/// AudioDeviceCreateIOProcID without depending on how pointer nullability is imported.
AudioDeviceIOProc ab_ioproc_pointer(void);
#endif

#ifdef __cplusplus
}
#endif

#endif
