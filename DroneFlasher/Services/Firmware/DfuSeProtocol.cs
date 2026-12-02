using DroneFlasher.Constants;
using DroneFlasher.Infrastructure;

namespace DroneFlasher.Services.Firmware;

/// <summary>Timing knobs for <see cref="DfuSeProtocol"/>; tests use <see cref="Fast"/>.</summary>
public sealed record DfuTimings
{
    /// <summary>Mass erase of a 2 MB H7/F7 can take well over 30 s.</summary>
    public TimeSpan MassEraseTimeout { get; init; } = TimeSpan.FromSeconds(120);
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(250);
    public int MinPollDelayMs { get; init; } = 10;
    public int MaxPollDelayMs { get; init; } = 5000;

    /// <summary>How long to wait for the bootloader to drop off the bus after "leave".</summary>
    public TimeSpan DetachTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan PresencePollInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    public static DfuTimings Default { get; } = new();

    public static DfuTimings Fast { get; } = new()
    {
        MassEraseTimeout = TimeSpan.FromSeconds(2),
        CommandTimeout = TimeSpan.FromSeconds(1),
        RetryDelay = TimeSpan.FromMilliseconds(1),
        MinPollDelayMs = 0,
        MaxPollDelayMs = 1,
        DetachTimeout = TimeSpan.FromMilliseconds(200),
        PresencePollInterval = TimeSpan.FromMilliseconds(5)
    };
}

/// <summary>
/// ST DfuSe (AN3156) state machine on top of a raw <see cref="IDfuTransport"/>.
/// Every DNLOAD is followed by GETSTATUS polling, honouring bwPollTimeout and
/// tolerating the STALL/timeouts the STM32 produces while it is busy erasing.
/// </summary>
public sealed class DfuSeProtocol
{
    private const int StatusLength = 6;

    private readonly IDfuTransport _transport;
    private readonly DfuTimings _timings;
    private readonly OperationReporter _log;

    public DfuSeProtocol(IDfuTransport transport, DfuTimings? timings = null, OperationReporter? log = null)
    {
        _transport = transport;
        _timings = timings ?? DfuTimings.Default;
        _log = log ?? OperationReporter.Null;
    }

    public int TransferSize => DfuConstants.TransferBlockSize;

    // ---------------------------------------------------------------- basic requests

    public Task<DfuStatusInfo> GetStatusAsync(CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        byte[] buffer = new byte[StatusLength];
        int read = _transport.ControlIn(DfuConstants.DFU_GETSTATUS, 0, buffer);

        if (read != StatusLength)
            throw new DfuProtocolException($"GETSTATUS повернув {read} байт замість {StatusLength}.");

        uint pollTimeout = (uint)(buffer[1] | (buffer[2] << 8) | (buffer[3] << 16));
        return new DfuStatusInfo(buffer[0], pollTimeout, buffer[4], buffer[5]);
    }, ct);

    public Task ClearStatusAsync(CancellationToken ct) =>
        Task.Run(() => _transport.ControlOut(DfuConstants.DFU_CLRSTATUS, 0, []), ct);

    public Task AbortAsync(CancellationToken ct) =>
        Task.Run(() => _transport.ControlOut(DfuConstants.DFU_ABORT, 0, []), ct);

    private Task DnloadAsync(ushort blockNumber, byte[] data, CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        int written = _transport.ControlOut(DfuConstants.DFU_DNLOAD, blockNumber, data);
        if (written != data.Length)
            throw new DfuProtocolException($"DNLOAD #{blockNumber}: передано {written} з {data.Length} байт.");
    }, ct);

    // ---------------------------------------------------------------- state handling

    /// <summary>
    /// Brings the device to dfuIDLE from any recoverable state: dfuERROR is cleared
    /// with CLRSTATUS, dnload/upload-idle states (left over from an interrupted
    /// session) are aborted.
    /// </summary>
    public async Task<DfuStatusInfo> EnsureIdleAsync(CancellationToken ct)
    {
        DfuStatusInfo? status = null;
        Exception? lastError = null;

        for (int attempt = 1; attempt <= 4; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                status = await GetStatusAsync(ct);
                lastError = null;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // A stale STALL from a previous session — CLRSTATUS usually unwedges it.
                lastError = ex;
                _log.Debug($"GETSTATUS не вдався ({ex.Message}); CLRSTATUS і повтор...");
                await TryAsync(() => ClearStatusAsync(ct));
                await Task.Delay(_timings.RetryDelay, ct);
                continue;
            }

            _log.Debug($"Стан DFU: {status}");

            if (status.DfuState == DfuState.DfuIdle && status.IsOk)
                return status;

            if (status.DfuState == DfuState.Error || !status.IsOk)
            {
                _log.Debug("CLRSTATUS → скидання помилки DFU.");
                await TryAsync(() => ClearStatusAsync(ct));
            }
            else
            {
                _log.Debug($"ABORT → вихід зі стану {status.DfuState} у dfuIDLE.");
                await TryAsync(() => AbortAsync(ct));
            }

            await Task.Delay(_timings.RetryDelay, ct);
        }

        throw new DfuProtocolException(
            $"Не вдалося перевести DFU у стан dfuIDLE. Останній стан: {status?.ToString() ?? "невідомо"}.",
            status, lastError);
    }

    /// <summary>
    /// Polls GETSTATUS until the pending DNLOAD has been executed. While the chip is
    /// erasing it may not answer at all, so transfer errors are retried until the
    /// deadline instead of failing immediately.
    /// </summary>
    public async Task<DfuStatusInfo> WaitForIdleAfterDownloadAsync(string operation, TimeSpan timeout, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        Exception? lastError = null;
        DfuStatusInfo? last = null;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            DfuStatusInfo status;
            try
            {
                status = await GetStatusAsync(ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                lastError = ex;
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException($"DFU не відповідає під час '{operation}' ({timeout.TotalSeconds:F0} с). {ex.Message}", ex);

                await Task.Delay(_timings.RetryDelay, ct);
                continue;
            }

            last = status;

            if (!status.IsOk || status.DfuState == DfuState.Error)
            {
                // Leave the device in a clean state for whoever runs next.
                await TryAsync(() => ClearStatusAsync(ct));
                throw new DfuProtocolException($"DFU помилка під час '{operation}': {status}", status);
            }

            switch (status.DfuState)
            {
                case DfuState.DnloadSync:
                case DfuState.DnBusy:
                    if (DateTime.UtcNow > deadline)
                        throw new TimeoutException($"'{operation}' не завершилась за {timeout.TotalSeconds:F0} с. {status}");

                    int delay = Math.Clamp((int)status.PollTimeoutMs, _timings.MinPollDelayMs, _timings.MaxPollDelayMs);
                    await Task.Delay(delay, ct);
                    continue;

                case DfuState.DnloadIdle:
                case DfuState.DfuIdle:
                    return status;

                default:
                    throw new DfuProtocolException(
                        $"Неочікуваний стан DFU {status.DfuState} під час '{operation}'. {lastError?.Message}", last);
            }
        }
    }

    // ---------------------------------------------------------------- DfuSe commands

    public async Task SetAddressAsync(uint address, CancellationToken ct)
    {
        byte[] command =
        [
            DfuConstants.DFUSE_CMD_SET_ADDRESS,
            (byte)address, (byte)(address >> 8), (byte)(address >> 16), (byte)(address >> 24)
        ];

        await DnloadAsync(0, command, ct);
        await WaitForIdleAfterDownloadAsync($"Set Address 0x{address:X8}", _timings.CommandTimeout, ct);
    }

    public async Task MassEraseAsync(CancellationToken ct)
    {
        await DnloadAsync(0, [DfuConstants.DFUSE_CMD_ERASE], ct);
        // The erase actually starts on the first GETSTATUS, so poll immediately.
        await WaitForIdleAfterDownloadAsync("Mass Erase", _timings.MassEraseTimeout, ct);
    }

    public async Task DownloadBlockAsync(ushort blockNumber, byte[] data, CancellationToken ct)
    {
        if (blockNumber < DfuConstants.DfuSeFirstDataBlock)
            throw new ArgumentOutOfRangeException(nameof(blockNumber), "DfuSe data blocks start at 2.");

        await DnloadAsync(blockNumber, data, ct);
        await WaitForIdleAfterDownloadAsync($"Запис блоку #{blockNumber}", _timings.CommandTimeout, ct);
    }

    public Task<byte[]> UploadBlockAsync(ushort blockNumber, int length, CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        byte[] buffer = new byte[length];
        int read = _transport.ControlIn(DfuConstants.DFU_UPLOAD, blockNumber, buffer);
        if (read != length)
            throw new DfuProtocolException($"UPLOAD #{blockNumber}: отримано {read} з {length} байт.");
        return buffer;
    }, ct);

    /// <summary>
    /// DfuSe "leave": point the address pointer at the application, send a zero-length
    /// DNLOAD and trigger manifestation with GETSTATUS. The STM32 then jumps to the
    /// application, so a failing/garbled GETSTATUS here is expected.
    /// </summary>
    public async Task LeaveAsync(uint applicationAddress, CancellationToken ct)
    {
        await EnsureIdleAsync(ct);
        await SetAddressAsync(applicationAddress, ct);
        await DnloadAsync(DfuConstants.DfuSeFirstDataBlock, [], ct);

        try
        {
            DfuStatusInfo status = await GetStatusAsync(ct);
            _log.Debug($"Відповідь на вихід з DFU: {status}");

            if (!status.IsOk)
                throw new DfuProtocolException($"Bootloader відхилив вихід з DFU: {status}", status);
        }
        catch (DfuProtocolException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.Debug($"GETSTATUS після виходу не відповів ({ex.Message}) — очікувано, чип перезапускається.");
        }
    }

    public void ResetDevice() => _transport.ResetDevice();

    private static async Task TryAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { throw; }
        catch { /* best effort recovery step */ }
    }
}
