using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AudioBalance.Engine;

/// <summary>
/// Drives Equalizer APO's preamp, which is how this program achieves volume above 100%.
///
/// WHY THIS DEPENDENCY EXISTS.
///
/// Windows' per-application volume only attenuates - it has no setting above 100% - and
/// the audio engine that mixes everything (audiodg.exe) is a protected process that
/// cannot be injected into. So there are exactly three ways to make something louder
/// than full volume on Windows:
///
///  1. A system audio effect (an APO), which is what Equalizer APO provides.
///  2. Raising the master volume and attenuating everything else to compensate, which
///     works but is limited by wherever the master already sits and affects audio this
///     program does not manage.
///  3. Routing the audio through this program and multiplying the samples, which costs
///     40-60 ms of latency on everything and risks doubled audio.
///
/// The first is the only one that is both real amplification and free of latency, so it
/// is what the boost half of the volume sliders is built on.
///
/// HOW BOOST IS ACTUALLY DELIVERED. The APO preamp is system-wide, not per-application,
/// so it cannot boost one app on its own. It is used as headroom instead: to put one app
/// at 200%, the preamp goes up 6 dB and every other application's Windows volume comes
/// down 6 dB. The boosted app is genuinely louder; everything else sounds exactly as it
/// did. Their Windows numbers move, but what you hear from them does not.
///
/// If Equalizer APO is not installed, everything still works - there is simply no boost,
/// and sliders above 100% have nothing to give.
/// </summary>
internal sealed class EqualizerApoPreamp
{
    /// <summary>Our own config fragment, so the user's own settings are never touched.</summary>
    private const string FragmentName = "AudioBalance.txt";

    private readonly string? _configDirectory;
    private double _currentDb = double.NaN;

    public EqualizerApoPreamp()
    {
        _configDirectory = FindConfigDirectory();

        if (_configDirectory is null)
        {
            Log.Info("Equalizer APO not found - boost above 100% is unavailable.");
            return;
        }

        Log.Info($"Equalizer APO found at {_configDirectory}.");
        EnsureIncluded();
    }

    /// <summary>True when Equalizer APO is installed on this machine at all.</summary>
    public bool IsInstalled => _configDirectory is not null;

    /// <summary>
    /// True when boost is possible: Equalizer APO is installed AND attached to the output
    /// device that is actually in use.
    ///
    /// The second half was missing, and it mattered more than the first. Equalizer APO is
    /// enabled per output device, by a list its Device Selector keeps. "It is installed"
    /// says nothing about whether it is processing the device you are listening to - and
    /// Windows gives a device a brand-new identity whenever its driver is reinstalled or
    /// updated, which silently drops it off that list.
    ///
    /// That is what happened on the machine this was written for: a driver update gave
    /// the headphones a new identity, Equalizer APO stayed attached to the old one, and
    /// from then on the preamp and the limiter did nothing at all. This program carried on
    /// as if they worked - which means every application was turned DOWN to make room for
    /// a boost that never arrived. With levelling on that is 24 dB too quiet, with no
    /// error anywhere.
    ///
    /// So everything that relies on the preamp asks this, and when the answer is no the
    /// program falls back to what Windows alone can do: sliders up to 100%, cuts only.
    /// </summary>
    public bool IsAvailable => _configDirectory is not null && _onDevice;

    private bool _onDevice;

    /// <summary>The device Equalizer APO was last checked against, for the log and the UI.</summary>
    public string? DeviceId { get; private set; }

    /// <summary>
    /// Tells the preamp which output device is in use, so it can work out whether
    /// Equalizer APO is attached to it. Called whenever the engine binds to a device.
    /// </summary>
    public void SetDevice(string? deviceId)
    {
        bool sameDevice = string.Equals(deviceId, DeviceId, StringComparison.OrdinalIgnoreCase);
        DeviceId = deviceId;
        bool attached = _configDirectory is not null && IsAttachedTo(deviceId);

        // Logged when the answer or the device changes, not on every check - the panel
        // asks again each time it opens.
        if (attached != _onDevice || !sameDevice)
        {
            if (_configDirectory is not null)
            {
                if (attached) Log.Info($"Equalizer APO is active on the output device {deviceId}.");
                else Log.Warn($"Equalizer APO is installed but NOT enabled on the output device {deviceId} - " +
                              "boost and levelling are unavailable until it is ticked in Equalizer APO's Device Selector.");
            }
        }

        _onDevice = attached;

        // Not attached: make sure our fragment asks for nothing. It may still be read by
        // a different device that does have Equalizer APO, and a +24 dB preamp left
        // behind there would be a nasty surprise.
        if (!attached && _configDirectory is not null)
        {
            _currentDb = double.NaN;
            SetGainDb(0.0);
        }
    }

    /// <summary>
    /// Whether Equalizer APO's own records list this device.
    ///
    /// Its installer and Device Selector keep one registry key per device they have been
    /// attached to, under HKLM\SOFTWARE\EqualizerAPO\Child APOs, named by the device's
    /// GUID - the same GUID that ends a Windows device id. Reading it needs no special
    /// rights. If the key is missing altogether (a version that keeps its records some
    /// other way) the answer is "assume yes", because refusing to boost on a guess would
    /// break a working setup, whereas the failure this guards against leaves the key in
    /// place with the wrong device in it.
    /// </summary>
    private static bool IsAttachedTo(string? deviceId)
    {
        if (string.IsNullOrEmpty(deviceId)) return false;

        try
        {
            int brace = deviceId.LastIndexOf('{');
            if (brace < 0) return true;
            string guid = deviceId.Substring(brace);

            using Microsoft.Win32.RegistryKey? children =
                Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\EqualizerAPO\Child APOs");

            if (children is null) return true;

            foreach (string name in children.GetSubKeyNames())
            {
                if (string.Equals(name, guid, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not check whether Equalizer APO is on this device, assuming it is: {ex.Message}");
            return true;
        }
    }

    /// <summary>Equalizer APO's own tool for choosing which devices it is attached to.</summary>
    public string? DeviceSelectorPath
    {
        get
        {
            string? root = _configDirectory is null ? null : Path.GetDirectoryName(_configDirectory);
            if (root is null) return null;

            foreach (string name in new[] { "DeviceSelector.exe", "Configurator.exe" })
            {
                string candidate = Path.Combine(root, name);
                if (File.Exists(candidate)) return candidate;
            }

            return null;
        }
    }

    /// <summary>
    /// Locates a WORKING Equalizer APO install.
    ///
    /// The config folder alone is not enough, and assuming it was cost a round of
    /// debugging: an uninstall leaves the folder behind, so a machine with no Equalizer
    /// APO at all can still have a plausible-looking config directory. Writing a preamp
    /// there does nothing whatsoever, and the symptom is boost silently not working -
    /// which looks like a bug in this program rather than a missing dependency.
    ///
    /// So the binaries have to be there too.
    /// </summary>
    private static string? FindConfigDirectory()
    {
        string[] roots =
        {
            @"C:\Program Files\EqualizerAPO",
            @"C:\Program Files (x86)\EqualizerAPO"
        };

        foreach (string root in roots)
        {
            string config = Path.Combine(root, "config");
            if (!Directory.Exists(config)) continue;

            bool hasBinaries =
                File.Exists(Path.Combine(root, "Configurator.exe")) ||
                File.Exists(Path.Combine(root, "EqualizerAPO.dll")) ||
                Directory.Exists(Path.Combine(root, "bin"));

            if (hasBinaries) return config;

            Log.Warn($"Found {config} but no Equalizer APO binaries - " +
                     "it looks like a leftover from an uninstall. Boost is unavailable.");
        }

        return null;
    }

    /// <summary>
    /// Adds an Include line for our fragment to Equalizer APO's config.txt, once.
    ///
    /// A separate file rather than editing config.txt's own Preamp line, because that
    /// line belongs to the user - they may have set it deliberately, and this one is
    /// already at -6 dB. Writing our gain into our own file means their configuration is
    /// preserved exactly and ours can be cleared without guessing what was theirs.
    /// </summary>
    private void EnsureIncluded()
    {
        try
        {
            string configPath = Path.Combine(_configDirectory!, "config.txt");
            string includeLine = $"Include: {FragmentName}";

            // Write the fragment first, at unity, so the Include never points at nothing.
            WriteFragment(0.0);

            string[] lines = File.Exists(configPath) ? File.ReadAllLines(configPath) : Array.Empty<string>();
            if (lines.Any(l => l.Trim().Equals(includeLine, StringComparison.OrdinalIgnoreCase))) return;

            File.AppendAllText(configPath, Environment.NewLine + includeLine + Environment.NewLine);
            Log.Info("Added AudioBalance's preamp fragment to the Equalizer APO configuration.");
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not set up the Equalizer APO configuration: {ex.Message}");
        }
    }

    /// <summary>
    /// Sets the system preamp, in dB. Equalizer APO reloads its configuration whenever
    /// the file changes, so this takes effect within a few tens of milliseconds.
    /// </summary>
    public void SetGainDb(double gainDb)
    {
        if (_configDirectory is null) return;

        // Never write more than the boost actually needs. Digital gain has no free
        // headroom - content already near full scale will clip - so the preamp is raised
        // only as far as a slider has asked for, and dropped straight back afterwards.
        gainDb = _onDevice ? Math.Clamp(gainDb, 0.0, MaxGainDb) : 0.0;

        // Writing the same value repeatedly would have Equalizer APO reloading its
        // configuration several times a second for no reason.
        if (!double.IsNaN(_currentDb) && Math.Abs(gainDb - _currentDb) < 0.05) return;

        if (WriteFragment(gainDb))
        {
            _currentDb = gainDb;
            if (gainDb > 0.01) Log.Debug($"System preamp -> +{gainDb:0.0} dB");
        }
    }

    /// <summary>Whether the system limiter is applied.</summary>
    public bool LimiterEnabled { get; set; }

    /// <summary>
    /// The most boost the preamp may give, in dB.
    ///
    /// +12 normally, because without a limiter behind it, a boosted signal that reaches
    /// full scale simply clips. With levelling on, the preamp sits IN FRONT of LoudMax -
    /// Equalizer APO works in floating point, so nothing clips between the two, and the
    /// limiter catches the result - so it can safely go to +24 and lift genuinely quiet
    /// material all the way up.
    /// </summary>
    public double MaxGainDb =>
        _onDevice && LimiterEnabled && !Suspended && FindLimiterPlugin() is not null ? 24.0 : 12.0;

    /// <summary>
    /// How far down the levelling threshold sits, in dB.
    ///
    /// Fixed rather than exposed - a "how much do you want this to work" control is just a
    /// way to half-disable the feature. But the number is a real trade, and it has moved:
    ///
    /// It started at -18 dB. A report that it had "lost intensity on highs and lows" was
    /// read as the limiter flattening transients, and the setting was eased to -12 dB.
    ///
    /// That was a misreading. The complaint was that quiet was still too quiet and loud
    /// still too loud - NOT flat enough - which is the opposite direction. -24 dB lifts
    /// harder than either and pins more of the material to the ceiling.
    ///
    /// A limiter has a hard limit on how far this can go. It applies one fixed lift and
    /// catches peaks; a quiet PASSAGE gets the same lift as a loud one and stays quieter.
    /// Levelling passages against each other is done by the passage riding in the engine,
    /// in front of this.
    ///
    /// Now -30 dB, the bottom of LoudMax's range, on the request to turn everything up or
    /// down as far as needed. Everything above -30 dBFS is pinned to the ceiling; the cost
    /// is that dense material is flattened hard, so punch and dynamics are traded away for
    /// evenness - which is exactly the trade asked for.
    /// </summary>
    private const double LevellingThresholdDb = -30.0;

    /// <summary>
    /// Gain applied after the levelling, in dB - set by the engine's output controller so
    /// the levelled sound lands at the calibrated loudness. Positive values add a safety
    /// limiter at the end so they cannot clip.
    /// </summary>
    public double OutputGainDb { get; set; }

    /// <summary>True while the engine is bypassed: no limiter, nothing but the preamp.</summary>
    public bool Suspended { get; set; }

    // ---- Per-application limiter ----------------------------------------------------
    //
    // THE PROBLEM. The levelling limiter works on the finished mix. A limiter turns the
    // whole signal down for as long as any part of it is too loud - so one loud sound in
    // one application turned EVERY application down with it. Heard as: a bang in the game
    // and the music or the call drops out for a moment. Nothing was ducking; it is simply
    // what a limiter on a mix does.
    //
    // THE FIX. Equalizer APO runs in two places: once on the finished mix ("post-mix",
    // where everything of ours lived until now) and once on each application's own stream
    // before mixing ("pre-mix"). A limiter placed pre-mix is a separate limiter per
    // application, so a bang in the game is caught inside the game's stream and nothing
    // else is touched.
    //
    // WHAT WAS MEASURED BEFORE BUILDING IT (28 Nov 2026, a 1 kHz tone at -12 dBFS with a
    // pre-mix limiter, at 100% and at 25% application volume):
    //
    //   - Output loudness was identical at both volumes. So Windows applies an
    //     application's volume BEFORE the pre-mix stage, not after.
    //   - The per-application capture read the limited level, not the tone's own level.
    //     So the loudness meters hear each application AFTER its pre-mix stage.
    //
    // The first result decides the whole design. It means there is no per-application
    // volume control after a pre-mix limiter: if every application were simply pinned to
    // the ceiling there (the obvious version of this fix), the sliders, ducking and
    // auto-balance would all stop doing anything, because the limiter would undo them.
    //
    // So the pre-mix limiter is NOT used to lift anything. It has no gain of its own - it
    // is a ceiling and nothing else - and the ceiling sits a fixed distance above the
    // level every application is being held to. Below it an application's volume works
    // exactly as before; only the part of a sound that overshoots is caught. The lifting
    // of quiet sounds is still done where it was, on the mix.
    //
    // Being gain-neutral also makes it safe: a stream that Windows does not pass through
    // the pre-mix stage (raw or exclusive-mode audio) is simply not caught, instead of
    // coming out at the wrong level.

    private double _appCeilingDb = double.NaN;

    /// <summary>
    /// Sets the level no single application's stream may exceed, in dBFS as that stream
    /// is at the pre-mix stage (after its Windows volume). Only written while levelling;
    /// the engine works out the number - see AudioEngine.ApplyGainsLocked.
    /// </summary>
    public void SetAppCeilingDb(double ceilingDb)
    {
        // Not-a-number means "no per-application limiter". Half a decibel of change is
        // not worth a reload of Equalizer APO's configuration, and no change is worth
        // nothing at all - this is called on every tick.
        bool unchanged = double.IsNaN(ceilingDb)
            ? double.IsNaN(_appCeilingDb)
            : !double.IsNaN(_appCeilingDb) && Math.Abs(ceilingDb - _appCeilingDb) < 0.5;

        if (unchanged) return;

        _appCeilingDb = ceilingDb;
        Refresh();
    }

    // Strength and Ceiling used to be exposed here. Both are gone: the ceiling belongs at
    // 0 dB and nowhere else, since lowering it makes the output quieter without making it
    // more even - and how loud things are is the master volume's job.

    private string? _cachedPlugin;
    private DateTime _pluginCheckedUtc = DateTime.MinValue;

    /// <summary>
    /// The limiter plugin, re-checked at most every five seconds.
    ///
    /// The answer is needed on every 50 ms tick - whether levelling is possible decides
    /// how much boost is allowed - and scanning the plugin folder twenty times a second
    /// is pointless disk traffic for something that changes only when a file is added.
    /// </summary>
    private string? FindLimiterPlugin()
    {
        if ((DateTime.UtcNow - _pluginCheckedUtc).TotalSeconds < 5) return _cachedPlugin;

        _cachedPlugin = ScanForLimiterPlugin();
        _pluginCheckedUtc = DateTime.UtcNow;
        return _cachedPlugin;
    }

    /// <summary>
    /// The limiter plugin to load, or null if none is installed.
    ///
    /// VST2 (.dll) is preferred: Equalizer APO's plugin host is built around VST2, and
    /// VST3 support is inconsistent across versions. A .vst3 is accepted as a fallback
    /// because it is what most downloads put in front of you, and failing loudly later is
    /// better than refusing to try.
    /// </summary>
    private string? ScanForLimiterPlugin()
    {
        if (_configDirectory is null) return null;

        string? root = Path.GetDirectoryName(_configDirectory);
        if (root is null) return null;

        string pluginDirectory = Path.Combine(root, "VSTPlugins");
        if (!Directory.Exists(pluginDirectory)) return null;

        var candidates = new List<string>();

        foreach (string pattern in new[] { "*.dll", "*.vst3" })
        {
            foreach (string file in Directory.GetFiles(pluginDirectory, pattern))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (name.Contains("loudmax", StringComparison.OrdinalIgnoreCase)) candidates.Add(file);
            }
        }

        if (candidates.Count == 0) return null;
        // Order matters, and getting it wrong is silent.
        //
        // Equalizer APO runs inside audiodg.exe, which is 64-bit, so a 32-bit plugin
        // simply will not load - and a download typically contains both, named so that
        // the 32-bit one sorts first. Taking whatever came back first picked exactly the
        // build that cannot work.
        //
        // 64-bit VST2 first, then any VST2, then VST3 as a last resort.
        return candidates.FirstOrDefault(IsSixtyFourBitDll)
               ?? candidates.FirstOrDefault(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
               ?? candidates[0];
    }

    private static bool IsSixtyFourBitDll(string path)
    {
        if (!path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) return false;

        string name = Path.GetFileNameWithoutExtension(path);
        return name.Contains("64", StringComparison.OrdinalIgnoreCase)
               || name.Contains("x64", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when a limiter plugin is available to load.</summary>
    public bool LimiterAvailable => FindLimiterPlugin() is not null;

    /// <summary>
    /// True when the only limiter found is a VST3, which Equalizer APO's plugin host
    /// may refuse to load.
    ///
    /// Worth surfacing rather than leaving to chance: a plugin that fails to load does so
    /// silently, and the symptom is the feature appearing to do nothing at all - which is
    /// indistinguishable from a bug in this program.
    /// </summary>
    public bool LimiterIsVst3 =>
        FindLimiterPlugin() is string path &&
        path.EndsWith(".vst3", StringComparison.OrdinalIgnoreCase);

    private bool WriteFragment(double gainDb)
    {
        try
        {
            string path = Path.Combine(_configDirectory!, FragmentName);

            var text = new System.Text.StringBuilder();
            text.AppendLine("# Written by AudioBalance. Do not edit - this file is overwritten.");
            text.AppendLine("# It exists so your own Equalizer APO settings are never modified.");

            // Suspended covers bypass, and therefore calibration.
            //
            // Bypass used to reset the preamp and leave the limiter running. Calibration
            // runs in bypass, so with levelling on the reference being judged was itself
            // levelled - lifted and flattened into something louder than it was generated
            // at - and the volume chosen was a volume for THAT, not for the reference.
            bool limiting = _onDevice && LimiterEnabled && !Suspended && FindLimiterPlugin() is not null;

            // Nothing but a flat fragment unless Equalizer APO is on the device in use.
            if (!_onDevice) gainDb = 0.0;

            string? plugin = limiting ? FindLimiterPlugin() : null;
            var invariant = System.Globalization.CultureInfo.InvariantCulture;

            if (plugin is not null && !double.IsNaN(_appCeilingDb))
            {
                // One limiter per application, before mixing. See the Per-application
                // limiter section above for why, and for why it has no gain of its own.
                //
                // LoudMax cannot be asked for "a ceiling at -34 dB" directly: both of its
                // controls stop at -30. Threshold and output both at -30 is a limiter at
                // exactly -30 dBFS with no make-up gain, and a preamp either side of it
                // slides that ceiling to wherever it is wanted while cancelling out for
                // everything underneath.
                double shift = -30.0 - _appCeilingDb;
                string bottom = Normalise(-30.0);

                text.AppendLine("Stage: pre-mix");
                if (Math.Abs(shift) > 0.05) text.AppendLine($"Preamp: {shift.ToString("0.0", invariant)} dB");
                text.AppendLine($"VSTPlugin: Library \"{plugin}\" Thresh {bottom} Output {bottom}");
                if (Math.Abs(shift) > 0.05) text.AppendLine($"Preamp: {(-shift).ToString("0.0", invariant)} dB");
            }

            // Everything below is for the finished mix on the way to the speakers, and is
            // now said so. Left unsaid, Equalizer APO applies a configuration to its
            // capture stage as well - which would put our preamp and limiter on a
            // microphone, if Equalizer APO were ever enabled for one.
            if (plugin is not null) text.AppendLine("Stage: post-mix");

            text.AppendLine($"Preamp: {gainDb.ToString("0.0", invariant)} dB");

            if (plugin is not null)
            {
                // Fixed settings, no controls.
                //
                // Strength and Ceiling were exposed as sliders, and neither had a second
                // sensible answer. Ceiling belongs at 0 dB: anything lower just makes the
                // output quieter without making it more even, and how loud things are is
                // the master volume's job. Strength wants to be high enough that sounds
                // genuinely meet at one level, which is the entire point of the feature -
                // a low setting is a half-disabled version of it.
                //
                // So the levelling is simply on or off, everything arrives at the same
                // place, and the master volume decides where that place is.
                string drive = Normalise(LevellingThresholdDb);
                string ceiling = Normalise(0.0);

                // Parameters are NAME VALUE pairs separated by spaces, and the values are
                // NORMALISED 0-1 rather than decibels. Both were wrong at first - it
                // wrote "Thresh=-6.0", which Equalizer APO cannot parse, and an
                // unparseable line is ignored in silence, so the plugin loaded and sat at
                // its defaults doing nothing.

                text.AppendLine($"VSTPlugin: Library \"{plugin}\" Thresh {drive} Output {ceiling}");

                // Post-processing volume: one gain stage after the levelling.
                //
                // Equalizer APO applies filters in the order they are written, so a Preamp
                // line placed AFTER the plugin acts on the levelled result - the same way
                // an app's own slider acts on that app, but for the processed mix as a
                // whole.
                if (Math.Abs(OutputGainDb) > 0.05)
                {
                    string gain = OutputGainDb.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
                    text.AppendLine($"Preamp: {gain} dB");
                }

                // Above 100% the levelled audio would clip: the limiter has already
                // brought everything right up to full scale, so there is no headroom left
                // to boost into, and digital clipping is crackle rather than loudness. A
                // second instance at the very end catches anything over 0 dB, so a boost
                // makes things louder and denser instead of distorted. Below 100% there is
                // nothing to catch, so it is only added when it has work to do.
                if (OutputGainDb > 0.05)
                {
                    string top = Normalise(0.0);
                    text.AppendLine($"VSTPlugin: Library \"{plugin}\" Thresh {top} Output {top}");
                }

                // Hand the stage selection back the way it was found. This file is
                // included from the user's own configuration, and anything they add after
                // the Include should behave as if we had never changed it.
                text.AppendLine("Stage: post-mix capture");
            }

            File.WriteAllText(path, text.ToString());
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not write the Equalizer APO preamp: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Converts a decibel value into the 0-1 range Equalizer APO passes to a VST.
    ///
    /// LoudMax's Thresh and Output both run from -30 dB to 0 dB, so 0 dB is 1.0 and
    /// -30 dB is 0.0. Written with an invariant decimal point, because a machine with a
    /// comma as its decimal separator would otherwise produce a line the parser drops.
    /// </summary>
    private static string Normalise(double db)
    {
        const double range = 30.0;
        double normalised = Math.Clamp((db + range) / range, 0.0, 1.0);
        return normalised.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Rewrites the fragment so limiter changes take effect immediately.</summary>
    public void Refresh()
    {
        if (_configDirectory is null) return;

        double current = double.IsNaN(_currentDb) ? 0.0 : _currentDb;
        WriteFragment(current);
    }

    /// <summary>Returns the system to unity gain. Called on shutdown and on bypass.</summary>
    public void Reset()
    {
        if (_configDirectory is null) return;

        // Force the write even if we think it is already zero - leaving the system
        // boosted after we exit would be both surprising and, at volume, unpleasant.
        _currentDb = double.NaN;
        SetGainDb(0.0);
    }
}
