using System;
using System.Collections.Generic;

namespace AudioBalance.Engine.Audio;

/// <summary>
/// ITU-R BS.1770-4 / EBU R128 loudness meter.
///
/// This is the measurement that makes automatic equalization possible, and the reason
/// the capture path exists at all. Windows can tell us an application's peak level, but
/// peak is close to useless for "how loud does this sound to a person": a compressed
/// game mix and a quiet podcast can share a peak level and differ by 15 dB to the ear.
///
/// BS.1770 is the standard broadcasters and streaming services use to make everything
/// sit at the same perceived loudness, which is exactly the problem here. It works in
/// three steps: filter the audio the way a head and ear respond to it (K-weighting),
/// take the mean square over short blocks, then average the blocks with *gating* so
/// silence and near-silence do not drag the answer down.
///
/// The gating is the part that matters most for this application. A naive running
/// average turns into an automatic gain control: it pumps, it makes quiet passages as
/// loud as explosions, and it makes a voice call swell during the gaps. Gated
/// integrated loudness is deliberately slow and deliberately ignores the quiet parts,
/// so what comes out is "these two sources are equally loud", not "everything is the
/// same volume all the time".
/// </summary>
internal sealed class LoudnessMeter
{
    private const double AbsoluteGateLufs = -70.0;
    private const double RelativeGateOffset = -10.0;
    private const double LoudnessOffset = -0.691;   // the BS.1770 constant

    private readonly int _channels;
    private readonly int _sampleRate;
    private readonly Biquad[] _shelf;
    private readonly Biquad[] _highPass;

    /// <summary>Sub-block length: 100 ms, giving 400 ms blocks with 75% overlap.</summary>
    private readonly int _subBlockFrames;

    private readonly double[] _subBlockSum;      // per channel, current sub-block
    private int _subBlockFilled;

    /// <summary>Recent sub-block mean squares, per channel. 30 of them = 3 seconds.</summary>
    private readonly Queue<double[]> _recent = new();

    /// <summary>
    /// How far back the integrated measurement remembers, in seconds.
    ///
    /// This is the dial between "balancing" and "compression", and there is no line
    /// between them - only where you choose to sit.
    ///
    /// The measurement was originally cumulative: every block counted forever, equally.
    /// That is right for giving each application one stable character, and wrong for a
    /// single source whose own loudness changes. After ten minutes the average holds
    /// thousands of blocks, so a loud passage is outvoted by its own history and the
    /// correction barely moves.
    ///
    /// A rolling window fixes that by forgetting. Longer keeps each app's character and
    /// stays invisible; shorter tracks changes within one source and eventually starts
    /// to breathe, because it is then reacting to the audio rather than describing it.
    /// </summary>
    public double MemorySeconds { get; set; } = 60.0;

    /// <summary>
    /// Loudness of each 400 ms block that cleared the absolute gate, newest last.
    ///
    /// Replaces the fixed histogram this used to keep. A histogram gave the same answer
    /// in constant memory, but it could only ever accumulate - there was no way to
    /// remove the oldest block, which is precisely what a rolling window has to do. At
    /// ten blocks a second, even a ten-minute window is a few thousand doubles.
    /// </summary>
    private readonly Queue<double> _gatedBlocks = new();

    private long _blockCount;

    public LoudnessMeter(int sampleRate, int channels)
    {
        _sampleRate = sampleRate;
        _channels = channels;
        _subBlockFrames = Math.Max(1, sampleRate / 10);

        _subBlockSum = new double[channels];
        _shelf = new Biquad[channels];
        _highPass = new Biquad[channels];

        // K-weighting: a high shelf approximating the acoustic effect of the head,
        // then a high-pass rolling off content too low to contribute to loudness.
        // Coefficients are derived for the actual sample rate rather than hard-coded
        // for 48 kHz, because a device running at 44.1 kHz would otherwise be measured
        // through a filter that is subtly the wrong shape.
        for (int channel = 0; channel < channels; channel++)
        {
            _shelf[channel] = Biquad.HighShelf(sampleRate, 1681.974450955533, 0.7071752369554196, 3.999843853973347);
            _highPass[channel] = Biquad.HighPass(sampleRate, 38.13547087602444, 0.5003270373238773);
        }
    }

    /// <summary>Loudness over the last 3 seconds. Reacts quickly; good for display.</summary>
    public double ShortTermLufs { get; private set; } = double.NegativeInfinity;

    /// <summary>Loudness over the last 400 ms.</summary>
    public double MomentaryLufs { get; private set; } = double.NegativeInfinity;

    /// <summary>
    /// Gated integrated loudness over everything measured so far. This is the number
    /// the equalizer acts on: stable, slow, and immune to transients.
    /// </summary>
    public double IntegratedLufs { get; private set; } = double.NegativeInfinity;

    /// <summary>How many 400 ms blocks have passed the absolute gate. Confidence measure.</summary>
    public long GatedBlockCount => _blockCount;

    /// <summary>True once there is enough gated audio for the integrated value to mean something.</summary>
    public bool HasSettled => _blockCount >= 30;   // about 3 seconds of non-silent audio

    /// <summary>
    /// Feeds interleaved float samples. Safe to call with any length; the meter keeps
    /// its own sub-block alignment.
    /// </summary>
    public void Add(ReadOnlySpan<float> interleaved)
    {
        int frames = interleaved.Length / _channels;

        for (int frame = 0; frame < frames; frame++)
        {
            int baseIndex = frame * _channels;

            for (int channel = 0; channel < _channels; channel++)
            {
                double sample = interleaved[baseIndex + channel];
                sample = _shelf[channel].Process(sample);
                sample = _highPass[channel].Process(sample);
                _subBlockSum[channel] += sample * sample;
            }

            if (++_subBlockFilled < _subBlockFrames) continue;

            var meanSquares = new double[_channels];
            for (int channel = 0; channel < _channels; channel++)
            {
                meanSquares[channel] = _subBlockSum[channel] / _subBlockFrames;
                _subBlockSum[channel] = 0.0;
            }

            _subBlockFilled = 0;
            PushSubBlock(meanSquares);
        }
    }

    private void PushSubBlock(double[] meanSquares)
    {
        _recent.Enqueue(meanSquares);
        while (_recent.Count > 30) _recent.Dequeue();   // 3 seconds

        if (_recent.Count >= 4)
        {
            MomentaryLufs = LoudnessOfLast(4);

            bool audible = MomentaryLufs > AbsoluteGateLufs;

            // Every slice counts toward the activity estimate, whether or not it had
            // sound in it - that ratio is the whole point.
            ActivityFraction += ((audible ? 1.0 : 0.0) - ActivityFraction) * ActivityAlpha;

            // A 400 ms block enters the integrated measurement only if it clears the
            // absolute gate. Silence between sentences must not count as quiet audio.
            if (audible)
            {
                _gatedBlocks.Enqueue(MomentaryLufs);

                // Blocks arrive every 100 ms, so the window holds ten per second. Drop
                // whatever has aged out before recomputing.
                int capacity = Math.Max(10, (int)(MemorySeconds * 10.0));
                while (_gatedBlocks.Count > capacity) _gatedBlocks.Dequeue();

                _blockCount = _gatedBlocks.Count;
                RecomputeIntegrated();

                if (++_blocksSinceRange >= 10)
                {
                    _blocksSinceRange = 0;
                    RecomputeRange();
                }
            }
        }

        if (_recent.Count >= 30) ShortTermLufs = LoudnessOfLast(30);
    }

    private double LoudnessOfLast(int subBlocks)
    {
        var sums = new double[_channels];
        int counted = 0;
        int skip = _recent.Count - subBlocks;

        foreach (double[] block in _recent)
        {
            if (counted++ < skip) continue;
            for (int channel = 0; channel < _channels; channel++) sums[channel] += block[channel];
        }

        double total = 0.0;
        for (int channel = 0; channel < _channels; channel++)
        {
            // Channel weights per BS.1770: front channels 1.0, surrounds 1.41. Stereo
            // and mono - which is everything we will realistically meter - are all 1.0.
            double weight = _channels > 2 && channel >= 4 ? 1.41 : 1.0;
            total += weight * (sums[channel] / subBlocks);
        }

        return total <= 0.0
            ? double.NegativeInfinity
            : LoudnessOffset + 10.0 * Math.Log10(total);
    }

    /// <summary>
    /// How consistently this application is actually producing sound, 0 to 1.
    ///
    /// The fraction of recent 100 ms slices that cleared the absolute gate, smoothed
    /// over roughly half a minute. Music or a video runs near 1.0; a voice call sits
    /// nearer 0.3, because most of a conversation is other people and pauses.
    ///
    /// Used to choose the memory window. Intermittent audio is speech, and speech is
    /// where the level has to move quickly - the next person to talk may be far louder
    /// or quieter than the last, and a long window would average them together into a
    /// compromise that suits neither.
    /// </summary>
    public double ActivityFraction { get; private set; }

    /// <summary>Smoothing coefficient for the activity estimate: about a 30-second view.</summary>
    private const double ActivityAlpha = 0.1 / 30.0;

    /// <summary>
    /// Loudness range of the window, in LU - the spread between the quiet and loud parts
    /// of what this application has been playing.
    ///
    /// The EBU R128 loudness range idea: the 10th to 95th percentile of the gated
    /// blocks, which ignores both the near-silences and the occasional bang. A podcast
    /// or a game's ambient loop sits around 3-6 LU; a film, or a video that goes from a
    /// whisper to an explosion, runs 15-20 LU or more.
    ///
    /// This is what lets the memory window choose itself: steady material wants a long
    /// memory so its character is described rather than chased, while wildly varying
    /// material needs a short one or the loud parts are outvoted by their own history.
    /// </summary>
    public double LoudnessRangeLu { get; private set; }

    /// <summary>
    /// Loudness of this source's LOUD parts - the 95th percentile of the window, LUFS.
    ///
    /// This, not the average, is what the equalizer should match, and the difference
    /// matters enormously for anything dynamic.
    ///
    /// A shooter is mostly footsteps and ambience, so its average is quiet. Matching that
    /// average lifts the whole game, and the gunfire - which barely moves an average,
    /// being rare - arrives at the raised level and is deafening. Judging it by its loud
    /// parts instead sets the gain so the gunfire lands at the target, and the footsteps
    /// are simply quiet, which is what footsteps are supposed to be.
    ///
    /// For steady material this is only a decibel or two above the average, so podcasts
    /// and music behave almost exactly as before. The two numbers only diverge for
    /// content with a lot of range, which is precisely the content that needed different
    /// treatment.
    /// </summary>
    public double LoudLufs { get; private set; } = double.NegativeInfinity;

    /// <summary>
    /// Loudness of this source's QUIET parts - the 10th percentile of the window, LUFS.
    ///
    /// The other end of the same measurement, and the one that decides whether the
    /// detail in a source survives being mixed with anything else. In a shooter this is
    /// footsteps and reloads; in a film, dialogue under a score.
    ///
    /// Taken at the 10th percentile rather than the minimum so it describes "the quiet
    /// parts that matter" rather than the quietest single moment, which would be near
    /// silence and tell us nothing.
    /// </summary>
    public double QuietLufs { get; private set; } = double.NegativeInfinity;

    private int _blocksSinceRange;

    /// <summary>
    /// Recomputes the loudness range. Deliberately not done on every block - it sorts
    /// the window, and once a second is plenty for a number that drives a setting
    /// measured in minutes.
    /// </summary>
    private void RecomputeRange()
    {
        if (_gatedBlocks.Count < 40)
        {
            LoudnessRangeLu = 0.0;
            return;
        }

        double[] sorted = _gatedBlocks.ToArray();
        Array.Sort(sorted);

        int low = (int)(sorted.Length * 0.10);
        int high = (int)(sorted.Length * 0.95);
        if (high >= sorted.Length) high = sorted.Length - 1;

        LoudnessRangeLu = Math.Max(0.0, sorted[high] - sorted[low]);

        // Plain percentiles. These describe the shape of what is playing and feed the
        // automatic memory window; the equalizer matches gated integrated loudness.
        //
        // LoudLufs used to be a peak-hold that fell only a few decibels a minute, to stop
        // a quiet stretch dragging the equalizer's target down. That was a workaround for
        // the equalizer chasing peaks, which it no longer does - the limiter handles
        // peaks - so the measurement can go back to describing the audio instead of
        // defending against a consequence of how it was used.
        LoudLufs = sorted[high];
        QuietLufs = sorted[low];
    }

    /// <summary>
    /// Applies the relative gate: blocks more than 10 LU below the ungated mean are
    /// dropped, and the integrated value is the mean of what survives.
    /// </summary>
    private void RecomputeIntegrated()
    {
        if (_gatedBlocks.Count == 0)
        {
            IntegratedLufs = double.NegativeInfinity;
            return;
        }

        // Ungated mean of everything in the window, in power rather than dB - averaging
        // decibels directly would under-weight the loud blocks.
        double ungatedPowerSum = 0.0;
        foreach (double loudness in _gatedBlocks)
            ungatedPowerSum += Math.Pow(10.0, (loudness - LoudnessOffset) / 10.0);

        double ungatedMean = LoudnessOffset + 10.0 * Math.Log10(ungatedPowerSum / _gatedBlocks.Count);
        double relativeGate = ungatedMean + RelativeGateOffset;

        // The relative gate drops anything more than 10 LU below that mean, so quiet
        // passages do not pull the answer down.
        double gatedPowerSum = 0.0;
        int gatedCount = 0;

        foreach (double loudness in _gatedBlocks)
        {
            if (loudness <= relativeGate) continue;
            gatedPowerSum += Math.Pow(10.0, (loudness - LoudnessOffset) / 10.0);
            gatedCount++;
        }

        IntegratedLufs = gatedCount == 0
            ? ungatedMean
            : LoudnessOffset + 10.0 * Math.Log10(gatedPowerSum / gatedCount);
    }

    /// <summary>
    /// Forgets everything measured so far. Used when the user resets an application's
    /// learned profile, or when something changes that invalidates the history.
    /// </summary>
    public void Reset()
    {
        _gatedBlocks.Clear();
        _recent.Clear();
        Array.Clear(_subBlockSum);
        _subBlockFilled = 0;
        _blockCount = 0;
        IntegratedLufs = double.NegativeInfinity;
        ShortTermLufs = double.NegativeInfinity;
        MomentaryLufs = double.NegativeInfinity;
        LoudLufs = double.NegativeInfinity;
        QuietLufs = double.NegativeInfinity;
        LoudnessRangeLu = 0.0;
    }

    /// <summary>Direct-form-1 biquad. One per channel per filter stage.</summary>
    private sealed class Biquad
    {
        private double _b0, _b1, _b2, _a1, _a2;
        private double _x1, _x2, _y1, _y2;

        public double Process(double x)
        {
            double y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
            _x2 = _x1; _x1 = x;
            _y2 = _y1; _y1 = y;
            return y;
        }

        public static Biquad HighShelf(int sampleRate, double frequency, double q, double gainDb)
        {
            double a = Math.Pow(10.0, gainDb / 40.0);
            double w0 = 2.0 * Math.PI * frequency / sampleRate;
            double cos = Math.Cos(w0);
            double alpha = Math.Sin(w0) / (2.0 * q);
            double sqrtA = Math.Sqrt(a);

            double b0 = a * ((a + 1) + (a - 1) * cos + 2 * sqrtA * alpha);
            double b1 = -2 * a * ((a - 1) + (a + 1) * cos);
            double b2 = a * ((a + 1) + (a - 1) * cos - 2 * sqrtA * alpha);
            double a0 = (a + 1) - (a - 1) * cos + 2 * sqrtA * alpha;
            double a1 = 2 * ((a - 1) - (a + 1) * cos);
            double a2 = (a + 1) - (a - 1) * cos - 2 * sqrtA * alpha;

            return Normalised(b0, b1, b2, a0, a1, a2);
        }

        public static Biquad HighPass(int sampleRate, double frequency, double q)
        {
            double w0 = 2.0 * Math.PI * frequency / sampleRate;
            double cos = Math.Cos(w0);
            double alpha = Math.Sin(w0) / (2.0 * q);

            double b0 = (1 + cos) / 2;
            double b1 = -(1 + cos);
            double b2 = (1 + cos) / 2;
            double a0 = 1 + alpha;
            double a1 = -2 * cos;
            double a2 = 1 - alpha;

            return Normalised(b0, b1, b2, a0, a1, a2);
        }

        private static Biquad Normalised(double b0, double b1, double b2, double a0, double a1, double a2) =>
            new()
            {
                _b0 = b0 / a0,
                _b1 = b1 / a0,
                _b2 = b2 / a0,
                _a1 = a1 / a0,
                _a2 = a2 / a0
            };
    }
}
