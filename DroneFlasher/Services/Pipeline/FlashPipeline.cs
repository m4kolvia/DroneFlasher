using System.IO;
using DroneFlasher.Infrastructure;
using DroneFlasher.Models;
using DroneFlasher.Services.Configuration;
using DroneFlasher.Services.EspFlasher;
using DroneFlasher.Services.Firmware;
using DroneFlasher.Services.Usb;

namespace DroneFlasher.Services.Pipeline;

public sealed record FlashJob(string? FirmwarePath, string? DumpPath, string? ElrsPath)
{
    public bool HasFirmware => IsUsable(FirmwarePath);
    public bool HasDump => IsUsable(DumpPath);
    public bool HasElrs => IsUsable(ElrsPath);
    public bool IsEmpty => !HasFirmware && !HasDump && !HasElrs;

    private static bool IsUsable(string? path) => !string.IsNullOrWhiteSpace(path) && File.Exists(path);
}

public sealed record PipelineResult(bool Success, string Summary, string? LastPortName, bool HasWarnings = false);

/// <summary>
/// Orchestrates the full per-drone job: STM32 firmware (DFU) → CLI configuration → ELRS receiver.
/// Every step reports through <see cref="OperationReporter"/>; failures throw and stop the job.
/// </summary>
public class FlashPipeline
{
    private static readonly TimeSpan PortAfterFirmwareTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PortAfterSaveTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PortForElrsTimeout = TimeSpan.FromSeconds(5);

    private readonly DfuService _dfu;
    private readonly ConfigurationService _config;
    private readonly ElrsFlashService _elrs;
    private readonly FlightControllerWatcherService _ports;

    public FlashPipeline(DfuService dfu, ConfigurationService config, ElrsFlashService elrs, FlightControllerWatcherService ports)
    {
        _dfu = dfu;
        _config = config;
        _elrs = elrs;
        _ports = ports;
    }

    public async Task<PipelineResult> RunAsync(FlashJob job, string? portName, OperationReporter reporter, CancellationToken ct = default)
    {
        if (job.IsEmpty)
            throw new InvalidOperationException("Оберіть файл для роботи!");

        var done = new List<string>();
        bool warnings = false;

        // 1. STM32 firmware --------------------------------------------------------
        if (job.HasFirmware)
        {
            if (!await _dfu.EnterBootloaderAndWaitAsync(portName, reporter, ct))
                throw new InvalidOperationException("Помилка підготовки STM32 Bootloader.");

            reporter.Status("Запис прошивки...");
            FirmwareFlashOutcome outcome = await _dfu.FlashFirmwareAsync(job.FirmwarePath!, reporter, FirmwareFlashOptions.Default, ct);
            warnings |= outcome == FirmwareFlashOutcome.CompletedNeedsReplug;
            done.Add("ПРОШИВКУ FC");
            portName = null; // the old COM port is gone after DFU

            if (job.HasDump || job.HasElrs)
            {
                reporter.Status("Очікування перезавантаження плати...");
                portName = await _ports.WaitForPortAsync(PortAfterFirmwareTimeout, ct)
                    ?? throw new InvalidOperationException("Плата не підключилася як COM-порт після прошивки!");

                // Freshly flashed Betaflight initialises its config on first boot.
                await Task.Delay(1000, ct);
            }
        }

        // 2. CLI configuration -----------------------------------------------------
        if (job.HasDump)
        {
            portName ??= (await _ports.GetFlightControllerPortsAsync(ct)).LastOrDefault()
                ?? throw new InvalidOperationException("Не знайдено активний COM-порт польотника!");

            ConfigurationResult config = await _config.ApplyDumpAsync(portName, job.DumpPath!, reporter, ct);
            warnings |= config.HasErrors;
            done.Add("КОНФІГУРАЦІЮ");

            reporter.Log("[CONFIG] Перезавантаження після налаштувань...", LogLevel.Success);
            reporter.Status("Перезавантаження після налаштувань...");
            await _ports.WaitForPortToDisappearAsync(portName, TimeSpan.FromSeconds(2), ct);
            portName = await _ports.WaitForPortAsync(PortAfterSaveTimeout, ct) ?? portName;
        }

        // 3. ELRS receiver ---------------------------------------------------------
        if (job.HasElrs)
        {
            reporter.Status("Підготовка ELRS...");
            portName = (await _ports.GetFlightControllerPortsAsync(ct)).FirstOrDefault()
                ?? await _ports.WaitForPortAsync(PortForElrsTimeout, ct)
                ?? throw new InvalidOperationException("Для ELRS passthrough не знайдено COM-порт польотного контролера.");

            ElrsFlashResult elrs = await _elrs.RunAsync(portName, job.ElrsPath!, new ElrsFlashOptions(), reporter, ct);
            if (!elrs.Success)
                throw new InvalidOperationException($"ELRS: {elrs.Message}");

            done.Add("ELRS");
        }

        string summary = $"ГОТОВО! {string.Join(" ТА ", done)} ЗАСТОСОВАНО" + (warnings ? " (є попередження, див. журнал)" : "");
        return new PipelineResult(true, summary, portName, warnings);
    }
}
