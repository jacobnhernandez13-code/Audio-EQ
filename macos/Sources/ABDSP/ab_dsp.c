// The real-time mixer. See ABDSP.h for why this is C and what may call what.
//
// Nothing below allocates, locks or waits except the functions documented as "call while
// I/O is stopped", which the engine only calls with the aggregate device's I/O stopped.

#include "ab_internal.h"

#include <math.h>
#include <stdatomic.h>
#include <stdlib.h>
#include <string.h>

// ---- Ring --------------------------------------------------------------------------------

bool ab_ring_init(ab_ring *ring, uint32_t minimum_capacity)
{
    uint32_t capacity = 1;
    while (capacity < minimum_capacity) capacity <<= 1;

    ring->data = (float *)calloc(capacity, sizeof(float));
    if (ring->data == NULL) return false;

    ring->capacity = capacity;
    atomic_store(&ring->write_index, 0);
    atomic_store(&ring->read_index, 0);
    return true;
}

void ab_ring_free(ab_ring *ring)
{
    free(ring->data);
    ring->data = NULL;
    ring->capacity = 0;
}

uint32_t ab_ring_write(ab_ring *ring, const float *samples, uint32_t count)
{
    if (ring->data == NULL) return 0;

    uint32_t write = atomic_load_explicit(&ring->write_index, memory_order_relaxed);
    uint32_t read = atomic_load_explicit(&ring->read_index, memory_order_acquire);
    uint32_t free_space = ring->capacity - (write - read);
    if (count > free_space) count = free_space;

    uint32_t mask = ring->capacity - 1;
    for (uint32_t i = 0; i < count; i++) ring->data[(write + i) & mask] = samples[i];

    atomic_store_explicit(&ring->write_index, write + count, memory_order_release);
    return count;
}

uint32_t ab_ring_read(ab_ring *ring, float *samples, uint32_t max_count)
{
    if (ring->data == NULL) return 0;

    uint32_t read = atomic_load_explicit(&ring->read_index, memory_order_relaxed);
    uint32_t write = atomic_load_explicit(&ring->write_index, memory_order_acquire);
    uint32_t available = write - read;
    if (available > max_count) available = max_count;

    uint32_t mask = ring->capacity - 1;
    for (uint32_t i = 0; i < available; i++) samples[i] = ring->data[(read + i) & mask];

    atomic_store_explicit(&ring->read_index, read + available, memory_order_release);
    return available;
}

void ab_ring_discard(ab_ring *ring)
{
    uint32_t write = atomic_load_explicit(&ring->write_index, memory_order_acquire);
    atomic_store_explicit(&ring->read_index, write, memory_order_release);
}

// ---- Limiter -----------------------------------------------------------------------------

/// A ceiling high enough that nothing reaches it: how a limiter is "off" without leaving
/// the signal path. It stays in the path either way so that switching it on or off never
/// changes the delay, which would be heard as a jump.
#define AB_NO_CEILING 1.0e9f

void ab_limiter_init(ab_limiter *limiter, double sample_rate, double lookahead_ms, double release_ms)
{
    memset(limiter, 0, sizeof(*limiter));

    double frames = sample_rate * lookahead_ms / 1000.0;
    uint32_t lookahead = (uint32_t)(frames + 0.5);
    if (lookahead < 1) lookahead = 1;
    if (lookahead > AB_MAX_LOOKAHEAD) lookahead = AB_MAX_LOOKAHEAD;
    limiter->lookahead = lookahead;

    double release_frames = sample_rate * release_ms / 1000.0;
    if (release_frames < 1.0) release_frames = 1.0;
    limiter->release_coefficient = (float)(1.0 - exp(-1.0 / release_frames));

    ab_limiter_reset(limiter);
}

void ab_limiter_reset(ab_limiter *limiter)
{
    memset(limiter->delay_l, 0, sizeof(limiter->delay_l));
    memset(limiter->delay_r, 0, sizeof(limiter->delay_r));
    limiter->delay_position = 0;

    limiter->min_head = 0;
    limiter->min_count = 0;
    limiter->time = 0;

    for (uint32_t i = 0; i < AB_MAX_LOOKAHEAD; i++) limiter->average_ring[i] = 1.0f;
    limiter->average_position = 0;
    limiter->average_sum = (double)limiter->lookahead;

    limiter->gain = 1.0f;
    limiter->last_reduction = 1.0f;
}

void ab_limiter_process(ab_limiter *limiter, float *left, float *right, uint32_t frames,
                        float drive, float ceiling)
{
    const uint32_t n = limiter->lookahead;
    float smallest = 1.0f;

    for (uint32_t i = 0; i < frames; i++) {
        float l = left[i] * drive;
        float r = right[i] * drive;

        // The gain this frame needs, on its own.
        float peak = fmaxf(fabsf(l), fabsf(r));
        float required = peak > ceiling ? ceiling / peak : 1.0f;

        // Running minimum over the last n frames (monotonic deque, oldest at the head).
        uint64_t now = limiter->time++;
        while (limiter->min_count > 0) {
            uint32_t tail = (limiter->min_head + limiter->min_count - 1) % n;
            if (limiter->min_values[tail] < required) break;
            limiter->min_count--;
        }
        uint32_t slot = (limiter->min_head + limiter->min_count) % n;
        limiter->min_values[slot] = required;
        limiter->min_times[slot] = now;
        limiter->min_count++;
        while (limiter->min_times[limiter->min_head] + n <= now) {
            limiter->min_head = (limiter->min_head + 1) % n;
            limiter->min_count--;
        }
        float held = limiter->min_values[limiter->min_head];

        // Average of the held gain over the same n frames: turns the step into a ramp
        // that has fully arrived by the time the peak comes out of the delay line.
        limiter->average_sum += held - limiter->average_ring[limiter->average_position];
        limiter->average_ring[limiter->average_position] = held;
        limiter->average_position = (limiter->average_position + 1) % n;
        float average = (float)(limiter->average_sum / n);
        if (average > 1.0f) average = 1.0f;

        // Down at once (the ramp already makes it smooth), up on the release.
        if (average < limiter->gain) limiter->gain = average;
        else limiter->gain += (average - limiter->gain) * limiter->release_coefficient;

        if (limiter->gain < smallest) smallest = limiter->gain;

        // Delay of n - 1 frames: write, then read the oldest.
        uint32_t position = limiter->delay_position;
        limiter->delay_l[position] = l;
        limiter->delay_r[position] = r;
        uint32_t oldest = (position + 1) % n;
        limiter->delay_position = oldest;

        float out_l = limiter->delay_l[oldest] * limiter->gain;
        float out_r = limiter->delay_r[oldest] * limiter->gain;

        // Last resort against rounding in the running sum. Never expected to act.
        if (out_l > ceiling) out_l = ceiling; else if (out_l < -ceiling) out_l = -ceiling;
        if (out_r > ceiling) out_r = ceiling; else if (out_r < -ceiling) out_r = -ceiling;

        left[i] = out_l;
        right[i] = out_r;
    }

    limiter->last_reduction = smallest;
}

// ---- Mixer -------------------------------------------------------------------------------

// Look-ahead and release for the three limiters. The application limiter and the mix
// limiter stand in for the two LoudMax instances on Windows (pre-mix and post-mix), and
// use similar timing: a few milliseconds of look-ahead, a release short enough not to
// leave a hole after a bang and long enough not to distort low notes.
#define AB_SOURCE_LOOKAHEAD_MS 2.0
#define AB_SOURCE_RELEASE_MS 80.0
#define AB_MIX_LOOKAHEAD_MS 3.0
#define AB_MIX_RELEASE_MS 120.0
#define AB_SAFETY_LOOKAHEAD_MS 1.5
#define AB_SAFETY_RELEASE_MS 50.0

/// Where the safety limiter holds the finished output: -0.2 dBFS. Always on, because
/// unlike Windows, boost here is real gain inside our own path, and two boosted
/// applications playing at once could otherwise go over full scale and crackle.
#define AB_SAFETY_CEILING 0.977f

/// A second of stereo at 48 kHz, rounded up. The engine drains it every 50 ms.
#define AB_METER_RING_SAMPLES (96000u * 2u)

static float one_pole(double sample_rate, double milliseconds)
{
    double frames = sample_rate * milliseconds / 1000.0;
    if (frames < 1.0) frames = 1.0;
    return (float)(1.0 - exp(-1.0 / frames));
}

ab_mixer *ab_mixer_create(double sample_rate)
{
    if (!(sample_rate > 0.0)) return NULL;

    ab_mixer *mixer = (ab_mixer *)calloc(1, sizeof(ab_mixer));
    if (mixer == NULL) return NULL;

    mixer->sample_rate = sample_rate;

    // 10 ms: long enough that a gain change from the 50 ms control tick is a glide rather
    // than a step (which would click), short enough that ducking still reacts in time.
    mixer->gain_coefficient = one_pole(sample_rate, 10.0);

    for (uint32_t i = 0; i < AB_MAX_SOURCES; i++) {
        atomic_store(&mixer->sources[i].enabled, 0);
        atomic_store(&mixer->sources[i].target_gain, 1.0f);
        atomic_store(&mixer->sources[i].ceiling, 0.0f);
    }

    for (uint32_t i = 0; i < AB_MAX_STREAMS; i++) mixer->input_map[i] = -1;

    atomic_store(&mixer->levelling, 0);
    atomic_store(&mixer->mix_drive, 1.0f);
    atomic_store(&mixer->mix_ceiling, 1.0f);
    atomic_store(&mixer->output_gain, 1.0f);
    atomic_store(&mixer->calibrating, 0);
    mixer->applied_output_gain = 1.0f;

    ab_limiter_init(&mixer->mix_limiter, sample_rate, AB_MIX_LOOKAHEAD_MS, AB_MIX_RELEASE_MS);
    ab_limiter_init(&mixer->safety_limiter, sample_rate, AB_SAFETY_LOOKAHEAD_MS, AB_SAFETY_RELEASE_MS);

    if (!ab_ring_init(&mixer->output_meter, AB_METER_RING_SAMPLES)) {
        free(mixer);
        return NULL;
    }

    return mixer;
}

void ab_mixer_destroy(ab_mixer *mixer)
{
    if (mixer == NULL) return;

    for (uint32_t i = 0; i < AB_MAX_SOURCES; i++) ab_ring_free(&mixer->sources[i].meter);
    ab_ring_free(&mixer->output_meter);
    free(mixer->phrase);
    free(mixer);
}

double ab_mixer_sample_rate(const ab_mixer *mixer)
{
    return mixer->sample_rate;
}

bool ab_mixer_activate_source(ab_mixer *mixer, uint32_t slot, float target_gain)
{
    if (slot >= AB_MAX_SOURCES) return false;
    ab_source *source = &mixer->sources[slot];

    if (source->meter.data == NULL && !ab_ring_init(&source->meter, AB_METER_RING_SAMPLES))
        return false;

    ab_ring_discard(&source->meter);
    ab_limiter_init(&source->limiter, mixer->sample_rate, AB_SOURCE_LOOKAHEAD_MS, AB_SOURCE_RELEASE_MS);

    source->gain = target_gain;
    source->fraction_state = 0.0f;
    atomic_store(&source->target_gain, target_gain);
    atomic_store(&source->ceiling, 0.0f);
    atomic_store(&source->peak, 0.0f);
    atomic_store(&source->ceiling_fraction, 0.0f);
    atomic_store(&source->dropped, 0);
    atomic_store(&source->enabled, 1);
    return true;
}

void ab_mixer_deactivate_source(ab_mixer *mixer, uint32_t slot)
{
    if (slot >= AB_MAX_SOURCES) return;
    ab_source *source = &mixer->sources[slot];

    atomic_store(&source->enabled, 0);
    ab_ring_free(&source->meter);
}

void ab_mixer_set_input_map(ab_mixer *mixer, const int32_t *slots, uint32_t count)
{
    if (count > AB_MAX_STREAMS) count = AB_MAX_STREAMS;

    for (uint32_t i = 0; i < AB_MAX_STREAMS; i++) mixer->input_map[i] = -1;

    for (uint32_t i = 0; i < count; i++) {
        int32_t slot = slots[i];
        if (slot < 0 || slot >= AB_MAX_SOURCES) continue;

        // One stream per source. A source's limiter and gain ramp are state; running two
        // streams through the same state would corrupt both.
        bool taken = false;
        for (uint32_t j = 0; j < i; j++) if (mixer->input_map[j] == slot) taken = true;
        if (!taken) mixer->input_map[i] = slot;
    }

    mixer->input_map_count = count;
}

void ab_mixer_set_source_gain(ab_mixer *mixer, uint32_t slot, float linear_gain)
{
    if (slot >= AB_MAX_SOURCES) return;
    if (!(linear_gain >= 0.0f)) linear_gain = 0.0f;   // also catches NaN
    atomic_store_explicit(&mixer->sources[slot].target_gain, linear_gain, memory_order_relaxed);
}

void ab_mixer_set_source_ceiling(ab_mixer *mixer, uint32_t slot, float linear_ceiling)
{
    if (slot >= AB_MAX_SOURCES) return;
    if (!(linear_ceiling > 0.0f)) linear_ceiling = 0.0f;
    atomic_store_explicit(&mixer->sources[slot].ceiling, linear_ceiling, memory_order_relaxed);
}

float ab_mixer_take_source_peak(ab_mixer *mixer, uint32_t slot)
{
    if (slot >= AB_MAX_SOURCES) return 0.0f;
    return atomic_exchange_explicit(&mixer->sources[slot].peak, 0.0f, memory_order_relaxed);
}

float ab_mixer_source_ceiling_fraction(ab_mixer *mixer, uint32_t slot)
{
    if (slot >= AB_MAX_SOURCES) return 0.0f;
    return atomic_load_explicit(&mixer->sources[slot].ceiling_fraction, memory_order_relaxed);
}

uint32_t ab_mixer_read_source_meter(ab_mixer *mixer, uint32_t slot, float *samples, uint32_t max_samples)
{
    if (slot >= AB_MAX_SOURCES) return 0;
    return ab_ring_read(&mixer->sources[slot].meter, samples, max_samples & ~1u);
}

void ab_mixer_discard_source_meter(ab_mixer *mixer, uint32_t slot)
{
    if (slot >= AB_MAX_SOURCES) return;
    ab_ring_discard(&mixer->sources[slot].meter);
}

void ab_mixer_set_levelling(ab_mixer *mixer, bool levelling, float drive, float ceiling)
{
    if (!(drive > 0.0f)) drive = 1.0f;
    if (!(ceiling > 0.0f)) ceiling = 1.0f;
    atomic_store_explicit(&mixer->mix_drive, drive, memory_order_relaxed);
    atomic_store_explicit(&mixer->mix_ceiling, ceiling, memory_order_relaxed);
    atomic_store_explicit(&mixer->levelling, levelling ? 1 : 0, memory_order_relaxed);
}

void ab_mixer_set_output_gain(ab_mixer *mixer, float linear_gain)
{
    if (!(linear_gain >= 0.0f)) linear_gain = 0.0f;
    atomic_store_explicit(&mixer->output_gain, linear_gain, memory_order_relaxed);
}

uint32_t ab_mixer_read_output_meter(ab_mixer *mixer, float *samples, uint32_t max_samples)
{
    return ab_ring_read(&mixer->output_meter, samples, max_samples & ~1u);
}

float ab_mixer_take_output_peak(ab_mixer *mixer)
{
    return atomic_exchange_explicit(&mixer->output_peak, 0.0f, memory_order_relaxed);
}

bool ab_mixer_set_phrase(ab_mixer *mixer, const float *interleaved_stereo, uint32_t frames)
{
    float *copy = NULL;

    if (interleaved_stereo != NULL && frames > 0) {
        copy = (float *)malloc((size_t)frames * 2 * sizeof(float));
        if (copy == NULL) return false;
        memcpy(copy, interleaved_stereo, (size_t)frames * 2 * sizeof(float));
    }

    float *old = mixer->phrase;
    mixer->phrase = copy;
    mixer->phrase_frames = copy != NULL ? frames : 0;
    mixer->phrase_position = 0;
    free(old);
    return true;
}

void ab_mixer_set_calibrating(ab_mixer *mixer, bool calibrating)
{
    if (calibrating) mixer->phrase_position = 0;
    atomic_store_explicit(&mixer->calibrating, calibrating ? 1 : 0, memory_order_release);
}

uint64_t ab_mixer_cycles(const ab_mixer *mixer)
{
    return atomic_load_explicit(&mixer->cycles, memory_order_relaxed);
}

uint32_t ab_mixer_layout_mismatches(const ab_mixer *mixer)
{
    return atomic_load_explicit(&mixer->overloads, memory_order_relaxed);
}

/// Raises an atomic maximum. The control side resets it to zero with an exchange; a
/// compare-and-swap loop means a reset in the middle can never be overwritten by a stale
/// larger value from before it.
static void raise_peak(_Atomic float *target, float value)
{
    float current = atomic_load_explicit(target, memory_order_relaxed);
    while (value > current) {
        if (atomic_compare_exchange_weak_explicit(target, &current, value,
                                                  memory_order_relaxed, memory_order_relaxed))
            break;
    }
}

/// One stream's share of one block: meter it raw, apply its gain and its own limiter, and
/// add it to the mix.
static void process_source(ab_mixer *mixer, ab_source *source, const float *input,
                           uint32_t channels, uint32_t frames, bool calibrating)
{
    float *l = mixer->source_l;
    float *r = mixer->source_r;
    float raw_peak = 0.0f;

    for (uint32_t i = 0; i < frames; i++) {
        float a = input[i * channels];
        float b = channels >= 2 ? input[i * channels + 1] : a;
        l[i] = a;
        r[i] = b;
        mixer->interleaved[2 * i] = a;
        mixer->interleaved[2 * i + 1] = b;
        float m = fmaxf(fabsf(a), fabsf(b));
        if (m > raw_peak) raw_peak = m;
    }

    // Measured BEFORE our gain. On Windows the capture came after the application's
    // volume, and the volume had to be divided back out; here the meter simply hears the
    // application as it sent its audio.
    uint32_t wanted = frames * 2;
    uint32_t written = ab_ring_write(&source->meter, mixer->interleaved, wanted);
    if (written < wanted) atomic_fetch_add_explicit(&source->dropped, wanted - written, memory_order_relaxed);
    raise_peak(&source->peak, raw_peak);

    float target = atomic_load_explicit(&source->target_gain, memory_order_relaxed);
    float gain = source->gain;
    float k = mixer->gain_coefficient;
    float post_peak = 0.0f;

    for (uint32_t i = 0; i < frames; i++) {
        gain += (target - gain) * k;
        l[i] *= gain;
        r[i] *= gain;
        float m = fmaxf(fabsf(l[i]), fabsf(r[i]));
        if (m > post_peak) post_peak = m;
    }
    if (fabsf(gain - target) < 1.0e-6f) gain = target;
    source->gain = gain;

    // The application's own limiter: a ceiling and nothing else, no gain of its own.
    // Off during calibration, which judges the reference with nothing processing it.
    float ceiling = calibrating ? 0.0f : atomic_load_explicit(&source->ceiling, memory_order_relaxed);

    if (ceiling > 0.0f) {
        // How much of this application's LOUD audio is on the ceiling - the same count,
        // with the same constants, as ProcessCaptureStream.TrackCeiling on Windows, which
        // explains it at length. In short: only blocks within 12 dB of the ceiling count,
        // because counting the quiet ones too (breaths, pauses) diluted the figure exactly
        // when an application was most over-driven. "On" is within half a decibel.
        if (post_peak >= ceiling * 0.25f) {
            float hit = post_peak >= ceiling * 0.944f ? 1.0f : 0.0f;
            source->fraction_state += (hit - source->fraction_state) * 0.02f;
            atomic_store_explicit(&source->ceiling_fraction, source->fraction_state, memory_order_relaxed);
        }
    } else if (source->fraction_state != 0.0f) {
        source->fraction_state = 0.0f;
        atomic_store_explicit(&source->ceiling_fraction, 0.0f, memory_order_relaxed);
    }

    ab_limiter_process(&source->limiter, l, r, frames, 1.0f, ceiling > 0.0f ? ceiling : AB_NO_CEILING);

    for (uint32_t i = 0; i < frames; i++) {
        mixer->mix_l[i] += l[i];
        mixer->mix_r[i] += r[i];
    }
}

static void process_block(ab_mixer *mixer,
                          const float *const *inputs, const uint32_t *input_channels, uint32_t input_count,
                          float *const *outputs, const uint32_t *output_channels, uint32_t output_count,
                          uint32_t offset, uint32_t frames)
{
    bool calibrating = atomic_load_explicit(&mixer->calibrating, memory_order_acquire) != 0;

    memset(mixer->mix_l, 0, frames * sizeof(float));
    memset(mixer->mix_r, 0, frames * sizeof(float));

    for (uint32_t k = 0; k < input_count; k++) {
        if (k >= mixer->input_map_count) break;

        int32_t slot = mixer->input_map[k];
        if (slot < 0) continue;

        ab_source *source = &mixer->sources[slot];
        if (!atomic_load_explicit(&source->enabled, memory_order_relaxed)) continue;

        uint32_t channels = input_channels[k];
        if (inputs[k] == NULL || channels == 0) continue;

        process_source(mixer, source, inputs[k] + (size_t)offset * channels, channels, frames, calibrating);
    }

    if (calibrating && mixer->phrase != NULL && mixer->phrase_frames > 0) {
        for (uint32_t i = 0; i < frames; i++) {
            uint32_t p = mixer->phrase_position;
            mixer->mix_l[i] += mixer->phrase[2 * p];
            mixer->mix_r[i] += mixer->phrase[2 * p + 1];
            if (++p >= mixer->phrase_frames) p = 0;
            mixer->phrase_position = p;
        }
    }

    // The mix limiter: LoudMax's job on Windows. While levelling, the whole mix is driven
    // into it so everything sits at the ceiling; otherwise it waits with nothing to do,
    // in the path so the delay never changes.
    bool levelling = !calibrating && atomic_load_explicit(&mixer->levelling, memory_order_relaxed);
    float drive = levelling ? atomic_load_explicit(&mixer->mix_drive, memory_order_relaxed) : 1.0f;
    float mix_ceiling = levelling ? atomic_load_explicit(&mixer->mix_ceiling, memory_order_relaxed) : AB_NO_CEILING;
    ab_limiter_process(&mixer->mix_limiter, mixer->mix_l, mixer->mix_r, frames, drive, mix_ceiling);

    // The output trim, steered by the engine so levelled audio lands on the calibrated
    // loudness. Unity during calibration, which is what it is calibrating.
    float target_output = calibrating ? 1.0f : atomic_load_explicit(&mixer->output_gain, memory_order_relaxed);
    float output_gain = mixer->applied_output_gain;
    float k = mixer->gain_coefficient;
    for (uint32_t i = 0; i < frames; i++) {
        output_gain += (target_output - output_gain) * k;
        mixer->mix_l[i] *= output_gain;
        mixer->mix_r[i] *= output_gain;
    }
    if (fabsf(output_gain - target_output) < 1.0e-6f) output_gain = target_output;
    mixer->applied_output_gain = output_gain;

    ab_limiter_process(&mixer->safety_limiter, mixer->mix_l, mixer->mix_r, frames, 1.0f, AB_SAFETY_CEILING);

    float output_peak = 0.0f;
    for (uint32_t i = 0; i < frames; i++) {
        mixer->interleaved[2 * i] = mixer->mix_l[i];
        mixer->interleaved[2 * i + 1] = mixer->mix_r[i];
        float m = fmaxf(fabsf(mixer->mix_l[i]), fabsf(mixer->mix_r[i]));
        if (m > output_peak) output_peak = m;
    }
    ab_ring_write(&mixer->output_meter, mixer->interleaved, frames * 2);
    raise_peak(&mixer->output_peak, output_peak);

    // Left and right to the first two channels of the device, wherever they fall across
    // its streams; anything else silent. A device with a single channel gets the mono sum.
    uint32_t total_channels = 0;
    for (uint32_t s = 0; s < output_count; s++) total_channels += output_channels[s];

    uint32_t base = 0;
    for (uint32_t s = 0; s < output_count; s++) {
        uint32_t channels = output_channels[s];
        float *out = outputs[s];
        if (out == NULL || channels == 0) { base += channels; continue; }

        out += (size_t)offset * channels;
        for (uint32_t c = 0; c < channels; c++) {
            uint32_t channel = base + c;
            for (uint32_t i = 0; i < frames; i++) {
                float value;
                if (total_channels == 1) value = 0.5f * (mixer->mix_l[i] + mixer->mix_r[i]);
                else if (channel == 0) value = mixer->mix_l[i];
                else if (channel == 1) value = mixer->mix_r[i];
                else value = 0.0f;
                out[i * channels + c] = value;
            }
        }
        base += channels;
    }
}

void ab_mixer_process(ab_mixer *mixer,
                      const float *const *inputs, const uint32_t *input_channels, uint32_t input_count,
                      float *const *outputs, const uint32_t *output_channels, uint32_t output_count,
                      uint32_t frames)
{
    atomic_fetch_add_explicit(&mixer->cycles, 1, memory_order_relaxed);

    // More streams than the map describes means the aggregate device changed shape under
    // us. Those streams are ignored (they are not mapped) and it is counted so the engine
    // can log it and rebuild.
    if (input_count > mixer->input_map_count)
        atomic_fetch_add_explicit(&mixer->overloads, 1, memory_order_relaxed);

    uint32_t offset = 0;
    while (offset < frames) {
        uint32_t block = frames - offset;
        if (block > AB_BLOCK_FRAMES) block = AB_BLOCK_FRAMES;

        process_block(mixer, inputs, input_channels, input_count,
                      outputs, output_channels, output_count, offset, block);
        offset += block;
    }
}
