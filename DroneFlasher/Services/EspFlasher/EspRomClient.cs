using System.Diagnostics;
using DroneFlasher.Infrastructure;
using DroneFlasher.Infrastructure.Serial;

namespace DroneFlasher.Services.EspFlasher;

/// <param name="Synced">SYNC answered (even if READ_REG did not) — the ELRS stub may still accept a write.</param>
/// <param name="ForeignBytes">Bytes that were not ESP SLIP frames (e.g. CRSF telemetry from a receiver still running normally).</param>
public sealed record EspRomProbeResult(bool Connected, EspChipFamily Chip, uint? MagicValue, string Detail, bool Synced = false, int ForeignBytes = 0);

public sealed record EspRomTimings
{
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(6);
    public int ResponseWindowMs { get; init; } = 150;
    public int DrainQuietMs { get; init; } = 120;
    public int RetryDelayMs { get; init; } = 50;

    /// <summary>How long a flasher-stub command (FLASH_DATA, FLASH_END, MD5) may take to answer.</summary>
    public int StubCommandTimeoutMs { get; init; } = 5000;

    public static EspRomTimings Default { get; } = new();
    public static EspRomTimings Fast { get; } = new()
    {
        ConnectTimeout = TimeSpan.FromMilliseconds(300),
        ResponseWindowMs = 20,
        DrainQuietMs = 5,
        RetryDelayMs = 1,
        StubCommandTimeoutMs = 50
    };
}

/// <summary>
/// Minimal ESP ROM-loader client used to establish and verify the link through
/// Betaflight passthrough *before* esptool runs.
///
/// Why: stock esptool (v4.x) aborts its connect loop with UnsupportedCommandError
/// as soon as the ROM answers a garbled SYNC with an "invalid command" response,
/// which is exactly what happens on a freshly rebooted ELRS receiver behind
/// passthrough. Here such responses are ignored and SYNC is retried; once the ROM
/// has locked its baud rate esptool is started with --before no_reset_no_sync.
/// </summary>
public sealed class EspRomClient
{
    private readonly ISerialLinkFactory _linkFactory;
    private readonly EspRomTimings _timings;

    internal ISerialLinkFactory LinkFactory => _linkFactory;
    internal EspRomTimings Timings => _timings;

    public EspRomClient(ISerialLinkFactory linkFactory, EspRomTimings? timings = null)
    {
        _linkFactory = linkFactory;
        _timings = timings ?? EspRomTimings.Default;
    }

    public async Task<EspRomProbeResult> ConnectAndDetectAsync(string portName, int baudRate, OperationReporter? log = null, CancellationToken ct = default)
    {
        log ??= OperationReporter.Null;

        using ISerialLink link = await Task.Run(() => _linkFactory.Open(portName, baudRate), ct);
        var reader = new SlipFrameReader();

        var stats = new ReceiveStats();
        bool synced = await SyncAsync(link, reader, log, ct, stats) is not null;

        // Some loaders (e.g. an esptool stub left running by an earlier attempt) don't
        // answer SYNC but do answer READ_REG, so always try to detect the chip.
        EspRomResponse? magic = await RoundTripAsync(link, reader, EspSlip.BuildReadReg(EspChip.ChipDetectMagicRegister), EspRomCommand.ReadReg, attempts: 3, ct);
        Drain(link, reader);

        if (magic is null || !magic.IsSuccess)
        {
            string detail = synced
                ? "ROM відповів на SYNC, але не на READ_REG."
                : "Немає відповіді від ROM bootloader ESP (SYNC/READ_REG).";
            return new EspRomProbeResult(false, EspChipFamily.Unknown, null, detail, synced, stats.ForeignBytes);
        }

        EspChipFamily chip = EspChip.FromMagic(magic.Value);
        return new EspRomProbeResult(true, chip, magic.Value,
            $"{(synced ? "SYNC OK" : "SYNC без відповіді, READ_REG OK")}, magic=0x{magic.Value:X8} → {chip.ToDisplayName()}", synced, stats.ForeignBytes);
    }

    /// <summary>Raw traffic seen while waiting for ESP responses.</summary>
    internal sealed class ReceiveStats
    {
        public int RawBytes;
        public int CrsfSyncBytes; // 0xC8 = CRSF frame start: the receiver still runs its normal firmware

        /// <summary>Non-ESP bytes when the traffic looks like CRSF, otherwise 0.</summary>
        public int ForeignBytes => CrsfSyncBytes > 0 ? RawBytes : 0;
    }

    internal async Task<EspRomResponse?> SyncAsync(ISerialLink link, SlipFrameReader reader, OperationReporter log, CancellationToken ct, ReceiveStats? stats = null)
    {
        byte[] sync = EspSlip.BuildSync();
        var sw = Stopwatch.StartNew();
        int attempts = 0;
        int ignored = 0;
        var samples = new List<string>();

        link.DiscardInput();

        while (sw.Elapsed < _timings.ConnectTimeout)
        {
            ct.ThrowIfCancellationRequested();
            attempts++;

            link.Write(sync);
            var (response, junk) = await WaitForResponseAsync(link, reader, EspRomCommand.Sync, _timings.ResponseWindowMs, ct, samples, stats);
            ignored += junk;

            if (response is not null)
            {
                // The ROM answers one SYNC with several replies — swallow them all.
                Drain(link, reader);
                log.Debug($"ESP ROM SYNC успішний (спроба {attempts}, {sw.ElapsedMilliseconds} мс, проігноровано {ignored} сторонніх кадрів).");
                return response;
            }

            await Task.Delay(_timings.RetryDelayMs, ct);
        }

        log.Debug($"ESP ROM не відповів на SYNC за {attempts} спроб ({ignored} сторонніх кадрів).");
        if (stats is { CrsfSyncBytes: > 0 })
            log.Debug($"Отримано {stats.RawBytes} байт не-ESP даних (схоже на CRSF) — приймач ще працює у звичайному режимі, не в bootloader.");
        if (samples.Count > 0)
        {
            log.Debug("Приклади отриманих кадрів (hex) — надішліть їх розробнику:");
            foreach (string s in samples)
                log.Debug("  " + s);
        }
        return null;
    }

    private async Task<EspRomResponse?> RoundTripAsync(ISerialLink link, SlipFrameReader reader, byte[] command, byte opcode, int attempts, CancellationToken ct)
    {
        for (int i = 0; i < attempts; i++)
        {
            link.Write(command);
            var (response, _) = await WaitForResponseAsync(link, reader, opcode, _timings.ResponseWindowMs * 2, ct);
            if (response is not null) return response;
        }
        return null;
    }

    /// <summary>Reads frames until one is a response for <paramref name="opcode"/>; everything else is counted and ignored.</summary>
    internal static Task<(EspRomResponse? Response, int Ignored)> WaitForResponseAsync(ISerialLink link, SlipFrameReader reader, byte opcode, int windowMs, CancellationToken ct, List<string>? samples = null, ReceiveStats? stats = null) =>
        Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            byte[] buffer = new byte[4096];
            int ignored = 0;

            while (sw.ElapsedMilliseconds < windowMs)
            {
                ct.ThrowIfCancellationRequested();
                int remaining = Math.Max(1, windowMs - (int)sw.ElapsedMilliseconds);
                int read = link.Read(buffer, Math.Min(remaining, 50));
                if (read <= 0) continue;

                if (stats is not null)
                {
                    stats.RawBytes += read;
                    for (int i = 0; i < read; i++)
                        if (buffer[i] == 0xC8) stats.CrsfSyncBytes++;
                }

                foreach (byte[] frame in reader.Feed(buffer.AsMemory(0, read)))
                {
                    EspRomResponse? response = EspSlip.TryParseResponse(frame);
                    if (response is not null && response.Opcode == opcode)
                        return (response, ignored);
                    ignored++;
                    if (samples is not null && samples.Count < 8)
                        samples.Add($"[{frame.Length} B] {EspSlip.ToHex(frame)}");
                }
            }

            return ((EspRomResponse?)null, ignored);
        }, ct);

    internal void Drain(ISerialLink link, SlipFrameReader reader)
    {
        byte[] buffer = new byte[4096];
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 1000 && link.Read(buffer, _timings.DrainQuietMs) > 0)
        {
            // discard
        }
        reader.Feed(new[] { EspSlip.End }); // reset partial frame state
        link.DiscardInput();
    }
}
