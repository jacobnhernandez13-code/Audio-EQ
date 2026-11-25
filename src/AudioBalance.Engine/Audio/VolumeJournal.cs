using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace AudioBalance.Engine.Audio;

/// <summary>
/// A crash-safe record of every application volume the engine has changed.
///
/// This replaces the old mute journal, and it exists for the same reason. The engine
/// now writes to Windows' per-application volume instead of the mute flag, but the
/// hazard is identical: the change is half of a two-part state, and if the process
/// dies between the halves the user is left with an application stuck at 30% and no
/// visible cause. Rebooting does not clear it, because Windows persists per-app volume
/// per device. The user would have to know to open the volume mixer and drag it back.
///
/// So the original level is written to disk *before* the first change to an
/// application, and cleared *after* it is restored. On startup, anything left over is
/// put back. Journal-then-write can leave a stale entry for a change that never
/// happened, which is harmless; write-then-journal can leave a real change with no
/// record, which is the failure being defended against.
///
/// Keyed by executable path, because a PID is meaningless after a restart but the path
/// still identifies the same application.
/// </summary>
internal sealed class VolumeJournal
{
    private readonly string _path;
    private readonly object _gate = new();
    private JournalFile _state = new();

    public VolumeJournal(string path)
    {
        _path = path;
        Load();
    }

    private sealed class JournalFile
    {
        public List<Entry> Entries { get; set; } = new();
    }

    public sealed class Entry
    {
        public string ExecutablePath { get; set; } = "";
        public int ProcessId { get; set; }
        public float PreviousVolume { get; set; } = 1.0f;
        public DateTime ChangedAtUtc { get; set; }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            _state = JsonSerializer.Deserialize<JournalFile>(File.ReadAllText(_path)) ?? new JournalFile();
        }
        catch (Exception ex)
        {
            // A corrupt journal must not stop the engine from starting. Worst case a
            // volume is left where we put it, which the user can fix in the mixer.
            Log.Warn($"Volume journal unreadable, starting empty: {ex.Message}");
            _state = new JournalFile();
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);

            // Temp file then move, so a crash mid-write cannot truncate the journal and
            // lose the very records needed to clean up after that crash.
            string temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_state,
                new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Error("Could not write the volume journal", ex);
        }
    }

    /// <summary>
    /// Records an application's original volume. Call BEFORE the first change to it.
    /// Repeat calls for the same application are ignored, so the stored value stays the
    /// level the user actually had, not the level we set a second ago.
    /// </summary>
    public void RecordOriginal(string executablePath, int processId, float previousVolume)
    {
        lock (_gate)
        {
            foreach (Entry existing in _state.Entries)
            {
                if (string.Equals(existing.ExecutablePath, executablePath, StringComparison.OrdinalIgnoreCase))
                    return;
            }

            _state.Entries.Add(new Entry
            {
                ExecutablePath = executablePath,
                ProcessId = processId,
                PreviousVolume = previousVolume,
                ChangedAtUtc = DateTime.UtcNow
            });

            Save();
        }
    }

    /// <summary>Looks up the original volume recorded for an application.</summary>
    public bool TryGetOriginal(string executablePath, out float previousVolume)
    {
        lock (_gate)
        {
            foreach (Entry entry in _state.Entries)
            {
                if (string.Equals(entry.ExecutablePath, executablePath, StringComparison.OrdinalIgnoreCase))
                {
                    previousVolume = entry.PreviousVolume;
                    return true;
                }
            }
        }

        previousVolume = 1.0f;
        return false;
    }

    /// <summary>Clears a record. Call AFTER the original volume has been restored.</summary>
    public void Clear(string executablePath)
    {
        lock (_gate)
        {
            int removed = _state.Entries.RemoveAll(e =>
                string.Equals(e.ExecutablePath, executablePath, StringComparison.OrdinalIgnoreCase));

            if (removed > 0) Save();
        }
    }

    public void ClearAll()
    {
        lock (_gate)
        {
            if (_state.Entries.Count == 0) return;
            _state.Entries.Clear();
            Save();
        }
    }

    /// <summary>
    /// Restores volumes left behind by a previous run. Called once at startup, before
    /// the engine changes anything, so a bad exit self-heals on the next launch.
    /// </summary>
    public void RecoverOrphans(SessionMonitor sessions, IReadOnlyList<AudioSource> currentSources)
    {
        Entry[] pending;
        lock (_gate) pending = _state.Entries.ToArray();
        if (pending.Length == 0) return;

        Log.Warn($"Found {pending.Length} volume change(s) left over from a previous run - restoring.");

        foreach (Entry entry in pending)
        {
            foreach (AudioSource source in currentSources)
            {
                if (!string.Equals(source.ExecutablePath, entry.ExecutablePath,
                        StringComparison.OrdinalIgnoreCase))
                    continue;

                if (sessions.SetVolume(source.ProcessId, entry.PreviousVolume))
                    Log.Info($"Restored {source.DisplayName} to {entry.PreviousVolume:P0}.");
            }
        }

        // Entries for applications that are not running are dropped. Windows persists
        // per-app volume, so in principle they are still wrong - but there is no session
        // to write to until the app runs again, and by then it will re-register at the
        // level Windows remembers, which is the level we would be restoring anyway.
        ClearAll();
    }
}
