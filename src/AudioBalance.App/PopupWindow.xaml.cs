using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AudioBalance.Engine;
using AudioBalance.Engine.Audio;

namespace AudioBalance.App;

public partial class PopupWindow : Window
{
    private readonly AudioEngine _engine;
    private readonly ObservableCollection<SourceRow> _rows = new();
    private readonly DispatcherTimer _refresh;
    private SnapPreview? _snapPreview;
    private bool _loading = true;

    public PopupWindow(AudioEngine engine)
    {
        InitializeComponent();
        _engine = engine;
        SourceList.ItemsSource = _rows;

        DuckDepthSlider.Value = _engine.DuckDepthDb;
        HoldSlider.Value = _engine.DuckHoldSeconds * 1000.0;
        // The Master bar IS the Windows master volume.
        //
        // There were two loudness controls - a balance target in LUFS and the system
        // volume - and they multiplied. Changing either changed how loud things were, so
        // neither meant anything alone, and calibrating one was invalidated by the other.
        // Now auto-balance makes apps equally loud at a fixed internal target, and exactly
        // one control decides how loud that is: the volume Windows already has.
        //
        // It lived under Settings as "Level", visible only in Advanced mode. It is the
        // most-used control in the panel, so it moved to the top, above the applications,
        // where it is always on screen. Moved rather than copied: two sliders for one
        // value is one more thing to wonder about.
        MasterSlider.Value = _engine.MasterVolume;
        MemorySlider.Value = _engine.EqMemorySeconds;
        AutoMemoryCheck.IsChecked = _engine.EqAutoMemory;
        MaxCorrectionSlider.Value = _engine.EqMaxCorrectionDb;
        RateSlider.Value = _engine.EqRateDbPerSecond;
        EqualizerCheck.IsChecked = _engine.EqualizerEnabled;
        DuckingCheck.IsChecked = _engine.DuckingEnabled;
        LimiterCheck.IsChecked = _engine.LimiterEnabled;
        LimiterCheck.IsEnabled = _engine.LimiterAvailable;
        LevellingOutputSlider.Value = SourceRow.GainToPosition(_engine.LevellingOutputGain);

        LevellingOutputSlider.ValueChanged += (_, _) =>
        {
            if (!_loading)
            {
                // Same snap points and rounding as the app sliders.
                double gain = SourceRow.SnapGain(SourceRow.PositionToGain(LevellingOutputSlider.Value));
                _engine.LevellingOutputGain = gain;
            }

            UpdateSettingsText();
        };

        // Levelling is on or off, nothing else. See EqualizerApoPreamp for why the
        // Strength and Ceiling controls were removed.
        LimiterCheck.Click += (_, _) =>
        {
            _engine.LimiterEnabled = LimiterCheck.IsChecked == true;
            UpdateSettingsText();
        };

        StartupCheck.IsChecked = StartupRegistration.IsEnabled();

        // Say so up front when boost cannot work. Silently doing nothing when a slider
        // goes past 100% reads as a broken program rather than a missing dependency.
        // Which of the two it is - not installed, or installed but not attached to the
        // output in use - is worked out in UpdateSettingsText, because it can change
        // while the program runs: the default device changes, or a driver update drops
        // the device off Equalizer APO's list.
        BoostFixLink.Click += (_, _) => FixBoost();
        UpdateSettingsText();
        _loading = false;

        DuckDepthSlider.ValueChanged += (_, _) =>
        {
            if (!_loading) _engine.DuckDepthDb = DuckDepthSlider.Value;
            UpdateSettingsText();
        };

        HoldSlider.ValueChanged += (_, _) =>
        {
            if (!_loading) _engine.DuckHoldSeconds = HoldSlider.Value / 1000.0;
            UpdateSettingsText();
        };

        MasterSlider.ValueChanged += (_, _) =>
        {
            if (!_loading) _engine.MasterVolume = (float)MasterSlider.Value;
            UpdateSettingsText();
        };

        MemorySlider.ValueChanged += (_, _) =>
        {
            if (!_loading) _engine.EqMemorySeconds = MemorySlider.Value;
            UpdateSettingsText();
        };

        MaxCorrectionSlider.ValueChanged += (_, _) =>
        {
            if (!_loading) _engine.EqMaxCorrectionDb = MaxCorrectionSlider.Value;
            UpdateSettingsText();
        };

        RateSlider.ValueChanged += (_, _) =>
        {
            if (!_loading) _engine.EqRateDbPerSecond = RateSlider.Value;
            UpdateSettingsText();
        };

        // Ducking as a percentage for simple mode. 50% means "half as loud", which is
        // -6 dB - the same number the advanced slider shows, in the units most people
        // actually think in.
        DuckPercentSlider.Value = DepthToPercent(_engine.DuckDepthDb);

        DuckPercentSlider.ValueChanged += (_, _) =>
        {
            if (!_loading)
            {
                _engine.DuckDepthDb = PercentToDepth(DuckPercentSlider.Value);
                DuckDepthSlider.Value = _engine.DuckDepthDb;
            }

            UpdateSettingsText();
        };

        CalibrateButton.Click += (_, _) =>
        {
            // Hide first: the popup closes on deactivate, and the calibration window
            // taking focus would otherwise dismiss it out from under the dialog.
            Hide();
            new CalibrationWindow(_engine) { Owner = null }.ShowDialog();

            // Calibration sets the master volume, which is now the Level, and resets the
            // levelling Volume to 100%.
            _loading = true;
            MasterSlider.Value = _engine.MasterVolume;
            LevellingOutputSlider.Value = SourceRow.GainToPosition(_engine.LevellingOutputGain);
            _loading = false;
            UpdateSettingsText();
        };

        AdvancedCheck.IsChecked = _engine.Config.AdvancedMode;
        ApplyMode();
        ApplyPinnedState();

        AdvancedCheck.Click += (_, _) =>
        {
            _engine.Config.AdvancedMode = AdvancedCheck.IsChecked == true;
            _engine.Config.Save();
            ApplyMode();

            // The panel changes height a lot between modes, so it has to be put back
            // against the bottom of the screen rather than left where it was.
            if (IsVisible) Reposition();
        };

        AutoMemoryCheck.Click += (_, _) =>
        {
            _engine.EqAutoMemory = AutoMemoryCheck.IsChecked == true;
            UpdateSettingsText();
        };

        EqualizerCheck.Click += (_, _) => _engine.EqualizerEnabled = EqualizerCheck.IsChecked == true;
        DuckingCheck.Click += (_, _) => _engine.DuckingEnabled = DuckingCheck.IsChecked == true;
        StartupCheck.Click += (_, _) => StartupRegistration.SetEnabled(StartupCheck.IsChecked == true);
        BypassButton.Click += (_, _) => ToggleBypass();

        // A timer rather than an event subscription for the live values. Meters and
        // ducking move continuously; pushing an event per change would mean thousands of
        // dispatcher marshals a second for something the eye samples at 20 Hz anyway.
        _refresh = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };

        _refresh.Tick += (_, _) => Refresh();

        Deactivated += (_, _) =>
        {
            // A panel you have deliberately placed should stay where you put it and stay
            // open. Closing it on click-away is right for something anchored to the tray
            // and wrong for something you have moved somewhere on purpose.
            if (!_engine.Config.PanelPinned) Hide();
        };

        PreviewKeyDown += (_, args) => { if (args.Key == Key.Escape) Hide(); };

        HeaderBar.MouseLeftButtonDown += (_, args) =>
        {
            if (args.ButtonState != MouseButtonState.Pressed) return;

            double startLeft = Left;
            double startTop = Top;

            LocationChanged += OnDragLocationChanged;

            try { DragMove(); }
            catch (InvalidOperationException) { return; }   // mouse released mid-call
            finally
            {
                LocationChanged -= OnDragLocationChanged;
                _snapPreview?.HidePreview();
            }

            // A click is not a drag. Without this, clicking the header of a panel that
            // happens to be sitting near its docked position would snap and un-pin it,
            // so a stray click somewhere harmless would undo the placement.
            bool moved = Math.Abs(Left - startLeft) > 3 || Math.Abs(Top - startTop) > 3;
            if (moved) SettleAfterDrag();
        };

        DockButton.Click += (_, _) =>
        {
            // Dock means "put it away", so it just hides - it does not march the panel
            // across to the tray first.
            //
            // Moving it looked reasonable and was jarring in practice: a panel pinned on
            // a second monitor jumped to the primary one and sat there, which reads as
            // the window having escaped rather than been dismissed. Whether it moves is
            // invisible anyway, because the next thing that happens is it disappearing.
            //
            // Un-pinning is the part that matters: reopening from the tray puts it back
            // at the tray, which is what the button promised.
            _engine.Config.PanelPinned = false;
            _engine.Config.Save();
            ApplyPinnedState();
            Hide();
        };

        // The panel resizes itself as rows come and go, so position has to follow height
        // rather than being set once.
        SizeChanged += (_, _) => { if (IsVisible) Reposition(); };

        IsVisibleChanged += OnVisibilityChanged;
    }

    /// <summary>
    /// Positions the popup just above the notification area and shows it.
    ///
    /// The taskbar can be on any edge and the tray is not where the mouse is, so this
    /// works from the working area rather than the cursor: the working area excludes the
    /// taskbar, so its bottom-right corner is the inside corner of the tray on a default
    /// setup, and the same arithmetic degrades sensibly on the other edges.
    /// </summary>
    public void ShowNearTray()
    {
        // Populate before measuring. The rows are filled by a timer, so showing first
        // means the window sizes itself while empty, gets positioned for that height, and
        // then grows downward as applications appear - straight off the bottom of the
        // screen.
        Refresh();

        Rect work = SystemParameters.WorkArea;
        MaxHeight = Math.Max(240, work.Height - 24);

        Show();
        UpdateLayout();
        Reposition();

        Activate();
        Focus();
        _refresh.Start();
    }

    /// <summary>
    /// Shows or hides the snap outline while a drag is in progress.
    ///
    /// Runs on every position change during the drag, which is often - so it does
    /// nothing but arithmetic and a visibility check, and reuses one window rather than
    /// creating anything.
    /// </summary>
    private void OnDragLocationChanged(object? sender, EventArgs e)
    {
        if (!IsOverDockZone())
        {
            _snapPreview?.HidePreview();
            return;
        }

        (double dockedLeft, double dockedTop) = DockedPosition();

        _snapPreview ??= new SnapPreview();
        _snapPreview.ShowAt(dockedLeft, dockedTop, Width, ActualHeight);
    }

    /// <summary>
    /// Where the panel sits when docked, and therefore where the snap outline is drawn
    /// and which region snaps. One definition for all three.
    /// </summary>
    private (double Left, double Top) DockedPosition()
    {
        Rect work = SystemParameters.WorkArea;
        double height = Math.Min(ActualHeight, Math.Max(240, work.Height - 24));

        return (Math.Max(work.Left + 8, work.Right - Width - 12),
                Math.Max(work.Top + 8, work.Bottom - height - 12));
    }

    /// <summary>
    /// How close to its docked position the panel has to be dropped to snap home.
    ///
    /// Applies to the window's own corner, as a fallback. The primary test is where the
    /// cursor is - see IsOverDockZone.
    /// </summary>
    private const double SnapDistance = 90.0;

    /// <summary>Size of the corner region the cursor has to be in to snap, in DIU.</summary>
    private const double DockZoneSize = 320.0;

    /// <summary>
    /// Whether the drag should snap home: is the cursor inside the outline?
    ///
    /// The zone IS the blue box. Not a corner square that happens to contain it, not a
    /// distance from the window's corner - the region shown on screen and the region that
    /// snaps are the same rectangle, so what you see is exactly what you get.
    ///
    /// Both earlier attempts got this wrong by measuring something the user cannot see.
    /// First the window's top-left corner, which sits far from the pointer and moves
    /// depending on where the header was grabbed. Then a fixed corner square, which did
    /// not line up with the outline being drawn - so the preview could vanish while the
    /// pointer was still visibly inside it.
    /// </summary>
    private bool IsOverDockZone()
    {
        (double dockedLeft, double dockedTop) = DockedPosition();

        Rect work = SystemParameters.WorkArea;
        double height = Math.Min(ActualHeight, Math.Max(240, work.Height - 24));

        var zone = new Rect(dockedLeft, dockedTop, Width, height);
        return zone.Contains(CursorPosition());
    }

    /// <summary>The mouse position in device-independent units, matching window coordinates.</summary>
    private Point CursorPosition()
    {
        System.Drawing.Point physical = System.Windows.Forms.Control.MousePosition;
        DpiScale dpi = VisualTreeHelper.GetDpi(this);

        return new Point(physical.X / dpi.DpiScaleX, physical.Y / dpi.DpiScaleY);
    }

    /// <summary>
    /// Decides what a drag meant: moved away, or put back.
    ///
    /// Dropping it near where it docks snaps it home and returns it to normal behaviour -
    /// anchored to the tray, closing on click-away. Dropping it anywhere else pins it
    /// there and keeps it open.
    ///
    /// No modes to learn and nothing to enable: the position is the setting. Dragging it
    /// away says "keep this where I put it", and dragging it back undoes that.
    /// </summary>
    private void SettleAfterDrag()
    {
        (double dockedLeft, double dockedTop) = DockedPosition();
        bool nearDock = IsOverDockZone();

        _engine.Config.PanelPinned = !nearDock;

        if (nearDock)
        {
            Left = dockedLeft;
            Top = dockedTop;
        }
        else
        {
            _engine.Config.PanelLeft = Left;
            _engine.Config.PanelTop = Top;
        }

        _engine.Config.Save();
        ApplyPinnedState();
    }

    private void ApplyPinnedState()
    {
        DockButton.Visibility = _engine.Config.PanelPinned
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void Reposition()
    {
        Rect work = SystemParameters.WorkArea;
        double maxHeight = Math.Max(240, work.Height - 24);

        if (Math.Abs(MaxHeight - maxHeight) > 1) MaxHeight = maxHeight;

        double height = Math.Min(ActualHeight, maxHeight);

        if (_engine.Config.PanelPinned)
        {
            // Keep the placed position, but never let growth push it off screen - the
            // Settings expander can add a lot of height in one click.
            //
            // Clamped to the VIRTUAL screen, which spans every monitor. Clamping to
            // SystemParameters.WorkArea was the bug that kept dragging the panel back to
            // the primary display: that rectangle covers one monitor, so any position on
            // a second one is outside it and got pulled to its edge. The guard meant to
            // keep the window reachable was moving it off the monitor it was placed on.
            double virtualLeft = SystemParameters.VirtualScreenLeft;
            double virtualTop = SystemParameters.VirtualScreenTop;
            double virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
            double virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;

            Left = Math.Clamp(_engine.Config.PanelLeft, virtualLeft,
                Math.Max(virtualLeft, virtualRight - Width));

            Top = Math.Clamp(_engine.Config.PanelTop, virtualTop,
                Math.Max(virtualTop, virtualBottom - height));

            return;
        }

        Left = Math.Max(work.Left + 8, work.Right - Width - 12);
        Top = Math.Max(work.Top + 8, work.Bottom - height - 12);

        // Logged because "I can't see it" has two very different causes - a control that
        // did not render, and a window positioned off the visible area - and they are
        // indistinguishable from the outside.
        Log.Debug($"Popup geometry: work={work.Width:0}x{work.Height:0} at ({work.Left:0},{work.Top:0}) " +
                  $"window={Width:0}x{ActualHeight:0} at ({Left:0},{Top:0}) maxHeight={maxHeight:0}");
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);

        // Only stop refreshing if the panel is going away. A pinned panel stays on
        // screen after losing focus - on a second monitor, next to a fullscreen game,
        // which is exactly when watching the meters is useful - and stopping the timer
        // there left it visible but frozen.
        if (!_engine.Config.PanelPinned) _refresh.Stop();
    }

    /// <summary>
    /// When the panel last became hidden.
    ///
    /// Needed to make the tray icon toggle correctly. Clicking the icon moves focus away
    /// from the panel, which fires Deactivated and hides it - and only then does the
    /// click handler run, find a hidden panel, and helpfully show it again. The click
    /// that was meant to close it reopens it instead, so it takes two.
    ///
    /// The tray handler uses this to tell "the user wants it open" from "it just closed
    /// because of this very click".
    /// </summary>
    public DateTime LastHiddenUtc { get; private set; } = DateTime.MinValue;

    /// <summary>Refresh only while actually on screen, whatever the focus is doing.</summary>
    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            // Opening the panel is the moment someone comes back from Equalizer APO's
            // Device Selector, so it is when the answer is most likely to have changed.
            _engine.RecheckBoostAvailability();
            _refresh.Start();
        }
        else
        {
            _refresh.Stop();
            LastHiddenUtc = DateTime.UtcNow;
        }
    }

    private void ToggleBypass()
    {
        _engine.Bypassed = !_engine.Bypassed;
        UpdateSettingsText();
    }

    /// <summary>
    /// Shows or hides the advanced controls.
    ///
    /// What stays in simple mode is what changes the behaviour: which apps are how loud,
    /// which one has priority, and whether balancing and ducking are on at all. What
    /// hides is the tuning - target loudness, memory window, correction limit, speed,
    /// duck depth and hold. Those have defaults that work, and every one of them is a
    /// number you would have to understand the measurement to set well.
    ///
    /// Simple mode also switches memory to automatic, because a hidden manual window
    /// would otherwise sit at whatever it was last set to with no way to see or fix it.
    /// </summary>
    /// <summary>
    /// "Turn down by N%" as a decibel attenuation. 50% is half as loud, which is -6 dB;
    /// 100% is silence. Percentages are what people think in; decibels are what the
    /// ducker needs.
    /// </summary>
    private static double PercentToDepth(double percent)
    {
        double remaining = 1.0 - Math.Clamp(percent, 0, 100) / 100.0;
        if (remaining <= 0.001) return -40.0;
        return Math.Clamp(20.0 * Math.Log10(remaining), -40.0, 0.0);
    }

    private static double DepthToPercent(double depthDb)
    {
        double remaining = Math.Pow(10.0, Math.Clamp(depthDb, -40.0, 0.0) / 20.0);
        return Math.Clamp((1.0 - remaining) * 100.0, 0, 100);
    }

    private void ApplyMode()
    {
        bool advanced = _engine.Config.AdvancedMode;

        EqAdvanced.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        DuckAdvanced.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        DuckSimple.Visibility = advanced ? Visibility.Collapsed : Visibility.Visible;

        if (!advanced && !_engine.EqAutoMemory)
        {
            _engine.EqAutoMemory = true;
            AutoMemoryCheck.IsChecked = true;
        }

        // The per-app Windows percentage is bookkeeping, not something to act on, and in
        // simple mode it just invites the question of why it does not match the slider.
        foreach (SourceRow row in _rows) row.RefreshMode();

        UpdateSettingsText();
    }

    /// <summary>
    /// Shows why boost and levelling are unavailable, when they are, with the way to fix it.
    ///
    /// Two different problems that used to share one message ("not installed"), which
    /// was simply false in the second case and left no clue what to do about it.
    /// </summary>
    private void UpdateBoostWarning()
    {
        if (_engine.BoostAvailable)
        {
            BoostWarningText.Visibility = Visibility.Collapsed;
            return;
        }

        BoostWarningText.Visibility = Visibility.Visible;

        if (!_engine.BoostInstalled)
        {
            BoostWarningRun.Text = "Boost above 100% and levelling need Equalizer APO, which is not " +
                                   "installed. Sliders still work up to 100%. ";
            BoostFixRun.Text = "Get Equalizer APO";
        }
        else
        {
            BoostWarningRun.Text = "Equalizer APO is installed but not switched on for the output you are " +
                                   "using, so boost above 100% and levelling are off. Windows does this " +
                                   "when a driver update re-creates the device. ";
            BoostFixRun.Text = "Open its Device Selector";
        }
    }

    /// <summary>
    /// Opens whatever fixes the missing boost: Equalizer APO's own Device Selector if it
    /// is installed, its download page if it is not.
    ///
    /// The Device Selector asks Windows for administrator rights itself, which is right -
    /// attaching an audio effect to a device is a system change, and this program stays
    /// unelevated. Tick the device, let it restart audio or reboot, and the next time the
    /// panel opens it is checked again.
    /// </summary>
    private void FixBoost()
    {
        try
        {
            if (_engine.BoostInstalled && _engine.DeviceSelectorPath is string selector)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(selector)
                {
                    UseShellExecute = true,

                    // Started IN Equalizer APO's own folder, which is not optional. The
                    // Device Selector is a Qt program whose Qt files sit in a "qt" folder
                    // beside it, and it looks for them relative to the folder it is
                    // started in, not the folder it lives in. Started from anywhere else
                    // it dies at once with "no Qt platform plugin could be initialized" -
                    // which is exactly what the first version of this link did.
                    WorkingDirectory = System.IO.Path.GetDirectoryName(selector)!
                });
                return;
            }

            // Not installed. The installer puts a setup script beside the program that
            // fetches Equalizer APO and LoudMax from their makers; use it when it is
            // there, and fall back to the download page for a copy run from a build
            // folder.
            string script = System.IO.Path.Combine(AppContext.BaseDirectory, "Setup-BoostAndLevelling.ps1");

            var start = System.IO.File.Exists(script)
                ? new System.Diagnostics.ProcessStartInfo("powershell.exe",
                    $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\"")
                : new System.Diagnostics.ProcessStartInfo("https://sourceforge.net/projects/equalizerapo/");

            start.UseShellExecute = true;
            System.Diagnostics.Process.Start(start);
        }
        catch (Exception ex)
        {
            // Declining the administrator prompt lands here. Not an error worth a dialog.
            Log.Info($"Did not open the Equalizer APO fix: {ex.Message}");
        }
    }

    private void UpdateSettingsText()
    {
        DuckDepthText.Text = $"{DuckDepthSlider.Value:0} dB";
        HoldText.Text = $"{HoldSlider.Value:0} ms";
        MasterText.Text = $"{MasterSlider.Value * 100:0}%";
        // Automatic memory owns the value, so the slider is greyed out and the readout
        // shows what was actually chosen rather than the now-ignored manual setting.
        bool auto = _engine.EqAutoMemory;
        MemorySlider.IsEnabled = !auto;
        MemorySlider.Opacity = auto ? 0.4 : 1.0;

        double memorySeconds = auto ? _engine.AutoMemorySeconds : MemorySlider.Value;

        MemoryText.Text = memorySeconds >= 90
            ? $"{memorySeconds / 60.0:0.0} min"
            : $"{memorySeconds:0} s";

        DuckPercentText.Text = $"{DuckPercentSlider.Value:0}%";

        // Ducking with nothing starred looks identical to ducking being broken, so say
        // which it is.
        bool hasPriority = false;
        foreach (AudioSource source in _engine.Sources)
        {
            if (source.IsPriority) { hasPriority = true; break; }
        }

        DuckStatusText.Text = _engine.DuckingEnabled && !hasPriority ? "star an app" : "";
        // Name the actual thing that is missing. "needs LoudMax" was shown for every
        // case, including the ones where LoudMax was installed and the problem was
        // Equalizer APO - which sends someone off to reinstall the wrong thing.
        LimiterStatusText.Text = !_engine.BoostInstalled ? "needs Equalizer APO"
            : !_engine.BoostAvailable ? "not on this output"
            : !_engine.LimiterAvailable ? "needs LoudMax"
            : _engine.LimiterIsVst3 ? "VST3 - may not load"
            : "";

        LimiterCheck.IsEnabled = _engine.LimiterAvailable;
        UpdateBoostWarning();

        // The volume only acts on the levelled sound, so it is greyed out while levelling
        // is off rather than sitting there looking like it should do something.
        LevellingOutputText.Text = $"{SourceRow.PositionToGain(LevellingOutputSlider.Value) * 100:0}%";
        LevellingOutputSlider.IsEnabled = _engine.LimiterEnabled;
        LevellingOutputSlider.Opacity = _engine.LimiterEnabled ? 1.0 : 0.4;
        MaxCorrectionText.Text = $"-{MaxCorrectionSlider.Value:0} dB";
        RateText.Text = $"{RateSlider.Value:0.0} dB/s";
        BypassButton.Content = _engine.Bypassed ? "Resume" : "Bypass";

        int learning = 0;
        foreach (AudioSource source in _engine.Sources)
        {
            if (source.IsMetered && !source.MeasurementSettled) learning++;
        }

        EqStatusText.Text = learning > 0 ? $"measuring {learning}…" : "";

        StatusText.Text = _engine.Bypassed ? "bypassed"
            : _engine.IsDucking ? "ducking"
            : "";
    }

    /// <summary>
    /// Forgets what an application has learned and measures it again.
    ///
    /// Worth having because the learned value is a long-run average: if an application
    /// spent an hour playing something unusually quiet, that hour is baked into its
    /// profile and the correction stays wrong until it is thrown away.
    /// </summary>
    /// <summary>
    /// Cycles one application's memory window: auto, then a few fixed lengths.
    ///
    /// A cycling label rather than another slider per row. The row already carries a
    /// volume slider, a star, a checkbox and a correction readout; a second slider would
    /// double its height for a setting that is adjusted rarely and only ever wants a few
    /// values in practice.
    /// </summary>
    private void CycleMemory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SourceRow row }) return;

        double?[] cycle = { null, 30.0, 60.0, 120.0, 300.0 };

        double? current = _engine.Config.ProfileFor(row.ExecutablePath).MemorySeconds;
        int index = Array.FindIndex(cycle, value =>
            value is null ? current is null : current is double c && Math.Abs(c - value.Value) < 1);

        _engine.SetAppMemory(row.ExecutablePath, cycle[(index + 1) % cycle.Length]);
    }

    private void ResetMeasurement_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SourceRow row })
            _engine.ResetMeasurement(row.ExecutablePath);
    }

    private void Refresh()
    {
        IReadOnlyList<AudioSource> sources = _engine.Sources;

        // Reconcile in place rather than rebuilding the collection. Replacing the list
        // every 50 ms would reset any slider the user is mid-drag on, which makes the
        // control unusable.
        foreach (AudioSource source in sources)
        {
            SourceRow? row = _rows.FirstOrDefault(r => r.Matches(source));
            if (row is null) _rows.Add(new SourceRow(source, _engine));
            else row.Update(source);
        }

        for (int i = _rows.Count - 1; i >= 0; i--)
        {
            if (!sources.Any(s => _rows[i].Matches(s))) _rows.RemoveAt(i);
        }

        EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // Follow the Windows volume when it is changed elsewhere - media keys, the
        // system flyout - but never while the user is dragging this slider, or the write
        // and the read fight each other mid-gesture.
        if (!MasterSlider.IsMouseCaptureWithin && !MasterSlider.IsKeyboardFocusWithin)
        {
            float master = _engine.MasterVolume;
            if (Math.Abs(master - MasterSlider.Value) > 0.01)
            {
                _loading = true;
                MasterSlider.Value = master;
                _loading = false;
            }
        }

        UpdateSettingsText();
    }
}

/// <summary>One application's row in the popup.</summary>
public sealed class SourceRow : INotifyPropertyChanged
{
    private readonly AudioEngine _engine;
    private AudioSource _source;
    private bool _suppressWrite;

    public SourceRow(AudioSource source, AudioEngine engine)
    {
        _source = source;
        _engine = engine;
    }

    public bool Matches(AudioSource source) =>
        string.Equals(source.ExecutablePath, _source.ExecutablePath, StringComparison.OrdinalIgnoreCase);

    public void Update(AudioSource source)
    {
        _source = source;

        // Everything except the values the user is actively driving. Writing UserGain
        // back here would fight the slider under the user's finger.
        _suppressWrite = true;
        Raise(nameof(DisplayName));
        Raise(nameof(AppliedText));
        Raise(nameof(MeterWidth));
        Raise(nameof(EqText));
        Raise(nameof(IsPriority));
        Raise(nameof(StarGlyph));
        Raise(nameof(StarBrush));
        Raise(nameof(ExemptFromDucking));
        Raise(nameof(MemoryText));
        Raise(nameof(MemoryBrush));
        _suppressWrite = false;
    }

    public string DisplayName => _source.DisplayName;

    /// <summary>The application's own icon, recognised faster than its name is read.</summary>
    public BitmapSource? Icon => AppIcons.For(_source.ExecutablePath);

    /// <summary>What kind of app this was guessed to be - "call", "game", and so on.</summary>
    public string CategoryText => AppClassifier.Describe(_source.Category);

    /// <summary>
    /// The raw Windows volume is shown only in advanced mode. It is bookkeeping - after
    /// the equalizer, the slider and any ducking - so in simple mode it mostly invites
    /// the question of why it does not match the slider above it.
    /// </summary>
    public Visibility AppliedVisibility =>
        _engine.Config.AdvancedMode ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Called when simple/advanced changes, so the row re-reads what it shows.</summary>
    public void RefreshMode() => Raise(nameof(AppliedVisibility));

    /// <summary>Identity, for the reset button to act on.</summary>
    public string ExecutablePath => _source.ExecutablePath;

    /// <summary>What Windows' own volume for this application currently reads.</summary>
    public string AppliedText => $"{_source.AppliedGain:P0}";

    /// <summary>Meter width in pixels, against the 340-ish px the row allows.</summary>
    public double MeterWidth => Math.Clamp(_source.PeakLevel, 0f, 1f) * 340.0;

    public string EqText
    {
        get
        {
            if (!_source.IsMetered) return "no measurement";
            if (!_source.MeasurementSettled) return "learning…";

            double db = _source.EqualizationGain <= 0.0001
                ? -80 : 20 * Math.Log10(_source.EqualizationGain);

            return $"auto {db:+0.0;-0.0} dB";
        }
    }

    /// <summary>
    /// The slider's position, 0 to 1, mapped non-linearly onto the gain.
    ///
    /// The slider does not move at a constant rate. Around 100% it moves slowly - about
    /// six times as much travel per percent as at the ends - so unity is easy to land on
    /// and easy to sit near, while the extremes stay coarse where precision does not
    /// matter anyway.
    ///
    /// This replaces a wide snap zone, which achieved the same ease of hitting 100% by
    /// making 90-110% unreachable. That is the wrong trade: those values are perfectly
    /// legitimate, and a control that silently refuses to produce them is broken rather
    /// than helpful. Warping the scale gives the centre more room without taking any
    /// value away.
    /// </summary>
    /// <summary>This app's memory window, and whether it was chosen or inherited.</summary>
    public string MemoryText
    {
        get
        {
            double seconds = _source.MemorySeconds;
            string length = seconds >= 90 ? $"{seconds / 60.0:0.0} min" : $"{seconds:0} s";
            return _source.HasOwnMemory ? $"mem {length}" : $"mem {length} (auto)";
        }
    }

    /// <summary>An app with its own window is highlighted, so overrides are visible at a glance.</summary>
    public Brush MemoryBrush => _source.HasOwnMemory
        ? new SolidColorBrush(Color.FromRgb(0x50, 0xC8, 0xFF))
        : new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xA6));

    public double UserGainPosition
    {
        get => GainToPosition(_source.UserGain);
        set => UserGain = PositionToGain(value);
    }

    /// <summary>Exponent of the warp. Higher means more travel devoted to the centre.</summary>
    private const double WarpExponent = 1.8;

    internal static double PositionToGain(double position)
    {
        double offset = (Math.Clamp(position, 0.0, 1.0) - 0.5) * 2.0;   // -1 .. 1
        double gain = 1.0 + Math.Sign(offset) * Math.Pow(Math.Abs(offset), WarpExponent);
        return Math.Clamp(gain, 0.0, 2.0);
    }

    internal static double GainToPosition(double gain)
    {
        double difference = Math.Clamp(gain, 0.0, 2.0) - 1.0;
        double offset = Math.Sign(difference) * Math.Pow(Math.Abs(difference), 1.0 / WarpExponent);
        return Math.Clamp(offset / 2.0 + 0.5, 0.0, 1.0);
    }

    /// <summary>The volumes every 0-200% slider snaps to.</summary>
    internal static readonly double[] SnapGains = { 0.25, 0.5, 1.0, 1.25, 1.5 };

    /// <summary>
    /// The same snap points, converted to slider positions.
    ///
    /// These sliders use a warped scale - finer near 100% - so a volume and its position
    /// on the track are not the same number: 50% sits at about 16% of the way along, not
    /// halfway. The snap has to be expressed in positions or it lands in the wrong place.
    /// Worked out from SnapGains rather than written in by hand, so changing the warp
    /// cannot leave them pointing somewhere stale.
    /// </summary>
    public static string SnapPositions { get; } = string.Join(",",
        Array.ConvertAll(SnapGains, gain => GainToPosition(gain)
            .ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>
    /// Settles a volume onto an exact snap value if it is within a hair of one.
    ///
    /// The slider's own snap puts the thumb in the right place, but the value then
    /// round-trips through the warp and floating point, and lands on 0.4998 instead of
    /// 0.5. This makes the stored value - and the readout - exact.
    /// </summary>
    internal static double SnapGain(double gain)
    {
        foreach (double point in SnapGains)
        {
            if (Math.Abs(gain - point) < 0.012) return point;
        }

        return Math.Round(gain, 3);
    }

    public double UserGain
    {
        get => _source.UserGain;
        set
        {
            if (_suppressWrite || Math.Abs(value - _source.UserGain) < 0.002) return;

            double rounded = SnapGain(value);

            _engine.SetUserGain(_source.ExecutablePath, (float)rounded);
            Raise(nameof(UserGain));
            Raise(nameof(UserGainText));
        }
    }

    public string UserGainText => $"{_source.UserGain * 100:0}%";

    public bool IsPriority
    {
        get => _source.IsPriority;
        set
        {
            if (_suppressWrite) return;
            _engine.SetPriority(value ? _source.ExecutablePath : null);
            Raise(nameof(IsPriority));
            Raise(nameof(StarGlyph));
            Raise(nameof(StarBrush));
        }
    }

    public string StarGlyph => _source.IsPriority ? "\u2605" : "\u2606";

    public Brush StarBrush => _source.IsPriority
        ? new SolidColorBrush(Color.FromRgb(0x50, 0xC8, 0xFF))
        : new SolidColorBrush(Color.FromRgb(0x6A, 0x70, 0x76));

    public bool ExemptFromDucking
    {
        get => _source.ExemptFromDucking;
        set
        {
            if (_suppressWrite) return;
            _engine.SetDuckExempt(_source.ExecutablePath, value);
            Raise(nameof(ExemptFromDucking));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

