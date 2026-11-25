using System;
using System.Drawing;
using System.Threading;
using System.Windows;
using AudioBalance.Engine;
using Forms = System.Windows.Forms;

namespace AudioBalance.App;

/// <summary>
/// Application entry point and tray host.
///
/// There is deliberately no main window. The program lives in the notification area and
/// the only window is a popup that appears above the tray icon and closes when it loses
/// focus - which is what was asked for, and also what suits the job: this is something
/// you adjust for ten seconds and dismiss, not something you sit in front of.
/// </summary>
public partial class App : Application
{
    private Forms.NotifyIcon? _trayIcon;
    private PopupWindow? _popup;
    private AudioEngine? _engine;
    private Mutex? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        RepairEnvironment();

        // Everything that touches the engine lives in StartCore, and nothing in THIS
        // method does - on purpose. If Windows refuses to load AudioBalance.Engine.dll,
        // the refusal happens when the first method that mentions it is compiled, before
        // a single line of that method has run, so a try/catch inside it never sees the
        // failure. Keeping the engine out of this method puts the catch one level up,
        // where it works.
        //
        // That is not hypothetical. Smart App Control, which is on by default on a clean
        // Windows 11 install, blocks unsigned files it has not seen before, and it did
        // exactly that to the first installed build: the program died before it could
        // draw anything, with nothing on screen and only "Application Control policy has
        // blocked this file" in the Windows event log. A program that will not start
        // should at least say why.
        try
        {
            StartCore(e);
        }
        catch (Exception ex) when (ex is System.IO.FileLoadException
                                       or System.IO.FileNotFoundException
                                       or BadImageFormatException)
        {
            MessageBox.Show(
                "AudioBalance could not start because Windows refused to load one of its files:\n\n" +
                ex.Message + "\n\n" +
                "This is usually Smart App Control (Windows Security > App & browser control), " +
                "which blocks programs that are not signed by a publisher it recognises. " +
                "The details are in Event Viewer under Applications and Services Logs > " +
                "Microsoft > Windows > CodeIntegrity > Operational.",
                "AudioBalance", MessageBoxButton.OK, MessageBoxImage.Error);

            // Not Shutdown(): that runs the normal exit path, which mentions the engine
            // again and would fail the same way.
            Environment.Exit(1);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void StartCore(StartupEventArgs e)
    {

        // Info-level logging unless asked otherwise. Debug was left on throughout
        // development, which is right while building and wrong for something that runs
        // all day: it wrote about twenty lines a second and the log reached nine
        // megabytes. "--debug" on the command line, or DebugLogging in config.json, turns
        // it back on when something needs diagnosing.
        bool debugRequested = Array.Exists(e.Args, a =>
            a.Equals("--debug", StringComparison.OrdinalIgnoreCase));
        Log.MinimumLevel = debugRequested ? LogLevel.Debug : LogLevel.Info;

        // Two copies of this program would fight over every application's volume, each
        // overwriting the other several times a second. Refuse to start rather than let
        // that happen.
        _singleInstance = new Mutex(true, "AudioBalance.SingleInstance", out bool isFirst);
        if (!isFirst)
        {
            MessageBox.Show("AudioBalance is already running - look for it in the notification area.",
                "AudioBalance", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        try
        {
            _engine = new AudioEngine();
            if (_engine.Config.DebugLogging) Log.MinimumLevel = LogLevel.Debug;
            _engine.Start();

            // Take over the run-at-startup entry if it points at an older copy.
            StartupRegistration.RepointIfStale();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"AudioBalance could not start:\n\n{ex.Message}",
                "AudioBalance", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
            return;
        }

        try
        {
            _popup = new PopupWindow(_engine);
            CreateTrayIcon();
        }
        catch (Exception ex)
        {
            // A failure building the UI is otherwise invisible: WinExe has no console, and
            // Windows Error Reporting records only "a managed exception happened". Logging
            // it here is the difference between a diagnosable fault and a program that
            // silently does not start.
            Log.Error("Failed to build the user interface", ex);
            MessageBox.Show($"AudioBalance could not build its interface:\n\n{ex}",
                "AudioBalance", MessageBoxButton.OK, MessageBoxImage.Error);
            Cleanup();
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("Unhandled UI exception", args.Exception);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Error("Unhandled exception", args.ExceptionObject as Exception);

        // Restoring volumes on exit is not optional - see VolumeJournal. Session end
        // (logoff, shutdown) does not raise a normal exit, so it is hooked separately.
        SessionEnding += (_, _) => Cleanup();
    }

    /// <summary>
    /// Repairs environment variables WPF depends on but does not check.
    ///
    /// WPF's font cache builds a file URI from the "windir" variable during the static
    /// initialisation of System.Windows.Window. If that variable is missing or empty -
    /// which happens when the program is launched by a parent with a stripped
    /// environment, such as a service, a scheduler, or an automation tool - the URI is
    /// invalid and the exception surfaces as "the type initializer for
    /// System.Windows.Window threw an exception", four levels of TypeInitializationException
    /// deep, before any window exists.
    ///
    /// Nothing about that message points at an environment variable, so it is worth a
    /// couple of lines to prevent rather than a diagnosis every time it appears.
    /// SystemRoot carries the same value and is set far more reliably.
    /// </summary>
    private static void RepairEnvironment()
    {
        // "Usable", not just "set". The first version only repaired an EMPTY value, and
        // there is a second way for it to be wrong: Windows stores windir in the registry
        // as the literal text "%SystemRoot%", and a launcher that builds an environment
        // from the registry without expanding it hands that text over as-is. It is not
        // empty, so it was left alone, and it is not a path, so WPF failed exactly as
        // before. Anything that is not a real, rooted folder is replaced.
        if (IsUsableFolder(Environment.GetEnvironmentVariable("windir"))) return;

        string? systemRoot = Environment.GetEnvironmentVariable("SystemRoot");
        if (!IsUsableFolder(systemRoot)) systemRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!IsUsableFolder(systemRoot)) systemRoot = @"C:\Windows";

        Environment.SetEnvironmentVariable("windir", systemRoot);
    }

    private static bool IsUsableFolder(string? path)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(path)
                   && !path.Contains('%')
                   && System.IO.Path.IsPathFullyQualified(path)
                   && System.IO.Directory.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private void CreateTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => ShowPopup());
        menu.Items.Add(new Forms.ToolStripSeparator());

        var bypassItem = new Forms.ToolStripMenuItem("Bypass all processing")
        {
            CheckOnClick = true
        };

        bypassItem.CheckedChanged += (_, _) =>
        {
            if (_engine is not null) _engine.Bypassed = bypassItem.Checked;
        };

        menu.Items.Add(bypassItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => { Cleanup(); Shutdown(); });

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = TrayIconFactory.Create(),
            Text = "AudioBalance",
            Visible = true,
            ContextMenuStrip = menu
        };

        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left) ShowPopup();
        };
    }

    private void ShowPopup()
    {
        if (_popup is null) return;

        if (_popup.IsVisible)
        {
            _popup.Hide();
            return;
        }

        // If it went away in the last fraction of a second, this click is what closed
        // it - focus left the panel, its deactivate handler hid it, and only then did
        // this handler run. Showing it again would mean the click that dismissed it also
        // brought it back, so the icon appears to need clicking twice.
        if ((DateTime.UtcNow - _popup.LastHiddenUtc).TotalMilliseconds < 300) return;

        _popup.ShowNearTray();
    }

    private void Cleanup()
    {
        try
        {
            if (_trayIcon is not null)
            {
                // Without this the icon lingers in the tray as a ghost until the user
                // hovers over it. Disposing is the only reliable way to remove it.
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }

            _engine?.Dispose();
            _engine = null;
        }
        catch (Exception ex)
        {
            Log.Error("Shutdown cleanup failed", ex);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Cleanup();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}

/// <summary>
/// Draws the tray icon at runtime.
///
/// Generated rather than shipped as a .ico file, so the repository holds no binary
/// assets and the icon can adapt later (for example, showing a different glyph while
/// bypassed) without a design round trip.
/// </summary>
internal static class TrayIconFactory
{
    public static Icon Create(bool bypassed = false)
    {
        using var bitmap = new Bitmap(32, 32);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);

            // Three bars of different heights - a level meter, which is roughly what the
            // program is about.
            Color colour = bypassed ? Color.FromArgb(128, 128, 128) : Color.FromArgb(80, 200, 255);
            using var brush = new SolidBrush(colour);

            graphics.FillRectangle(brush, 5, 18, 6, 10);
            graphics.FillRectangle(brush, 13, 8, 6, 20);
            graphics.FillRectangle(brush, 21, 14, 6, 14);
        }

        return Icon.FromHandle(bitmap.GetHicon());
    }
}
