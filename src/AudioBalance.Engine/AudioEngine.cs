using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using AudioBalance.Engine.Audio;
using AudioBalance.Engine.Interop;

namespace AudioBalance.Engine;

/// <summary>
/// The engine.
///
/// ARCHITECTURE, and why it changed after the first real test:
///
/// The first version captured every application, mixed the streams itself, and rendered
/// the result, muting the originals so only its own copy was heard. It worked - capture,
/// mix and render were all proven on hardware - but it was the wrong trade, and testing
/// it in headphones made that obvious. Putting the whole audio path through this process
/// cost 40-60 ms of added latency on every source, created a doubling failure whenever a
/// single session escaped the mute, required a crash journal to avoid leaving
/// applications silent, and could not handle exclusive-mode applications at all. All of
/// that was paid continuously, on every source, to enable one feature: boost above 100%.
///
/// This version is a direct line. The audio never leaves the Windows mixer. All three
/// features resolve to a single per-application volume, written through
/// ISimpleAudioVolume - the same control the Windows volume mixer uses. Zero added
/// latency, no duplication, nothing to unmute if we crash.
///
/// Capture is still here, but only to MEASURE. The loudness meter needs real PCM to
/// compute BS.1770 loudness, and process loopback is the only way to get per-app audio.
/// Nothing is muted and nothing is played back, so the capture is inaudible and adds no
/// delay. If capture fails for an application - exclusive mode, activation refused -
/// that application simply cannot be auto-balanced; its volume control still works.
///
/// WHAT WAS ADDED ON TOP, and where each piece lives:
///
///  - BOOST above 100%. Windows has no per-app volume above 100%, so boost comes from
///    Equalizer APO's system preamp: the preamp goes up and every other application's
///    volume comes down by the same amount. See EqualizerApoPreamp and ApplyGainsLocked.
///  - LEVELLING ("hold every sound to one level"). Two stages. Passage riding, here,
///    moves each application's volume over seconds; the LoudMax limiter, inside
///    Equalizer APO, catches individual sounds in milliseconds. See the Passage riding
///    section below.
///  - A LIMITER PER APPLICATION, also inside Equalizer APO but before mixing, so one
///    application's loud sound cannot push the others down. See the Per-application
///    limiter section below.
///  - OUTPUT TRIM. A loopback meter on the final output steers a gain after the limiter
///    so levelled audio lands on the loudness approved in calibration. See the Output
///    loudness controller section below.
///
/// All of these depend on Equalizer APO being attached to the output device in use. When it
/// is not, they switch off and the program is exactly the direct line described above.
/// </summary>
public sealed class AudioEngine : IDisposable
{
    private static readonly string DataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AudioBalance");

    private readonly object _gate = new();
    private readonly SessionMonitor _sessions = new();
    private readonly VolumeJournal _journal = new(Path.Combine(DataDirectory, "volume-journal.json"));
    private readonly Dictionary<string, ProcessCaptureStream> _meters = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AudioSource> _sources = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _excludedPaths = new(StringComparer.OrdinalIgnoreCase);

    private DeviceWatcher? _watcher;
    private IMMDevice? _device;
    private WaveFormat? _captureFormat;
    private Timer? _pollTimer;
    private Timer? _tickTimer;
    private Timer? _startupRefreshTimer;
    private long _lastTickTicks;
    private bool _running;
    private bool _bypassed;
    private bool _rebuildInProgress;

    /// <summary>
    /// Opens the log before any other field is initialised.
    ///
    /// Field initialisers run in declaration order, so this has to come first: the
    /// configuration loader and the Equalizer APO probe both log during construction,
    /// and until the file is open those messages go nowhere. The Equalizer APO one is
    /// the message that tells you why boost is unavailable, which is precisely when the
    /// log is worth reading.
    /// </summary>
    private readonly bool _logReady = OpenLog();

    private static bool OpenLog()
    {
        try
        {
            Directory.CreateDirectory(DataDirectory);
            Log.OpenFile(Path.Combine(DataDirectory, "engine.log"));
        }
        catch
        {
            // Logging is never worth failing to start over.
        }

        return true;
    }

    private readonly Configuration _config =
        Configuration.Load(Path.Combine(DataDirectory, "config.json"));

    private readonly Equalizer _equalizer = new();
    private readonly Ducker _ducker = new();
    private readonly EqualizerApoPreamp _preamp = new();

    /// <summary>
    /// True when boost above 100% is possible: Equalizer APO is installed and attached to
    /// the output device in use.
    /// </summary>
    public bool BoostAvailable => _preamp.IsAvailable;

    /// <summary>
    /// True when Equalizer APO is installed, whether or not it is on this device. With
    /// <see cref="BoostAvailable"/> this tells the UI which of two different problems to
    /// describe: "not installed" and "installed, but not enabled for this output".
    /// </summary>
    public bool BoostInstalled => _preamp.IsInstalled;

    /// <summary>Equalizer APO's Device Selector, for the UI's "fix it" link. Null if absent.</summary>
    public string? DeviceSelectorPath => _preamp.DeviceSelectorPath;

    /// <summary>
    /// Checks again whether Equalizer APO is on the output device. The engine checks when
    /// it binds to a device; this is for after the user has been sent to the Device
    /// Selector, which changes the answer without the device itself changing.
    /// </summary>
    public void RecheckBoostAvailability()
    {
        lock (_gate)
        {
            _preamp.SetDevice(_preamp.DeviceId);
            _equalizer.BoostAvailable = _preamp.IsAvailable;
            if (_running && !_bypassed) ApplyGainsLocked();
        }

        SourcesChanged?.Invoke();
    }

    /// <summary>True when a limiter plugin is installed and can be loaded.</summary>
    public bool LimiterAvailable => _preamp.IsAvailable && _preamp.LimiterAvailable;

    /// <summary>True when the limiter found is a VST3, which may not load.</summary>
    public bool LimiterIsVst3 => _preamp.LimiterIsVst3;

    /// <summary>
    /// Holds every sound to the same ceiling, sample by sample.
    ///
    /// This is the one thing volume control cannot do. Writing an application's volume
    /// takes about 100 ms to react, so the start of every transient - a gunshot, a door
    /// slam, a notification - is already heard before anything can be done about it. A
    /// limiter runs inside the audio path after mixing and acts on the samples
    /// themselves, which is why it can do in principle what four attempts at
    /// volume-based levelling could only approximate.
    ///
    /// The levelling itself is done on the final mix: per-app balance decides how loud
    /// each source sits relative to the others, and the limiter holds that mix to one
    /// level. It also has a second, smaller limiter on each application's own stream,
    /// added later, so that one application's loud sound is caught before it reaches the
    /// mix and cannot push the others down - see the Per-application limiter section.
    /// </summary>
    public bool LimiterEnabled
    {
        get => _config.LimiterEnabled;
        set
        {
            lock (_gate)
            {
                _config.LimiterEnabled = value;
                _preamp.LimiterEnabled = value;
                _preamp.Refresh();
                _config.Save();
            }

            SourcesChanged?.Invoke();
        }
    }

    // Strength and Ceiling are gone. Levelling is on or off; everything lands at the same
    // place, and the master volume decides where that place is.

    /// <summary>
    /// Volume after the levelling, as a multiplier: 1.0 is unchanged, up to 2.0.
    ///
    /// The same shape as an application's own slider, applied to the processed mix. It
    /// exists because levelling decides how EVEN everything is and deliberately has no
    /// opinion on how loud - so this is where "a bit louder than that" lives, without
    /// touching the master volume that everything else in Windows shares.
    /// </summary>
    public double LevellingOutputGain
    {
        get => _config.LevellingOutputGain;
        set
        {
            lock (_gate)
            {
                double clamped = Math.Clamp(value, 0.0, 2.0);
                _config.LevellingOutputGain = clamped;

                // The slider's offset is added at WRITE time, never folded into the
                // controller's own correction. It used to be folded in - each slider move
                // added its change in decibels to the correction, which is clamped - and
                // that ratcheted: dragging toward 0% asked for -60 dB, the clamp kept only
                // -30 and discarded the rest, dragging back up then added the full +58, and
                // the output ended up around 16 dB LOUDER than before the drag. Keeping the
                // two apart makes the result depend only on where the slider is now.
                WriteOutputCorrectionLocked(force: true);
                _config.Save();
            }
        }
    }

    // ---- Output loudness controller -------------------------------------------------
    //
    // WHY THIS EXISTS. Levelling lifts everything until its peaks touch full scale, and
    // how loud that comes out depends on the material: a heavily compressed game and a
    // spoken podcast, both levelled, differ by several decibels. So no fixed setting can
    // make the levelled sound land at the loudness the user approved in calibration.
    //
    // The answer is to measure what actually comes out - a loopback capture of the whole
    // output, after Equalizer APO - and slowly steer the gain after the limiter until it
    // reads the calibration reference loudness, plus whatever the Volume slider adds.
    // Closed loop, so it is exact whatever is playing.

    private ProcessCaptureStream? _outputMeter;

    private readonly AudioSource _outputSource = new()
    {
        ProcessId = 0,
        ExecutablePath = "(output)",
        DisplayName = "Output"
    };

    private double _outputCorrectionDb = double.NaN;
    private double _lastWrittenOutputDb = double.NaN;

    /// <summary>Measured loudness of the final output, LUFS. For diagnostics.</summary>
    public double OutputLufs => _outputSource.IntegratedLufs;

    /// <summary>
    /// Clears the output measurement, so what follows is measured on its own. Called when
    /// calibration starts, so the reference is not averaged with whatever played before.
    /// </summary>
    public void ResetOutputMeasurement()
    {
        lock (_gate) _outputMeter?.ResetMeasurement();
    }

    /// <summary>
    /// Records the calibration reference exactly as it measures at the output, and makes
    /// that the loudness levelled audio is held at.
    ///
    /// Measured, not assumed. The reference is generated at -16 LUFS, but it reaches the
    /// output through everything else in Equalizer APO - including settings that belong
    /// to the user, such as a preamp of their own. On this machine that alone put the
    /// reference 6 dB below its nominal level, so aiming levelled audio at -16 would have
    /// landed 6 dB louder than what was approved. Recording what the reference actually
    /// measured makes "the same loudness as calibration" true by construction.
    ///
    /// Returns false if nothing usable was measured, in which case the previous target is
    /// kept rather than replaced with a guess.
    /// </summary>
    public bool CaptureCalibrationReference()
    {
        lock (_gate)
        {
            if (!_outputSource.MeasurementSettled || double.IsNegativeInfinity(_outputSource.IntegratedLufs))
            {
                Log.Warn("Calibration reference was not measurable at the output - keeping the previous target.");
                return false;
            }

            _config.CalibratedOutputLufs = _outputSource.IntegratedLufs;
            _config.Save();

            Log.Info($"Calibration reference measured {_config.CalibratedOutputLufs:0.0} LUFS at the output " +
                     $"(generated at {CalibrationSignal.ReferenceLufs:0.0}).");
            return true;
        }
    }

    /// <summary>
    /// What the levelled output is held at: the calibration reference as measured, plus
    /// the Volume slider. Falls back to the nominal reference if never calibrated.
    /// </summary>
    private double OutputTargetLufs =>
        (_config.CalibratedOutputLufs ?? CalibrationSignal.ReferenceLufs)
        + GainToDb(_config.LevellingOutputGain);

    private void StartOutputMeterLocked()
    {
        if (_captureFormat is null || _outputMeter is not null) return;

        try
        {
            // A longer window than the passage riding uses, so this trim sees the overall
            // level rather than the passage of the moment - that separation of timescales
            // is what stops the two controls fighting.
            _outputMeter = new ProcessCaptureStream(_outputSource, _captureFormat, endpointLoopback: true)
            {
                MemorySeconds = 15.0
            };

            _outputMeter.Start();
            Log.Info("Output metering started.");
        }
        catch (Exception ex)
        {
            Log.Warn($"Output metering unavailable - levelled loudness cannot be matched: {ex.Message}");
            _outputMeter?.Dispose();
            _outputMeter = null;
        }
    }

    private void StopOutputMeterLocked()
    {
        _outputMeter?.Dispose();
        _outputMeter = null;
        _outputSource.IntegratedLufs = double.NegativeInfinity;
        _outputSource.ShortTermLufs = double.NegativeInfinity;
        _outputSource.MeasurementSettled = false;
    }

    /// <summary>
    /// One step of the output controller. Proportional and rate-limited, so it glides to
    /// the target over a few seconds and cannot oscillate against the measurement's lag.
    /// </summary>
    private void UpdateOutputLevelLocked(double elapsedSeconds)
    {
        if (!_config.LimiterEnabled || _bypassed || !LimiterAvailable) return;

        if (double.IsNaN(_outputCorrectionDb))
            _outputCorrectionDb = _config.LevellingLearnedGainDb;

        bool measurable = _outputSource.MeasurementSettled
                          && !double.IsNegativeInfinity(_outputSource.IntegratedLufs)
                          && !double.IsNegativeInfinity(_outputSource.ShortTermLufs)
                          && _outputSource.ShortTermLufs > -45.0;

        // Only steer while something is actually playing. Silence reads as "far too
        // quiet", and correcting for it would wind the gain up for the next sound.
        if (measurable)
        {
            double target = OutputTargetLufs;
            double error = target - _outputSource.IntegratedLufs;

            if (Math.Abs(error) > 1.0)
            {
                // This is an overall TRIM, not a leveller - passage riding does the
                // moment-to-moment work. So it moves slowly both ways and ignores anything
                // within a decibel. When it was quicker it chased the same passages the
                // riding was already handling, and the two nudging each other was audible
                // as the sound jumping around for no reason.
                //
                // The one exception is safety: well over target (4 dB or more) it still
                // comes down fast, because an output that loud is a problem right now, not
                // a trim to be made gradually.
                double step;
                if (error < -4.0)
                    step = Math.Max(error * 0.5 * elapsedSeconds, -6.0 * elapsedSeconds);
                else
                    step = Math.Clamp(error * 0.08 * elapsedSeconds, -0.3 * elapsedSeconds, 0.3 * elapsedSeconds);

                // No wind-up: if the written gain is already pinned at a limit in the
                // direction the controller wants to push, pushing further only stores up
                // a correction that would be released all at once later.
                double written = WrittenOutputGainDb(_outputCorrectionDb);
                bool pinnedHigh = written >= MaxOutputGainDb - 0.01 && step > 0;
                bool pinnedLow = written <= MinOutputGainDb + 0.01 && step < 0;

                if (!pinnedHigh && !pinnedLow)
                    _outputCorrectionDb = Math.Clamp(_outputCorrectionDb + step, -40.0, MaxOutputGainDb);
            }
        }

        WriteOutputCorrectionLocked(force: false);
    }

    /// <summary>
    /// Pushes the correction to Equalizer APO, but only in steps of half a decibel.
    /// Every write makes Equalizer APO reload its configuration, and reloading many times
    /// a second for inaudible changes is wasteful and risks small glitches.
    /// </summary>
    private void WriteOutputCorrectionLocked(bool force)
    {
        if (double.IsNaN(_outputCorrectionDb)) _outputCorrectionDb = _config.LevellingLearnedGainDb;

        double written = WrittenOutputGainDb(_outputCorrectionDb);

        if (!force && !double.IsNaN(_lastWrittenOutputDb)
            && Math.Abs(written - _lastWrittenOutputDb) < 0.5)
            return;

        _preamp.OutputGainDb = written;
        _preamp.Refresh();
        _lastWrittenOutputDb = written;

        // Remembered, so the next start begins at the right level instead of re-finding
        // it. Only the controller's own part - never the slider's offset.
        _config.LevellingLearnedGainDb = _outputCorrectionDb;
    }

    /// <summary>Loudest gain ever written after the limiter. A second limiter catches it.</summary>
    private const double MaxOutputGainDb = 12.0;

    /// <summary>Quietest gain written after the limiter - effectively silent.</summary>
    private const double MinOutputGainDb = -60.0;

    /// <summary>
    /// The gain actually written: the controller's correction plus the Volume slider's
    /// offset, combined at the last moment and clamped only here. Clamping the combined
    /// value, rather than storing a clamped sum, is what stops the slider ratcheting.
    /// </summary>
    private double WrittenOutputGainDb(double correctionDb) =>
        Math.Clamp(correctionDb + GainToDb(_config.LevellingOutputGain), MinOutputGainDb, MaxOutputGainDb);

    /// <summary>Linear gain to dB, with zero treated as effectively silent rather than -infinity.</summary>
    private static double GainToDb(double gain) =>
        gain <= 0.001 ? -60.0 : 20.0 * Math.Log10(gain);

    public Configuration Config => _config;

    /// <summary>Automatic loudness matching. Disable to leave levels alone.</summary>
    public bool EqualizerEnabled
    {
        // The SAVED setting, not the equalizer's live state. Levelling switches the
        // equalizer on for itself while it runs, and reporting that back here made the
        // checkbox show "on" for someone who had turned it off.
        get => _config.EqualizerEnabled;
        set { _equalizer.Enabled = value; _config.EqualizerEnabled = value; _config.Save(); }
    }

    /// <summary>Priority ducking.</summary>
    public bool DuckingEnabled
    {
        get => _ducker.Enabled;
        set { _ducker.Enabled = value; _config.DuckingEnabled = value; _config.Save(); }
    }

    /// <summary>How far non-priority applications drop while the priority one is talking.</summary>
    public double DuckDepthDb
    {
        get => _ducker.DuckDepthDb;
        set { _ducker.DuckDepthDb = value; _config.DuckDepthDb = value; _config.Save(); }
    }

    /// <summary>
    /// How far back the loudness measurement remembers, in seconds.
    ///
    /// The dial between balancing and levelling. Long remembers each application's
    /// overall character and never reacts to what is playing right now; short follows a
    /// single source as its own loudness changes, and short enough becomes slow
    /// compression. Applied to every running measurement immediately.
    /// </summary>
    public double EqMemorySeconds
    {
        get => _config.EqMemorySeconds;
        set
        {
            lock (_gate)
            {
                double clamped = Math.Clamp(value, 10.0, 900.0);
                _config.EqMemorySeconds = clamped;

                foreach (ProcessCaptureStream meter in _meters.Values)
                    meter.MemorySeconds = clamped;

                // The gain has to keep pace with the target, or a short memory looks
                // like a setting that does nothing.
                _equalizer.MemorySeconds = clamped;

                _config.Save();
            }

            SourcesChanged?.Invoke();
        }
    }

    /// <summary>
    /// Whether each application picks its own memory window from what it is playing.
    ///
    /// The right window depends entirely on the material, which the user cannot know in
    /// advance and which changes while they listen. Steady content - a podcast, a game's
    /// ambience, music - wants a long memory so its overall character is described
    /// rather than chased. Wildly varying content - a film, a video that goes from a
    /// whisper to an explosion - needs a short one, or the loud parts are outvoted by
    /// their own history and the correction barely moves.
    ///
    /// Measured per application rather than globally, because a call and a film playing
    /// at once genuinely want different windows.
    /// </summary>
    public bool EqAutoMemory
    {
        get => _config.EqAutoMemory;
        set
        {
            lock (_gate)
            {
                _config.EqAutoMemory = value;

                // Returning to manual puts every meter back on the user's chosen value,
                // rather than leaving it wherever the automatic choice happened to land.
                if (!value)
                {
                    foreach (ProcessCaptureStream meter in _meters.Values)
                        meter.MemorySeconds = _config.EqMemorySeconds;

                    _equalizer.MemorySeconds = _config.EqMemorySeconds;
                }

                _config.Save();
            }

            SourcesChanged?.Invoke();
        }
    }

    /// <summary>
    /// Picks a memory window for one application from three things about its audio.
    ///
    /// HOW VARIABLE IT IS sets the starting point. Below about 6 LU of loudness range
    /// the material is steady and gets the long end; above 16 LU it swings wildly and
    /// gets the short end, because otherwise the loud parts are outvoted by the source's
    /// own history and the correction barely moves.
    ///
    /// HOW CONSISTENTLY IT PLAYS shortens it. Intermittent audio is speech - a call, a
    /// stream of people taking turns - and that is precisely where the level needs to
    /// move quickly, because the next voice may be much louder or quieter than the last.
    /// Continuous audio is a video or music, which has one character worth describing
    /// slowly.
    ///
    /// This used to do the opposite, on the reasoning that a window measured in
    /// wall-clock time holds less real audio from an intermittent source. That reasoning
    /// was simply wrong: blocks only enter the measurement when they clear the silence
    /// gate, so the window already holds its full length in actual sound however much
    /// silence sat between. Gating had solved it already, and stretching on top of that
    /// gave a voice call a window three times longer than intended - the exact opposite
    /// of what a call wants.
    ///
    /// HOW LOUD IT IS stretches it slightly at the bottom. Very near the gate the
    /// measurement gets unreliable, since blocks drop in and out of it and what qualifies
    /// is unrepresentative.
    /// </summary>
    private static double MemoryForContent(double rangeLu, double activity, double integratedLufs,
        AppCategory category)
    {
        const double steadyRange = 6.0, dynamicRange = 16.0;
        const double longMemory = 300.0, shortMemory = 25.0;

        if (rangeLu <= 0.0) return AppClassifier.SuggestedMemorySeconds(category) ?? 120.0;

        double t = Math.Clamp((rangeLu - steadyRange) / (dynamicRange - steadyRange), 0.0, 1.0);
        double memory = longMemory + t * (shortMemory - longMemory);

        // Activity deliberately does NOT shorten the window any more.
        //
        // Silence already cannot consume it: blocks only enter the measurement once they
        // clear the absolute gate, so a 30-second window holds 30 seconds of actual
        // speech no matter how long the pauses between sentences were. Scaling the window
        // by activity on top of that was the same correction applied twice - it made a
        // call's window shorter than asked for, and its level jumpier, because of gaps
        // that had already been excluded.

        // Below -30 LUFS, stretch toward 1.5x as it approaches the gate.
        if (!double.IsNegativeInfinity(integratedLufs) && integratedLufs < -30.0)
        {
            double quietness = Math.Clamp((-30.0 - integratedLufs) / 20.0, 0.0, 1.0);
            memory *= 1.0 + 0.5 * quietness;
        }

        // Blend with what this KIND of application usually wants.
        //
        // The measurements describe what is playing right now, which is not the same as
        // what the application is for: a call is silent between sentences and a game is
        // steady while you stand still, and neither moment should decide the window on
        // its own. The category is the stable half of the answer and the measurement is
        // the responsive half, so both get a say.
        //
        // Geometric mean rather than arithmetic, because these are time constants -
        // halfway between 30 seconds and 300 is 95, not 165.
        if (AppClassifier.SuggestedMemorySeconds(category) is double typical)
            memory = Math.Sqrt(memory * typical);

        return Math.Clamp(memory, 20.0, 900.0);
    }

    // ---- Passage riding -------------------------------------------------------------
    //
    // "Every sound the exact same volume" needs TWO stages, and levelling alone was only
    // ever one of them:
    //
    //  - FAST: individual sounds - a gunshot, a door slam, a shout. Far too quick for
    //    volume control, which reacts in about 100 ms. LoudMax does this, sample by
    //    sample, in the audio path.
    //  - SLOW: whole passages - a quiet scene after a loud one, a whispered stretch of
    //    dialogue, a game's menu against its gameplay. A limiter cannot do this: it gives
    //    every passage the same fixed lift, so a quiet passage stays quiet. This is a
    //    leveller's job - riding the volume up and down over seconds.
    //
    // Auto-balance IS a leveller; it just normally moves slowly, on a long memory, because
    // its usual job is matching whole applications to each other. With levelling on it is
    // switched to a short memory and allowed to move further and settle closer, so it
    // rides passages - and LoudMax catches whatever is too fast for it. That is how
    // broadcast loudness levelling is built, and it needs nothing new installed.
    //
    // The cost is the honest one: riding quiet passages up lifts everything in them, room
    // tone and hiss included. The silence guard in the equalizer still stops it winding up
    // on genuine silence.

    /// <summary>
    /// Memory while riding passages. 8 seconds - long enough to measure a passage rather
    /// than a moment, short enough to catch a scene change quickly. It was 12, then 5 on
    /// the request to push the levelling as far as it goes; 5 turned out to follow the
    /// audio too closely and jumped around audibly, so it settled here.
    /// </summary>
    private const double RidingMemorySeconds = 8.0;

    /// <summary>How far a passage may be moved while riding, either way.</summary>
    private const double RidingMaxCorrectionDb = 30.0;

    private bool PassageRiding => _config.LimiterEnabled && !_bypassed && LimiterAvailable;

    private void ApplyPassageRidingLocked()
    {
        bool riding = PassageRiding;

        // Levelling implies balancing: "hold every sound to one level" cannot be honoured
        // with the slow half switched off, so it runs whatever its own checkbox says.
        _equalizer.Enabled = _config.EqualizerEnabled || riding;

        _equalizer.MaxCorrectionDb = riding
            ? Math.Max(_config.EqMaxCorrectionDb, RidingMaxCorrectionDb)
            : _config.EqMaxCorrectionDb;

        // A one-decibel dead zone in this mode too. It was tightened to half a decibel for
        // "the same", which in practice meant the gain was never allowed to sit still -
        // every small wobble in the measurement produced a correction, heard as the level
        // shifting under steady material.
        _equalizer.DeadZoneDb = 1.0;
        _equalizer.RiseFactor = riding ? 0.6 : 0.3;
    }

    /// <summary>
    /// Applies the automatic memory choice. Called once per poll, since the window is
    /// measured in seconds-to-minutes and does not need revisiting more often than that.
    /// </summary>
    private void UpdateAutoMemoryLocked()
    {
        // While riding passages every application uses the short memory, whatever it was
        // set to - a long window would describe the whole session rather than the passage
        // being played, which is the thing that needs levelling.
        if (PassageRiding)
        {
            foreach (KeyValuePair<string, ProcessCaptureStream> pair in _meters)
            {
                pair.Value.MemorySeconds = RidingMemorySeconds;
                if (_sources.TryGetValue(pair.Key, out AudioSource? riddenSource))
                    riddenSource.MemorySeconds = RidingMemorySeconds;
            }

            _equalizer.MemorySeconds = RidingMemorySeconds;
            AutoMemorySeconds = RidingMemorySeconds;
            return;
        }

        if (_meters.Count == 0) return;

        double sum = 0;
        int count = 0;

        foreach (KeyValuePair<string, ProcessCaptureStream> pair in _meters)
        {
            ProcessCaptureStream meter = pair.Value;
            _sources.TryGetValue(pair.Key, out AudioSource? source);

            // An application with its own window keeps it, whatever the global setting
            // says and whatever the automatic choice would have picked. An explicit
            // decision outranks both.
            double? own = _config.ProfileFor(pair.Key).MemorySeconds;

            if (own is double fixedWindow)
            {
                meter.MemorySeconds = fixedWindow;

                if (source is not null)
                {
                    source.MemorySeconds = fixedWindow;
                    source.HasOwnMemory = true;
                }

                continue;
            }

            if (source is not null) source.HasOwnMemory = false;

            if (_config.EqAutoMemory)
            {
                double integrated = source?.IntegratedLufs ?? double.NegativeInfinity;
                AppCategory category = source?.Category ?? AppCategory.Unknown;

                double chosen = MemoryForContent(meter.LoudnessRangeLu, meter.ActivityFraction,
                    integrated, category);

                // Ease toward the new value rather than stepping. A jump in window length
                // changes the target loudness abruptly, which the gain then chases -
                // audible, and entirely avoidable.
                meter.MemorySeconds += (chosen - meter.MemorySeconds) * 0.1;
            }
            else
            {
                meter.MemorySeconds = _config.EqMemorySeconds;
            }

            if (source is not null) source.MemorySeconds = meter.MemorySeconds;

            sum += meter.MemorySeconds;
            count++;
        }

        if (count > 0 && _config.EqAutoMemory)
        {
            double average = sum / count;
            _equalizer.MemorySeconds = average;
            AutoMemorySeconds = average;
        }
    }

    /// <summary>The memory window currently chosen automatically, averaged. For display.</summary>
    public double AutoMemorySeconds { get; private set; } = 60.0;

    /// <summary>
    /// The Windows master volume for the output device, 0 to 1.
    ///
    /// Used by loudness calibration, which is the one feature that legitimately touches
    /// the system volume: the whole point is to find where the user's comfortable
    /// listening level actually sits and leave it there.
    /// </summary>
    public float MasterVolume
    {
        get
        {
            IAudioEndpointVolume? endpoint = GetEndpointVolume();
            if (endpoint is null) return 1.0f;

            try { return endpoint.GetMasterVolumeLevelScalar(out float level) == HResults.S_OK ? level : 1.0f; }
            finally { Marshal.ReleaseComObject(endpoint); }
        }
        set
        {
            IAudioEndpointVolume? endpoint = GetEndpointVolume();
            if (endpoint is null)
            {
                Log.Warn("Master volume could not be reached - the endpoint is unavailable.");
                return;
            }

            try
            {
                float wanted = Math.Clamp(value, 0.0f, 1.0f);
                int hr = endpoint.SetMasterVolumeLevelScalar(wanted, IntPtr.Zero);
                endpoint.GetMasterVolumeLevelScalar(out float readBack);

                Log.Debug($"Master volume -> {wanted:P0} (hr=0x{hr:X8}, reads back {readBack:P0})");
            }
            finally
            {
                Marshal.ReleaseComObject(endpoint);
            }
        }
    }

    /// <summary>
    /// Opens the default output's master volume control, fresh, on the calling thread.
    ///
    /// Deliberately does NOT reuse the engine's own device object. That object was created
    /// on the audio thread, and Windows audio objects cannot simply be handed to another
    /// thread - the UI thread asking it for anything fails with E_NOINTERFACE. That is
    /// what happened: every read and write of the master volume from the panel and from
    /// calibration failed, logged a warning, and silently did nothing. The Level slider
    /// was moving a number on screen and nothing else.
    ///
    /// Opening a new enumerator each time costs a little, and is correct on any thread.
    /// </summary>
    private IAudioEndpointVolume? GetEndpointVolume()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;

        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            if (enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out device)
                != HResults.S_OK || device is null)
                return null;

            var iid = typeof(IAudioEndpointVolume).GUID;
            if (device.Activate(ref iid, 1, IntPtr.Zero, out object obj) != HResults.S_OK) return null;

            return (IAudioEndpointVolume)obj;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not access the master volume: {ex.Message}");
            return null;
        }
        finally
        {
            if (device is not null) try { Marshal.ReleaseComObject(device); } catch { /* gone */ }
            if (enumerator is not null) try { Marshal.ReleaseComObject(enumerator); } catch { /* gone */ }
        }
    }

    /// <summary>
    /// Silences every managed application, remembering where each one was.
    ///
    /// Used by loudness calibration. The reference has to be judged on its own: anything
    /// else playing is judged along with it, and the resulting level is then set for a
    /// mix that includes a video the user forgot about. Asking them to pause everything
    /// works until they forget, so the program does it.
    ///
    /// This program's own output is not affected - it is never one of the managed
    /// sources - so the reference itself still plays.
    /// </summary>
    public void SilenceForCalibration()
    {
        lock (_gate)
        {
            _calibrationVolumes.Clear();

            foreach (AudioSource source in _sources.Values)
            {
                if (_sessions.TryGetVolume(source.CurrentProcessId, out float current))
                    _calibrationVolumes[source.ExecutablePath] = current;

                SetVolumeFor(source, 0.0f);
                source.AppliedGain = 0.0f;
            }

            Log.Info($"Silenced {_calibrationVolumes.Count} application(s) for calibration.");
        }
    }

    /// <summary>Puts everything back after calibration.</summary>
    public void RestoreAfterCalibration()
    {
        lock (_gate)
        {
            foreach (KeyValuePair<string, float> saved in _calibrationVolumes)
            {
                if (!_sources.TryGetValue(saved.Key, out AudioSource? source)) continue;

                SetVolumeFor(source, saved.Value);
                source.AppliedGain = saved.Value;
            }

            _calibrationVolumes.Clear();
        }
    }

    private readonly Dictionary<string, float> _calibrationVolumes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Sets one application's own memory window, or null to follow the global setting
    /// and the automatic choice again.
    /// </summary>
    public void SetAppMemory(string executablePath, double? seconds)
    {
        lock (_gate)
        {
            AppProfile profile = _config.ProfileFor(executablePath);
            profile.MemorySeconds = seconds is double value ? Math.Clamp(value, 10.0, 900.0) : null;
            _config.Save();

            if (_meters.TryGetValue(executablePath, out ProcessCaptureStream? meter))
            {
                meter.MemorySeconds = profile.MemorySeconds ?? _config.EqMemorySeconds;

                if (_sources.TryGetValue(executablePath, out AudioSource? source))
                {
                    source.MemorySeconds = meter.MemorySeconds;
                    source.HasOwnMemory = profile.MemorySeconds is not null;
                }
            }
        }

        SourcesChanged?.Invoke();
    }

    /// <summary>Largest correction the equalizer may apply, in either direction.</summary>
    public double EqMaxCorrectionDb
    {
        // The saved setting, for the same reason as EqualizerEnabled: levelling widens
        // the live limit to 30 dB while it runs, which is not what the slider is set to.
        get => _config.EqMaxCorrectionDb;
        set { _equalizer.MaxCorrectionDb = value; _config.EqMaxCorrectionDb = value; _config.Save(); }
    }

    /// <summary>How fast corrections move, dB per second.</summary>
    public double EqRateDbPerSecond
    {
        get => _equalizer.RateDbPerSecond;
        set { _equalizer.RateDbPerSecond = value; _config.EqRateDbPerSecond = value; _config.Save(); }
    }

    /// <summary>Gate timings in seconds. Hold is the one worth tuning by ear.</summary>
    public double DuckHoldSeconds
    {
        get => _ducker.HoldSeconds;
        set { _ducker.HoldSeconds = value; _config.DuckHoldSeconds = value; _config.Save(); }
    }

    public double DuckAttackSeconds
    {
        get => _ducker.AttackSeconds;
        set { _ducker.AttackSeconds = value; _config.DuckAttackSeconds = value; _config.Save(); }
    }

    public double DuckReleaseSeconds
    {
        get => _ducker.ReleaseSeconds;
        set { _ducker.ReleaseSeconds = value; _config.DuckReleaseSeconds = value; _config.Save(); }
    }

    /// <summary>True while ducking is actively applied.</summary>
    public bool IsDucking => _ducker.IsDucking;

    public double CurrentDuckDepthDb => _ducker.CurrentDepthDb;

    public event Action? SourcesChanged;

    public static string DataFolder => DataDirectory;

    private static readonly string OwnProcessPath =
        System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName ?? "";

    public IReadOnlyList<AudioSource> Sources
    {
        get { lock (_gate) return _sources.Values.ToArray(); }
    }

    /// <summary>
    /// Bypass: restore every application to the volume it had before we touched it and
    /// stop applying gains. Cheap now - it is a handful of volume writes, not a teardown
    /// of an audio graph.
    /// </summary>
    public bool Bypassed
    {
        get => _bypassed;
        set
        {
            lock (_gate)
            {
                if (_bypassed == value) return;
                _bypassed = value;

                if (value)
                {
                    // Drop the system preamp - and the limiter - before restoring volumes.
                    // Leaving either in place would mean "bypass" still processed the
                    // audio, which is what made calibration judge a levelled reference.
                    _preamp.Suspended = true;
                    _preamp.Reset();
                    RestoreAll();
                    RestoreSystemSoundsLocked();
                    Log.Info("Bypass ON - original volumes restored.");
                }
                else
                {
                    Log.Info("Bypass OFF - applying gains again.");
                    _preamp.Suspended = false;
                    _preamp.Refresh();
                    ApplyGainsLocked();
                }
            }

            SourcesChanged?.Invoke();
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_running) return;

            Directory.CreateDirectory(DataDirectory);
            Log.OpenFile(Path.Combine(DataDirectory, "engine.log"));
            Log.Info("=== AudioBalance engine starting (direct-line) ===");

            BuildDevice();

            _equalizer.Enabled = _config.EqualizerEnabled;
            _equalizer.LevelDb = 0.0;
            _equalizer.BoostAvailable = _preamp.IsAvailable;
            _equalizer.MaxCorrectionDb = _config.EqMaxCorrectionDb;
            _equalizer.RateDbPerSecond = _config.EqRateDbPerSecond;
            _equalizer.MemorySeconds = _config.EqMemorySeconds;
            _ducker.Enabled = _config.DuckingEnabled;
            _ducker.DuckDepthDb = _config.DuckDepthDb;
            _ducker.AttackSeconds = _config.DuckAttackSeconds;
            _ducker.HoldSeconds = _config.DuckHoldSeconds;
            _ducker.ReleaseSeconds = _config.DuckReleaseSeconds;

            _preamp.LimiterEnabled = _config.LimiterEnabled;
            _outputCorrectionDb = _config.LevellingLearnedGainDb;
            _preamp.OutputGainDb = WrittenOutputGainDb(_outputCorrectionDb);
            _preamp.Refresh();

            // Write it again a couple of seconds later.
            //
            // Equalizer APO reloads its configuration when the files change, but it is
            // still starting up alongside us - and a write that lands before it is
            // watching is simply missed. The symptom was that the limiter did nothing
            // until a slider was nudged, because nudging a slider produced the second
            // write that actually got noticed.
            //
            // Held in a field. It was a discarded local, and a timer nothing refers to
            // can be garbage-collected before it fires - so whether this fix ran at all
            // depended on when the collector happened to run.
            _startupRefreshTimer?.Dispose();
            _startupRefreshTimer = new Timer(_ =>
            {
                try { lock (_gate) { if (_running && !_bypassed) _preamp.Refresh(); } }
                catch (Exception ex) { Log.Debug($"Delayed preamp refresh failed: {ex.Message}"); }
            }, null, 2500, Timeout.Infinite);

            _watcher = new DeviceWatcher();
            _watcher.RebuildRequired += OnRebuildRequired;

            _pollTimer = new Timer(_ => SafePoll(), null, 500, 1000);

            // The gain tick runs far faster than the source poll. Ducking has to react
            // within about 80 ms of someone starting to speak, which a one-second poll
            // could never do; the equalizer does not need the speed but costs nothing at
            // this rate, since it is a handful of arithmetic per source.
            _lastTickTicks = DateTime.UtcNow.Ticks;
            _tickTimer = new Timer(_ => SafeTick(), null, 50, 50);

            _running = true;
        }

        SourcesChanged?.Invoke();
    }

    private void BuildDevice()
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        try
        {
            int hr = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out IMMDevice device);
            if (hr != HResults.S_OK)
                throw new COMException("No default output device is available.", hr);

            _device = device;
            _sessions.AttachTo(device);

            // Boost and levelling only exist if Equalizer APO is attached to THIS device,
            // so the question is asked every time the engine binds to one - at start, and
            // again whenever the default output changes.
            device.GetId(out string deviceId);
            _preamp.SetDevice(deviceId);
            _equalizer.BoostAvailable = _preamp.IsAvailable;

            // System sounds are per device as well; whatever was remembered belongs to
            // the device we just left.
            _systemSoundsOriginal = -1f;
            _systemSoundsApplied = -1f;

            // The capture format only has to be something the loopback client accepts and
            // the meter can read. Matching the device's mix format keeps it conversion-free.
            var clientIid = new Guid(ComGuids.IAudioClient);
            hr = device.Activate(ref clientIid, 1, IntPtr.Zero, out object clientObj);
            if (hr != HResults.S_OK) throw new COMException("Could not activate the output device.", hr);

            var probeClient = (IAudioClient)clientObj;
            try
            {
                hr = probeClient.GetMixFormat(out IntPtr formatPtr);
                if (hr != HResults.S_OK) throw new COMException("GetMixFormat failed.", hr);

                try { _captureFormat = WaveFormat.FromPointer(formatPtr).AsFloat(); }
                finally { NativeMethods.CoTaskMemFree(formatPtr); }
            }
            finally
            {
                Marshal.ReleaseComObject(probeClient);
            }

            Log.Info($"Device ready. Capture format: {_captureFormat}");
            StartOutputMeterLocked();

            // Recover before touching anything: a previous run may have left applications
            // at levels the user did not choose.
            _journal.RecoverOrphans(_sessions, _sessions.Enumerate());
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
        }
    }

    private void SafePoll()
    {
        try { Poll(); }
        catch (Exception ex) { Log.Error("Source poll failed", ex); }
    }

    /// <summary>
    /// The gain tick: recompute equalization and ducking, then write the result.
    ///
    /// Both stages only ever write to their own multiplier on AudioSource - the
    /// equalizer owns EqualizationGain, the ducker owns DuckGain, the user owns
    /// UserGain. Nothing here reads back what another stage decided, which is what keeps
    /// a permanent slider setting and a momentary duck from being confused for each
    /// other.
    /// </summary>
    private void SafeTick()
    {
        try
        {
            long now = DateTime.UtcNow.Ticks;
            double elapsed = (now - Interlocked.Exchange(ref _lastTickTicks, now)) / (double)TimeSpan.TicksPerSecond;
            if (elapsed <= 0 || elapsed > 1.0) return;   // first tick, or the machine stalled

            lock (_gate)
            {
                if (!_running || _rebuildInProgress || _bypassed) return;

                AudioSource[] sources = _sources.Values.ToArray();
                if (sources.Length == 0) return;

                ApplyPassageRidingLocked();
                _equalizer.Update(sources, elapsed);
                _ducker.Update(sources, elapsed);
                ApplyGainsLocked();
                UpdateOutputLevelLocked(elapsed);
                LogSourceDiagnosticsLocked();
            }
        }
        catch (Exception ex)
        {
            Log.Error("Gain tick failed", ex);
        }
    }

    private int _diagnosticTicks;

    /// <summary>
    /// Reports what the equalizer can see for each source, once every ten seconds.
    ///
    /// "It is not balancing that app" has several possible causes that look identical
    /// from outside - no capture, a capture producing silence, a measurement that never
    /// settles, a correction that is being clamped - and guessing between them wastes
    /// more time than logging them does.
    /// </summary>
    private void LogSourceDiagnosticsLocked()
    {
        // Debug logging only. Reading the master volume opens a COM object, and none of
        // this is worth doing every ten seconds for lines that will be thrown away.
        if (!Log.DebugEnabled) return;

        if (++_diagnosticTicks < 200) return;   // 200 ticks at 50 ms
        _diagnosticTicks = 0;

        string output = double.IsNegativeInfinity(_outputSource.IntegratedLufs)
            ? "-" : $"{_outputSource.IntegratedLufs:0.0}";
        Log.Debug($"output: measured={output} LUFS target={OutputTargetLufs:0.0} " +
                  $"correction={_outputCorrectionDb:+0.0;-0.0}dB levelling={_config.LimiterEnabled} " +
                  $"riding={PassageRiding} boost={_preamp.IsAvailable} master={MasterVolume:P0} " +
                  $"appceiling={(double.IsNaN(_appCeilingDb) ? "-" : $"{_appCeilingDb:0}dBFS")}");

        foreach (AudioSource source in _sources.Values)
        {
            string loud = double.IsNegativeInfinity(source.LoudLufs) ? "-" : $"{source.LoudLufs:0.0}";
            string quiet = double.IsNegativeInfinity(source.QuietLufs) ? "-" : $"{source.QuietLufs:0.0}";
            string integrated = double.IsNegativeInfinity(source.IntegratedLufs) ? "-" : $"{source.IntegratedLufs:0.0}";
            double eqDb = source.EqualizationGain <= 0.0001 ? -80 : 20 * Math.Log10(source.EqualizationGain);

            // What Windows says the volume actually is, beside what we believe we set. The
            // two should agree; when they do not, something else is moving the volume or
            // our write is landing on the wrong session, and the measurement (which
            // divides by what we believe) is off by the difference.
            string actual = _sessions.TryGetVolume(source.CurrentProcessId, out float windows)
                ? $"{windows:P0}" : "?";

            // The loudest raw sample in the last ten seconds, to read against the ceiling
            // above: at it means the application's limiter is catching things, well under
            // means it has nothing to catch, and well OVER means the stream is not going
            // through the pre-mix stage at all (or the application has several streams,
            // which are limited one by one and then add up).
            string raw = "-";
            if (_meters.TryGetValue(source.ExecutablePath, out ProcessCaptureStream? meter))
            {
                float rawPeak = meter.TakeRawPeak();
                if (rawPeak > 0.00001f) raw = $"{20 * Math.Log10(rawPeak):0.0}dBFS";
            }

            Log.Debug($"state {source.DisplayName}: metered={source.IsMetered} " +
                      $"settled={source.MeasurementSettled} loud={loud} quiet={quiet} " +
                      $"int={integrated} range={source.LoudnessRangeLu:0.0} " +
                      $"eq={eqDb:+0.0;-0.0}dB applied={source.AppliedGain:P0} windows={actual} " +
                      $"rawpeak={raw} onceiling={source.CeilingFraction:P0} " +
                      $"pids={string.Join(",", source.ProcessIds)}");
        }
    }

    private void Poll()
    {
        bool changed = false;

        lock (_gate)
        {
            if (!_running || _rebuildInProgress) return;

            IReadOnlyList<AudioSource> current = _sessions.Enumerate();
            var currentPaths = new HashSet<string>(
                current.Select(s => s.ExecutablePath), StringComparer.OrdinalIgnoreCase);

            foreach (string gone in _sources.Keys.Where(k => !currentPaths.Contains(k)).ToList())
            {
                RemoveSource(gone);
                changed = true;
            }

            // One application can be running more than once - two Minecraft instances are
            // the same javaw.exe with two unrelated process trees. They share one row and
            // one profile, so every tree has to be collected before anything is written.
            //
            // This used to keep a single process id per application and overwrite it with
            // whichever instance the enumeration listed last, so the volume was written to
            // one instance per poll, alternating, and never to both.
            var rootsByPath = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            foreach (AudioSource source in current)
            {
                if (!rootsByPath.TryGetValue(source.ExecutablePath, out List<int>? roots))
                    rootsByPath[source.ExecutablePath] = roots = new List<int>();

                if (!roots.Contains(source.ProcessId)) roots.Add(source.ProcessId);
            }

            foreach (AudioSource source in current)
            {
                if (string.Equals(source.ExecutablePath, OwnProcessPath, StringComparison.OrdinalIgnoreCase))
                    continue;

                int[] roots = rootsByPath[source.ExecutablePath].ToArray();

                if (_sources.TryGetValue(source.ExecutablePath, out AudioSource? known))
                {
                    bool sameSet = roots.Length == known.ProcessIds.Count && roots.All(known.ProcessIds.Contains);
                    if (sameSet) continue;

                    known.ProcessIds = roots;

                    // An instance appeared or went away. Whatever is new has never had
                    // our level written to it, and the change detector would skip it
                    // because the level itself has not changed - so force one write.
                    _rewrite.Add(known.ExecutablePath);

                    // If the process being measured is the one that went, measure one
                    // that is still here. Otherwise the application stays in the list
                    // with a meter attached to a process that no longer exists, and it
                    // is never balanced again until the program restarts.
                    if (!roots.Contains(known.CurrentProcessId))
                    {
                        known.CurrentProcessId = roots[0];

                        if (_meters.Remove(known.ExecutablePath, out ProcessCaptureStream? stale))
                            stale.Dispose();

                        StartMeter(known);
                        Log.Info($"{known.DisplayName} restarted - now following pid {known.CurrentProcessId}.");
                    }

                    changed = true;
                    continue;
                }

                source.Excluded = _excludedPaths.Contains(source.ExecutablePath);
                source.CurrentProcessId = source.ProcessId;
                source.ProcessIds = roots;
                ApplyProfile(source);

                // Record the user's original level before we ever write to it, and take
                // it as our starting point. AppliedGain is what the change detector
                // compares against, so assuming 100% when the session is actually at 80%
                // means we never write - and the application stays wherever it was left,
                // looking like a stuck volume with no cause.
                if (_sessions.TryGetVolume(source.ProcessId, out float found))
                {
                    // What the application is at now is not necessarily what the USER set.
                    //
                    // Windows remembers each application's volume between launches. If an
                    // application closed while we had it turned down - and with levelling
                    // on that means about 6% - it comes back at 6%, and taking that as
                    // "the original" meant it was restored to 6% when we exited: stuck
                    // nearly silent in the Windows mixer, with nothing running to explain
                    // it. So the profile remembers the level we left it at and the level
                    // it really had; a match with the first means use the second.
                    AppProfile profile = _config.ProfileFor(source.ExecutablePath);
                    float original = found;

                    if (profile.LeftAtVolume is float left && profile.OriginalVolume is float real
                        && Math.Abs(found - left) < 0.01f)
                    {
                        original = real;
                        Log.Info($"{source.DisplayName} came back at {found:P0}, which is where we left it - " +
                                 $"its own level is {real:P0}.");
                    }

                    profile.OriginalVolume = original;
                    profile.LeftAtVolume = null;

                    _journal.RecordOriginal(source.ExecutablePath, source.ProcessId, original);
                    source.AppliedGain = found;
                }

                _sources[source.ExecutablePath] = source;
                StartMeter(source);
                changed = true;
            }

            KeepOwnVolumeAtUnityLocked();

            if (changed || _sources.Count > 0) ApplyGainsLocked();
            UpdateAutoMemoryLocked();
        }

        if (changed) SourcesChanged?.Invoke();
    }

    private static readonly int OwnProcessId = Environment.ProcessId;

    /// <summary>
    /// Keeps this program's own audio session at 100%.
    ///
    /// AudioBalance has an audio session of its own - opening a loopback capture creates
    /// one, and the calibration phrase plays through it - and, as far as testing could
    /// tell, that session's volume scales what the captures hear. The evidence: in a test
    /// where this program's session was being turned down along with the application
    /// under test (see BelongsTo in SessionMonitor for how that happened), every reading
    /// came out low by exactly the amount of the cut, and the correction settled that far
    /// short; with the session back at 100% the same signal read correctly to 0.1 dB.
    ///
    /// Nothing in the program sets it any more, but Windows remembers it between runs, so
    /// one accident - a mixer slider, another volume tool - would quietly skew every
    /// measurement from then on. Calibration needs it at 100% for the same reason: the
    /// phrase is only a known loudness if nothing is turning it down.
    /// </summary>
    private void KeepOwnVolumeAtUnityLocked()
    {
        if (!_sessions.TryGetVolume(OwnProcessId, out float own)) return;
        if (Math.Abs(own - 1.0f) < 0.005f) return;

        if (_sessions.SetVolume(OwnProcessId, 1.0f))
            Log.Warn($"AudioBalance's own audio session was at {own:P0}, which skews every measurement - put back to 100%.");
    }

    /// <summary>
    /// Starts a measurement-only capture. Failure is not fatal and not even unusual:
    /// it costs the application automatic equalization, nothing else.
    /// </summary>
    private void StartMeter(AudioSource source)
    {
        if (source.Excluded) return;

        var stream = new ProcessCaptureStream(source, _captureFormat!)
        {
            MemorySeconds = _config.ProfileFor(source.ExecutablePath).MemorySeconds
                            ?? _config.EqMemorySeconds
        };
        try
        {
            stream.Start();
            source.IsMetered = true;
            source.MeterUnavailableReason = null;
            _meters[source.ExecutablePath] = stream;
        }
        catch (Exception ex)
        {
            source.IsMetered = false;
            source.MeterUnavailableReason = ex is COMException com
                ? $"capture unavailable (0x{com.HResult:X8})"
                : ex.Message;

            Log.Warn($"No measurement for {source.DisplayName}: {source.MeterUnavailableReason}");
            stream.Dispose();
        }
    }

    /// <summary>
    /// Turns each source's gain chain into a Windows volume, and writes it.
    ///
    /// Attenuation is per application and independent - moving one slider writes one
    /// app's volume. Boost is different, and has to be, because Windows has no per-app
    /// volume above 100%: it is delivered by raising the system preamp and attenuating
    /// everything else by the same amount. The boosted app genuinely gets louder and the
    /// others sound unchanged, even though their Windows numbers move.
    ///
    /// Without Equalizer APO there is no preamp, so sliders above 100% simply clamp.
    /// </summary>
    private void ApplyGainsLocked()
    {
        if (_bypassed || _sources.Count == 0) return;

        // How much boost anyone is asking for. Only the user's sliders can exceed unity;
        // the equalizer is clamped at the ceiling precisely so it can never do this on
        // its own and drag the whole mix down.
        double highest = 1.0;
        foreach (AudioSource source in _sources.Values)
        {
            if (source.Excluded) continue;
            if (source.EffectiveGain > highest) highest = source.EffectiveGain;
        }

        // The preamp can only give so much. Cap the demand at what it can actually deliver
        // BEFORE dividing through by it.
        //
        // Dividing by the uncapped demand was a bug that only mattered once corrections
        // got large: an app asking for +20 dB with a +12 dB preamp still pushed every
        // other application down by the full 20, so they came out 8 dB quieter than they
        // were supposed to be - the one app that could not be fully lifted dragged the
        // rest down to meet it.
        double maxBoostDb = _preamp.IsAvailable ? _preamp.MaxGainDb : 0.0;
        double deliverable = Math.Min(highest, Math.Pow(10.0, maxBoostDb / 20.0));

        // While riding passages the preamp is held at a FIXED maximum instead of following
        // demand, and every application is scaled down from it.
        //
        // Following demand meant rewriting the Equalizer APO file whenever any
        // application's correction moved, which during riding was about ten times a
        // second - and every rewrite makes Equalizer APO reload, which can be heard as a
        // small jump. With the preamp fixed, the file stays still and ALL of the motion
        // happens through Windows' per-application volume, which it applies smoothly.
        // Nothing clips, because LoudMax sits after the preamp.
        if (PassageRiding) deliverable = Math.Pow(10.0, maxBoostDb / 20.0);

        double boostDb = _preamp.IsAvailable ? 20.0 * Math.Log10(deliverable) : 0.0;
        _preamp.SetGainDb(boostDb);
        UpdateAppCeilingLocked(boostDb);

        // With the preamp making up the difference, dividing through by the delivered
        // boost is what keeps every other application sounding exactly as it did.
        double scale = _preamp.IsAvailable ? 1.0 / deliverable : 1.0;

        foreach (AudioSource source in _sources.Values)
        {
            if (source.Excluded) continue;

            float applied = (float)Math.Clamp(source.EffectiveGain * scale, 0.0, 1.0);

            // Only write when it actually moved. Rewriting the same value every tick
            // would fight applications that manage their own volume, and would spam the
            // volume-change notifications other apps listen to.
            //
            // Relative, not absolute. The test was "moved by 0.4 of a percentage point",
            // which is fine near 100% and far too coarse at the bottom: with levelling
            // on, applications sit around 6%, where 0.4 points is more than half a
            // decibel - so small corrections were silently dropped and the level moved
            // in visible steps. 2% of the current value is about 0.17 dB anywhere.
            bool force = _rewrite.Remove(source.ExecutablePath);
            float threshold = Math.Max(0.0005f, source.AppliedGain * 0.02f);
            if (!force && Math.Abs(applied - source.AppliedGain) < threshold) continue;

            if (SetVolumeFor(source, applied))
            {
                source.AppliedGain = applied;
                _unwritable.Remove(source.ExecutablePath);
                if (Log.DebugEnabled)
                    Log.Debug($"{source.DisplayName} -> {applied:P1} (desired {source.EffectiveGain:0.00}x)");
            }
            else if (_unwritable.Add(source.ExecutablePath))
            {
                // Said once per application, not every tick. It matters because an
                // application whose volume cannot be written stays at full volume while
                // the preamp is raised for everything else.
                Log.Warn($"Could not set the volume of {source.DisplayName} - it will not follow the balance.");
            }
        }

        // Keep Windows' own sounds with the mix.
        //
        // Notifications are not balanced - they have no ongoing loudness to measure - but
        // they are affected by everything else being turned down. With the mix at 60%, a
        // chime at 100% is louder than anything actually being listened to, which is
        // exactly the complaint this program exists to fix.
        ApplySystemSoundsLevelLocked();
    }

    // ---- Per-application limiter ----------------------------------------------------
    //
    // The limiter that does the levelling works on the finished mix, and a limiter on a
    // mix turns everything down together: one loud sound in one application pushed every
    // other application down with it for as long as it lasted. So while levelling is on,
    // each application also gets a limiter of its own, before mixing, that stops its
    // overshoots inside its own stream. EqualizerApoPreamp has the full account, including
    // the measurements that shaped it; this part only decides where the ceiling goes.

    /// <summary>
    /// How far above the level every application is held to its own limiter sits, in dB.
    ///
    /// It is a peak ceiling over a loudness target, and those are different things:
    /// ordinary speech and music have peaks 8 to 14 dB above their loudness. So this is a
    /// trade with a wrong answer on each side.
    ///
    ///  - Too high, and it does nothing: a bang 15 dB over the rest gets through whole,
    ///    the mix limiter turns everything down by 15 dB to fit it, and the other
    ///    applications drop out - the fault this exists to fix.
    ///  - Too low, and ordinary sound cannot reach the target at all, because its own
    ///    peaks hit the ceiling first. The equalizer then keeps pushing against a limiter
    ///    that keeps taking it back.
    ///
    /// 8 dB is under the peaks of anything dynamic, so every overshoot is caught, and
    /// leaves a loud burst only about 4 dB of loudness above everything else - which is
    /// the most the other applications can now be pushed down by. The equalizer's own
    /// check (CeilingHoldFraction) covers material too spiky to reach the target under it.
    /// </summary>
    private const double AppHeadroomDb = 8.0;

    private double _appCeilingDb = double.NaN;

    /// <summary>
    /// Places the per-application ceiling, in the terms the pre-mix stage sees.
    ///
    /// That stage sees each stream AFTER its Windows volume (measured), and while riding
    /// every application's volume has already been divided by the fixed preamp. So an
    /// application sitting on target is at the reference loudness minus the preamp there,
    /// and the ceiling goes AppHeadroomDb above that.
    ///
    /// It also rises with the highest volume slider. A slider above 100% asks for that
    /// application to be louder than the rest, and a ceiling left where it was would
    /// simply flatten the extra away again; raised by the same amount, the boosted
    /// application keeps its headroom and the others are no worse off than before.
    ///
    /// Rounded to a whole decibel, so dragging a slider rewrites Equalizer APO's file a
    /// handful of times rather than continuously.
    /// </summary>
    private void UpdateAppCeilingLocked(double boostDb)
    {
        if (!PassageRiding || !_config.PerAppLimiter)
        {
            ProcessCaptureStream.AppCeiling = 0f;
            _appCeilingDb = double.NaN;
            _preamp.SetAppCeilingDb(double.NaN);
            return;
        }

        double loudestSlider = 1.0;
        foreach (AudioSource source in _sources.Values)
        {
            if (!source.Excluded && source.UserGain > loudestSlider) loudestSlider = source.UserGain;
        }

        double ceilingDb = Math.Round(
            Equalizer.ReferenceLufs + AppHeadroomDb + 20.0 * Math.Log10(loudestSlider) - boostDb);

        if (ceilingDb != _appCeilingDb)
            Log.Debug($"Per-application ceiling -> {ceilingDb:0} dBFS at the pre-mix stage.");

        _appCeilingDb = ceilingDb;
        _preamp.SetAppCeilingDb(ceilingDb);
        ProcessCaptureStream.AppCeiling = (float)Math.Pow(10.0, ceilingDb / 20.0);
    }

    /// <summary>Applications whose next volume write must happen even if the level is unchanged.</summary>
    private readonly HashSet<string> _rewrite = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Applications already reported as refusing volume writes, so it is logged once.</summary>
    private readonly HashSet<string> _unwritable = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Writes one level to every running instance of an application.
    ///
    /// Everything that sets an application's volume goes through here rather than calling
    /// the session monitor with a single process id, so a second instance of the same
    /// program is never left behind at a different level.
    /// </summary>
    private bool SetVolumeFor(AudioSource source, float level)
    {
        if (source.ProcessIds.Count == 0) return _sessions.SetVolume(source.CurrentProcessId, level);

        bool any = false;
        foreach (int pid in source.ProcessIds) any |= _sessions.SetVolume(pid, level);
        return any;
    }

    private float _systemSoundsOriginal = -1f;
    private float _systemSoundsApplied = -1f;

    private void ApplySystemSoundsLevelLocked()
    {
        if (!_config.BalanceSystemSounds) return;

        // The QUIETEST application, not the average.
        //
        // The average was wrong in a way that is obvious in hindsight: with one app at
        // 100% and another at 10%, notifications landed at 70% - louder than most of the
        // mix, and far louder than whatever was actually being listened to. A chime
        // should never be the loudest thing that happens, so it follows the quietest
        // source rather than the middle of the range.
        float quietest = 1.0f;
        int count = 0;

        foreach (AudioSource source in _sources.Values)
        {
            if (source.Excluded) continue;
            quietest = Math.Min(quietest, source.AppliedGain);
            count++;
        }

        if (count == 0) return;

        // Remember where the user had them, once, so exiting can put them back.
        if (_systemSoundsOriginal < 0 && _sessions.TryGetSystemSoundsVolume(out float original))
            _systemSoundsOriginal = original;

        float target = Math.Clamp(quietest, 0.05f, 1.0f);
        if (Math.Abs(target - _systemSoundsApplied) < 0.02f) return;

        if (_sessions.SetSystemSoundsVolume(target)) _systemSoundsApplied = target;
    }

    private void RestoreSystemSoundsLocked()
    {
        if (_systemSoundsOriginal < 0) return;

        _sessions.SetSystemSoundsVolume(_systemSoundsOriginal);
        _systemSoundsOriginal = -1f;
        _systemSoundsApplied = -1f;
    }

    /// <summary>Recomputes and writes volumes. Call after changing any source's gain.</summary>
    public void ApplyGains()
    {
        lock (_gate) ApplyGainsLocked();
        SourcesChanged?.Invoke();
    }

    /// <summary>Discards an application's learned loudness history and starts measuring again.</summary>
    public void ResetMeasurement(string executablePath)
    {
        lock (_gate)
        {
            if (_meters.TryGetValue(executablePath, out ProcessCaptureStream? meter))
                meter.ResetMeasurement();
        }

        SourcesChanged?.Invoke();
    }

    /// <summary>
    /// Restores an application's saved settings, and seeds its equalization gain from
    /// the loudness learned last time.
    ///
    /// The seeding is what removes the warm-up period. Gated loudness needs 10-20
    /// seconds of real audio to mean anything; without a starting point, every
    /// application would sit at the wrong level for its first twenty seconds on every
    /// launch. Starting from last time's answer means the measurement only has to refine
    /// a value that is already close.
    /// </summary>
    private void ApplyProfile(AudioSource source)
    {
        AppProfile profile = _config.ProfileFor(source.ExecutablePath);

        source.Category = AppClassifier.Classify(source.ExecutablePath, source.DisplayName);

        // Guess sensible defaults the first time an application is seen, and never again.
        // The user knows instantly whether something is a call or a game; the program has
        // to infer it, and an inference that keeps overruling the user is worse than none.
        if (!profile.Seeded)
        {
            profile.Seeded = true;

            // The category is NOT written in as a fixed window. It feeds the automatic
            // choice instead, so the app type and what is actually playing both get a
            // say - and the user can still pin a window per app if they want one.
            if (source.Category != AppCategory.Unknown)
                Log.Info($"{source.DisplayName} looks like a {AppClassifier.Describe(source.Category)}.");

            if (AppClassifier.SuggestedDuckExempt(source.Category))
                profile.ExemptFromDucking = true;

            _config.Save();
        }

        source.UserGain = profile.UserGain;
        source.IsPriority = profile.IsPriority;
        source.ExemptFromDucking = profile.ExemptFromDucking;
        if (profile.Excluded) source.Excluded = true;

        if (profile.LearnedLufs is double learned && _equalizer.Enabled)
        {
            double correctionDb = Math.Clamp(
                _equalizer.LevelDb + (Equalizer.ReferenceLufs - learned),
                _equalizer.LevelDb - _equalizer.MaxCorrectionDb,
                _preamp.IsAvailable
                    ? _equalizer.LevelDb + _equalizer.MaxCorrectionDb
                    : Math.Min(0.0, _equalizer.LevelDb + _equalizer.MaxCorrectionDb));

            source.EqualizationGain = (float)Math.Pow(10.0, correctionDb / 20.0);
            Log.Debug($"{source.DisplayName} seeded from profile: {learned:0.0} LUFS " +
                      $"-> {correctionDb:+0.0;-0.0} dB");
        }
    }

    /// <summary>Writes what an application has learned back to its profile.</summary>
    private void SaveProfile(AudioSource source)
    {
        AppProfile profile = _config.ProfileFor(source.ExecutablePath);

        profile.UserGain = source.UserGain;
        profile.IsPriority = source.IsPriority;
        profile.ExemptFromDucking = source.ExemptFromDucking;
        profile.Excluded = source.Excluded;

        // Only overwrite the learned value with a settled measurement. An application
        // that played two seconds of a notification sound has a technically valid
        // integrated loudness that would be badly wrong as a starting point next time.
        if (source.MeasurementSettled && !double.IsNegativeInfinity(source.IntegratedLufs))
            profile.LearnedLufs = source.IntegratedLufs;
    }

    private void RemoveSource(string executablePath)
    {
        if (_meters.Remove(executablePath, out ProcessCaptureStream? meter)) meter.Dispose();

        if (_sources.Remove(executablePath, out AudioSource? source))
        {
            // Save what it learned before letting go of it. An application that just
            // closed is exactly the one whose measurement is most complete.
            SaveProfile(source);
            _config.Save();

            // Put the application back where the user had it before we interfered. By
            // now it has usually exited and there is nothing left to write to - in which
            // case note the level it was left at, so that the next time it starts we can
            // tell our leftover from a level the user chose. See Poll.
            if (_journal.TryGetOriginal(executablePath, out float original))
            {
                bool restored = SetVolumeFor(source, original);
                AppProfile profile = _config.ProfileFor(executablePath);

                profile.OriginalVolume = original;
                profile.LeftAtVolume = restored || Math.Abs(source.AppliedGain - original) < 0.01f
                    ? null
                    : source.AppliedGain;

                _config.Save();
            }

            _journal.Clear(executablePath);
            Log.Info($"Released {source.DisplayName}.");
        }
    }

    private void RestoreAll()
    {
        foreach (AudioSource source in _sources.Values)
        {
            if (_journal.TryGetOriginal(source.ExecutablePath, out float original))
            {
                SetVolumeFor(source, original);
                source.AppliedGain = original;
            }
        }
    }

    /// <summary>
    /// Makes one application the priority source, or clears the priority if null.
    /// Only one at a time - the ducker takes the first it finds, and two priorities
    /// would mean neither ever ducks for the other.
    /// </summary>
    public void SetPriority(string? executablePath)
    {
        lock (_gate)
        {
            foreach (AudioSource source in _sources.Values)
            {
                source.IsPriority = executablePath is not null
                    && string.Equals(source.ExecutablePath, executablePath, StringComparison.OrdinalIgnoreCase);

                _config.ProfileFor(source.ExecutablePath).IsPriority = source.IsPriority;
            }

            // Clear the flag on any saved profile that is not currently running, so a
            // previous priority does not resurrect when that application launches again.
            foreach (AppProfile profile in _config.Applications)
            {
                if (executablePath is null ||
                    !string.Equals(profile.ExecutablePath, executablePath, StringComparison.OrdinalIgnoreCase))
                {
                    if (!_sources.ContainsKey(profile.ExecutablePath)) profile.IsPriority = false;
                }
            }

            _config.Save();
        }

        SourcesChanged?.Invoke();
    }

    /// <summary>Sets the user slider for an application, 0.0 to 2.0, and persists it.</summary>
    public void SetUserGain(string executablePath, float gain)
    {
        lock (_gate)
        {
            if (_sources.TryGetValue(executablePath, out AudioSource? source)) source.UserGain = gain;
            _config.ProfileFor(executablePath).UserGain = Math.Clamp(gain, 0.0f, 2.0f);
            _config.Save();
            ApplyGainsLocked();
        }

        SourcesChanged?.Invoke();
    }

    /// <summary>Exempts an application from ducking - it keeps its level while others drop.</summary>
    public void SetDuckExempt(string executablePath, bool exempt)
    {
        lock (_gate)
        {
            if (_sources.TryGetValue(executablePath, out AudioSource? source)) source.ExemptFromDucking = exempt;
            _config.ProfileFor(executablePath).ExemptFromDucking = exempt;
            _config.Save();
        }

        SourcesChanged?.Invoke();
    }

    public void SetExcluded(string executablePath, bool excluded)
    {
        lock (_gate)
        {
            if (excluded)
            {
                _excludedPaths.Add(executablePath);

                if (_sources.TryGetValue(executablePath, out AudioSource? source))
                {
                    source.Excluded = true;

                    if (_journal.TryGetOriginal(executablePath, out float original))
                        SetVolumeFor(source, original);

                    if (_meters.Remove(executablePath, out ProcessCaptureStream? meter)) meter.Dispose();
                }
            }
            else
            {
                _excludedPaths.Remove(executablePath);
                if (_sources.TryGetValue(executablePath, out AudioSource? source))
                {
                    source.Excluded = false;
                    StartMeter(source);
                }
            }

            ApplyGainsLocked();
        }

        SourcesChanged?.Invoke();
    }

    private void OnRebuildRequired(string reason)
    {
        lock (_gate)
        {
            if (!_running || _rebuildInProgress) return;
            _rebuildInProgress = true;
        }

        try
        {
            Log.Warn($"Output device changed ({reason}) - re-attaching.");
            Thread.Sleep(300);

            lock (_gate)
            {
                // Volumes are per-device in Windows, so the levels we set on the old
                // device do not carry over and do not need undoing. Drop the meters,
                // re-attach, and let the next poll rebuild against the new endpoint.
                foreach (ProcessCaptureStream meter in _meters.Values) meter.Dispose();
                StopOutputMeterLocked();
                _meters.Clear();
                _sources.Clear();

                if (_device is not null)
                {
                    try { Marshal.ReleaseComObject(_device); } catch { /* already gone */ }
                    _device = null;
                }

                BuildDevice();
            }

            SafePoll();
        }
        catch (Exception ex)
        {
            Log.Error("Re-attach failed - engine idle until the next device change", ex);
        }
        finally
        {
            lock (_gate) _rebuildInProgress = false;
            SourcesChanged?.Invoke();
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (!_running) return;
            _running = false;

            _pollTimer?.Dispose();
            _pollTimer = null;

            _tickTimer?.Dispose();
            _tickTimer = null;

            // Save what every running application learned this session before tearing
            // down, so the next launch starts from it instead of relearning.
            foreach (AudioSource source in _sources.Values) SaveProfile(source);
            _config.Save();

            if (_watcher is not null)
            {
                _watcher.RebuildRequired -= OnRebuildRequired;
                _watcher.Dispose();
                _watcher = null;
            }

            RestoreAll();
            RestoreSystemSoundsLocked();

            // Boost AND levelling are system-wide, so neither may outlive the program. Reset
            // alone zeroed the preamp but kept writing the limiter line, so closing the
            // app left every sound on the machine being levelled with nothing in charge.
            _preamp.Suspended = true;
            _preamp.Reset();

            foreach (ProcessCaptureStream meter in _meters.Values) meter.Dispose();
            StopOutputMeterLocked();
            _meters.Clear();
            _sources.Clear();

            _journal.ClearAll();

            if (_device is not null)
            {
                try { Marshal.ReleaseComObject(_device); } catch { /* already gone */ }
                _device = null;
            }

            Log.Info("=== AudioBalance engine stopped ===");
        }

        SourcesChanged?.Invoke();
    }

    public void Dispose()
    {
        Stop();
        _sessions.Dispose();
        Log.Close();
    }
}
