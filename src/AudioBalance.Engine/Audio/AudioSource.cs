using System;
using System.Collections.Generic;
using System.Threading;

namespace AudioBalance.Engine.Audio;

/// <summary>
/// One application producing audio. This is the object the UI will bind to and the
/// object Phase 2 hangs the loudness meter, user slider and duck state off.
///
/// Identity is the full executable path, not the process name. Two reasons, both
/// learned the hard way by everyone who builds this kind of tool:
///  - PIDs are recycled and change on every launch, so they cannot key settings.
///  - Image names collide. Minecraft Java Edition is "javaw.exe", and so is every
///    other Java application; keying on the name would have them share one profile.
/// </summary>
public sealed class AudioSource
{
    public required int ProcessId { get; init; }
    public required string ExecutablePath { get; init; }
    public required string DisplayName { get; init; }

    /// <summary>Stable settings key. Case-insensitive because Windows paths are.</summary>
    public string IdentityKey => ExecutablePath.ToLowerInvariant();

    // --- Gain chain -------------------------------------------------------
    // final = EqualizationGain * UserGain * DuckGain
    //
    // Three separate multipliers rather than one number, because each is owned by a
    // different part of the system and they must not overwrite each other. This is the
    // structural reason the equalizer and the user slider do not fight: pulling the
    // slider down moves you down *from* whatever the equalizer decided, and the
    // equalizer keeps correcting underneath it.

    private float _equalizationGain = 1.0f;
    private float _userGain = 1.0f;
    private float _duckGain = 1.0f;

    /// <summary>Automatic loudness-matching gain. Owned by the equalizer.</summary>
    public float EqualizationGain
    {
        get => Volatile.Read(ref _equalizationGain);
        // Up to 32x, +30 dB. It was 4x (+12 dB), which was right when the equalizer could
        // move 12 dB at most - and then quietly capped passage riding, which is allowed 30,
        // at 12 as well. Each caller clamps to its own limit; this is only a sanity bound.
        set => Volatile.Write(ref _equalizationGain, Math.Clamp(value, 0.0f, 32.0f));
    }

    /// <summary>User slider, 0.0 to 2.0, where 1.0 is the centre detent.</summary>
    public float UserGain
    {
        get => Volatile.Read(ref _userGain);
        set => Volatile.Write(ref _userGain, Math.Clamp(value, 0.0f, 2.0f));
    }

    /// <summary>Ducking attenuation. Owned by the ducker (Phase 2).</summary>
    public float DuckGain
    {
        get => Volatile.Read(ref _duckGain);
        set => Volatile.Write(ref _duckGain, Math.Clamp(value, 0.0f, 1.0f));
    }

    public float EffectiveGain => EqualizationGain * UserGain * DuckGain;

    /// <summary>Marked as the priority source; never ducked itself.</summary>
    public bool IsPriority { get; set; }

    /// <summary>Never ducked, even when it is not the priority source.</summary>
    public bool ExemptFromDucking { get; set; }

    /// <summary>Left entirely alone - not captured, not muted. The escape hatch.</summary>
    public bool Excluded { get; set; }

    // --- Live state -------------------------------------------------------

    /// <summary>Most recent peak level of the measurement capture, linear 0..1.</summary>
    public float PeakLevel { get; internal set; }

    /// <summary>Loudness over the last 3 seconds, LUFS. Moves quickly; for display.</summary>
    public double ShortTermLufs { get; internal set; } = double.NegativeInfinity;

    /// <summary>
    /// Gated integrated loudness, LUFS. This is what the equalizer acts on - slow and
    /// stable by design, so the correction settles once instead of riding the audio.
    /// </summary>
    public double IntegratedLufs { get; internal set; } = double.NegativeInfinity;

    /// <summary>True once enough non-silent audio has been measured to trust the number.</summary>
    public bool MeasurementSettled { get; internal set; }

    /// <summary>
    /// Spread between the quiet and loud parts of this app's recent audio, in LU.
    ///
    /// Drives the peak headroom in the equalizer, and the automatic memory window.
    /// </summary>
    public double LoudnessRangeLu { get; internal set; }

    /// <summary>
    /// How consistently this app is producing sound, 0 to 1. Near 1 for a video or
    /// music, nearer 0.3 for a conversation.
    /// </summary>
    public double ActivityFraction { get; internal set; }

    /// <summary>
    /// Loudness of this app's loud parts, LUFS - the 95th percentile of what it has been
    /// playing. What the equalizer matches, so that a game's gunfire lands on target
    /// rather than its footsteps.
    /// </summary>
    public double LoudLufs { get; internal set; } = double.NegativeInfinity;

    /// <summary>
    /// Loudness of this app's quiet parts, LUFS - the 10th percentile. Footsteps,
    /// reloads, dialogue under a score: the detail that has to survive the mix.
    /// </summary>
    public double QuietLufs { get; internal set; } = double.NegativeInfinity;

    /// <summary>
    /// How much of this app's recent sound is up against its own limiter, 0 to 1. Zero
    /// when levelling is off. The equalizer stops turning an app up once this is high,
    /// because past that point more volume only flattens it - see ProcessCaptureStream.
    /// </summary>
    public float CeilingFraction { get; internal set; }

    /// <summary>What kind of application this looks like. Used only to seed defaults.</summary>
    public AppCategory Category { get; internal set; }

    /// <summary>The memory window this application's measurement is currently using, seconds.</summary>
    public double MemorySeconds { get; internal set; } = 60.0;

    /// <summary>
    /// True when this application's window is set by hand rather than followed from the
    /// global setting or chosen automatically.
    /// </summary>
    public bool HasOwnMemory { get; internal set; }

    /// <summary>
    /// The PID currently owning this application's sessions. Distinct from ProcessId,
    /// which is the identity we were created with: an application can restart, and the
    /// volume writes need a PID that exists right now.
    /// </summary>
    public int CurrentProcessId { get; internal set; }

    /// <summary>
    /// The root process of every running instance of this application. Usually one; two
    /// when the same program is open twice. Volume writes go to all of them.
    /// </summary>
    public IReadOnlyList<int> ProcessIds { get; internal set; } = Array.Empty<int>();

    /// <summary>
    /// The volume actually written to Windows for this application, 0..1.
    ///
    /// This is not the same as EffectiveGain. Desired gains can exceed 1.0, and Windows
    /// cannot, so the engine divides everything by the largest desired gain before
    /// writing - the balance is preserved, the absolute level is not.
    /// </summary>
    public float AppliedGain { get; internal set; } = 1.0f;

    /// <summary>
    /// True when a measurement capture is running for this application. False means it
    /// cannot be auto-equalized - its volume control still works normally.
    /// </summary>
    public bool IsMetered { get; internal set; }

    /// <summary>Why measurement is unavailable, for display. Null when it is available.</summary>
    public string? MeterUnavailableReason { get; internal set; }

    public override string ToString() =>
        $"{DisplayName} (pid {CurrentProcessId}){(IsMetered ? "" : $" [no measurement: {MeterUnavailableReason}]")}";
}
