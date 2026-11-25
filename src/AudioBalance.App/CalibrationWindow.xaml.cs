using System;
using System.IO;
using System.Media;
using System.Windows;
using AudioBalance.Engine;

namespace AudioBalance.App;

/// <summary>
/// Finds the volume the user likes, and records how loud that is.
///
/// WHAT THIS PRODUCES. Two things, both kept:
///  - The Windows master volume, left wherever the user settled.
///  - The loudness the reference measured at the output while they judged it, which
///    becomes the level that "hold every sound to one level" holds everything at.
///
/// HOW IT WORKS. A short phrase plays at a fixed loudness with every other application
/// silenced and all processing bypassed, so the only thing being judged is the phrase.
/// The slider is the real Windows volume. The user finds "too loud", then "too quiet",
/// and is offered the midpoint - people judge those two limits far more repeatably than
/// they judge "correct", and the midpoint of two bounds is steadier than one guess.
///
/// WHAT WAS TRIED AND DROPPED. Earlier versions inferred a loudness target from where the
/// volume ended up, or moved the volume to 100% and folded the difference into a target.
/// Each made the result depend on things that move independently - where the volume
/// started, what the target was at the time, what else was playing - so the same
/// procedure gave different answers on different days. There is no separate loudness
/// target any more: balancing aims at one fixed internal level, and how loud that is
/// is simply the master volume.
///
/// IT ALWAYS PUTS THINGS BACK. Starting this silences every application and bypasses the
/// engine. Every way out - Done, Cancel, the close button, Alt+F4 - goes through the same
/// restore, because the alternative is a machine left with everything muted.
/// </summary>
public partial class CalibrationWindow : Window
{
    private readonly AudioEngine _engine;
    private SoundPlayer? _player;
    private string? _tempFile;

    private int _step;
    private double _loudBound;
    private double _quietBound;
    private readonly float _originalMaster;
    private readonly bool _wasBypassed;

    /// <summary>Where the master volume starts for the test.</summary>
    private const float StartingMaster = 0.4f;

    public CalibrationWindow(AudioEngine engine)
    {
        InitializeComponent();
        _engine = engine;
        _originalMaster = _engine.MasterVolume;

        // Bypass for the duration: no corrections, no preamp, nothing else audible.
        _wasBypassed = _engine.Bypassed;
        _engine.Bypassed = true;
        _engine.SilenceForCalibration();

        // Measure the reference on its own, from a clean slate.
        _engine.ResetOutputMeasurement();

        VolumeSlider.Minimum = 0.02;
        VolumeSlider.Maximum = 1.0;
        VolumeSlider.Value = StartingMaster;

        VolumeSlider.ValueChanged += (_, _) => ApplyLevel();

        NextButton.Click += (_, _) => Advance();
        CancelButton.Click += (_, _) => Cancel();

        Loaded += (_, _) => Start();
        Closed += (_, _) =>
        {
            StopSignal();

            // Closed some other way than Done or Cancel - Alt+F4, or the program being
            // shut down underneath it. Without this the window went away and left every
            // application at zero volume with the engine bypassed, which looks exactly
            // like the computer's sound having broken.
            if (!_finished) Abandon();
        };
    }

    /// <summary>
    /// Moves the real master volume, which is what the test is measuring.
    ///
    /// The reference is a fixed loudness, so the question being answered is "at what
    /// volume is this loudness comfortable" - and the answer is a volume, which is why
    /// the slider moves the actual system volume rather than attenuating our playback.
    /// Where it ends is where it stays.
    /// </summary>
    private void ApplyLevel()
    {
        _engine.MasterVolume = (float)VolumeSlider.Value;
        VolumeText.Text = $"{VolumeSlider.Value * 100:0}%";
    }

    private void Start()
    {
        try
        {
            byte[] wav = CalibrationSignal.CreateWav();

            // SoundPlayer loops from a stream happily, but wants a seekable one; a temp
            // file is simpler than keeping the whole buffer alive and rewinding it.
            _tempFile = Path.Combine(Path.GetTempPath(), "audiobalance-calibration.wav");
            File.WriteAllBytes(_tempFile, wav);

            _player = new SoundPlayer(_tempFile);
            _player.Load();
            _player.PlayLooping();

            // The session only exists once something is playing, so the level is applied
            // after starting rather than before.
            ApplyLevel();
        }
        catch (Exception ex)
        {
            Log.Error("Could not start the calibration signal", ex);
            StepText.Text = "Could not play the calibration signal. Closing.";
            return;
        }

        _step = 0;
        ShowStep();
    }

    private void ShowStep()
    {
        switch (_step)
        {
            case 0:
                StepText.Text = "You'll hear a short repeating phrase at a fixed loudness, " +
                                "with everything else muted. The slider is your Windows volume.\n\n" +
                                "Raise it until it is clearly too loud - not painful, just past " +
                                "where you would want to listen. Then press Next.";
                HintText.Text = "Finding your upper limit.";
                NextButton.Content = "Too loud";
                break;

            case 1:
                StepText.Text = "Now lower it until it is clearly too quiet - still audible, " +
                                "but below where you would want to listen. Then press Next.";
                HintText.Text = "Finding your lower limit.";
                NextButton.Content = "Too quiet";
                break;

            case 2:
                StepText.Text = "This is halfway between your two limits, which is where " +
                                "you are most likely to be comfortable.\n\n" +
                                "Adjust if you want, then press Done.";
                HintText.Text = "Your volume stays here, and the balance level is set to match it, " +
                                "so every app arrives at this loudness.";
                NextButton.Content = "Done";
                break;
        }
    }

    private void Advance()
    {
        switch (_step)
        {
            case 0:
                _loudBound = VolumeSlider.Value;
                _step = 1;
                ShowStep();
                break;

            case 1:
                _quietBound = VolumeSlider.Value;
                _step = 2;

                // Geometric mean: halfway in decibels, which is the perceptual middle of
                // two volumes rather than the arithmetic middle of two percentages.
                VolumeSlider.Value = Math.Clamp(Math.Sqrt(_loudBound * _quietBound),
                    VolumeSlider.Minimum, VolumeSlider.Maximum);

                ShowStep();
                break;

            default:
                Finish();
                break;
        }
    }

    /// <summary>
    /// Keeps both halves: the volume you chose, and the level it was chosen for.
    ///
    /// The reference was a fixed loudness, so settling on a volume means "this loudness
    /// is comfortable at this volume". Both numbers are therefore known, and both are
    /// kept - the master stays where you left it, and the balance level is set to the
    /// loudness the reference was playing at. Apps corrected to that level then arrive at
    /// exactly what you approved.
    /// </summary>
    private void Finish()
    {
        double chosenMaster = VolumeSlider.Value;

        // Capture BEFORE the signal stops: this is the reference exactly as it reached
        // the output while it was being judged, and it becomes what levelled audio is
        // held at.
        _engine.CaptureCalibrationReference();

        StopSignal();
        _finished = true;
        _engine.RestoreAfterCalibration();
        _engine.Bypassed = _wasBypassed;

        // Your volume stays where you put it - not restored, not forced to anything.
        _engine.MasterVolume = (float)chosenMaster;

        _engine.Config.CalibratedMasterVolume = chosenMaster;
        _engine.Config.Save();

        // Calibration defines the preferred loudness, so any offset left on the levelling
        // Volume slider is cleared. That slider is relative to the calibration; leaving it
        // at, say, 50% meant the levelled sound sat 6 dB below the loudness just approved,
        // and calibrating appeared not to have worked at all.
        _engine.LevellingOutputGain = 1.0;

        Log.Info($"Calibrated: master {chosenMaster:P0} (was {_originalMaster:P0}).");

        DialogResult = true;
        Close();
    }

    private void Cancel()
    {
        StopSignal();
        Abandon();

        DialogResult = false;
        Close();
    }

    /// <summary>True once the window has put everything back, by any route.</summary>
    private bool _finished;

    /// <summary>Puts every application, the engine and the master volume back as they were.</summary>
    private void Abandon()
    {
        if (_finished) return;
        _finished = true;

        try
        {
            _engine.RestoreAfterCalibration();
            _engine.MasterVolume = _originalMaster;
            _engine.Bypassed = _wasBypassed;
        }
        catch (Exception ex)
        {
            Log.Error("Could not restore after an abandoned calibration", ex);
        }
    }

    private void StopSignal()
    {
        try
        {
            _player?.Stop();
            _player?.Dispose();
            _player = null;

            if (_tempFile is not null && File.Exists(_tempFile)) File.Delete(_tempFile);
            _tempFile = null;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not clean up the calibration signal: {ex.Message}");
        }
    }
}
