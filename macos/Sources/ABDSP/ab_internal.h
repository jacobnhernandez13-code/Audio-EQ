// Internal structures of the real-time mixer. Not part of the module's public header:
// see ABDSP.h for why.

#ifndef AB_INTERNAL_H
#define AB_INTERNAL_H

#include "ABDSP.h"

// ---- Single-producer / single-consumer ring of floats ----------------------------------

typedef struct ab_ring {
    float *data;
    uint32_t capacity;              // a power of two
    _Atomic uint32_t write_index;   // only the producer writes this
    _Atomic uint32_t read_index;    // only the consumer writes this
} ab_ring;

bool ab_ring_init(ab_ring *ring, uint32_t minimum_capacity);
void ab_ring_free(ab_ring *ring);
/// Producer. Writes what fits and drops the rest; the meter would rather lose a block
/// than have the audio thread wait for it.
uint32_t ab_ring_write(ab_ring *ring, const float *samples, uint32_t count);
/// Consumer. Returns how many samples were read.
uint32_t ab_ring_read(ab_ring *ring, float *samples, uint32_t max_count);
/// Consumer. Throws away anything waiting.
void ab_ring_discard(ab_ring *ring);

// ---- Look-ahead peak limiter -------------------------------------------------------------
//
// Stereo-linked. The signal is delayed by the look-ahead; the gain needed to keep each
// frame under the ceiling is held at its minimum over a window as long as the
// look-ahead, then averaged over the same length. Hold-then-average guarantees the gain
// is already down to what a peak needs by the time that peak leaves the delay line, with
// a ramp instead of a step, so nothing gets through and nothing clicks. Release is a
// one-pole rise back toward unity.

typedef struct ab_limiter {
    uint32_t lookahead;             // frames, >= 1
    float release_coefficient;      // per frame

    // delay line, stereo
    float delay_l[AB_MAX_LOOKAHEAD];
    float delay_r[AB_MAX_LOOKAHEAD];
    uint32_t delay_position;

    // monotonic deque for the running minimum of the required gain
    float min_values[AB_MAX_LOOKAHEAD];
    uint64_t min_times[AB_MAX_LOOKAHEAD];
    uint32_t min_head, min_count;
    uint64_t time;

    // running average of the held gain
    float average_ring[AB_MAX_LOOKAHEAD];
    uint32_t average_position;
    double average_sum;

    float gain;                     // after release smoothing
    float last_reduction;           // smallest gain of the last block, for diagnostics
} ab_limiter;

void ab_limiter_init(ab_limiter *limiter, double sample_rate, double lookahead_ms, double release_ms);
void ab_limiter_reset(ab_limiter *limiter);
/// Processes in place. drive multiplies the input first; ceiling is linear and must be > 0.
void ab_limiter_process(ab_limiter *limiter, float *left, float *right, uint32_t frames,
                        float drive, float ceiling);

// ---- One application -------------------------------------------------------------------

typedef struct ab_source {
    // control -> audio
    _Atomic float target_gain;      // EqualizationGain * UserGain * DuckGain, linear
    _Atomic float ceiling;          // the application's own limiter, linear; 0 = off
    _Atomic int enabled;

    // audio -> control
    _Atomic float peak;             // largest raw sample since the control side last took it
    _Atomic float ceiling_fraction; // share of LOUD audio that reached the ceiling (see .c)
    _Atomic uint32_t dropped;       // meter samples lost because the ring was full

    // audio thread only
    float gain;                     // the gain actually being applied, ramping to target
    ab_limiter limiter;
    float fraction_state;

    // raw, pre-gain stereo samples for the loudness meter
    ab_ring meter;
} ab_source;

// ---- The mixer ---------------------------------------------------------------------------

struct ab_mixer {
    double sample_rate;
    float gain_coefficient;         // one-pole smoothing for application gains

    ab_source sources[AB_MAX_SOURCES];

    // which source each input stream of the aggregate device feeds; -1 = ignore
    int32_t input_map[AB_MAX_STREAMS];
    uint32_t input_map_count;

    // mix stage, control -> audio
    _Atomic int levelling;          // drive the mix into its limiter
    _Atomic float mix_drive;        // linear, used while levelling
    _Atomic float mix_ceiling;      // linear
    _Atomic float output_gain;      // the trim after the mix limiter, linear
    _Atomic int calibrating;        // mix processing off, calibration phrase on

    // audio thread only
    float applied_output_gain;
    ab_limiter mix_limiter;
    ab_limiter safety_limiter;
    float mix_l[AB_BLOCK_FRAMES];
    float mix_r[AB_BLOCK_FRAMES];
    float source_l[AB_BLOCK_FRAMES];
    float source_r[AB_BLOCK_FRAMES];
    float interleaved[AB_BLOCK_FRAMES * 2];

    // the finished output, for the output loudness meter
    ab_ring output_meter;
    _Atomic float output_peak;

    // calibration phrase, stereo interleaved, looped. Set while I/O is stopped or while
    // calibrating is 0.
    float *phrase;
    uint32_t phrase_frames;
    uint32_t phrase_position;

    _Atomic uint64_t cycles;        // I/O cycles run, for "is audio flowing" diagnostics
    _Atomic uint32_t overloads;     // cycles where the input layout did not match the map
};



#endif
