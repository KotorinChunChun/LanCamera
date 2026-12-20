using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LanCamera.Runtime;

/// <summary>
/// Operational log: daily files, deleted after 7 days. Never write video, PINs, keys, tokens or
/// session descriptions here (security doc 3, S10). <see cref="Redact"/> masks long hex/base64 runs
/// as a safety net.
/// </summary>
public static partial class RuntimeLog
{
    private static readonly BlockingCollection<string> Queue = new(4096);
    private static string? _directory;
    private static string _name = "lancamera";
    private static Thread? _writer;

    public static event Action<string>? Line;

    public static TimeSpan Retention { get; } = TimeSpan.FromDays(7);

    public static void Configure(string directory, string name)
    {
        _directory = directory;
        _name = name;
        Directory.CreateDirectory(directory);
        Cleanup(directory, DateTime.Now);
        if (_writer is null)
        {
            _writer = new Thread(WriterLoop) { IsBackground = true, Name = "LanCamera log" };
            _writer.Start();
        }
    }

    public static int Cleanup(string directory, DateTime now)
    {
        var removed = 0;
        foreach (var f in Directory.EnumerateFiles(directory, "*.log"))
        {
            try
            {
                if (now - File.GetLastWriteTime(f) > Retention)
                {
                    File.Delete(f);
                    removed++;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return removed;
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message, Exception? ex = null) => Write("ERROR", ex is null ? message : $"{message}: {Describe(ex)}");

    internal static string Describe(Exception ex) => $"{ex.GetType().Name} (0x{ex.HResult:X8})";

    [GeneratedRegex("[0-9a-fA-F]{40,}|[A-Za-z0-9+/]{40,}={0,2}")]
    private static partial Regex LongSecretLike();

    [GeneratedRegex("""\b(pin|code|secret|token|access_token|refresh_token|password|key)\b["']?\s*[:=]\s*(?:"(?:\\.|[^"\\])*"|'.*'|\S+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SensitiveField();

    [GeneratedRegex("""\b(authorization|cookie|set-cookie)\b\s*[:=].*""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SensitiveHeader();

    public static string Redact(string s)
    {
        var line = s.Replace('\r', ' ').Replace('\n', ' ');
        var headerSafe = SensitiveHeader().Replace(line, "$1=[redacted]");
        return LongSecretLike().Replace(SensitiveField().Replace(headerSafe, "$1=[redacted]"), "[redacted]");
    }

    private static void Write(string level, string message)
    {
        var line = string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {Redact(message)}");
        Line?.Invoke(line);
        if (_directory is not null) Queue.TryAdd(line);
    }

    private static void WriterLoop()
    {
        var cleaned = DateTime.Today;
        foreach (var line in Queue.GetConsumingEnumerable())
        {
            try
            {
                var now = DateTime.Now;
                if (cleaned != now.Date)
                {
                    Cleanup(_directory!, now);
                    cleaned = now.Date;
                }
                var path = Path.Combine(_directory!, $"{_name}-{now:yyyyMMdd}.log");
                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
