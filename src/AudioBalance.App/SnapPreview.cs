using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace AudioBalance.App;

/// <summary>
/// The translucent outline that appears while dragging, showing where the panel will
/// land if it is dropped here.
///
/// Snapping without a preview is a guess: the snap zone is 90 pixels wide and completely
/// invisible, so the difference between "this will dock" and "this will stay here" is
/// something you only discover after letting go. The outline makes the zone visible at
/// the moment the decision is being made.
///
/// Built in code rather than XAML because it is one rectangle and needs no styling
/// hooks, and created once and reused - constructing a window mid-drag is slow enough to
/// stutter the drag it is meant to help.
/// </summary>
internal sealed class SnapPreview : Window
{
    public SnapPreview()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        Topmost = true;

        // Never takes focus. Activating a window mid-drag would end the drag, which
        // would make this preview the reason the gesture failed.
        ShowActivated = false;
        IsHitTestVisible = false;

        Content = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(2),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xCC, 0x50, 0xC8, 0xFF)),
            Background = new SolidColorBrush(Color.FromArgb(0x33, 0x50, 0xC8, 0xFF))
        };

        SourceInitialized += (_, _) => MakeClickThrough();
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr window, int index, int newStyle);

    /// <summary>
    /// Makes the outline invisible to the mouse at the operating-system level.
    ///
    /// IsHitTestVisible only tells WPF not to route input to the content - the window
    /// itself is still a window sitting under the cursor, and while a drag is in progress
    /// that is enough to interrupt it. The symptom is the preview flickering on and off
    /// as the pointer crosses it, because the drag keeps being broken and resumed.
    ///
    /// WS_EX_TRANSPARENT makes the operating system pass clicks straight through to
    /// whatever is underneath, so the outline cannot touch the drag it is describing.
    /// NOACTIVATE keeps it from ever taking focus, and TOOLWINDOW keeps it out of Alt+Tab.
    /// </summary>
    private void MakeClickThrough()
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;

        int style = GetWindowLong(handle, GWL_EXSTYLE);
        SetWindowLong(handle, GWL_EXSTYLE,
            style | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
    }

    /// <summary>Shows the outline at a position, or moves it if already shown.</summary>
    public void ShowAt(double left, double top, double width, double height)
    {
        Left = left;
        Top = top;
        Width = width;
        Height = height;

        if (!IsVisible) Show();
    }

    public void HidePreview()
    {
        if (IsVisible) Hide();
    }
}
