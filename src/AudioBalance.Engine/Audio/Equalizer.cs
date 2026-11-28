using System;
using System.Collections.Generic;

namespace AudioBalance.Engine.Audio;

/// <summary>
/// Turns each application's measured loudness into a correction gain, so that
/// everything sits at the same perceived level.
///
/// The whole design here is about being slow and boring. An equalizer that reacts
/// quickly is an automatic gain compressor: it pumps, it lifts quiet passages to match
/// loud ones, and it makes a voice call swell during pauses. Three mechanisms keep that
/// from happening, and all three matter:
///
///  - It acts on GATED INTEGRATED loudness, which is a long-run average that already
///    ignores silence, not on the instantaneous level.
///  - A DEAD ZONE means corrections under about a decibel are simply not made. Below
///    that threshold nobody can hear the difference, and acting on it would mean the
///    gain never stops moving.
///  - A RATE LIMIT of roughly one decibel per second means that even a large correction
///    arrives as a slow fade rather than a step. A step is audible; a slow fade is not.
///
/// The result should be that you never notice it working - things simply are the same
/// loudness a few seconds after they start.
/// </summary>
internal sealed class Equalizer
{
    /// <summary>
    /// The loudness every application is balanced to - the same number the calibration
    /// reference is played at, deliberately.
    ///
    /// These were two separate constants, -14 and -16 LUFS, which meant calibration
    /// approved one loudness and auto-balance delivered another 2 dB louder. One
    /// definition now, so "the level I calibrated" and "the level everything is balanced
    /// to" cannot drift apart again.
    /// </summary>
    public const double ReferenceLufs = CalibrationSignal.ReferenceLufs;

    /// <summary>
    /// Where a normal application sits, in dB relative to full volume. 0 dB is 100%,
    /// -2 dB is about 80%.
    ///
    /// This is the headroom, and it is what lets the equalizer pull UP as well as down.
    /// A quiet application is raised from here toward 100%; a loud one is pushed below
    /// it. At 0 dB there is nowhere above to go, so only cuts are possible - which is
    /// the honest cost of running everything at full volume.
    /// </summary>
    public double LevelDb { get; set; } = -2.0;

    /// <summary>
    /// Largest correction away from the level, in either direction.
    /// </summary>
    public double MaxCorrectionDb { get; set; } = 12.0;

    /// <summary>Corrections smaller than this are not made at all.</summary>
    public double DeadZoneDb { get; set; } = 1.0;

    /// <summary>
    /// How fast a gain may rise relative to how fast it may fall. 0.3 normally; close to 1
    /// while riding passages, where lifting quiet material quickly is the point.
    /// </summary>
    public double RiseFactor { get; set; } = 0.3;

    /// <summary>
    /// How far the last few seconds may fall below the memory window's level before it is
    /// treated as something ending, and correction holds still. 8 LU.
    /// </summary>
    public double FadeHoldLu { get; set; } = 8.0;

    /// <summary>
    /// How fast the correction is allowed to move, for a small correction.
    ///
    /// A floor rather than a fixed speed - see the scaling in Update.
    /// </summary>
    public double RateDbPerSecond { get; set; } = 1.0;

    /// <summary>
    /// The measurement window, mirrored from the meter so the gain can keep pace with it.
    ///
    /// A short memory means the target itself moves quickly, and a gain crawling at a
    /// fixed decibel per second would never catch it - the setting would appear to do
    /// nothing. Shorter memory therefore permits proportionally faster movement.
    /// </summary>
    public double MemorySeconds { get; set; } = 60.0;

    /// <summary>
    /// Whether real boost is available (Equalizer APO installed).
    ///
    /// This decides whether the equalizer may ask for more than 100%. With a preamp, a
    /// boost is delivered for real - the system gain goes up and the other applications
    /// come down to match, so they sound unchanged - and a quiet app can genuinely be
    /// lifted to meet a loud one.
    ///
    /// Without it, a boost could only be faked by turning everything else down, which
    /// made one quiet app drag the entire mix down with it. So when there is no preamp
    /// the equalizer is restricted to cutting, and the way to balance a quiet app is to
    /// lower the Level until there is room for it.
    /// </summary>
    public bool BoostAvailable { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Moves every source's equalization gain one step toward where it should be.
    /// Called on a timer; <paramref name="elapsedSeconds"/> is the time since the last
    /// call, so the rate limit stays correct regardless of tick interval.
    /// </summary>
    public void Update(IReadOnlyList<AudioSource> sources, double elapsedSeconds)
    {
        if (elapsedSeconds <= 0) return;

        foreach (AudioSource source in sources)
        {
            if (source.Excluded) continue;

            double currentDb = LinearToDb(source.EqualizationGain);

            if (!Enabled)
            {
                // Disabled means unity, and it has to actually GET there. The dead zone
                // below exists to stop the gain fidgeting around a target while running;
                // applying it here instead left every application stranded up to a
                // decibel off unity forever, which then showed up as the whole mix
                // sitting at 80% for no visible reason - one app stuck slightly boosted
                // drags everything else down, since Windows cannot exceed 100%.
                if (Math.Abs(currentDb) < 0.05)
                {
                    source.EqualizationGain = 1.0f;
                    continue;
                }

                double unityStep = MaxStepFor(currentDb, elapsedSeconds);
                double toUnity = Math.Clamp(-currentDb, -unityStep, unityStep);
                source.EqualizationGain = (float)DbToLinear(currentDb + toUnity);
                continue;
            }

            double desiredDb;

            if (!source.MeasurementSettled || double.IsNegativeInfinity(source.IntegratedLufs))
            {
                // No usable measurement - the capture failed, or it has not heard enough
                // yet. Sit at the level a normal application sits at, rather than at
                // unity.
                //
                // Unity was wrong whenever anything else was being corrected: every
                // measured app gets pulled toward the level, the unmeasured one stays at
                // 100%, and it ends up the loudest thing playing purely because it could
                // not be measured. Parking it at the level makes it wrong by the
                // difference between it and a typical app, instead of wrong by however
                // far everything else was moved.
                double parked = Math.Clamp(LevelDb, -MaxCorrectionDb, 0.0);
                double toParked = Math.Clamp(parked - currentDb,
                    -MaxStepFor(parked - currentDb, elapsedSeconds),
                    MaxStepFor(parked - currentDb, elapsedSeconds));

                if (Math.Abs(parked - currentDb) > DeadZoneDb)
                    source.EqualizationGain = (float)DbToLinear(currentDb + toParked);

                continue;
            }

            if (double.IsNegativeInfinity(source.ShortTermLufs)
                || (source.ShortTermLufs < SilenceThresholdLufs
                    && source.ActivityFraction < SteadyActivityThreshold))
            {
                // Nothing meaningful is playing, so there is nothing to learn from.
                //
                // Only applied to INTERMITTENT sources. The freeze exists for games and
                // calls, where a lull drags the measurement down and the gain creeps up
                // before something loud arrives. Steady material - a video, music - is
                // playing continuously by definition, so a quiet passage is part of the
                // content rather than an absence of it, and freezing there would leave it
                // uncorrected through every quiet scene.
                continue;
            }

            if (source.ShortTermLufs < source.IntegratedLufs - FadeHoldLu)
            {
                // Sound falling away fast - most often something ENDING: a song fading
                // out, a video finishing, a sentence trailing off. Hold still.
                //
                // Without this, the tail of every ending read as "this passage just got
                // quiet", and the gain was lifted to match - pumping the fade-out up in
                // the moment before it stopped. That was audible as the sound jumping
                // around right before things went silent, for no reason.
                //
                // A genuinely quieter passage that CONTINUES is still caught: once the
                // quiet has lasted long enough to fill the memory window, the two numbers
                // come back together and correction resumes - a few seconds late, which
                // is the right trade against pumping every ending.
                continue;
            }

            {
                // Match each application's overall loudness. That is all this does now.
                //
                // It went through several more elaborate versions - matching the 95th
                // percentile, subtracting headroom for dynamic material, compromising
                // between the loud and quiet ends - and every one was trying to solve a
                // problem volume control cannot solve: that a single application contains
                // sounds of wildly different loudness. The limiter solves that properly,
                // in the audio path, sample by sample.
                //
                // So this is back to what it should always have been: gated integrated
                // loudness, a stable long-run average, and exactly the right measure for
                // "how loud is this app compared to that one".
                double correction = LevelDb + (ReferenceLufs - source.IntegratedLufs);

                // The upper limit depends on whether boost is real. With a preamp the
                // equalizer may push past 100% and a quiet app can be lifted to meet a
                // loud one. Without one, it may only cut - see BoostAvailable.
                double upper = BoostAvailable
                    ? LevelDb + MaxCorrectionDb
                    : Math.Min(0.0, LevelDb + MaxCorrectionDb);

                desiredDb = Math.Clamp(correction, LevelDb - MaxCorrectionDb, upper);
            }

            double difference = desiredDb - currentDb;

            // Flat against its own limiter, and the loudness is not asking for a cut:
            // ease it back out.
            //
            // With levelling on, each application has a limiter of its own and is measured
            // after it. Once nearly all of its loud sound is on that ceiling, extra volume
            // buys nothing - the limiter takes it straight back - yet the loudness can
            // still read "about right" or "too quiet", so nothing else would ever bring
            // the gain down again. It gets there honestly: riding turns a quiet passage
            // up, and then something loud and spiky starts. Left there, the application
            // stays crushed, its background noise stays lifted, and its slider and ducking
            // have to fight through the surplus before they are heard.
            //
            // Slowly, because this is tidying up rather than correcting something audible.
            if (source.CeilingFraction >= CeilingReleaseFraction && difference > -DeadZoneDb)
            {
                double eased = Math.Max(LevelDb - MaxCorrectionDb,
                    currentDb - CeilingReleaseDbPerSecond * elapsedSeconds);
                source.EqualizationGain = (float)DbToLinear(eased);
                continue;
            }

            if (Math.Abs(difference) < DeadZoneDb) continue;

            // Mostly against its own limiter: do not turn it up any further.
            //
            // The same fact from the other side. Past this point more volume cannot make
            // it measure louder, so the loudness would go on reading "too quiet" for ever
            // and the gain would climb to the end of its range. In 1.0.3 that is exactly
            // what happened to Discord - see ProcessCaptureStream.TrackCeiling for why the
            // check that was meant to prevent it did not fire.
            //
            // Turning DOWN is never blocked, so an application that arrives too hot still
            // comes back out of the limiter by the ordinary route.
            if (difference > 0 && source.CeilingFraction >= CeilingHoldFraction) continue;

            double step = Math.Clamp(difference, -MaxStepFor(difference, elapsedSeconds),
                                                  MaxStepFor(difference, elapsedSeconds));

            // Turning something down is urgent; turning it up is usually not.
            //
            // If a source has been quiet for a while its measured level drifts down and
            // the gain creeps up - and then the next gunshot arrives amplified. Rising
            // slowly means a quiet stretch cannot wind the gain up before something loud
            // happens, while falling at full speed keeps the response to something
            // genuinely loud immediate.
            //
            // While riding passages the rise is much closer to the fall, because lifting a
            // quiet passage IS the job - and the limiter now catches the amplified gunshot
            // that the slow rise used to be protecting against.
            if (step > 0) step *= RiseFactor;

            source.EqualizationGain = (float)DbToLinear(currentDb + step);
        }
    }

    /// <summary>
    /// How far the gain may move this tick, given how wrong it currently is.
    ///
    /// The speed is not constant. A fixed rate has to be tuned for the worst case, which
    /// makes it wrong everywhere else: set it fast enough to fix a 12 dB mismatch in
    /// reasonable time and every small adjustment becomes audible; set it slow enough to
    /// be invisible and a large correction takes a quarter of a minute, during which the
    /// balance is simply wrong.
    ///
    /// So it scales with the size of the error. A large correction moves quickly because
    /// it is obvious anyway - nobody notices a fade being fast when the level was wrong
    /// to begin with - while a small one keeps the slow, invisible pace that stops the
    /// gain fidgeting. The movement is proportional to the error, so it decelerates as
    /// it arrives rather than stopping dead.
    ///
    /// It also scales with the memory window. With a short memory the target is moving
    /// quickly by design, and a gain limited to a fixed decibel per second would never
    /// catch it, making the memory setting look broken.
    /// </summary>
    private double MaxStepFor(double differenceDb, double elapsedSeconds)
    {
        double error = Math.Abs(differenceDb);

        // Doubles the speed for every ~3 dB of error: 1 dB moves at about 1.3x the base
        // rate, 12 dB at 7x.
        double errorFactor = 1.0 + error / 2.0;

        // 60 seconds is the reference. A 15-second memory moves four times faster, a
        // 10-minute memory a tenth as fast. Clamped so neither extreme runs away.
        double memoryFactor = Math.Clamp(60.0 / Math.Max(5.0, MemorySeconds), 0.25, 4.0);

        return RateDbPerSecond * errorFactor * memoryFactor * elapsedSeconds;
    }

    /// <summary>
    /// Below this short-term level, a source is treated as not really playing and its
    /// correction is left alone.
    ///
    /// Well below speech and quiet game ambience, so it only catches genuine lulls:
    /// menus, paused video, a call with nobody talking.
    /// </summary>
    public double SilenceThresholdLufs { get; set; } = -48.0;

    /// <summary>
    /// Above this activity fraction a source counts as steady, and keeps being measured
    /// through quiet passages rather than freezing.
    ///
    /// 0.7 separates things that play continuously - video, music - from things that
    /// come and go, like conversation and gameplay.
    /// </summary>
    public double SteadyActivityThreshold { get; set; } = 0.7;

    /// <summary>
    /// The share of an application's LOUD sound that may sit on its own limiter before it
    /// is no longer turned up. See the checks in Update. Only non-zero with levelling on.
    ///
    /// Four fifths, which is deliberately a lot. The limiter's ceiling is a peak level
    /// and the target is a loudness, and speech has peaks far above its loudness - so for
    /// a voice to be as LOUD as a piece of music, most of its syllables have to be
    /// leaning on the ceiling. Stopping earlier would leave every voice a few decibels
    /// under everything else, which is the opposite of what levelling is for.
    /// </summary>
    public float CeilingHoldFraction { get; set; } = 0.8f;

    /// <summary>
    /// Above this share, the application is flat against its limiter and is eased back
    /// until it is not. Between this and the hold fraction it is neither turned up nor
    /// eased back, which is the gap that stops the two rules chasing each other.
    /// </summary>
    public float CeilingReleaseFraction { get; set; } = 0.95f;

    /// <summary>How fast an application is eased back off its limiter, dB per second.</summary>
    public double CeilingReleaseDbPerSecond { get; set; } = 3.0;

    private static double LinearToDb(double linear) =>
        linear <= 0.0001 ? -80.0 : 20.0 * Math.Log10(linear);

    private static double DbToLinear(double db) => Math.Pow(10.0, db / 20.0);
}
