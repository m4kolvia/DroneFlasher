using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Text;
using DroneFlasher.Infrastructure;
using DroneFlasher.Models;

namespace DroneFlasher.Services.Configuration;

public sealed record ConfigurationResult(int TotalCommands, int FailedCommands, bool Saved)
{
    public bool HasErrors => FailedCommands > 0;
}

/// <summary>Restores a Betaflight CLI dump/diff over the FC's virtual COM port.</summary>
public class ConfigurationService
{
    private const int BaudRate = 115200;

    /// <summary>Upper bound per command; we return as soon as the "# " prompt arrives.</summary>
    private const int CommandTimeoutMs = 250;
    private const int EnterCliTimeoutMs = 2000;
    private const int SaveTimeoutMs = 1500;

    /// <summary>"defaults nosave" rebuilds the whole config in RAM; give it more time than a "set".</summary>
    private const int ResetDefaultsTimeoutMs = 3000;

    public Task<ConfigurationResult> ApplyDumpAsync(string portName, string dumpFilePath, IProgress<string> statusProgress, IProgress<LogEntry> logProgress, CancellationToken ct = default) =>
        ApplyDumpAsync(portName, dumpFilePath, new OperationReporter(statusProgress, logProgress), ct);

    public Task<ConfigurationResult> ApplyConfigurationAsync(string portName, string[] configLines, IProgress<string> statusProgress, IProgress<LogEntry> logProgress, CancellationToken ct = default) =>
        ApplyConfigurationAsync(portName, configLines, new OperationReporter(statusProgress, logProgress), ct);

    public async Task<ConfigurationResult> ApplyDumpAsync(string portName, string dumpFilePath, OperationReporter log, CancellationToken ct = default)
    {
        if (!File.Exists(dumpFilePath))
            throw new FileNotFoundException("Файл конфігурації не знайдено.", dumpFilePath);

        string[] lines = await File.ReadAllLinesAsync(dumpFilePath, ct);
        return await ApplyConfigurationAsync(portName, lines, log, ct);
    }

    public async Task<ConfigurationResult> ApplyConfigurationAsync(string portName, string[] configLines, OperationReporter log, CancellationToken ct = default)
    {
        var commands = CliCommandFilter.GetCommandPlan(configLines);
        CliConfigFile fileInfo = CliConfigFile.Parse(configLines);
        LogFileInfo(fileInfo, configLines.Length - commands.Count, log);

        bool resetsToDefaults = commands.Count > 0 && commands[0] == CliCommandFilter.ResetToDefaultsCommand;
        if (resetsToDefaults)
            log.Log("Файл містить 'defaults': спочатку плату буде скинуто до стандартних налаштувань (defaults nosave), як у Betaflight Configurator.", LogLevel.Warning);

        if (commands.Count == 0)
        {
            log.Log("У файлі немає команд для виконання.", LogLevel.Warning);
            return new ConfigurationResult(0, 0, Saved: false);
        }

        using var port = new SerialPort(portName, BaudRate)
        {
            ReadTimeout = 100,
            WriteTimeout = 500,
            DtrEnable = true,
            RtsEnable = true,
            NewLine = "\r\n"
        };

        log.Status("Підключення...");
        port.Open();

        try
        {
            port.DiscardInBuffer();
            port.Write("#\r\n");
            string banner = await ReadUntilPromptAsync(port, EnterCliTimeoutMs, ct);

            if (CliResponseParser.EndsWithPrompt(banner))
                log.Log($"Порт {portName}: CLI готовий.", LogLevel.Warning);
            else
                log.Warn($"Порт {portName}: CLI-підказку не отримано, продовжуємо.");

            port.DiscardInBuffer();

            await CheckBoardMatchesFileAsync(port, fileInfo, log, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Error($"Помилка підключення: {ex.Message}");
        }

        int total = commands.Count;
        int failed = 0;
        log.Info($"Початок відправки {total} команд...");

        try { port.Write("batch start\r\n"); } catch { /* reported by first command */ }
        await ReadUntilPromptAsync(port, CommandTimeoutMs, ct);
        port.DiscardInBuffer();

        var throttle = Stopwatch.StartNew();
        for (int i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            string line = commands[i];

            try
            {
                bool isReset = line == CliCommandFilter.ResetToDefaultsCommand;
                port.Write(line + "\r\n");
                string response = await ReadUntilPromptAsync(port, isReset ? ResetDefaultsTimeoutMs : CommandTimeoutMs, ct);

                if (CliResponseParser.ContainsError(response, line))
                {
                    failed++;
                    log.Log($"✖ {line} -> {CliResponseParser.ExtractCleanError(response, line)}", LogLevel.Error);
                }
                else
                {
                    log.Log($"✓ {line}", LogLevel.Debug);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                log.Log($"✖ {line} -> Збій запису: {ex.Message}", LogLevel.Error);
            }

            if (throttle.ElapsedMilliseconds > 100 || i == total - 1)
            {
                log.Status(FormatProgress(i + 1, total));
                throttle.Restart();
            }
        }

        log.Log("Завершення batch-режиму...", LogLevel.Warning);
        try
        {
            port.Write("batch end\r\n");
            string batchEnd = await ReadUntilPromptAsync(port, CommandTimeoutMs * 2, ct);
            if (CliResponseParser.ContainsError(batchEnd))
                log.Error($"batch end: {CliResponseParser.ExtractCleanError(batchEnd, "batch end")}");
            port.DiscardInBuffer();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Debug($"batch end: {ex.Message}");
        }

        log.Log("Збереження налаштувань (save)...", LogLevel.Warning);
        string saveResponse = string.Empty;
        try
        {
            port.Write("save\r\n");
            saveResponse = await ReadForAsync(port, SaveTimeoutMs, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The FC reboots after save and the port disappears — expected.
            log.Debug($"save: {ex.Message}");
        }

        if (CliResponseParser.IsSaveRejected(saveResponse))
        {
            string detail = CliResponseParser.ExtractCleanError(saveResponse, "save");
            log.Error($"Betaflight відхилив save: {detail}");
            throw new InvalidOperationException(
                $"Конфігурацію НЕ збережено: Betaflight відхилив save через помилки в пакеті ({failed} команд з помилками).");
        }

        if (failed > 0)
            log.Warn($"Конфігурацію застосовано з помилками: {failed} з {total} команд відхилено (див. журнал).");
        else
            log.Success($"Усі {total} команд застосовано.");

        return new ConfigurationResult(total, failed, Saved: true);
    }

    private static void LogFileInfo(CliConfigFile file, int skippedLines, OperationReporter log)
    {
        string kind = file.Kind switch
        {
            CliConfigKind.Diff => "diff",
            CliConfigKind.Dump => "dump",
            _ => "невідомий формат"
        };
        string identity = file.Identity.Version is null
            ? "версію не вказано"
            : $"{file.Identity.Firmware} {file.Identity.Version} / {file.Identity.Mcu}{(file.Identity.BoardName is null ? "" : " / " + file.Identity.BoardName)}";

        log.Trace($"Файл конфігурації: {kind}, {identity}; пропущено службових рядків/коментарів: {skippedLines}.");

        if (file.Kind == CliConfigKind.Diff && !file.ResetsToDefaults)
            log.Warn("diff без рядка 'defaults' — буде застосовано поверх поточних налаштувань плати.");
    }

    /// <summary>Compares the backup header with the FC's "version" output; warns (does not block) on mismatch.</summary>
    private static async Task CheckBoardMatchesFileAsync(SerialPort port, CliConfigFile file, OperationReporter log, CancellationToken ct)
    {
        if (file.Identity.Version is null && file.Identity.BoardName is null)
            return;

        port.Write("version\r\n");
        string versionOutput = await ReadUntilPromptAsync(port, EnterCliTimeoutMs, ct);
        port.DiscardInBuffer();

        FirmwareIdentity board = CliConfigFile.ParseIdentity(versionOutput);
        if (board.Version is null && board.BoardName is null)
        {
            log.Trace("Не вдалося прочитати версію прошивки з плати; перевірку сумісності пропущено.");
            return;
        }

        List<string> mismatches = CliConfigFile.FindMismatches(file.Identity, board);
        if (mismatches.Count == 0)
            log.Success($"Файл відповідає платі ({board.Firmware} {board.Version} / {board.BoardName ?? board.Mcu}).");
        else
            log.Warn("Файл конфігурації створено для іншої плати/прошивки — частина команд може бути відхилена: " + string.Join("; ", mismatches) + ".");
    }

    private static async Task<string> ReadUntilPromptAsync(SerialPort port, int timeoutMs, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var sw = Stopwatch.StartNew();

        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                if (port.BytesToRead > 0)
                {
                    sb.Append(port.ReadExisting());
                    if (CliResponseParser.EndsWithPrompt(sb.ToString()))
                        break;
                    continue;
                }
            }
            catch
            {
                break;
            }

            await Task.Delay(2, ct);
        }

        return sb.ToString();
    }

    private static async Task<string> ReadForAsync(SerialPort port, int durationMs, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var sw = Stopwatch.StartNew();

        while (sw.ElapsedMilliseconds < durationMs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (port.BytesToRead > 0)
                    sb.Append(port.ReadExisting());
            }
            catch
            {
                break; // port vanished: FC is rebooting
            }

            await Task.Delay(20, ct);
        }

        return sb.ToString();
    }

    public static string FormatProgress(int current, int total) => $"{current * 100 / total}% ({current}/{total})";

    public static void UpdateProgress(IProgress<string> statusProgress, int current, int total)
    {
        if (total <= 0) return;
        statusProgress.Report(FormatProgress(current, total));
    }
}
