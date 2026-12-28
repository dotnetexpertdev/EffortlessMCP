using System.Globalization;
using System.Threading.Channels;

namespace EffortlessMCP.Features.Observability.Contracts;

/// <summary>Log files of a private runtime: five files of 50 MiB. Writing happens on its own thread, and a full disk never delays a call.</summary>
[ProviderAlias("File")]
public sealed class FileLog : ILoggerProvider
{
    private const long MaxFile = 50L * 1024 * 1024, MinFree = 200L * 1024 * 1024; private const int Keep = 5;
    private readonly string _dir; private readonly long _maxFile; private readonly Channel<string> _queue = Channel.CreateBounded<string>(new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private readonly Task _writer; private readonly Func<string, long> _free;
    public long Dropped { get; private set; }
    public string? Problem { get; private set; }

    public FileLog(string dir, long maxFile = MaxFile, Func<string, long>? freeSpace = null) { _dir = dir; _maxFile = maxFile; _free = freeSpace ?? (d => new DriveInfo(Path.GetFullPath(d)).AvailableFreeSpace); _writer = Task.Run(WriteAsync); }
    public ILogger CreateLogger(string categoryName) => new Entry(this, categoryName);

    private async Task WriteAsync()
    {
        await foreach (var line in _queue.Reader.ReadAllAsync())
            try
            {
                if (_free(_dir) < MinFree) { Problem = "less than 200 MiB of disk space is free"; Dropped++; continue; }
                var f = Path.Combine(_dir, "effortlessmcp.log");
                if (File.Exists(f) && new FileInfo(f).Length + line.Length > _maxFile)
                {
                    File.Delete($"{f}.{Keep - 1}"); for (var i = Keep - 2; i >= 1; i--) if (File.Exists($"{f}.{i}")) File.Move($"{f}.{i}", $"{f}.{i + 1}");
                    File.Move(f, f + ".1");
                }
                var o = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.ReadWrite };
                if (!OperatingSystem.IsWindows()) o.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                await using var w = new StreamWriter(f, o); await w.WriteLineAsync(line); Problem = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Problem = e.GetType().Name; Dropped++; }
    }

    public void Dispose() { _queue.Writer.TryComplete(); _writer.Wait(TimeSpan.FromSeconds(3)); }

    private sealed class Entry(FileLog owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            // One event is one line, whatever is in its fields. The exception's text could hold data, so only its type is kept.
            var text = formatter(state, null).ReplaceLineEndings(" ");
            if (!owner._queue.Writer.TryWrite($"{DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)} {logLevel} {eventId.Id} {category} {text}{(exception is null ? "" : $" [{exception.GetType().Name}]")}")) owner.Dropped++;
        }
    }
}
