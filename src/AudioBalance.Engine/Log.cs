using System;
using System.IO;

namespace AudioBalance.Engine;

public enum LogLevel { Debug, Info, Warn, Error }

/// <summary>
/// Minimal logging. Deliberately not a logging framework - the engine needs a
/// timestamped line in a file that survives a crash, and nothing more. The file
/// lives next to the mute journal so that when something goes wrong there is one
/// folder to look in.
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    private static StreamWriter? _writer;

    public static LogLevel MinimumLevel { get; set; } = LogLevel.Info;
    public static event Action<LogLevel, string>? Emitted;

    public static void OpenFile(string path)
    {
        lock (Gate)
        {
            _writer?.Dispose();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            RotateIfLarge(path);
            // AutoFlush because the interesting log lines are the ones written
            // immediately before the process dies.
            _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                AutoFlush = true
            };
        }
    }

    /// <summary>Largest the log is allowed to get before it is set aside.</summary>
    private const long MaximumBytes = 2 * 1024 * 1024;

    /// <summary>
    /// Sets the log aside as "engine.old.log" once it passes two megabytes.
    ///
    /// It had no limit, and the program is meant to run from login to shutdown every day.
    /// With debug logging left on from development it wrote around twenty lines a second
    /// and reached nine megabytes in a few evenings; left alone it would have grown
    /// forever. One previous file is kept, because the run you want to read after
    /// something goes wrong is very often the one before the restart.
    /// </summary>
    private static void RotateIfLarge(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < MaximumBytes) return;

            string old = Path.Combine(info.DirectoryName!, Path.GetFileNameWithoutExtension(path) + ".old" + info.Extension);
            File.Move(path, old, overwrite: true);
        }
        catch
        {
            // Never worth failing to start over. The log simply keeps growing this run.
        }
    }

    /// <summary>True when debug lines are being written - lets callers skip building them.</summary>
    public static bool DebugEnabled => MinimumLevel <= LogLevel.Debug;

    public static void Debug(string message) => Write(LogLevel.Debug, message);
    public static void Info(string message) => Write(LogLevel.Info, message);
    public static void Warn(string message) => Write(LogLevel.Warn, message);

    public static void Error(string message, Exception? ex = null) =>
        Write(LogLevel.Error, ex is null ? message : $"{message} :: {ex}");

    private static void Write(LogLevel level, string message)
    {
        if (level < MinimumLevel) return;

        // The date is in every line. It was time-only, and a log that spans weeks then
        // cannot tell you which day anything happened on.
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level,-5}] {message}";
        lock (Gate)
        {
            _writer?.WriteLine(line);
        }

        Emitted?.Invoke(level, message);
    }

    public static void Close()
    {
        lock (Gate)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }
}
