using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace AudioBalance.Engine;

/// <summary>
/// Per-application settings and learned loudness, persisted between runs.
///
/// The learned value is the important part. Gated integrated loudness needs 10-20
/// seconds of actual audio before it means anything, so without persistence every
/// application would spend its first twenty seconds at the wrong level, every single
/// time it launched. Storing what was learned last time means an application starts at
/// roughly the right gain immediately and the measurement only has to refine it.
///
/// Keyed by executable path, lower-cased, for the same reason identity is: process
/// names collide (every Java application is javaw.exe) and PIDs do not survive a
/// restart.
/// </summary>
public sealed class AppProfile
{
    public string ExecutablePath { get; set; } = "";

    /// <summary>The user's slider, 0.0 to 2.0. 1.0 is the centre detent.</summary>
    public float UserGain { get; set; } = 1.0f;

    /// <summary>
    /// Last measured integrated loudness, LUFS. Null means never measured - the
    /// equalizer then leaves the application at unity until it has its own reading.
    ///
    /// Nullable rather than NaN, because JSON has no way to write NaN or infinity and
    /// System.Text.Json throws rather than inventing one. Using NaN as the sentinel made
    /// every single config save fail, silently as far as the user was concerned.
    /// </summary>
    public double? LearnedLufs { get; set; }

    /// <summary>
    /// This application's own memory window, in seconds. Null follows the global setting
    /// or the automatic choice.
    ///
    /// Worth having per application because the right window is a property of the
    /// material, not of the machine: a film and a voice call playing at once genuinely
    /// want different windows, and a global number has to be wrong for one of them.
    /// </summary>
    public double? MemorySeconds { get; set; }

    /// <summary>
    /// True once this application's defaults have been guessed from what kind of app it
    /// is. Guessing happens exactly once - a suggestion that reasserts itself after the
    /// user has changed something is worse than no suggestion at all.
    /// </summary>
    public bool Seeded { get; set; }

    public bool IsPriority { get; set; }
    public bool ExemptFromDucking { get; set; }
    public bool Excluded { get; set; }

    /// <summary>
    /// The Windows volume this application had before this program touched it, 0 to 1.
    /// What it is put back to on exit and bypass.
    /// </summary>
    public float? OriginalVolume { get; set; }

    /// <summary>
    /// The level this program left the application at when it closed while still turned
    /// down, or null if it was put back properly.
    ///
    /// Windows restores an application's last volume when it next starts. Without this
    /// there is no way to tell "the user set this to 6%" from "we set this to 6% and it
    /// closed before we could undo it", and the second was being remembered as the
    /// first.
    /// </summary>
    public float? LeftAtVolume { get; set; }
}

/// <summary>Everything the engine persists. Plain JSON, hand-editable on purpose.</summary>
public sealed class Configuration
{
    /// <summary>
    /// Equalizer shaping. Exposed because the useful value differs by setup: someone
    /// mixing a loud game with quiet voice needs a larger correction limit than someone
    /// balancing two music sources.
    /// </summary>
    public double EqMaxCorrectionDb { get; set; } = 12.0;

    /// <summary>How fast corrections move. Higher settles sooner but is easier to hear.</summary>
    public double EqRateDbPerSecond { get; set; } = 1.0;

    /// <summary>
    /// How far back the loudness measurement remembers, in seconds.
    ///
    /// One minute by default: long enough that each application keeps a stable character
    /// and the correction does not chase the audio, short enough that a single source
    /// whose own loudness changes - a video that goes from very quiet to very loud - is
    /// actually followed rather than outvoted by its own history.
    /// </summary>
    public double EqMemorySeconds { get; set; } = 60.0;

    /// <summary>
    /// Let each application choose its own memory window from what it is playing and
    /// what kind of application it is. On by default: the window depends on the material,
    /// which changes while you listen, and a single number set by hand has to be wrong
    /// for something.
    /// </summary>
    public bool EqAutoMemory { get; set; } = true;

    public double DuckDepthDb { get; set; } = -6.0;

    /// <summary>Gate timings, in seconds. Exposed because the right hold depends on how
    /// the people in your calls actually talk, and no default suits everyone.</summary>
    public double DuckAttackSeconds { get; set; } = 0.08;

    public double DuckHoldSeconds { get; set; } = 0.35;
    public double DuckReleaseSeconds { get; set; } = 0.4;

    public bool EqualizerEnabled { get; set; } = true;
    public bool DuckingEnabled { get; set; } = true;

    /// <summary>
    /// Keep Windows' notification sounds at the same level as the balanced mix.
    ///
    /// They cannot be balanced on their own terms - a chime has no ongoing loudness to
    /// measure - but leaving them at full volume while everything else is pulled down
    /// makes every notification louder than what you are listening to.
    /// </summary>
    public bool BalanceSystemSounds { get; set; } = true;

    /// <summary>
    /// Whether levelling also puts a limiter on each application's own stream, so one
    /// application's loud sound cannot push the others down.
    ///
    /// On, and there is no control for it in the panel - there is no reason to want the
    /// fault back. It is a setting at all for two reasons: it let the fix be measured
    /// against the old behaviour with nothing else changed, and it is a way out, by
    /// editing this file, if the pre-mix stage ever misbehaves with some sound driver.
    /// </summary>
    public bool PerAppLimiter { get; set; } = true;

    /// <summary>
    /// Hold every sound to a ceiling, using a limiter inside the audio path.
    ///
    /// The only mechanism here that can act on an individual sound rather than on an
    /// application's overall level. Off by default because it needs a plugin installed.
    /// </summary>
    public bool LimiterEnabled { get; set; }

    /// <summary>
    /// Volume after levelling, as a multiplier - 1.0 unchanged, up to 2.0. Same shape as
    /// an application's own slider.
    /// </summary>
    public double LevellingOutputGain { get; set; } = 1.0;

    /// <summary>
    /// The post-levelling gain the output controller last settled on, dB. Remembered so
    /// the next start begins at roughly the right loudness rather than re-finding it.
    ///
    /// Starts at -8 because the limiter pushes peaks to full scale, which typically lands
    /// around 8 dB louder than the calibration reference; the controller corrects the
    /// rest by measurement.
    /// </summary>
    public double LevellingLearnedGainDb { get; set; } = -8.0;

    /// <summary>
    /// The calibration reference as it actually measured at the output, LUFS - the
    /// loudness levelled audio is held at. Null until calibration has been run.
    ///
    /// Recorded rather than assumed, because the reference reaches the output through
    /// the user's own Equalizer APO settings as well as ours.
    /// </summary>
    public double? CalibratedOutputLufs { get; set; }

    // LimiterThresholdDb and LimiterDriveDb were here. Levelling now runs at fixed
    // internal settings, so there is nothing to store; old config files that still carry
    // the fields load fine, since unknown JSON properties are ignored.

    /// <summary>
    /// Write debug-level lines to the log. Off by default: at debug level the engine logs
    /// every volume change, around twenty lines a second while levelling. Turn it on (or
    /// start the program with --debug) when something needs diagnosing.
    /// </summary>
    public bool DebugLogging { get; set; }

    /// <summary>
    /// Whether the panel shows the tuning controls.
    ///
    /// Simple mode keeps what changes behaviour - per-app volume, priority, and whether
    /// balancing and ducking are on - and hides what needs understanding of the
    /// measurement to set well. It is the default because every hidden setting has a
    /// working default and, with automatic memory, chooses itself.
    /// </summary>
    public bool AdvancedMode { get; set; }

    /// <summary>
    /// Whether the panel has been dragged away from the tray.
    ///
    /// Pinned, it stays where it was put and stops closing when you click elsewhere -
    /// because moving it somewhere deliberately is itself the request to keep it there.
    /// Dropping it back near the tray, or pressing Dock, clears this.
    /// </summary>
    public bool PanelPinned { get; set; }

    public double PanelLeft { get; set; }
    public double PanelTop { get; set; }

    /// <summary>
    /// Master volume found by loudness calibration, 0 to 1. Zero means never calibrated.
    ///
    /// Recorded rather than just applied, so the result survives someone knocking their
    /// volume with a media key and can be restored.
    /// </summary>
    public double CalibratedMasterVolume { get; set; }

    public List<AppProfile> Applications { get; set; } = new();

    private string? _path;

    public AppProfile ProfileFor(string executablePath)
    {
        foreach (AppProfile profile in Applications)
        {
            if (string.Equals(profile.ExecutablePath, executablePath, StringComparison.OrdinalIgnoreCase))
                return profile;
        }

        var created = new AppProfile { ExecutablePath = executablePath };
        Applications.Add(created);
        return created;
    }

    public static Configuration Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                Configuration? loaded = JsonSerializer.Deserialize<Configuration>(File.ReadAllText(path));
                if (loaded is not null)
                {
                    loaded._path = path;
                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            // A broken config must never stop the program starting. Losing settings is
            // an inconvenience; failing to launch over it is not acceptable.
            Log.Warn($"Configuration unreadable, using defaults: {ex.Message}");
        }

        return new Configuration { _path = path };
    }

    public void Save()
    {
        if (_path is null) return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);

            string temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this,
                new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Error("Could not save configuration", ex);
        }
    }
}
