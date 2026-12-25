namespace WinTorrent.Core;

public enum LogLevel { Info, Warning, Error }

public sealed record LogEntry(int Id, DateTimeOffset Time, LogLevel Level, string Message);

/// <summary>The execution log shown in the app and written to a size-limited file.</summary>
public static class Log
{
    const int Kept = 5000;
    static readonly Lock Gate = new();
    static readonly List<LogEntry> Items = [];
    static int nextId;

    public static event Action<LogEntry>? Added;
    public static string? FilePath { get; set; }

    public static void Info(string message) => Write(LogLevel.Info, message);
    public static void Warn(string message) => Write(LogLevel.Warning, message);
    public static void Error(string message) => Write(LogLevel.Error, message);

    public static IReadOnlyList<LogEntry> Entries
    {
        get
        {
            lock (Gate)
                return [.. Items];
        }
    }

    static void Write(LogLevel level, string message)
    {
        LogEntry entry;
        lock (Gate)
        {
            entry = new LogEntry(nextId++, DateTimeOffset.Now, level, message);
            Items.Add(entry);
            if (Items.Count > Kept)
                Items.RemoveRange(0, Kept / 10);
            if (FilePath is { } path)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    if (File.Exists(path) && new FileInfo(path).Length > 1 << 20)
                        File.Move(path, path + ".old", overwrite: true);
                    File.AppendAllText(path, $"{entry.Time:yyyy-MM-dd HH:mm:ss} [{level}] {message}{Environment.NewLine}");
                }
                catch (IOException)
                {
                    // Logging must never take the application down.
                }
            }
        }
        Added?.Invoke(entry);
    }
}
