// Tests for the real-time mixer. Plain C so they run anywhere, including on the Linux
// machine the port was written on, where Core Audio does not exist:
//
//     make -C macos/Tests/dsp
//
// Each test prints what it measured, so a failure says by how much.

#include "../../Sources/ABDSP/ab_internal.h"

#include <math.h>

#ifndef M_PI
#define M_PI 3.14159265358979323846
#endif
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static int failures = 0;

#define CHECK(condition, ...) do { \
    if (!(condition)) { failures++; printf("  FAIL %s:%d: ", __FILE__, __LINE__); printf(__VA_ARGS__); printf("\n"); } \
} while (0)

static double db(double linear) { return linear <= 0 ? -200.0 : 20.0 * log10(linear); }

/// Runs one stereo interleaved input stream through the mixer and returns the stereo
/// interleaved output.
static void run(ab_mixer *mixer, const float *input, float *output, uint32_t frames, uint32_t block)
{
    for (uint32_t offset = 0; offset < frames; offset += block) {
        uint32_t n = frames - offset < block ? frames - offset : block;
        const float *inputs[1] = { input + offset * 2 };
        uint32_t in_ch[1] = { 2 };
        float *outputs[1] = { output + offset * 2 };
        uint32_t out_ch[1] = { 2 };
        ab_mixer_process(mixer, inputs, in_ch, 1, outputs, out_ch, 1, n);
    }
}

static float *tone(uint32_t frames, double rate, double frequency, double amplitude)
{
    float *samples = malloc(frames * 2 * sizeof(float));
    for (uint32_t i = 0; i < frames; i++) {
        float v = (float)(amplitude * sin(2 * M_PI * frequency * i / rate));
        samples[2 * i] = v;
        samples[2 * i + 1] = v;
    }
    return samples;
}

static float peak_of(const float *samples, uint32_t from, uint32_t to)
{
    float peak = 0;
    for (uint32_t i = from * 2; i < to * 2; i++) if (fabsf(samples[i]) > peak) peak = fabsf(samples[i]);
    return peak;
}

static void test_ring(void)
{
    printf("ring\n");
    ab_ring ring;
    CHECK(ab_ring_init(&ring, 100), "init");
    CHECK(ring.capacity == 128, "capacity %u", ring.capacity);

    float in[200], out[200];
    for (int i = 0; i < 200; i++) in[i] = (float)i;

    CHECK(ab_ring_write(&ring, in, 200) == 128, "write stops at capacity");
    CHECK(ab_ring_read(&ring, out, 50) == 50, "partial read");
    CHECK(out[0] == 0 && out[49] == 49, "order");
    CHECK(ab_ring_write(&ring, in, 30) == 30, "wraps");
    uint32_t n = ab_ring_read(&ring, out, 200);
    CHECK(n == 108, "read rest %u", n);
    CHECK(out[77] == 127 && out[78] == 0 && out[107] == 29, "wrapped order");
    ab_ring_free(&ring);
}

static void test_limiter_holds_ceiling(void)
{
    printf("limiter holds its ceiling, with no overshoot\n");
    const double rate = 48000;
    ab_limiter limiter;
    ab_limiter_init(&limiter, rate, 2.0, 80.0);

    uint32_t frames = 48000;
    float *l = malloc(frames * sizeof(float)), *r = malloc(frames * sizeof(float));
    // Quiet tone with a burst 30 dB louder in the middle - the gunshot case.
    for (uint32_t i = 0; i < frames; i++) {
        double a = (i >= 20000 && i < 20480) ? 1.0 : 0.03;
        l[i] = r[i] = (float)(a * sin(2 * M_PI * 440 * i / rate));
    }

    float ceiling = 0.25f;
    ab_limiter_process(&limiter, l, r, frames, 1.0f, ceiling);

    float peak = 0;
    for (uint32_t i = 0; i < frames; i++) if (fabsf(l[i]) > peak) peak = fabsf(l[i]);
    printf("  peak %.4f against ceiling %.4f\n", peak, ceiling);
    CHECK(peak <= ceiling * 1.0001f, "overshoot: %.5f > %.5f", peak, ceiling);

    // Well after the burst, the quiet tone is back at its own level.
    float after = 0;
    for (uint32_t i = 30000; i < frames; i++) if (fabsf(l[i]) > after) after = fabsf(l[i]);
    printf("  after release %.4f (input 0.0300)\n", after);
    CHECK(fabsf(after - 0.03f) < 0.001f, "did not release: %.4f", after);

    // And the limiter's own gain never acted before the burst arrived within look-ahead.
    float before = 0;
    for (uint32_t i = 1000; i < 19800; i++) if (fabsf(l[i]) > before) before = fabsf(l[i]);
    CHECK(fabsf(before - 0.03f) < 0.0005f, "acted too early: %.4f", before);

    free(l); free(r);
}

static void test_limiter_delay_is_constant(void)
{
    printf("limiter delay is lookahead - 1 frames, whether or not it acts\n");
    ab_limiter limiter;
    ab_limiter_init(&limiter, 48000, 2.0, 80.0);
    uint32_t expected = limiter.lookahead - 1;

    float l[400] = {0}, r[400] = {0};
    l[10] = r[10] = 0.5f;
    ab_limiter_process(&limiter, l, r, 400, 1.0f, 1.0e9f);
    int at = -1;
    for (int i = 0; i < 400; i++) if (l[i] != 0) { at = i; break; }
    printf("  impulse moved from 10 to %d (look-ahead %u frames)\n", at, limiter.lookahead);
    CHECK(at == (int)(10 + expected), "delay %d", at - 10);
}

static void test_limiter_drive(void)
{
    printf("driven limiter pins a quiet signal to the ceiling\n");
    ab_limiter limiter;
    ab_limiter_init(&limiter, 48000, 3.0, 120.0);
    uint32_t frames = 48000;
    float *l = malloc(frames * sizeof(float)), *r = malloc(frames * sizeof(float));
    for (uint32_t i = 0; i < frames; i++) l[i] = r[i] = (float)(0.056 * sin(2 * M_PI * 220 * i / 48000.0));

    // +30 dB of drive into a 0 dBFS ceiling: LoudMax at Thresh -30, Output 0.
    ab_limiter_process(&limiter, l, r, frames, powf(10.0f, 30.0f / 20.0f), 1.0f);
    float peak = 0;
    for (uint32_t i = 24000; i < frames; i++) if (fabsf(l[i]) > peak) peak = fabsf(l[i]);
    printf("  -25 dBFS tone driven +30 dB comes out at %.1f dBFS\n", db(peak));
    CHECK(peak <= 1.0001f && peak > 0.95f, "peak %.4f", peak);
    free(l); free(r);
}

static void test_mixer_gain_and_meter(void)
{
    printf("mixer: gain reaches its target, meter hears the raw signal\n");
    const double rate = 48000;
    ab_mixer *mixer = ab_mixer_create(rate);
    CHECK(mixer != NULL, "create");

    int32_t map[2] = { -1, 3 };   // a device input first, then the tap
    ab_mixer_set_input_map(mixer, map, 2);
    CHECK(ab_mixer_activate_source(mixer, 3, 1.0f), "activate");
    ab_mixer_set_source_gain(mixer, 3, 0.5f);

    uint32_t frames = 9600;
    float *in = tone(frames, rate, 1000, 0.4);
    float *device_input = calloc(frames * 2, sizeof(float));
    for (uint32_t i = 0; i < frames * 2; i++) device_input[i] = 0.9f;   // must be ignored
    float *out = calloc(frames * 2, sizeof(float));

    for (uint32_t offset = 0; offset < frames; offset += 480) {
        const float *inputs[2] = { device_input + offset * 2, in + offset * 2 };
        uint32_t in_ch[2] = { 2, 2 };
        float *outputs[1] = { out + offset * 2 };
        uint32_t out_ch[1] = { 2 };
        ab_mixer_process(mixer, inputs, in_ch, 2, outputs, out_ch, 1, 480);
    }

    float settled = peak_of(out, 4800, frames);
    printf("  0.40 tone at gain 0.5 comes out at %.4f\n", settled);
    CHECK(fabsf(settled - 0.2f) < 0.002f, "gain %.4f", settled);

    float meter[4096];
    uint32_t got = ab_mixer_read_source_meter(mixer, 3, meter, 4096);
    float raw = 0;
    for (uint32_t i = 0; i < got; i++) if (fabsf(meter[i]) > raw) raw = fabsf(meter[i]);
    printf("  meter got %u samples, peak %.4f (pre-gain)\n", got, raw);
    CHECK(got == 4096 && fabsf(raw - 0.4f) < 0.001f, "meter %u %.4f", got, raw);

    float peak = ab_mixer_take_source_peak(mixer, 3);
    CHECK(fabsf(peak - 0.4f) < 0.001f && ab_mixer_take_source_peak(mixer, 3) == 0.0f, "peak %.4f", peak);
    CHECK(ab_mixer_layout_mismatches(mixer) == 0, "no mismatches");

    free(in); free(device_input); free(out);
    ab_mixer_destroy(mixer);
}

static void test_boost_cannot_clip(void)
{
    printf("mixer: two applications at 200%% cannot go over full scale\n");
    const double rate = 48000;
    ab_mixer *mixer = ab_mixer_create(rate);
    int32_t map[2] = { 0, 1 };
    ab_mixer_set_input_map(mixer, map, 2);
    ab_mixer_activate_source(mixer, 0, 2.0f);
    ab_mixer_activate_source(mixer, 1, 2.0f);

    uint32_t frames = 4800;
    float *a = tone(frames, rate, 440, 0.8), *b = tone(frames, rate, 440, 0.8);
    float *out = calloc(frames * 2, sizeof(float));
    for (uint32_t offset = 0; offset < frames; offset += 480) {
        const float *inputs[2] = { a + offset * 2, b + offset * 2 };
        uint32_t ch[2] = { 2, 2 };
        float *outputs[1] = { out + offset * 2 };
        uint32_t out_ch[1] = { 2 };
        ab_mixer_process(mixer, inputs, ch, 2, outputs, out_ch, 1, 480);
    }
    float peak = peak_of(out, 0, frames);
    printf("  3.2 of signal held to %.4f\n", peak);
    CHECK(peak <= 0.9771f, "clipped: %.4f", peak);
    free(a); free(b); free(out);
    ab_mixer_destroy(mixer);
}

/// The fault the per-application limiter exists to fix (design doc 4.4): a burst in one
/// application must not push another one down.
static void test_per_app_limiter_protects_others(void)
{
    printf("mixer: one application's burst pushes the other down less with its own limiter\n");
    const double rate = 48000;
    double pushed[2];

    for (int with_app_limiter = 0; with_app_limiter < 2; with_app_limiter++) {
        ab_mixer *mixer = ab_mixer_create(rate);
        int32_t map[2] = { 0, 1 };
        ab_mixer_set_input_map(mixer, map, 2);
        ab_mixer_activate_source(mixer, 0, 1.0f);
        ab_mixer_activate_source(mixer, 1, 1.0f);

        // Levelling: +30 dB into a 0 dBFS mix limiter, as LoudMax was set up.
        ab_mixer_set_levelling(mixer, true, powf(10.0f, 30.0f / 20.0f), 1.0f);
        ab_mixer_set_output_gain(mixer, powf(10.0f, -20.0f / 20.0f));

        // Ceiling 8 dB above -16 LUFS, in the terms the stream has here (no preamp).
        float ceiling = powf(10.0f, (-16.0f + 8.0f) / 20.0f);
        if (with_app_limiter) {
            ab_mixer_set_source_ceiling(mixer, 0, ceiling);
            ab_mixer_set_source_ceiling(mixer, 1, ceiling);
        }

        uint32_t frames = 96000;
        // Both held near the level levelling aims for (riding's job), as in the design
        // doc's rig: B steady 1 kHz, A 300 Hz with a 200 ms burst 20 dB louder.
        float *b = tone(frames, rate, 1000, 0.2);
        float *a = tone(frames, rate, 300, 0.2);
        for (uint32_t i = 60000; i < 69600; i++) { a[2 * i] *= 10; a[2 * i + 1] *= 10; }




        // Measure what B alone sounds like before and during A's burst by running the mix
        // twice: once with both, once with A only, and subtracting is messy - so measure
        // the 1 kHz component's level with a simple correlation against the clean tone.
        float *out = calloc(frames * 2, sizeof(float));
        for (uint32_t offset = 0; offset < frames; offset += 512) {
            uint32_t n = frames - offset < 512 ? frames - offset : 512;
            const float *inputs[2] = { a + offset * 2, b + offset * 2 };
            uint32_t ch[2] = { 2, 2 };
            float *outputs[1] = { out + offset * 2 };
            uint32_t out_ch[1] = { 2 };
            ab_mixer_process(mixer, inputs, ch, 2, outputs, out_ch, 1, n);
        }

        // Correlate against the 1 kHz reference (allowing for the limiters' delay by using
        // sin and cos), over a window before the burst and one inside it.
        double level[2];
        uint32_t windows[2][2] = { { 40000, 50000 }, { 62000, 68000 } };
        for (int w = 0; w < 2; w++) {
            double s = 0, c = 0;
            uint32_t from = windows[w][0], to = windows[w][1];
            for (uint32_t i = from; i < to; i++) {
                s += out[2 * i] * sin(2 * M_PI * 1000 * i / rate);
                c += out[2 * i] * cos(2 * M_PI * 1000 * i / rate);
            }
            level[w] = 2 * sqrt(s * s + c * c) / (to - from);
        }
        pushed[with_app_limiter] = db(level[0]) - db(level[1]);
        printf("  %s: B pushed down %.1f dB by A's burst\n",
               with_app_limiter ? "with per-app limiter" : "mix limiter only    ", pushed[with_app_limiter]);

        free(a); free(b); free(out);
        ab_mixer_destroy(mixer);
    }

    CHECK(pushed[1] < pushed[0] - 3.0, "per-app limiter did not help: %.1f vs %.1f", pushed[1], pushed[0]);
}

static void test_calibration_phrase(void)
{
    printf("mixer: calibration plays the phrase, silences applications, bypasses levelling\n");
    ab_mixer *mixer = ab_mixer_create(48000);
    int32_t map[1] = { 0 };
    ab_mixer_set_input_map(mixer, map, 1);
    ab_mixer_activate_source(mixer, 0, 0.0f);   // the engine silences every app
    ab_mixer_set_levelling(mixer, true, 31.6f, 1.0f);
    ab_mixer_set_output_gain(mixer, 0.1f);

    float phrase[200];
    for (int i = 0; i < 100; i++) { phrase[2 * i] = 0.25f; phrase[2 * i + 1] = -0.25f; }
    ab_mixer_set_phrase(mixer, phrase, 100);
    ab_mixer_set_calibrating(mixer, true);

    uint32_t frames = 4800;
    float *app = tone(frames, 48000, 500, 0.5);
    float *out = calloc(frames * 2, sizeof(float));
    run(mixer, app, out, frames, 480);

    float late = out[2 * 4000];
    printf("  output %.4f / %.4f (phrase 0.25 / -0.25, untouched)\n", late, out[2 * 4000 + 1]);
    CHECK(fabsf(late - 0.25f) < 0.001f && fabsf(out[2 * 4000 + 1] + 0.25f) < 0.001f, "phrase %.4f", late);
    free(app); free(out);
    ab_mixer_destroy(mixer);
}

static void test_output_layouts(void)
{
    printf("mixer: L/R land on the first two device channels, mono gets the sum\n");
    ab_mixer *mixer = ab_mixer_create(48000);
    int32_t map[1] = { 0 };
    ab_mixer_set_input_map(mixer, map, 1);
    ab_mixer_activate_source(mixer, 0, 1.0f);

    float in[64 * 2];
    for (int i = 0; i < 64; i++) { in[2 * i] = 0.3f; in[2 * i + 1] = 0.1f; }

    // Four mono streams (non-interleaved device).
    float o0[64], o1[64], o2[64], o3[64];
    for (int pass = 0; pass < 10; pass++) {   // longer than the limiters' delay
        const float *inputs[1] = { in };
        uint32_t in_ch[1] = { 2 };
        float *outputs[4] = { o0, o1, o2, o3 };
        uint32_t out_ch[4] = { 1, 1, 1, 1 };
        ab_mixer_process(mixer, inputs, in_ch, 1, outputs, out_ch, 4, 64);
    }
    CHECK(fabsf(o0[63] - 0.3f) < 1e-4 && fabsf(o1[63] - 0.1f) < 1e-4 && o2[63] == 0 && o3[63] == 0,
          "non-interleaved %.3f %.3f %.3f %.3f", o0[63], o1[63], o2[63], o3[63]);

    float mono[64];
    const float *inputs[1] = { in };
    uint32_t in_ch[1] = { 2 };
    float *outputs[1] = { mono };
    uint32_t out_ch[1] = { 1 };
    ab_mixer_process(mixer, inputs, in_ch, 1, outputs, out_ch, 1, 64);
    CHECK(fabsf(mono[63] - 0.2f) < 1e-4, "mono %.3f", mono[63]);
    ab_mixer_destroy(mixer);
}

static void test_ceiling_fraction(void)
{
    printf("mixer: ceiling fraction counts loud blocks on the ceiling\n");
    ab_mixer *mixer = ab_mixer_create(48000);
    int32_t map[1] = { 0 };
    ab_mixer_set_input_map(mixer, map, 1);
    ab_mixer_activate_source(mixer, 0, 1.0f);
    ab_mixer_set_source_ceiling(mixer, 0, 0.2f);

    uint32_t frames = 48000 * 4;
    float *loud = tone(frames, 48000, 300, 0.5);
    float *out = calloc(frames * 2, sizeof(float));
    run(mixer, loud, out, frames, 512);
    float on = ab_mixer_source_ceiling_fraction(mixer, 0);
    printf("  over-driven: %.0f%%\n", on * 100);
    CHECK(on > 0.95f, "fraction %.3f", on);

    // Quiet audio does not count at all - it neither raises nor dilutes the figure.
    float *quiet = tone(frames, 48000, 300, 0.01);
    run(mixer, quiet, out, frames, 512);
    float after = ab_mixer_source_ceiling_fraction(mixer, 0);
    printf("  after quiet audio: %.0f%%\n", after * 100);
    CHECK(fabsf(after - on) < 1e-6, "diluted %.3f", after);

    free(loud); free(quiet); free(out);
    ab_mixer_destroy(mixer);
}

int main(void)
{
    test_ring();
    test_limiter_holds_ceiling();
    test_limiter_delay_is_constant();
    test_limiter_drive();
    test_mixer_gain_and_meter();
    test_boost_cannot_clip();
    test_per_app_limiter_protects_others();
    test_calibration_phrase();
    test_output_layouts();
    test_ceiling_fraction();

    printf(failures == 0 ? "\nall passed\n" : "\n%d FAILED\n", failures);
    return failures == 0 ? 0 : 1;
}
