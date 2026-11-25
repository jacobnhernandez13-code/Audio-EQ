using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using AudioBalance.Engine;

namespace AudioBalance.App;

/// <summary>
/// Pulls an application's icon out of its executable, for display in the list.
///
/// A name is surprisingly weak identification when several rows are open - "Steam Client
/// WebHelper" next to "Steam", a browser next to another browser. An icon is recognised
/// before the name is read, which for a panel you open for ten seconds is the difference
/// between scanning and searching.
///
/// Cached by path. Extracting an icon hits the disk and converts a bitmap, and the list
/// redraws twenty times a second - doing that per frame would be absurd. Failures are
/// cached too, as null, so a file that cannot produce an icon is not retried forever.
/// </summary>
internal static class AppIcons
{
    private static readonly Dictionary<string, BitmapSource?> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    public static BitmapSource? For(string executablePath)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(executablePath, out BitmapSource? cached)) return cached;

            BitmapSource? icon = Extract(executablePath);
            Cache[executablePath] = icon;
            return icon;
        }
    }

    private static BitmapSource? Extract(string executablePath)
    {
        try
        {
            if (!File.Exists(executablePath)) return null;

            using Icon? icon = Icon.ExtractAssociatedIcon(executablePath);
            if (icon is null) return null;

            BitmapSource source = Imaging.CreateBitmapSourceFromHIcon(
                icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());

            // Frozen so it can be handed to the UI thread's bindings without further
            // synchronisation, and so WPF stops tracking it for changes.
            source.Freeze();
            return source;
        }
        catch (Exception ex)
        {
            Log.Debug($"No icon for {executablePath}: {ex.Message}");
            return null;
        }
    }
}
