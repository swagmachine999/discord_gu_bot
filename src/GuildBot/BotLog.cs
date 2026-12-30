using Microsoft.Extensions.Logging;
using System.Text;
using System.Text.RegularExpressions;

namespace GuildBot;

public sealed class BotLog(string dataDirectory, string? botToken, int maxBytes = 7 * 1024 * 1024) : ILoggerProvider
{
    public const int FileLimit = 7;
    private readonly string directory = Path.Combine(dataDirectory, "logs");
    private readonly Lock sync = new();
    private static readonly Regex Secrets = new(
        @"(?im)(?:Authorization|Cookie|Set-Cookie|[\w.-]*(?:token|password|secret|api[_-]?key))[""']?\s*[:=][^\r\n]*|(?:Bot|Bearer)\s+[^\s]+|https?://[^\s]+",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private string? current;
    private readonly int maxBytes = maxBytes >= 4 ? maxBytes : throw new ArgumentOutOfRangeException(nameof(maxBytes));

    private string GetPath(string prefix, int length)
    {
        if (current == null || !File.Exists(current)) current = Files().FirstOrDefault();
        var name = Path.GetFileName(current);
        var sameDay = name != null && name.StartsWith(prefix, StringComparison.Ordinal);
        if (sameDay && new FileInfo(current!).Length + length <= maxBytes) return current!;
        var number = sameDay ? int.Parse(name!.AsSpan(prefix.Length, 6)) + 1 : 1;
        var path = Path.Combine(directory, $"{prefix}{number:D6}.txt");
        foreach (var old in Files().Skip(FileLimit - 1)) File.Delete(old);
        current = path;
        return path;
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);
    public void Dispose() { }

    private string[] Files() => Directory.GetFiles(directory, "guild-*.txt")
        .Where(path => Regex.IsMatch(Path.GetFileName(path), @"^guild-[0-9]{8}-[0-9]{6}\.txt$"))
        .OrderDescending(StringComparer.Ordinal).ToArray();

    public void Write(DateTimeOffset time, LogLevel level, string category, string message)
    {
        try
        {
            var line = FormattableString.Invariant($"{time.UtcDateTime:yyyy-MM-dd HH:mm:ss.fff} UTC [{level}] {category}: {message}\n");
            if (!string.IsNullOrEmpty(botToken))
                line = line.Replace(botToken, "[скрыто]", StringComparison.Ordinal);
            var bytes = Encoding.UTF8.GetBytes(Secrets.Replace(line, "[скрыто]"));
            lock (sync)
            {
                Directory.CreateDirectory(directory);
                var prefix = FormattableString.Invariant($"guild-{time.UtcDateTime:yyyyMMdd}-");
                var remaining = bytes.AsSpan();
                while (!remaining.IsEmpty)
                {
                    var length = Math.Min(remaining.Length, maxBytes);
                    while (length < remaining.Length && (remaining[length] & 0xC0) == 0x80) length--;
                    var path = GetPath(prefix, length);
                    using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
                        stream.Write(remaining[..length]);
                    remaining = remaining[length..];
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Ошибка записи журнала бота: {error.GetType().Name}");
        }
    }

    public (MemoryStream Content, string Name, int Count)? Read(int part)
    {
        lock (sync)
        {
            if (!Directory.Exists(directory)) return null;
            var files = Files();
            if (part < 1 || part > files.Length || part > FileLimit) return null;
            var path = files[part - 1];
            if (new FileInfo(path).LinkTarget != null) return null;
            return (new MemoryStream(File.ReadAllBytes(path), writable: false), Path.GetFileName(path), files.Length);
        }
    }

    private sealed class FileLogger(BotLog log, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level != LogLevel.None;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(level)) return;
            var message = formatter(state, exception);
            if (exception != null) message += Environment.NewLine + exception;
            log.Write(DateTimeOffset.UtcNow, level, category, message);
        }
    }
}
