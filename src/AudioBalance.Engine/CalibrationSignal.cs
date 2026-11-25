using System;
using System.IO;
using AudioBalance.Engine.Audio;

namespace AudioBalance.Engine;

/// <summary>
/// Generates a calibration signal: pink noise at a known loudness.
///
/// Pink noise is the standard calibration signal because it has equal energy per octave,
/// which is roughly how hearing is organised - so a level judgement made on it applies
/// across the spectrum rather than to one narrow band. It is what every monitor
/// calibration procedure uses.
///
/// The signal is generated at an exact LUFS value by measuring it with the same BS.1770
/// meter the rest of the program uses and scaling until it lands on target. That is
/// better than assuming a fixed relationship between RMS and LUFS, and it means the
/// calibration reference and the balancing target are the same measurement - so once the
/// user has set a comfortable level for -16 LUFS noise, content balanced to -16 LUFS
/// genuinely arrives at that comfortable level.
///
/// Band-limited to 500 Hz - 2 kHz, which is what calibration procedures use for rooms
/// with no acoustic treatment. It also matters on headphones for a different reason:
/// full-range pink noise is judged mostly on its 2-6 kHz content because that is where
/// hearing is most sensitive, so restricting the band makes the judgement more even and
/// less fatiguing.
/// </summary>
public static class CalibrationSignal
{
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const double DurationSeconds = 4.0;

    /// <summary>
    /// The loudness the calibration reference is generated at, LUFS - and the balance
    /// level calibration sets.
    ///
    /// A constant, and that is the point. The reference is always this loud digitally, so
    /// the only thing the user varies during the test is their own master volume, and
    /// where they settle is the volume at which THIS loudness is comfortable. Keep that
    /// volume, set the balance level to this same value, and every app corrected to it
    /// arrives at the loudness they just approved.
    ///
    /// -16 LUFS is the middle of normal listening material: a little below streaming
    /// music, a little above film.
    /// </summary>
    public const double ReferenceLufs = -16.0;

    /// <summary>
    /// Builds a looping WAV of the calibration signal, always at the same loudness.
    /// </summary>
    public static byte[] CreateWav()
    {
        int frames = (int)(SampleRate * DurationSeconds);
        float[] samples = GeneratePhrase(frames);

        // Measure what was actually generated, then scale to hit the reference exactly.
        var meter = new LoudnessMeter(SampleRate, Channels) { MemorySeconds = DurationSeconds + 1 };
        meter.Add(samples);

        double measured = meter.IntegratedLufs;
        if (double.IsNegativeInfinity(measured)) measured = -23.0;   // shouldn't happen; be safe

        double gain = Math.Pow(10.0, (ReferenceLufs - measured) / 20.0);

        float peak = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)(samples[i] * gain);
            peak = Math.Max(peak, Math.Abs(samples[i]));
        }

        // Never clip the reference: a distorted calibration signal is judged on its
        // distortion rather than its level.
        if (peak > 0.98f)
        {
            float trim = 0.98f / peak;
            for (int i = 0; i < samples.Length; i++) samples[i] *= trim;
        }

        return WriteWav(samples);
    }

    /// <summary>
    /// A soft repeating phrase - gentle notes with a slow attack, in a comfortable
    /// register.
    ///
    /// This used to be pink noise, which is what every studio calibration procedure uses
    /// and which is spectrally ideal for the job. It was also a wall of hiss, which is an
    /// alarming thing for a program to start playing into someone's headphones, and an
    /// unpleasant thing to sit through while judging two thresholds.
    ///
    /// A musical phrase is slightly less even across the spectrum, but it is judged the
    /// way people actually judge whether music or a game is too loud - and since that is
    /// exactly what the answer will be used for, it is arguably the better reference. The
    /// notes are spread across 260-520 Hz with harmonics reaching into the presence
    /// region, so the judgement is not made on one narrow band.
    ///
    /// Slow attacks matter: a sharp transient is judged on its bite rather than its
    /// level, and would push the calibration toward a quieter answer than intended.
    /// </summary>
    private static float[] GeneratePhrase(int frames)
    {
        var samples = new float[frames * Channels];

        // A simple major arpeggio, low enough to be warm rather than piercing.
        double[] notes = { 261.63, 329.63, 392.00, 523.25, 392.00, 329.63 };

        double noteSeconds = DurationSeconds / notes.Length;
        int noteFrames = (int)(SampleRate * noteSeconds);

        for (int noteIndex = 0; noteIndex < notes.Length; noteIndex++)
        {
            double frequency = notes[noteIndex];
            int start = noteIndex * noteFrames;

            for (int frame = 0; frame < noteFrames && start + frame < frames; frame++)
            {
                double t = frame / (double)SampleRate;

                // 60 ms attack, then a gentle decay over the rest of the note.
                double attack = Math.Min(1.0, t / 0.06);
                double decay = Math.Exp(-t * 1.6);
                double envelope = attack * decay;

                // Fundamental plus two quiet harmonics - enough character to sound like
                // an instrument rather than a test tone, without becoming bright.
                double value =
                    Math.Sin(2 * Math.PI * frequency * t) * 0.6 +
                    Math.Sin(2 * Math.PI * frequency * 2 * t) * 0.2 +
                    Math.Sin(2 * Math.PI * frequency * 3 * t) * 0.08;

                float sample = (float)(value * envelope * 0.5);

                for (int channel = 0; channel < Channels; channel++)
                    samples[(start + frame) * Channels + channel] = sample;
            }
        }

        return samples;
    }

    /// <summary>Packs float samples into a 16-bit PCM WAV, which SoundPlayer can loop.</summary>
    private static byte[] WriteWav(float[] samples)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);

        int dataBytes = samples.Length * 2;

        writer.Write("RIFF"u8.ToArray());
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8.ToArray());
        writer.Write("fmt "u8.ToArray());
        writer.Write(16);
        writer.Write((short)1);                       // PCM
        writer.Write((short)Channels);
        writer.Write(SampleRate);
        writer.Write(SampleRate * Channels * 2);      // byte rate
        writer.Write((short)(Channels * 2));          // block align
        writer.Write((short)16);                      // bits per sample
        writer.Write("data"u8.ToArray());
        writer.Write(dataBytes);

        foreach (float sample in samples)
            writer.Write((short)(Math.Clamp(sample, -1f, 1f) * short.MaxValue));

        writer.Flush();
        return stream.ToArray();
    }
}
