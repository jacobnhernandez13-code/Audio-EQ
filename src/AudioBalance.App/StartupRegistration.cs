using System;
using System.Diagnostics;
using Microsoft.Win32;

namespace AudioBalance.App;

/// <summary>
/// Run-at-startup, via the per-user Run key.
///
/// HKCU\...\Run rather than Task Scheduler or the Startup folder. The Run key needs no
/// administrator rights, applies only to this user, and - the part that matters - is
/// trivially removable by hand if the program ever misbehaves. A scheduled task is more
/// capable but far harder for someone to find and delete when they are trying to make a
/// misbehaving audio utility stop launching.
/// </summary>
internal static class StartupRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "AudioBalance";

    public static bool IsEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) is not null;
        }
        catch (Exception ex)
        {
            Engine.Log.Warn($"Could not read the startup registration: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Points the startup entry at this copy of the program, if it is switched on and
    /// currently points somewhere else.
    ///
    /// The entry stores a full path, written whenever the box was ticked. During
    /// development that was a debug build inside the source folder, and installing the
    /// program properly did nothing to change it - Windows would have gone on starting
    /// the debug build at every login, or nothing at all once that folder was cleaned.
    ///
    /// A build running out of a "bin" folder never takes the entry over, so running a
    /// development build once does not steal startup back from the installed copy.
    /// </summary>
    public static void RepointIfStale()
    {
        try
        {
            string? executable = Process.GetCurrentProcess().MainModule?.FileName;
            if (executable is null) return;

            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key?.GetValue(ValueName) is not string registered) return;

            string registeredPath = registered.Trim().Trim('"');
            if (string.Equals(registeredPath, executable, StringComparison.OrdinalIgnoreCase)) return;

            bool developmentBuild = executable.Contains(@"\bin\", StringComparison.OrdinalIgnoreCase);
            bool registeredIsGone = !System.IO.File.Exists(registeredPath);

            if (developmentBuild && !registeredIsGone) return;

            key.SetValue(ValueName, $"\"{executable}\"");
            Engine.Log.Info($"Run-at-startup now points at {executable} (was {registeredPath}).");
        }
        catch (Exception ex)
        {
            Engine.Log.Warn($"Could not update the startup registration: {ex.Message}");
        }
    }

    public static void SetEnabled(bool enabled)
    {
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);

            if (!enabled)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                return;
            }

            string? executable = Process.GetCurrentProcess().MainModule?.FileName;
            if (executable is null) return;

            // Quoted, because the install path will contain spaces (Program Files) and an
            // unquoted Run entry with a space silently launches the wrong thing.
            key.SetValue(ValueName, $"\"{executable}\"");
        }
        catch (Exception ex)
        {
            Engine.Log.Warn($"Could not change the startup registration: {ex.Message}");
        }
    }
}
