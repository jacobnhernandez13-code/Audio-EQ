using System;
using System.Collections.Generic;

namespace AudioBalance.Engine.Audio;

/// <summary>
/// Priority ducking: while the priority application is actually producing sound,
/// everything else comes down.
///
/// Two things this is NOT, both worth stating because they are easy to get wrong:
///
///  - It is not a boost. The priority application stays exactly where it would
///    otherwise sit; it is never pushed up. "Discord is priority" means everything else
///    gets quieter while Discord is talking, not that Discord gets louder.
///  - It is not triggered by an application merely having an audio session open. A game
///    sitting at a menu, or Discord connected to a silent call, holds a session all day.
///    The trigger is measured sound.
///
/// The gate is where implementations of this feature usually fall down, so the envelope
/// is specified tightly. Speech has gaps in it: between words, between sentences,
/// between breaths. A gate with a single threshold and no hold flutters open and shut on
/// every one of those gaps, and the ducking stutters in a way that is far more annoying
/// than the overlap it was meant to fix.
/// </summary>
internal sealed class Ducker
{
    /// <summary>Level at which the gate opens. Above room noise, below quiet speech.</summary>
    public double OpenThresholdDbfs { get; set; } = -45.0;

    /// <summary>
    /// Level at which the gate closes. Deliberately lower than the open threshold:
    /// with one shared threshold, a signal hovering near it toggles the gate constantly.
    /// </summary>
    public double CloseThresholdDbfs { get; set; } = -55.0;

    /// <summary>Time to reach full attenuation. Fast enough not to lose the first word.</summary>
    public double AttackSeconds { get; set; } = 0.08;

    /// <summary>
    /// How long the gate stays open after the sound stops. This is the parameter that
    /// makes ducking usable: it bridges the gaps inside normal speech, so the level does
    /// not jump back up between words.
    ///
    /// Started at 600 ms, which held reliably through sentences but felt sluggish in a
    /// real call - the music stayed down noticeably after someone had finished talking.
    /// 350 ms still covers the pauses within speech (typically 150-250 ms) while
    /// releasing soon enough to feel responsive. Tunable, because the right value
    /// depends on how the people in the call actually talk.
    /// </summary>
    public double HoldSeconds { get; set; } = 0.35;

    /// <summary>Time to return to normal once the hold expires.</summary>
    public double ReleaseSeconds { get; set; } = 0.4;

    /// <summary>
    /// How far other applications are pushed down. -6 dB is roughly "half as loud" and
    /// is the default; the range runs to full mute.
    /// </summary>
    public double DuckDepthDb { get; set; } = -6.0;

    public bool Enabled { get; set; } = true;

    private bool _gateOpen;
    private double _holdRemaining;
    private double _currentDepthDb;

    /// <summary>
    /// The application that was priority most recently, while the duck is still
    /// releasing.
    ///
    /// Needed because clearing the priority does not instantly return the depth to zero -
    /// it releases over a few hundred milliseconds, as it should. Without remembering
    /// which application was exempt, that residual depth is applied to the app that was
    /// just un-starred, so un-starring something audibly turns it down for the length of
    /// the release. Exactly backwards.
    /// </summary>
    private string? _releasingPriorityPath;

    /// <summary>True while the priority application is being treated as active.</summary>
    public bool IsDucking => _gateOpen || _currentDepthDb < -0.05;

    /// <summary>Current attenuation being applied, in dB. 0 when not ducking.</summary>
    public double CurrentDepthDb => _currentDepthDb;

    public void Update(IReadOnlyList<AudioSource> sources, double elapsedSeconds)
    {
        if (elapsedSeconds <= 0) return;

        AudioSource? priority = null;
        foreach (AudioSource source in sources)
        {
            if (source.IsPriority && !source.Excluded) { priority = source; break; }
        }

        if (priority is null || !Enabled)
        {
            // No priority application, or ducking switched off: nothing may be ducked,
            // immediately and unconditionally.
            //
            // This used to release toward unity on the normal ramp, which is correct in
            // spirit and leaves a window where sources are still attenuated - and any
            // state left over from a previous priority kept applying during it. With no
            // star set there is nothing for ducking to be FOR, so the safe answer is
            // simply "everything at full", with no envelope to reason about.
            _gateOpen = false;
            _holdRemaining = 0;
            _currentDepthDb = 0.0;
            _releasingPriorityPath = null;

            foreach (AudioSource source in sources) source.DuckGain = 1.0f;
            return;
        }

        _releasingPriorityPath = priority.ExecutablePath;

        UpdateGate(priority, elapsedSeconds);

        double targetDepth = _gateOpen ? DuckDepthDb : 0.0;
        double rampSeconds = _gateOpen ? AttackSeconds : ReleaseSeconds;
        RampTowards(targetDepth, rampSeconds, elapsedSeconds);

        ApplyTo(sources, priority);
    }

    private void UpdateGate(AudioSource priority, double elapsedSeconds)
    {
        // PeakLevel is compensated back to the application's native output, so the gate
        // does not change behaviour just because the priority app happens to be turned
        // down at the moment.
        double levelDbfs = priority.PeakLevel <= 0.00001
            ? -100.0
            : 20.0 * Math.Log10(priority.PeakLevel);

        if (_gateOpen)
        {
            if (levelDbfs > CloseThresholdDbfs)
            {
                _holdRemaining = HoldSeconds;
            }
            else
            {
                _holdRemaining -= elapsedSeconds;
                if (_holdRemaining <= 0) _gateOpen = false;
            }
        }
        else if (levelDbfs > OpenThresholdDbfs)
        {
            _gateOpen = true;
            _holdRemaining = HoldSeconds;
        }
    }

    private void RampTowards(double targetDb, double rampSeconds, double elapsedSeconds)
    {
        if (rampSeconds <= 0)
        {
            _currentDepthDb = targetDb;
            return;
        }

        // Ramp in dB, not in linear gain. A linear ramp sounds like it moves fast at the
        // start and then crawls; a dB ramp sounds even, because hearing is logarithmic.
        double maxStep = Math.Abs(DuckDepthDb) * (elapsedSeconds / rampSeconds);
        double difference = targetDb - _currentDepthDb;

        if (Math.Abs(difference) <= maxStep) _currentDepthDb = targetDb;
        else _currentDepthDb += Math.Sign(difference) * maxStep;
    }

    private void ApplyTo(IReadOnlyList<AudioSource> sources, AudioSource? priority)
    {
        float duckGain = (float)Math.Pow(10.0, _currentDepthDb / 20.0);

        foreach (AudioSource source in sources)
        {
            // The app that was priority stays exempt until the release has finished.
            // Otherwise un-starring something applies the residual duck to it on the way
            // out, and the app you just promoted to "normal" gets quieter for a moment.
            bool wasPriority = _releasingPriorityPath is not null
                && string.Equals(source.ExecutablePath, _releasingPriorityPath,
                    StringComparison.OrdinalIgnoreCase);

            bool exempt = source.Excluded
                || source.ExemptFromDucking
                || wasPriority
                || ReferenceEquals(source, priority);

            source.DuckGain = exempt ? 1.0f : duckGain;
        }
    }
}
