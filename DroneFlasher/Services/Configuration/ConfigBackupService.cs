using System.Diagnostics;
using System.IO.Ports;
using System.Text;
using DroneFlasher.Infrastructure;

namespace DroneFlasher.Services.Configuration;

public sealed record ConfigBackup(string Text, FirmwareIdentity Identity, int LineCount)
{
    /// <summary>"SPEEDYBEEF7V3_4.5.1_20261129_1530.txt"</summary>
    public string SuggestedFileName(DateTime now)
    {
        string board = Identity.BoardName ?? Identity.Mcu ?? "FC";
        string version = Identity.Version is null ? "" : "_" + Identity.Version;
        return $"{board}{version}_{now:yyyyMMdd_HHmm}.txt";
    }
}

/// <summary>
/// Reads the configuration from the flight controller ("diff all") over the CLI — the same
/// backup Betaflight Configurator produces. Read-only: nothing on the board is changed.
/// </summary>
public class ConfigBackupService
{
    public const string DiffAllCommand = "diff all";

    private const int BaudRate = 115200;
    private const int EnterCliTimeoutMs = 2000;
    private const int TotalTimeoutMs = 30000;

    /// <summary>"diff all" prints many "# ..." comment lines, so a trailing '#' only means the
    /// prompt once the FC has also gone quiet for this long.</summary>
    private const int PromptQuietMs = 600;

    public virtual async Task<ConfigBackup> ReadDiffAsync(string portName, OperationReporter log, CancellationToken ct = default)
    {
        using var port = new SerialPort(portName, BaudRate)
        {
            ReadTimeout = 100,
            WriteTimeout = 500,
            DtrEnable = true,
            RtsEnable = true,
            NewLine = "\r\n"
        };

        log.Status("Підключення до CLI...");
        port.Open();

        try
        {
            port.DiscardInBuffer();
            port.Write("#\r\n");
            string banner = await ReadUntilQuietPromptAsync(port, EnterCliTimeoutMs, 150, ct);
            if (!CliResponseParser.EndsWithPrompt(banner))
                log.Warn($"Порт {portName}: CLI-підказку не отримано, все одно пробую прочитати налаштування.");
            port.DiscardInBuffer();

            log.Status("Читання налаштувань (diff all)...");
            log.Info($"{portName}: {DiffAllCommand}...");
            port.Write(DiffAllCommand + "\r\n");
            string raw = await ReadUntilQuietPromptAsync(port, TotalTimeoutMs, PromptQuietMs, ct, log);

            string text = CleanDiffOutput(raw);
            if (text.Length == 0)
                throw new InvalidOperationException("Польотний контролер не повернув налаштування (порожня відповідь на 'diff all'). Закрийте Betaflight Configurator і повторіть.");
            if (!text.Contains("# version") && CliResponseParser.ContainsError(text))
                throw new InvalidOperationException($"CLI відповів помилкою на 'diff all': {text.Split('\r', '\n')[0]}");

            FirmwareIdentity identity = CliConfigFile.ParseIdentity(text);
            int lines = text.Split('\n').Length;
            return new ConfigBackup(text, identity, lines);
        }
        finally
        {
            // Leave CLI so the FC returns to normal operation (Betaflight reboots on "exit").
            try { port.Write("exit\r\n"); } catch { /* FC may already be gone */ }
        }
    }

    /// <summary>
    /// Normalises the echo to "# diff all" (the header Betaflight Configurator writes, which the
    /// restore parser uses to recognise a diff), drops the trailing CLI prompt, uses CRLF.
    /// </summary>
    public static string CleanDiffOutput(string raw)
    {
        var lines = (raw ?? string.Empty)
            .Replace("\r\n", "\n").Replace('\r', '\n')
            .Split('\n')
            .Select(l => l.TrimEnd())
            .ToList();

        // Echo of the command (possibly preceded by the prompt: "# diff all").
        int echo = lines.FindIndex(l => l.TrimStart('#', ' ').Equals(DiffAllCommand, StringComparison.OrdinalIgnoreCase));
        if (echo >= 0)
            lines.RemoveRange(0, echo + 1);

        // Trailing prompt "#" and blank lines.
        while (lines.Count > 0 && (lines[^1].Length == 0 || lines[^1] == "#"))
            lines.RemoveAt(lines.Count - 1);

        // Leading blank lines.
        while (lines.Count > 0 && lines[0].Length == 0)
            lines.RemoveAt(0);

        if (lines.Count == 0)
            return string.Empty;

        lines.InsertRange(0, new[] { "# " + DiffAllCommand, "" });
        return string.Join("\r\n", lines) + "\r\n";
    }

    private static async Task<string> ReadUntilQuietPromptAsync(SerialPort port, int timeoutMs, int quietMs, CancellationToken ct, OperationReporter? log = null)
    {
        var sb = new StringBuilder();
        var total = Stopwatch.StartNew();
        var quiet = Stopwatch.StartNew();
        int lastReportedKb = 0;

        while (total.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();

            if (port.BytesToRead > 0)
            {
                sb.Append(port.ReadExisting());
                quiet.Restart();

                int kb = sb.Length / 1024;
                if (log is not null && kb != lastReportedKb)
                {
                    log.Status($"Читання налаштувань: {kb} КБ...");
                    lastReportedKb = kb;
                }
                continue;
            }

            if (sb.Length > 0 && quiet.ElapsedMilliseconds >= quietMs && CliResponseParser.EndsWithPrompt(sb.ToString()))
                break;

            await Task.Delay(10, ct);
        }

        return sb.ToString();
    }
}
