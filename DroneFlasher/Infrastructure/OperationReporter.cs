using DroneFlasher.Models;

namespace DroneFlasher.Infrastructure;

/// <summary>
/// Single reporting channel used by all services: a short "status" line for the UI
/// and a detailed, levelled log. Services never touch WPF directly; the UI supplies
/// <see cref="IProgress{T}"/> instances that marshal to the dispatcher.
/// </summary>
public sealed class OperationReporter
{
    public static readonly OperationReporter Null = new(null, null);

    private readonly IProgress<string>? _status;
    private readonly IProgress<LogEntry>? _log;
    private readonly string _prefix;

    public OperationReporter(IProgress<string>? status, IProgress<LogEntry>? log, string prefix = "")
    {
        _status = status;
        _log = log;
        _prefix = prefix;
    }

    /// <summary>Returns a reporter that prepends "[tag] " to every log line.</summary>
    public OperationReporter WithPrefix(string tag) => new(_status, _log, $"[{tag}] ");

    public void Status(string message) => _status?.Report(message);

    public void Log(string message, LogLevel level = LogLevel.Info) =>
        _log?.Report(new LogEntry(_prefix + message, level));

    public void Info(string message) => Log(message, LogLevel.Info);
    public void Success(string message) => Log("✓ " + message, LogLevel.Success);
    public void Warn(string message) => Log("⚠ " + message, LogLevel.Warning);
    public void Error(string message) => Log("✖ " + message, LogLevel.Error);
    public void Trace(string message) => Log(message, LogLevel.Gray);

    /// <summary>Technical detail (raw tool output, protocol traces) — hidden in the UI by default.</summary>
    public void Debug(string message) => Log(message, LogLevel.Debug);
}
