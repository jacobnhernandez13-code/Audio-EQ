using System;
using System.Linq;
using System.Threading;
using AudioBalance.Engine;
using AudioBalance.Engine.Audio;

namespace AudioBalance.Harness;

/// <summary>
/// Phase 1 test harness. Console only, deliberately.
///
/// The engine is the risky part of this product: it mutes real applications and
/// re-renders their audio, and if the process-loopback path does not work on a given
/// machine then nothing else matters. Proving it behind a console prompt means we find
/// that out before a single line of UI exists, and it keeps the failure modes visible
/// instead of hidden behind a tray icon.
/// </summary>
internal static class Program
{
    private static AudioEngine? _engine;

    // MTA because every audio thread in the engine is MTA and the COM objects are
    // freethreaded. An STA main thread would force marshalling through a message pump
    // that a console application does not run, which manifests as hangs.
    [MTAThread]
    private static void Main()
    {
        Console.Title = "AudioBalance - Phase 1 engine harness";

        Log.MinimumLevel = LogLevel.Debug;
        Log.Emitted += (level, message) =>
        {
            if (level >= LogLevel.Warn)
                WriteColoured(level == LogLevel.Error ? ConsoleColor.Red : ConsoleColor.Yellow,
                    $"  [{level}] {message}");
        };

        // Restore-on-exit, three ways, because leaving applications muted is the one
        // truly unacceptable failure. Ctrl+C, a normal exit, and an unhandled crash all
        // funnel into the same shutdown.
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; Shutdown(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Error("Unhandled exception - shutting down to restore audio", e.ExceptionObject as Exception);
            Shutdown();
        };

        Console.WriteLine("AudioBalance engine harness");
        Console.WriteLine($"Data folder: {AudioEngine.DataFolder}");
        Console.WriteLine();

        try
        {
            _engine = new AudioEngine();
            _engine.Start();
        }
        catch (Exception ex)
        {
            WriteColoured(ConsoleColor.Red, $"Engine failed to start: {ex.Message}");
            Console.WriteLine();
            Console.WriteLine("If this is a process-loopback activation failure, check that this is");
            Console.WriteLine("Windows 11 or Windows 10 build 20348 or later.");
            Console.WriteLine("Press any key to exit.");
            Console.ReadKey(true);
            return;
        }

        PrintHelp();

        // When stdin is redirected (running under an automation tool rather than a real
        // terminal) Console.ReadKey throws. Fall back to a line-based command loop with
        // the same commands, so the harness is drivable either way.
        if (Console.IsInputRedirected) RunLineCommandLoop();
        else RunCommandLoop();

        Shutdown();
    }

    /// <summary>
    /// Line-based equivalent of the key loop, for redirected stdin. Takes arguments on
    /// the same line ("g 0 1.8") because there is no interactive prompt to answer, and
    /// meters run for a fixed number of seconds rather than until a keypress.
    /// </summary>
    private static void RunLineCommandLoop()
    {
        string? line;
        while ((line = Console.ReadLine()) is not null)
        {
            string[] parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;

            string command = parts[0].ToLowerInvariant();
            var sources = _engine?.Sources ?? Array.Empty<AudioSource>();

            switch (command)
            {
                case "l":
                    PrintSources();
                    break;

                case "m":
                    int seconds = parts.Length > 1 && int.TryParse(parts[1], out int s) ? s : 5;
                    MonitorLevelsFor(seconds);
                    break;

                case "g":
                    if (parts.Length >= 3 &&
                        int.TryParse(parts[1], out int gi) && gi >= 0 && gi < sources.Count &&
                        float.TryParse(parts[2], out float gain))
                    {
                        _engine?.SetUserGain(sources[gi].ExecutablePath, gain);
                        Console.WriteLine($"  {sources[gi].DisplayName} desired {sources[gi].EffectiveGain:0.00}x " +
                                          $"-> Windows {sources[gi].AppliedGain:P0}");
                    }
                    else Console.WriteLine("  usage: g <index> <gain 0.0-2.0>");
                    break;

                case "x":
                    if (parts.Length >= 2 &&
                        int.TryParse(parts[1], out int xi) && xi >= 0 && xi < sources.Count)
                    {
                        _engine?.SetExcluded(sources[xi].ExecutablePath, !sources[xi].Excluded);
                        Console.WriteLine($"  {sources[xi].DisplayName} exclusion toggled.");
                    }
                    else Console.WriteLine("  usage: x <index>");
                    break;

                case "b":
                    if (_engine is null) break;
                    _engine.Bypassed = !_engine.Bypassed;
                    Console.WriteLine(_engine.Bypassed ? "  BYPASS ON" : "  BYPASS OFF");
                    break;

                case "u":
                    PrintLoudness();
                    break;

                case "r":
                    if (parts.Length >= 2 &&
                        int.TryParse(parts[1], out int ri) && ri >= 0 && ri < sources.Count)
                    {
                        _engine?.ResetMeasurement(sources[ri].ExecutablePath);
                        Console.WriteLine($"  {sources[ri].DisplayName} measurement reset.");
                    }
                    else Console.WriteLine("  usage: r <index>");
                    break;

                case "p":
                    if (parts.Length >= 2 && parts[1] == "none")
                    {
                        _engine?.SetPriority(null);
                        Console.WriteLine("  Priority cleared.");
                    }
                    else if (parts.Length >= 2 &&
                             int.TryParse(parts[1], out int pi) && pi >= 0 && pi < sources.Count)
                    {
                        _engine?.SetPriority(sources[pi].ExecutablePath);
                        Console.WriteLine($"  {sources[pi].DisplayName} is now the priority source.");
                    }
                    else Console.WriteLine("  usage: p <index> | p none");
                    break;

                case "nd":
                    if (parts.Length >= 2 &&
                        int.TryParse(parts[1], out int ni) && ni >= 0 && ni < sources.Count)
                    {
                        bool exempt = !sources[ni].ExemptFromDucking;
                        _engine?.SetDuckExempt(sources[ni].ExecutablePath, exempt);
                        Console.WriteLine($"  {sources[ni].DisplayName} duck exemption: {exempt}");
                    }
                    else Console.WriteLine("  usage: nd <index>");
                    break;

                case "dd":
                    if (parts.Length >= 2 && double.TryParse(parts[1], out double depth) && _engine is not null)
                    {
                        _engine.DuckDepthDb = depth;
                        Console.WriteLine($"  Duck depth is now {depth:0.0} dB.");
                    }
                    else Console.WriteLine("  usage: dd <dB, e.g. -6>");
                    break;

                case "eq":
                    if (_engine is null) break;
                    _engine.EqualizerEnabled = !_engine.EqualizerEnabled;
                    Console.WriteLine($"  Equalizer: {(_engine.EqualizerEnabled ? "ON" : "OFF")}");
                    break;

                case "dk":
                    if (_engine is null) break;
                    _engine.DuckingEnabled = !_engine.DuckingEnabled;
                    Console.WriteLine($"  Ducking: {(_engine.DuckingEnabled ? "ON" : "OFF")}");
                    break;

                case "hold":
                    if (parts.Length >= 2 && double.TryParse(parts[1], out double holdMs) && _engine is not null)
                    {
                        _engine.DuckHoldSeconds = holdMs / 1000.0;
                        Console.WriteLine($"  Duck hold is now {holdMs:0} ms.");
                    }
                    else Console.WriteLine("  usage: hold <milliseconds, e.g. 350>");
                    break;

                case "rel":
                    if (parts.Length >= 2 && double.TryParse(parts[1], out double relMs) && _engine is not null)
                    {
                        _engine.DuckReleaseSeconds = relMs / 1000.0;
                        Console.WriteLine($"  Duck release is now {relMs:0} ms.");
                    }
                    else Console.WriteLine("  usage: rel <milliseconds, e.g. 400>");
                    break;

                case "q":
                    return;

                default:
                    PrintHelp();
                    break;
            }

            Console.Out.Flush();
        }
    }

    /// <summary>
    /// Prints the BS.1770 measurements. Used to answer a question the engine cannot
    /// answer for itself: whether process loopback captures an application before or
    /// after its Windows volume is applied. If integrated loudness drops by 6 LU when
    /// the applied volume is halved, capture is post-volume and the equalizer has to
    /// compensate for its own corrections or it will chase its tail.
    /// </summary>
    private static void PrintLoudness()
    {
        if (_engine is null) return;

        var sources = _engine.Sources;
        Console.WriteLine();
        Console.WriteLine("   #  Application                       Win vol   Short-term   Integrated  Settled");
        Console.WriteLine("  ------------------------------------------------------------------------------");

        for (int i = 0; i < sources.Count; i++)
        {
            AudioSource source = sources[i];

            string shortTerm = double.IsNegativeInfinity(source.ShortTermLufs)
                ? "     -   " : $"{source.ShortTermLufs,7:0.0} LUFS";
            string integrated = double.IsNegativeInfinity(source.IntegratedLufs)
                ? "     -   " : $"{source.IntegratedLufs,7:0.0} LUFS";

            Console.WriteLine($"  {i,2}  {Truncate(source.DisplayName, 30),-30} " +
                              $"{source.AppliedGain,6:P0}  {shortTerm}  {integrated}  " +
                              $"{(source.MeasurementSettled ? "yes" : "no")}");
        }

        Console.WriteLine();
    }

    /// <summary>Prints level snapshots for a fixed duration. No cursor tricks - they do not survive redirection.</summary>
    private static void MonitorLevelsFor(int seconds)
    {
        if (_engine is null) return;

        for (int tick = 0; tick < seconds * 4; tick++)
        {
            var sources = _engine.Sources;
            if (sources.Count == 0)
            {
                Console.WriteLine("  (nothing is playing audio)");
            }
            else
            {
                var parts = sources.Take(6).Select(source =>
                {
                    int bars = (int)(Math.Clamp(source.PeakLevel, 0f, 1f) * 20);
                    return $"{Truncate(source.DisplayName, 16)} |{new string('#', bars).PadRight(20, '.')}|";
                });

                Console.WriteLine("  " + string.Join("   ", parts));
            }

            Console.Out.Flush();
            Thread.Sleep(250);
        }
    }

    private static void RunCommandLoop()
    {
        while (true)
        {
            ConsoleKeyInfo key = Console.ReadKey(true);

            switch (char.ToLowerInvariant(key.KeyChar))
            {
                case 'l':
                    PrintSources();
                    break;

                case 'm':
                    MonitorLevels();
                    break;

                case 'b':
                    if (_engine is null) break;
                    _engine.Bypassed = !_engine.Bypassed;
                    WriteColoured(_engine.Bypassed ? ConsoleColor.Yellow : ConsoleColor.Green,
                        _engine.Bypassed
                            ? "BYPASS ON - audio returned to Windows, applications unmuted."
                            : "BYPASS OFF - processing resumed.");
                    break;

                case 'x':
                    ToggleExclusion();
                    break;

                case 'g':
                    SetGain();
                    break;

                case '?':
                case 'h':
                    PrintHelp();
                    break;

                case 'q':
                    return;
            }
        }
    }

    private static void PrintHelp()
    {
        Console.WriteLine("  L  list audio sources          U  loudness measurements");
        Console.WriteLine("  M  live level meters           R  reset a source's measurement");
        Console.WriteLine("  G  set user gain               P  set priority source (p none to clear)");
        Console.WriteLine("  X  exclude/include a source    ND exempt a source from ducking");
        Console.WriteLine("  EQ toggle equalizer            DD set duck depth in dB");
        Console.WriteLine("  DK toggle ducking              B  toggle bypass");
        Console.WriteLine("  Q  quit");
        Console.WriteLine();
    }

    private static void PrintSources()
    {
        if (_engine is null) return;

        var sources = _engine.Sources;
        Console.WriteLine();

        if (sources.Count == 0)
        {
            Console.WriteLine("  (nothing is playing audio)");
            Console.WriteLine();
            return;
        }

        Console.WriteLine("   #  Application                    Win vol   EQ      User   Duck  Flags");
        Console.WriteLine("  --------------------------------------------------------------------------");

        for (int i = 0; i < sources.Count; i++)
        {
            AudioSource source = sources[i];

            double eqDb = source.EqualizationGain <= 0.0001 ? -80 : 20 * Math.Log10(source.EqualizationGain);
            double duckDb = source.DuckGain <= 0.0001 ? -80 : 20 * Math.Log10(source.DuckGain);

            string flags = source.IsPriority ? "PRIORITY " : "";
            if (source.ExemptFromDucking) flags += "no-duck ";
            if (source.Excluded) flags += "excluded ";
            if (!source.IsMetered) flags += "no-meter ";
            if (!source.MeasurementSettled && source.IsMetered) flags += "learning ";

            Console.WriteLine($"  {i,2}  {Truncate(source.DisplayName, 28),-28} {source.AppliedGain,6:P0}  " +
                              $"{eqDb,5:+0.0;-0.0}dB  {source.UserGain,4:0.00}  {duckDb,5:0.0}  {flags}");
        }

        Console.WriteLine();
    }

    private static void MonitorLevels()
    {
        if (_engine is null) return;

        Console.WriteLine();
        Console.WriteLine("Live levels - press any key to stop.");
        Console.WriteLine();

        while (!Console.KeyAvailable)
        {
            var sources = _engine.Sources;
            int lines = 0;

            foreach (AudioSource source in sources.Take(8))
            {
                int bars = (int)(Math.Clamp(source.PeakLevel, 0f, 1f) * 40);
                string meter = new string('#', bars).PadRight(40, '.');
                Console.WriteLine($"  {Truncate(source.DisplayName, 24),-24} |{meter}|");
                lines++;
            }

            if (lines == 0)
            {
                Console.WriteLine("  (nothing is playing audio)");
                lines = 1;
            }

            Thread.Sleep(100);

            // Redraw in place rather than scrolling, so the meters read like meters.
            Console.SetCursorPosition(0, Console.CursorTop - lines);
        }

        Console.ReadKey(true);
        Console.WriteLine();
    }

    private static void SetGain()
    {
        if (_engine is null) return;

        PrintSources();
        Console.Write("  Source number: ");
        if (!int.TryParse(Console.ReadLine(), out int index)) return;

        var sources = _engine.Sources;
        if (index < 0 || index >= sources.Count) return;

        Console.Write("  User gain (0.0 to 2.0, 1.0 = unity): ");
        if (!float.TryParse(Console.ReadLine(), out float gain)) return;

        sources[index].UserGain = gain;
        Console.WriteLine($"  {sources[index].DisplayName} -> {sources[index].EffectiveGain:0.00}x");
        Console.WriteLine();
    }

    private static void ToggleExclusion()
    {
        if (_engine is null) return;

        PrintSources();
        Console.Write("  Source number to toggle: ");
        if (!int.TryParse(Console.ReadLine(), out int index)) return;

        var sources = _engine.Sources;
        if (index < 0 || index >= sources.Count) return;

        AudioSource source = sources[index];
        _engine.SetExcluded(source.ExecutablePath, !source.Excluded);
        Console.WriteLine($"  {source.DisplayName} exclusion toggled.");
        Console.WriteLine();
    }

    private static string Truncate(string value, int length) =>
        value.Length <= length ? value : value[..(length - 1)] + "\u2026";

    private static void WriteColoured(ConsoleColor colour, string message)
    {
        ConsoleColor previous = Console.ForegroundColor;
        Console.ForegroundColor = colour;
        Console.WriteLine(message);
        Console.ForegroundColor = previous;
    }

    private static int _shutdownFlag;

    private static void Shutdown()
    {
        // Guard against the three exit paths racing each other. Disposing the engine
        // twice would be harmless in itself, but running the unmute pass concurrently
        // with the teardown is not worth reasoning about.
        if (Interlocked.Exchange(ref _shutdownFlag, 1) != 0) return;

        try
        {
            _engine?.Dispose();
            _engine = null;
            Console.WriteLine("Engine stopped, all applications unmuted.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Shutdown error: {ex.Message}");
        }
    }
}
