using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace AudioBalance.App;

/// <summary>
/// Makes sliders snap to meaningful values.
///
/// A slider with a centre detent is worth more than it looks. Without one it is
/// essentially impossible to put an app back to exactly 100% by hand - you land on 98%
/// or 103%, which is inaudible but means the readout never reads a clean number and you
/// can never be sure whether a source is actually untouched or slightly off. With a
/// detent, "back to normal" is a flick of the wrist and reads exactly 100%.
///
/// Implemented as an attached property rather than a custom control so it can be
/// applied to any slider, including ones inside a DataTemplate where there is no code
/// behind to hook.
///
/// Snapping is applied on value change rather than only on release, so the control
/// feels magnetic while dragging instead of jumping when the mouse is let go.
/// </summary>
internal static class SliderSnap
{
    /// <summary>Comma-separated values to snap to, e.g. "1.0" or "-6,0".</summary>
    public static readonly DependencyProperty PointsProperty =
        DependencyProperty.RegisterAttached(
            "Points", typeof(string), typeof(SliderSnap),
            new PropertyMetadata(null, OnPointsChanged));

    /// <summary>How close counts as close enough, in slider units.</summary>
    public static readonly DependencyProperty ToleranceProperty =
        DependencyProperty.RegisterAttached(
            "Tolerance", typeof(double), typeof(SliderSnap),
            new PropertyMetadata(0.05));

    public static void SetPoints(DependencyObject element, string value) =>
        element.SetValue(PointsProperty, value);

    public static string GetPoints(DependencyObject element) =>
        (string)element.GetValue(PointsProperty);

    public static void SetTolerance(DependencyObject element, double value) =>
        element.SetValue(ToleranceProperty, value);

    public static double GetTolerance(DependencyObject element) =>
        (double)element.GetValue(ToleranceProperty);

    private static void OnPointsChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not Slider slider) return;

        slider.ValueChanged -= OnValueChanged;
        if (e.NewValue is string text && !string.IsNullOrWhiteSpace(text))
            slider.ValueChanged += OnValueChanged;
    }

    private static void OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (sender is not Slider slider) return;

        string points = GetPoints(slider);
        if (string.IsNullOrWhiteSpace(points)) return;

        double tolerance = GetTolerance(slider);

        foreach (string part in points.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!double.TryParse(part.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double point))
                continue;

            if (Math.Abs(e.NewValue - point) > tolerance) continue;

            // Guard against re-entering: assigning Value raises ValueChanged again, and
            // without this the handler would recurse once per snap.
            if (Math.Abs(slider.Value - point) > double.Epsilon) slider.Value = point;
            return;
        }
    }
}
