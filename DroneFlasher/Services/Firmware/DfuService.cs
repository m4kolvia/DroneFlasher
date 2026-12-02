using System.Diagnostics;
using System.IO;
using DroneFlasher.Constants;
using DroneFlasher.Helpers;
using DroneFlasher.Infrastructure;
using DroneFlasher.Models;

namespace DroneFlasher.Services.Firmware;

public sealed record FirmwareFlashOptions
{
    /// <summary>Read the flash back with DFU_UPLOAD and compare after writing.</summary>
    public bool Verify { get; init; } = true;

    public static FirmwareFlashOptions Default { get; } = new();
}

public enum FirmwareFlashOutcome
{
    /// <summary>Written (and verified) and the board left DFU on its own.</summary>
    Completed,

    /// <summary>Written (and verified) but the bootloader is still on the bus; a manual replug is needed.</summary>
    CompletedNeedsReplug
}

/// <summary>
/// STM32 flight-controller flashing: reboot into the ROM DFU bootloader and
/// write an Intel-HEX image via DfuSe.
/// </summary>
public class DfuService
{
    private const int BootloaderWaitTimeoutMs = 10000;
    private const int BootloaderPollIntervalMs = 100;

    private readonly IDfuUsbClient _usbClient;
    private readonly DfuTimings _timings;

    public DfuService(IDfuUsbClient? usbClient = null, DfuTimings? timings = null)
    {
        _usbClient = usbClient ?? new DfuUsbClient();
        _timings = timings ?? DfuTimings.Default;
    }

    public bool IsBootloaderPresent() => _usbClient.IsDevicePresent();

    // ------------------------------------------------------------------ bootloader entry

    public Task<bool> EnterBootloaderAndWaitAsync(string? portName, IProgress<string>? statusProgress = null, IProgress<LogEntry>? logProgress = null, CancellationToken ct = default) =>
        EnterBootloaderAndWaitAsync(portName, new OperationReporter(statusProgress, logProgress), ct);

    public async Task<bool> EnterBootloaderAndWaitAsync(string? portName, OperationReporter reporter, CancellationToken ct = default)
    {
        var log = reporter.WithPrefix("DFU");
        reporter.Status("Налаштування пристрою...");

        if (!string.IsNullOrWhiteSpace(portName))
        {
            log.Log($"Переведення {portName} у Bootloader...", LogLevel.Warning);
            await SerialBootloaderTrigger.RebootToBootloaderAsync(portName, log, ct);
        }
        else
        {
            log.Info("Очікування безпосереднього підключення DFU...");
        }

        reporter.Status("Очікування STM32 DFU Bootloader...");
        log.Info("Очікування USB re-enumeration 0483:DF11...");

        var stopwatch = Stopwatch.StartNew();

        while (stopwatch.ElapsedMilliseconds < BootloaderWaitTimeoutMs)
        {
            ct.ThrowIfCancellationRequested();

            if (_usbClient.IsDevicePresent())
            {
                log.Success($"STM32 Bootloader 0483:DF11 знайдено за {stopwatch.ElapsedMilliseconds} мс.");
                reporter.Status("STM32 DFU Bootloader знайдено.");
                return true;
            }

            await Task.Delay(BootloaderPollIntervalMs, ct);
        }

        reporter.Status("✖ DFU Bootloader не знайдено.");
        log.Error($"0483:DF11 не з'явився за {stopwatch.ElapsedMilliseconds} мс.");
        log.Warn("Перевірте USB-кабель, живлення та драйвер WinUSB.");
        return false;
    }

    // ------------------------------------------------------------------ flashing

    public Task<FirmwareFlashOutcome> FlashFirmwareAsync(string filePath, IProgress<string>? statusProgress = null, IProgress<LogEntry>? logProgress = null, CancellationToken ct = default) =>
        FlashFirmwareAsync(filePath, new OperationReporter(statusProgress, logProgress), FirmwareFlashOptions.Default, ct);

    public async Task<FirmwareFlashOutcome> FlashFirmwareAsync(string filePath, OperationReporter reporter, FirmwareFlashOptions? options = null, CancellationToken ct = default)
    {
        options ??= FirmwareFlashOptions.Default;
        var log = reporter.WithPrefix("DFU");

        if (!File.Exists(filePath))
            throw new FileNotFoundException("Файл прошивки не знайдено.", filePath);

        List<HexMemoryBlock> blocks = await FirmwareLoader.LoadAsync(filePath, ct);
        if (blocks.Count == 0)
            throw new InvalidOperationException("Файл не містить даних для запису.");

        int totalBytes = blocks.Sum(b => b.Data.Length);
        uint startAddress = blocks.Min(b => b.Address);
        log.Info($"Прошивка підготовлена: {totalBytes / 1024.0:F1} КБ, {blocks.Count} сегмент(и), старт 0x{startAddress:X8}.");

        if (startAddress < DfuConstants.DefaultBaseAddress)
            log.Warn($"Початкова адреса 0x{startAddress:X8} нижче за 0x{DfuConstants.DefaultBaseAddress:X8} — перевірте, що це .hex для STM32.");

        using IDfuTransport transport = await Task.Run(_usbClient.Open, ct);
        log.Success("USB Interface 0 захоплено.");

        var dfu = new DfuSeProtocol(transport, _timings, log);

        // 1. Recover from any state left by an interrupted session.
        await dfu.EnsureIdleAsync(ct);
        log.Success("DFU у стані dfuIDLE.");

        // 2. Erase.
        reporter.Status("Стирання Flash-пам'яті...");
        log.Log("Mass Erase... (на великих чипах до 1–2 хв)", LogLevel.Warning);
        var eraseWatch = Stopwatch.StartNew();
        await dfu.MassEraseAsync(ct);
        log.Success($"Mass Erase завершено за {eraseWatch.Elapsed.TotalSeconds:F1} с.");

        // 3. Write.
        await WriteBlocksAsync(dfu, blocks, totalBytes, reporter, log, ct);
        log.Success($"Записано {totalBytes} байт.");

        // 4. Verify.
        if (options.Verify)
        {
            await VerifyBlocksAsync(dfu, blocks, totalBytes, reporter, log, ct);
            log.Success("Верифікацію пройдено: вміст Flash збігається з файлом.");
        }

        // 5. Leave DFU and start the application.
        reporter.Status("Запуск прошивки...");
        log.Info($"Вихід з DFU, старт з 0x{startAddress:X8}...");
        await dfu.LeaveAsync(startAddress, ct);

        bool detached = await WaitForDetachAsync(ct);
        if (!detached)
        {
            log.Debug("Bootloader ще на шині — USB reset...");
            try { dfu.ResetDevice(); } catch (Exception ex) { log.Debug($"USB reset: {ex.Message}"); }
            detached = await WaitForDetachAsync(ct);
        }

        if (!detached)
        {
            log.Warn("Прошивку записано, але плата не вийшла з DFU автоматично. Перепідключіть USB.");
            reporter.Status("Прошивку записано. Перепідключіть USB.");
            return FirmwareFlashOutcome.CompletedNeedsReplug;
        }

        log.Success("Прошивання успішно завершено, плата перезапускається.");
        reporter.Status("Прошивку записано!");
        return FirmwareFlashOutcome.Completed;
    }

    private async Task WriteBlocksAsync(DfuSeProtocol dfu, List<HexMemoryBlock> blocks, int totalBytes, OperationReporter reporter, OperationReporter log, CancellationToken ct)
    {
        int written = 0;
        var throttle = Stopwatch.StartNew();

        foreach (HexMemoryBlock block in blocks)
        {
            ct.ThrowIfCancellationRequested();
            log.Debug($"Сегмент 0x{block.Address:X8}, {block.Data.Length} байт.");

            await dfu.SetAddressAsync(block.Address, ct);

            foreach (var (blockNumber, offset, length) in EnumerateChunks(block.Data.Length, dfu.TransferSize))
            {
                byte[] chunk = block.Data.AsSpan(offset, length).ToArray();
                await dfu.DownloadBlockAsync(blockNumber, chunk, ct);

                written += length;
                if (throttle.ElapsedMilliseconds > 100 || written == totalBytes)
                {
                    reporter.Status($"Запис Flash: {written / 1024} / {totalBytes / 1024} КБ ({written * 100L / totalBytes}%)");
                    throttle.Restart();
                }
            }
        }
    }

    private async Task VerifyBlocksAsync(DfuSeProtocol dfu, List<HexMemoryBlock> blocks, int totalBytes, OperationReporter reporter, OperationReporter log, CancellationToken ct)
    {
        int verified = 0;
        var throttle = Stopwatch.StartNew();

        foreach (HexMemoryBlock block in blocks)
        {
            // UPLOAD is only accepted from dfuIDLE / dfuUPLOAD-IDLE, so abort after SET_ADDRESS.
            await dfu.EnsureIdleAsync(ct);
            await dfu.SetAddressAsync(block.Address, ct);
            await dfu.AbortAsync(ct);

            foreach (var (blockNumber, offset, length) in EnumerateChunks(block.Data.Length, dfu.TransferSize))
            {
                byte[] readBack = await dfu.UploadBlockAsync(blockNumber, length, ct);
                ReadOnlySpan<byte> expected = block.Data.AsSpan(offset, length);

                if (!expected.SequenceEqual(readBack))
                {
                    int mismatch = FirstMismatch(expected, readBack);
                    uint address = block.Address + (uint)(offset + mismatch);
                    throw new DfuProtocolException(
                        $"Верифікація не пройдена за адресою 0x{address:X8}: очікувалось 0x{expected[mismatch]:X2}, прочитано 0x{readBack[mismatch]:X2}.");
                }

                verified += length;
                if (throttle.ElapsedMilliseconds > 100 || verified == totalBytes)
                {
                    reporter.Status($"Перевірка Flash: {verified * 100L / totalBytes}%");
                    throttle.Restart();
                }
            }
        }

        await dfu.EnsureIdleAsync(ct);
        log.Trace("Верифікацію завершено.");
    }

    private async Task<bool> WaitForDetachAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < _timings.DetachTimeout)
        {
            if (!_usbClient.IsDevicePresent())
                return true;
            await Task.Delay(_timings.PresencePollInterval, ct);
        }
        return !_usbClient.IsDevicePresent();
    }

    /// <summary>Splits a segment into DfuSe blocks: (wBlockNum, offset, length), wBlockNum starting at 2.</summary>
    public static IEnumerable<(ushort BlockNumber, int Offset, int Length)> EnumerateChunks(int dataLength, int transferSize)
    {
        int maxBlocks = ushort.MaxValue - DfuConstants.DfuSeFirstDataBlock + 1;
        if ((dataLength + transferSize - 1) / transferSize > maxBlocks)
            throw new InvalidOperationException("Сегмент прошивки завеликий для одного DfuSe-запису.");

        ushort blockNumber = DfuConstants.DfuSeFirstDataBlock;
        for (int offset = 0; offset < dataLength; offset += transferSize)
            yield return (blockNumber++, offset, Math.Min(transferSize, dataLength - offset));
    }

    private static int FirstMismatch(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++)
            if (a[i] != b[i]) return i;
        return n;
    }
}
