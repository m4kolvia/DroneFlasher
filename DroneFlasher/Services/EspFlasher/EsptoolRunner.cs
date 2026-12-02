using System.Diagnostics;
using System.IO;
using System.Text;

namespace DroneFlasher.Services.EspFlasher;

public sealed record EsptoolResult(bool Success, int ExitCode, string Output, bool TimedOut)
{
    public bool OutputContains(string text) => Output.Contains(text, StringComparison.OrdinalIgnoreCase);
}

public interface IEsptoolRunner
{
    string ExecutablePath { get; }

    /// <summary>Runs esptool, streaming every output line to <paramref name="onLine"/> as it arrives.</summary>
    Task<EsptoolResult> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, Action<string>? onLine, CancellationToken ct);
}

/// <summary>Runs the bundled esptool.exe as a child process.</summary>
public sealed class EsptoolRunner : IEsptoolRunner
{
    public string ExecutablePath { get; }

    public EsptoolRunner(string executablePath)
    {
        ExecutablePath = executablePath;
    }

    public async Task<EsptoolResult> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, Action<string>? onLine, CancellationToken ct)
    {
        if (!File.Exists(ExecutablePath) || new FileInfo(ExecutablePath).Length == 0)
            throw new FileNotFoundException("esptool.exe не знайдено або файл порожній.", ExecutablePath);

        var startInfo = new ProcessStartInfo
        {
            FileName = ExecutablePath,
            WorkingDirectory = Path.GetDirectoryName(ExecutablePath)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
#if NETFRAMEWORK
        startInfo.Arguments = Net48Polyfills.JoinArguments(arguments);
#else
        foreach (string argument in arguments)
            startInfo.ArgumentList.Add(argument);
#endif

        // Ask Python not to buffer so progress lines arrive live.
        startInfo.Environment["PYTHONUNBUFFERED"] = "1";
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var output = new StringBuilder();
        var outputLock = new object();

        void Handle(string? line)
        {
            if (line is null) return;
            lock (outputLock) output.AppendLine(line);
            if (!string.IsNullOrWhiteSpace(line)) onLine?.Invoke(line.Trim());
        }

        process.OutputDataReceived += (_, e) => Handle(e.Data);
        process.ErrorDataReceived += (_, e) => Handle(e.Data);

        if (!process.Start())
            throw new InvalidOperationException("Не вдалося запустити esptool.exe.");

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
            // Ensure the async output handlers have flushed.
            process.WaitForExit();
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { /* already gone */ }

            if (ct.IsCancellationRequested)
                throw;

            lock (outputLock)
                return new EsptoolResult(false, -1, output.ToString(), TimedOut: true);
        }

        lock (outputLock)
            return new EsptoolResult(process.ExitCode == 0, process.ExitCode, output.ToString(), TimedOut: false);
    }
}
