using System.IO;
using DroneFlasher.Infrastructure;

namespace DroneFlasher.Services.EspFlasher;

public sealed record ElrsFlashOptions
{
    public int PassthroughBaudRate { get; init; } = 420000;

    /// <summary>Betaflight serial identifier used if Serial-RX UART cannot be detected (1 = UART2).</summary>
    public int? FallbackUartId { get; init; } = 1;

    /// <summary>False = diagnostics only: everything up to (not including) write_flash.</summary>
    public bool WriteFirmware { get; init; } = true;

    /// <summary>Pause after the bootloader request so the ESP can reboot into its ROM loader.</summary>
    public TimeSpan RebootSettleDelay { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>How many times to repeat "bootloader request → SYNC" before giving up.</summary>
    public int BootloaderAttempts { get; init; } = 4;
}

public enum ElrsFlashStage
{
    Validation,
    FirmwareImage,
    Passthrough,
    Bootloader,
    RomHandshake,
    Compatibility,
    Write,
    Done
}

public sealed record ElrsFlashResult(bool Success, ElrsFlashStage Stage, string Message, EspChipFamily Chip = EspChipFamily.Unknown, string? ReceiverTarget = null)
{
    public static ElrsFlashResult Fail(ElrsFlashStage stage, string message) => new(false, stage, message);
}

/// <summary>
/// End-to-end ExpressLRS receiver flashing through a Betaflight flight controller.
/// Single pass, no intermediate esptool invocations, so the receiver never sits in
/// an unknown state between steps.
/// </summary>
public sealed class ElrsFlashService
{
    private readonly EspFlasherService _esptool;
    private readonly BetaflightPassthroughService _passthrough;
    private readonly EspRomClient _rom;
    private readonly ElrsStubFlasher _stub;

    public ElrsFlashService(EspFlasherService esptool, BetaflightPassthroughService passthrough, EspRomClient rom)
    {
        _esptool = esptool;
        _passthrough = passthrough;
        _rom = rom;
        _stub = new ElrsStubFlasher(rom);
    }

    public async Task<ElrsFlashResult> RunAsync(string fcPortName, string firmwarePath, ElrsFlashOptions options, OperationReporter reporter, CancellationToken ct = default)
    {
        var log = reporter.WithPrefix("ELRS");

        // 1. Inputs ---------------------------------------------------------------
        reporter.Status("ELRS: перевірка файлів...");
        if (string.IsNullOrWhiteSpace(fcPortName))
            return Fail(log, ElrsFlashStage.Validation, "COM-порт польотного контролера не знайдено.");

        EspFirmwareImage.Inspection image = EspFirmwareImage.Inspect(firmwarePath);
        if (!image.IsValid)
            return Fail(log, ElrsFlashStage.Validation, image.Error!);

        try
        {
            if (!await _esptool.CheckVersionAsync(log, ct))
                return Fail(log, ElrsFlashStage.Validation, $"esptool не запускається ({_esptool.EsptoolPath}).");
        }
        catch (FileNotFoundException ex)
        {
            return Fail(log, ElrsFlashStage.Validation, ex.Message);
        }

        // 2. Firmware target ------------------------------------------------------
        EspChipFamily? imageChip = await _esptool.GetImageChipAsync(firmwarePath, log, ct);
        if (imageChip is null)
            return Fail(log, ElrsFlashStage.FirmwareImage, "esptool не зміг прочитати BIN — це не валідний образ ESP.");
        if (imageChip == EspChipFamily.Unknown)
            return Fail(log, ElrsFlashStage.FirmwareImage, "Не вдалося визначити, для якого чипа зібрана прошивка.");

        log.Success($"Прошивка: {Path.GetFileName(firmwarePath)} ({image.Length / 1024} КБ) для {imageChip.Value.ToDisplayName()}.");

        // 3. Passthrough ----------------------------------------------------------
        reporter.Status("ELRS: Betaflight passthrough...");
        if (!await _passthrough.EnablePassthroughAsync(fcPortName, options.FallbackUartId, options.PassthroughBaudRate, log, ct))
            return Fail(log, ElrsFlashStage.Passthrough, "Не вдалося увімкнути serialpassthrough. Закрийте Betaflight Configurator і повторіть.");

        // 4–5. Receiver → bootloader, then ROM handshake. ------------------------------
        // The receiver sometimes prints its target name but keeps running CRSF instead of
        // switching to its bootloader/stub (seen on ESP32 LR1121 RX). Repeating the "bl"
        // request is what used to fix it by hand (reconnecting), so do it automatically.
        string? target = null;
        EspRomProbeResult probe = null!;
        int attempts = Math.Max(1, options.BootloaderAttempts);

        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            if (attempt > 1)
                log.Warn($"Повторна спроба {attempt}/{attempts}: ще раз прошу приймач перейти в bootloader...");

            reporter.Status(attempt == 1
                ? "ELRS: перехід приймача в bootloader..."
                : $"ELRS: перехід у bootloader (спроба {attempt}/{attempts})...");
            string? answered = await _passthrough.RequestReceiverBootloaderAsync(fcPortName, options.PassthroughBaudRate, log, ct);
            if (answered is not null)
            {
                target = answered;
                log.Success($"Приймач відповів: {answered}");
            }
            else if (attempt == 1)
            {
                log.Warn("Приймач не назвав target (можливо, вже в bootloader). Перевіряємо ROM напряму.");
            }

            // Give the receiver a little more time on every retry.
            await Task.Delay(TimeSpan.FromTicks(options.RebootSettleDelay.Ticks * attempt), ct);

            reporter.Status("ELRS: з'єднання з ROM bootloader ESP...");
            probe = await _rom.ConnectAndDetectAsync(fcPortName, options.PassthroughBaudRate, log, ct);
            if (probe.Connected || probe.Synced)
                break;

            if (attempt < attempts)
            {
                log.Warn(probe.ForeignBytes > 0
                    ? "ESP не відповів: приймач досі шле CRSF (не перейшов у bootloader)."
                    : "ESP не відповів на SYNC.");
            }
        }

        if (!probe.Connected && options.WriteFirmware && imageChip.Value != EspChipFamily.Esp8266
            && target is not null)
        {
            // ELRS ESP32 receivers answer through their in-firmware stub; let esptool do the
            // handshake itself (ELRS binary_flash.upload_esp32_bf flow).
            log.Warn($"Власний SYNC не пройшов, але приймач — {target}. Пробую записати через stub ELRS / esptool...");
            uint fallbackOffset = EspFirmwareImage.GetFlashOffset(imageChip.Value, image.IsMergedEsp32Image);
            reporter.Status("Запис прошивки ELRS (не вимикайте живлення!)...");

            ElrsFlashResult? viaStub = await TryStubWriteAsync(fcPortName, firmwarePath, fallbackOffset, imageChip.Value, target, options, reporter, log, ct);
            if (viaStub is not null)
                return viaStub;

            var direct = new EspWriteRequest(fcPortName, firmwarePath, imageChip.Value, fallbackOffset,
                options.PassthroughBaudRate, UseStub: true, EsptoolSyncs: true);
            EsptoolResult directResult = await _esptool.WriteFlashAsync(direct, reporter, log, ct);
            if (directResult.Success)
            {
                const string ok = "ELRS прошито! Вимкніть і ввімкніть живлення дрона, щоб вийти з passthrough.";
                log.Success(ok);
                return new ElrsFlashResult(true, ElrsFlashStage.Done, ok, imageChip.Value, target);
            }
            log.Warn($"esptool також не зміг з'єднатися (код {directResult.ExitCode}).");
        }

        if (!probe.Connected)
        {
            if (probe.ForeignBytes > 0)
            {
                return Fail(log, ElrsFlashStage.RomHandshake,
                    $"Приймач не перейшов у bootloader після {attempts} спроб (досі шле CRSF). " +
                    "Вимкніть і ввімкніть живлення дрона та повторіть.");
            }

            return Fail(log, ElrsFlashStage.RomHandshake,
                $"{probe.Detail} Перевірте проводку RX↔FC (TX/RX), живлення приймача і що UART є Serial RX. " +
                "Після невдалої спроби вимкніть і ввімкніть живлення дрона.");
        }

        log.Success($"ROM bootloader на зв'язку: {probe.Detail}");

        // 6. Compatibility ---------------------------------------------------------
        EspChipFamily hwChip = probe.Chip;
        if (hwChip == EspChipFamily.Unknown)
        {
            log.Warn($"Апаратний чип не розпізнано (magic=0x{probe.MagicValue:X8}). Покладаємось на тип прошивки.");
            hwChip = imageChip.Value;
        }
        else if (hwChip != imageChip.Value)
        {
            return Fail(log, ElrsFlashStage.Compatibility,
                $"НЕСУМІСНІСТЬ: прошивка для {imageChip.Value.ToDisplayName()}, а приймач — {hwChip.ToDisplayName()}. Запис заборонено.");
        }

        if (target is not null && EspChip.FromName(target) is var targetChip && targetChip != EspChipFamily.Unknown && targetChip != hwChip)
            log.Warn($"Назва target '{target}' не відповідає виявленому чипу {hwChip.ToDisplayName()}.");

        log.Success($"Сумісність підтверджено: {hwChip.ToDisplayName()}.");

        if (!options.WriteFirmware)
        {
            const string msg = "Діагностику пройдено. Запис не виконувався — перезавантажте живлення дрона.";
            log.Success(msg);
            return new ElrsFlashResult(true, ElrsFlashStage.Compatibility, msg, hwChip, target);
        }

        // 7. Write -----------------------------------------------------------------
        uint offset = EspFirmwareImage.GetFlashOffset(hwChip, image.IsMergedEsp32Image);
        reporter.Status("Запис прошивки ELRS (не вимикайте живлення!)...");
        log.Info($"Запис {image.Length / 1024} КБ за адресою 0x{offset:X}...");

        var request = new EspWriteRequest(fcPortName, firmwarePath, hwChip, offset, options.PassthroughBaudRate, UseStub: true);
        EsptoolResult result;

        if (hwChip != EspChipFamily.Esp8266)
        {
            ElrsFlashResult? viaStub = await TryStubWriteAsync(fcPortName, firmwarePath, offset, hwChip, target, options, reporter, log, ct);
            if (viaStub is not null)
                return viaStub;
        }

        if (hwChip != EspChipFamily.Esp8266)
        {
            // ESP32-family ELRS RX does not reboot into ROM: its firmware already runs a
            // flasher stub. Let esptool sync and detect it, exactly like the ELRS tooling.
            result = await _esptool.WriteFlashAsync(request with { EsptoolSyncs = true }, reporter, log, ct);
            if (!result.Success)
            {
                log.Warn($"esptool (режим ELRS stub) завершився з кодом {result.ExitCode}. Пробую інший спосіб...");
                result = await _esptool.WriteFlashAsync(request, reporter, log, ct);
            }
        }
        else
        {
            result = await _esptool.WriteFlashAsync(request, reporter, log, ct);
        }

        if (!result.Success)
        {
            // Retry once without the flasher stub: ROM-only writes are slower but avoid
            // the stub upload, the most fragile part over a passthrough link.
            log.Warn($"esptool завершився з кодом {result.ExitCode}{(result.TimedOut ? " (таймаут)" : "")}. Повтор без stub...");

            EspRomProbeResult reprobe = await _rom.ConnectAndDetectAsync(fcPortName, options.PassthroughBaudRate, log, ct);
            if (!reprobe.Connected)
                return Fail(log, ElrsFlashStage.Write, "Запис не вдався, і ESP більше не відповідає. Вимкніть/увімкніть живлення та повторіть.");

            result = await _esptool.WriteFlashAsync(request with { UseStub = false }, reporter, log, ct);
            if (!result.Success)
                return Fail(log, ElrsFlashStage.Write, $"Запис ELRS не вдався (код {result.ExitCode}). Деталі — у журналі вище.");
        }

        if (!result.OutputContains("Hash of data verified"))
            log.Warn("esptool не підтвердив хеш записаних даних — перевірте журнал.");

        const string done = "ELRS прошито! Вимкніть і ввімкніть живлення дрона, щоб вийти з passthrough.";
        log.Success(done);
        return new ElrsFlashResult(true, ElrsFlashStage.Done, done, hwChip, target);
    }

    /// <summary>
    /// Native write through the ELRS in-firmware stub (see <see cref="ElrsStubFlasher"/>).
    /// Returns null when the device is not that stub, so the caller falls back to esptool.
    /// </summary>
    private async Task<ElrsFlashResult?> TryStubWriteAsync(string port, string firmwarePath, uint offset, EspChipFamily chip,
        string? target, ElrsFlashOptions options, OperationReporter reporter, OperationReporter log, CancellationToken ct)
    {
        ElrsStubWriteResult stub = await _stub.WriteAsync(port, options.PassthroughBaudRate, firmwarePath, offset, reporter, log, ct);
        switch (stub.Outcome)
        {
            case ElrsStubWriteOutcome.Success:
                const string ok = "ELRS прошито! Приймач перезавантажився. Вимкніть і ввімкніть живлення дрона, щоб вийти з passthrough.";
                log.Success(ok);
                return new ElrsFlashResult(true, ElrsFlashStage.Done, ok, chip, target);

            case ElrsStubWriteOutcome.Failed:
                return Fail(log, ElrsFlashStage.Write,
                    $"Запис через stub ELRS не вдався: {stub.Detail}. Вимкніть і ввімкніть живлення дрона та повторіть.");

            default:
                log.Warn($"Stub ELRS недоступний ({stub.Detail}). Використовую esptool...");
                return null;
        }
    }

    private static ElrsFlashResult Fail(OperationReporter log, ElrsFlashStage stage, string message)
    {
        log.Error(message);
        return ElrsFlashResult.Fail(stage, message);
    }
}
