using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using AudioBalance.Engine.Interop;

namespace AudioBalance.Engine.Audio;

/// <summary>
/// Discovers applications with audio sessions on the output device, and owns
/// muting/unmuting them.
///
/// Note this is only used for *discovery and muting*. The audio itself never flows
/// through here - the Windows session API can attenuate but cannot boost and cannot
/// measure loudness, which is why the capture path exists at all.
/// </summary>
internal sealed class SessionMonitor : IDisposable
{
    private readonly IMMDeviceEnumerator _enumerator;
    private IAudioSessionManager2? _sessionManager;
    private string? _deviceId;

    // No session cache. See SetMute for why: cached session pointers both miss sessions
    // that appear later and go stale when the enumerator releases the same object.

    public SessionMonitor()
    {
        _enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
    }

    /// <summary>Binds to a specific output device's session manager.</summary>
    public void AttachTo(IMMDevice device)
    {
        ReleaseSessions();

        device.GetId(out string id);
        _deviceId = id;

        var iid = new Guid(ComGuids.IAudioSessionManager2);
        int hr = device.Activate(ref iid, 1 /* CLSCTX_INPROC_SERVER */, IntPtr.Zero, out object manager);
        if (hr != HResults.S_OK)
            throw new COMException("Could not open the audio session manager for the output device.", hr);

        _sessionManager = (IAudioSessionManager2)manager;
        Log.Info($"Session monitor attached to device {id}");
    }

    /// <summary>
    /// Sessions already reported as skipped, so the reason is logged once rather than
    /// every second.
    /// </summary>
    private readonly HashSet<string> _loggedSkips = new(StringComparer.OrdinalIgnoreCase);

    private void LogSkip(string key, string reason)
    {
        if (_loggedSkips.Add(key)) Log.Debug($"Session skipped: {key} - {reason}");
    }

    /// <summary>
    /// Enumerates active sessions and returns one entry per distinct application.
    ///
    /// Distinct *application*, not distinct session or distinct process. Both of the
    /// looser groupings were tried and both are wrong:
    ///  - Per session shows Chrome four times, once per tab making noise.
    ///  - Per process shows Discord as whichever child happens to own the session,
    ///    which then does not match the process tree we capture.
    /// Grouping by application root means one row per application, and the row's PID is
    /// the same PID we hand to process loopback capture.
    /// </summary>
    public IReadOnlyList<AudioSource> Enumerate()
    {
        var results = new List<AudioSource>();
        if (_sessionManager is null) return results;

        _sessionManager.GetSessionEnumerator(out IAudioSessionEnumerator sessions);
        sessions.GetCount(out int count);

        Dictionary<int, ProcessTree.Entry> snapshot = ProcessTree.Snapshot();
        var seenRoots = new HashSet<int>();

        for (int i = 0; i < count; i++)
        {
            IAudioSessionControl? control = null;
            try
            {
                sessions.GetSession(i, out control);
                if (control is not IAudioSessionControl2 control2)
                {
                    LogSkip($"index {i}", "no IAudioSessionControl2");
                    continue;
                }

                // System sounds have no meaningful process to capture and muting them
                // would silence notifications system-wide. Always skipped.
                if (control2.IsSystemSoundsSession() == HResults.S_OK) continue;

                // GetProcessId reports success in more than one way. A session shared by
                // several processes returns AUDCLNT_S_NO_SINGLE_PROCESS - a SUCCESS code,
                // with a usable process id in it. Testing for S_OK exactly threw those
                // sessions away, which is why some applications never appeared at all.
                int pidResult = control2.GetProcessId(out int pid);

                if (pidResult < 0 || pid <= 0)
                {
                    LogSkip($"index {i}", $"no process id (hr=0x{pidResult:X8})");
                    continue;
                }

                int rootPid = ProcessTree.GetApplicationRoot(pid, snapshot);
                if (!seenRoots.Add(rootPid)) continue;

                string? exePath = TryGetProcessPath(rootPid) ?? TryGetProcessPath(pid);

                // A session whose path cannot be read is still a real application making
                // real sound. Falling back to the image name keeps it in the list with a
                // usable name and working volume control, instead of it silently not
                // existing - which is what happened to anti-cheat games.
                if (exePath is null)
                {
                    exePath = TryGetImageName(rootPid, snapshot) ?? TryGetImageName(pid, snapshot);
                    if (exePath is not null)
                        Log.Debug($"Using image name \"{exePath}\" for pid {rootPid} - path unreadable.");
                }

                if (exePath is null)
                {
                    LogSkip($"pid {rootPid}", "no path and no image name - process gone?");
                    continue;
                }

                if (IsSystemProcess(exePath))
                {
                    LogSkip(exePath, "system process");
                    continue;
                }

                results.Add(new AudioSource
                {
                    ProcessId = rootPid,
                    ExecutablePath = exePath,
                    DisplayName = FriendlyName.Resolve(rootPid, exePath)
                });
            }
            catch (Exception ex)
            {
                // A session disappearing mid-enumeration is completely normal, not an
                // error worth surfacing. Log at debug and carry on with the rest.
                Log.Debug($"Skipped a session during enumeration: {ex.Message}");
            }
            finally
            {
                if (control is not null) Marshal.ReleaseComObject(control);
            }
        }

        return results;
    }

    /// <summary>
    /// Processes that are the operating system making noise rather than an application
    /// the user thinks of as a source.
    ///
    /// svchost.exe showed up on the first run and was captured and muted like any other
    /// application. It is Windows itself - accessibility, notifications, shell audio -
    /// and muting it is both surprising and pointless, since the user cannot reason
    /// about a row called "Host Process for Windows Services".
    /// </summary>
    private static bool IsSystemProcess(string exePath)
    {
        string name = Path.GetFileName(exePath);
        return name.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("audiodg.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("csrss.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("dwm.exe", StringComparison.OrdinalIgnoreCase);
    }



    /// <summary>
    /// Whether a session's process belongs to the application whose root is given.
    ///
    /// "Belongs to" means the same thing here as it does when the list of applications
    /// is built: walk up from the process through parents running the SAME executable,
    /// and see whether you arrive at this root.
    ///
    /// It used to mean "is anywhere below the root in the process tree", which is a
    /// different and much larger set, and the difference was a serious bug. Anything an
    /// application launches is below it: every game is below Steam, Steam's web helper is
    /// below Steam, and almost everything is below Explorer. Those are separate rows with
    /// their own levels - and each of them was ALSO being written by its ancestor's row.
    /// So Steam and the game it started both set the game's volume, twenty times a second
    /// each, to two different values; and reading "the application's volume" returned the
    /// loudest thing anywhere beneath it rather than its own.
    ///
    /// It also reached this program. Anything that started AudioBalance could end up
    /// turning AudioBalance's own audio session down, and that session's volume scales
    /// the audio AudioBalance captures - so every measurement came out quiet by exactly
    /// the amount the launcher had been turned down.
    /// </summary>
    private static bool BelongsTo(int processId, int rootProcessId, Dictionary<int, ProcessTree.Entry> snapshot) =>
        processId == rootProcessId || ProcessTree.GetApplicationRoot(processId, snapshot) == rootProcessId;
    /// <summary>
    /// Sets the volume of every session belonging to an application, 0.0 to 1.0.
    ///
    /// This is now the engine's only actuator: all three features - equalization, the
    /// user slider and ducking - end up here as a single number per application. The
    /// audio itself stays inside the Windows mixer and never passes through us, which
    /// is what makes the whole thing latency-free.
    ///
    /// The 1.0 ceiling is the real constraint of this approach, and the reason boost
    /// above 100% is expressed as attenuating everything else instead.
    /// </summary>
    public bool SetVolume(int rootProcessId, float level)
    {
        if (_sessionManager is null) return false;

        level = Math.Clamp(level, 0.0f, 1.0f);

        try
        {
            Dictionary<int, ProcessTree.Entry> snapshot = ProcessTree.Snapshot();
            int changed = 0;

            _sessionManager.GetSessionEnumerator(out IAudioSessionEnumerator sessions);
            sessions.GetCount(out int count);

            for (int i = 0; i < count; i++)
            {
                IAudioSessionControl? control = null;
                try
                {
                    sessions.GetSession(i, out control);
                    if (control is not IAudioSessionControl2 control2) continue;
                    if (control2.IsSystemSoundsSession() == HResults.S_OK) continue;

                    // Any SUCCESS code, not S_OK exactly. A session shared by several
                    // processes answers AUDCLNT_S_NO_SINGLE_PROCESS with a usable pid.
                    // Enumerate() was fixed for this and these two were not, so such
                    // an application (Game Bar, Photos) was listed but its volume could
                    // never be written: it sat at 100% while everything else was scaled
                    // down under the preamp, which made it up to 24 dB too loud.
                    if (control2.GetProcessId(out int pid) < 0 || pid <= 0) continue;
                    if (!BelongsTo(pid, rootProcessId, snapshot)) continue;
                    if (control is not ISimpleAudioVolume volume) continue;

                    // Every session of the application gets the same level. An app that
                    // splits voice and notification sounds across sessions must have
                    // both moved, or the balance we just calculated is only half applied.
                    if (volume.SetMasterVolume(level, IntPtr.Zero) == HResults.S_OK) changed++;
                }
                catch (Exception ex)
                {
                    Log.Debug($"Volume skipped a session: {ex.Message}");
                }
                finally
                {
                    if (control is not null) Marshal.ReleaseComObject(control);
                }
            }

            return changed > 0;
        }
        catch (Exception ex)
        {
            Log.Warn($"SetVolume threw for pid {rootProcessId}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Sets the volume of the Windows system sounds session.
    ///
    /// Notifications, alerts and the device-connected chime are not an application and
    /// are deliberately skipped everywhere else - they have no process worth balancing
    /// and muting them would be surprising. But they are affected by everything else
    /// being turned down: once the mix sits at 60%, a notification at 100% is jarringly
    /// louder than anything the user is actually listening to.
    ///
    /// So they follow the mix rather than being balanced on their own terms.
    /// </summary>
    public bool SetSystemSoundsVolume(float level)
    {
        if (_sessionManager is null) return false;

        level = Math.Clamp(level, 0.0f, 1.0f);

        try
        {
            _sessionManager.GetSessionEnumerator(out IAudioSessionEnumerator sessions);
            sessions.GetCount(out int count);

            for (int i = 0; i < count; i++)
            {
                IAudioSessionControl? control = null;
                try
                {
                    sessions.GetSession(i, out control);
                    if (control is not IAudioSessionControl2 control2) continue;
                    if (control2.IsSystemSoundsSession() != HResults.S_OK) continue;
                    if (control is not ISimpleAudioVolume volume) continue;

                    return volume.SetMasterVolume(level, IntPtr.Zero) == HResults.S_OK;
                }
                catch
                {
                    // Session vanished; nothing useful to do.
                }
                finally
                {
                    if (control is not null) Marshal.ReleaseComObject(control);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"Could not set the system sounds volume: {ex.Message}");
        }

        return false;
    }

    /// <summary>Reads the current system sounds volume, for restoring it later.</summary>
    public bool TryGetSystemSoundsVolume(out float level)
    {
        level = 1.0f;
        if (_sessionManager is null) return false;

        try
        {
            _sessionManager.GetSessionEnumerator(out IAudioSessionEnumerator sessions);
            sessions.GetCount(out int count);

            for (int i = 0; i < count; i++)
            {
                IAudioSessionControl? control = null;
                try
                {
                    sessions.GetSession(i, out control);
                    if (control is not IAudioSessionControl2 control2) continue;
                    if (control2.IsSystemSoundsSession() != HResults.S_OK) continue;
                    if (control is not ISimpleAudioVolume volume) continue;

                    return volume.GetMasterVolume(out level) == HResults.S_OK;
                }
                catch
                {
                    // Session vanished.
                }
                finally
                {
                    if (control is not null) Marshal.ReleaseComObject(control);
                }
            }
        }
        catch
        {
            // Nothing to do.
        }

        return false;
    }

    /// <summary>Reads the current volume of an application, taking the loudest session.</summary>
    public bool TryGetVolume(int rootProcessId, out float level)
    {
        level = 1.0f;
        if (_sessionManager is null) return false;

        try
        {
            Dictionary<int, ProcessTree.Entry> snapshot = ProcessTree.Snapshot();
            bool found = false;
            float highest = 0f;

            _sessionManager.GetSessionEnumerator(out IAudioSessionEnumerator sessions);
            sessions.GetCount(out int count);

            for (int i = 0; i < count; i++)
            {
                IAudioSessionControl? control = null;
                try
                {
                    sessions.GetSession(i, out control);
                    if (control is not IAudioSessionControl2 control2) continue;
                    if (control2.IsSystemSoundsSession() == HResults.S_OK) continue;
                    if (control2.GetProcessId(out int pid) < 0 || pid <= 0) continue;   // see SetVolume
                    if (!BelongsTo(pid, rootProcessId, snapshot)) continue;
                    if (control is not ISimpleAudioVolume volume) continue;

                    if (volume.GetMasterVolume(out float current) == HResults.S_OK)
                    {
                        found = true;
                        if (current > highest) highest = current;
                    }
                }
                catch
                {
                    // Session vanished mid-read.
                }
                finally
                {
                    if (control is not null) Marshal.ReleaseComObject(control);
                }
            }

            if (found) level = highest;
            return found;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Finds a process's executable path, including for processes we cannot open fully.
    ///
    /// Tries QueryFullProcessImageName first. It needs only
    /// PROCESS_QUERY_LIMITED_INFORMATION, which Windows grants for elevated and
    /// anti-cheat-protected processes; Process.MainModule needs VM_READ, which those
    /// refuse outright. Getting this wrong meant a protected game - Siege, and anything
    /// else running under anti-cheat - never appeared in the list at all, because a
    /// session with no resolvable path was skipped.
    ///
    /// Falls back to MainModule, which occasionally succeeds where the first does not,
    /// and finally to the image name from the process snapshot. A bare name is worse than
    /// a full path for identity, but far better than dropping the application.
    /// </summary>
    private static string? TryGetProcessPath(int pid)
    {
        IntPtr handle = NativeMethods.OpenProcess(
            NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);

        if (handle != IntPtr.Zero)
        {
            try
            {
                var buffer = new System.Text.StringBuilder(1024);
                int size = buffer.Capacity;

                if (NativeMethods.QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0)
                    return buffer.ToString(0, size);
            }
            catch
            {
                // Fall through to the other options.
            }
            finally
            {
                NativeMethods.CloseHandle(handle);
            }
        }

        try
        {
            using Process process = Process.GetProcessById(pid);
            string? fromModule = process.MainModule?.FileName;
            if (!string.IsNullOrEmpty(fromModule)) return fromModule;
        }
        catch
        {
            // Access denied on a protected process, or it exited.
        }

        return null;
    }

    /// <summary>Last resort: the image name from the process snapshot, e.g. "RainbowSix.exe".</summary>
    private static string? TryGetImageName(int pid, Dictionary<int, ProcessTree.Entry> snapshot) =>
        snapshot.TryGetValue(pid, out ProcessTree.Entry entry) ? entry.ImageName : null;

    private void ReleaseSessions()
    {
        if (_sessionManager is not null)
        {
            try { Marshal.ReleaseComObject(_sessionManager); } catch { /* already gone */ }
            _sessionManager = null;
        }
    }


    public void Dispose()
    {
        ReleaseSessions();
        try { Marshal.ReleaseComObject(_enumerator); } catch { /* already gone */ }
    }
}

/// <summary>
/// Turns a process into something a human recognises in a list.
///
/// Windows is not much help here: the session display name is usually empty, and the
/// executable name is often not the product name. So this walks a short ladder of
/// increasingly desperate options.
/// </summary>
internal static class FriendlyName
{
    /// <summary>
    /// Executables whose own metadata is useless or misleading.
    ///
    /// javaw.exe is the case that forced this table to exist: Minecraft Java Edition
    /// renders all of its audio from the JVM, so the process is "javaw.exe" and the
    /// file description is "Java(TM) Platform SE binary". Without a mapping the row in
    /// the UI reads "Java(TM) Platform SE binary", which tells you nothing.
    /// </summary>
    private static readonly Dictionary<string, string> Overrides = new(StringComparer.OrdinalIgnoreCase)
    {
        ["javaw.exe"] = "Minecraft (Java)",
        ["java.exe"] = "Java application",
        ["audiodg.exe"] = "Windows Audio Device Graph"
    };

    public static string Resolve(int pid, string exePath)
    {
        string fileName = Path.GetFileName(exePath);

        if (Overrides.TryGetValue(fileName, out string? mapped))
        {
            // For Java specifically, try to do better than the generic label by looking
            // at the window title - a running Minecraft names its window properly.
            string? windowTitle = TryGetWindowTitle(pid);
            return !string.IsNullOrWhiteSpace(windowTitle) ? windowTitle! : mapped;
        }

        try
        {
            var info = FileVersionInfo.GetVersionInfo(exePath);
            if (!string.IsNullOrWhiteSpace(info.FileDescription)) return info.FileDescription!;
            if (!string.IsNullOrWhiteSpace(info.ProductName)) return info.ProductName!;
        }
        catch
        {
            // Unsigned or unusual binaries may have no version resource at all.
        }

        return Path.GetFileNameWithoutExtension(exePath);
    }

    private static string? TryGetWindowTitle(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            string title = process.MainWindowTitle;
            return string.IsNullOrWhiteSpace(title) ? null : title;
        }
        catch
        {
            return null;
        }
    }
}
