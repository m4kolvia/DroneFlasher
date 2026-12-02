using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using DroneFlasher.Infrastructure;
using DroneFlasher.Infrastructure.Serial;

namespace DroneFlasher.Services.EspFlasher;

public enum ElrsStubWriteOutcome
{
    /// <summary>Firmware written, MD5 confirmed, receiver rebooted.</summary>
    Success,

    /// <summary>The device is not the ELRS in-firmware stub (e.g. a real ROM) — use esptool instead.</summary>
    NotApplicable,

    /// <summary>The stub accepted the session but the write failed part-way.</summary>
    Failed
}

public sealed record ElrsStubWriteResult(ElrsStubWriteOutcome Outcome, string Detail);

/// <summary>
/// Writes firmware to an ExpressLRS ESP32-family receiver that is in its "serialUpdate"
/// state, speaking directly to the esptool-compatible stub built into the ELRS firmware
/// (src/lib/SerialUpdate).
///
/// Why not esptool: that stub rejects FLASH_BEGIN with ESP_BAD_BLOCKSIZE (0xC2) when the
/// block size is above 0x1000, but stock esptool always uses 0x4000 with a stub. ELRS works
/// around it with a patched esptool (--passthrough → FLASH_WRITE_SIZE = 0x800); here the
/// same small blocks are sent natively.
///
/// The stub writes through the Arduino Update (OTA) library, so the flash offset is ignored
/// by the device; integrity is confirmed with SPI_FLASH_MD5 before FLASH_END, and FLASH_END
/// with argument 0 makes the stub commit the image and reboot.
/// </summary>
public sealed class ElrsStubFlasher
{
    public const int BlockSize = 0x800;

    private const byte EspBadBlockSize = 0xC2;
    private const byte EspInvalidCommand = 0xC3;
    private const byte EspCmdNotImplemented = 0xFF;

    private readonly EspRomClient _rom;

    public ElrsStubFlasher(EspRomClient rom) => _rom = rom;

    /// <summary>
    /// True for the ELRS ESP32 stub's SYNC answer: 2 status bytes (ESP32 ROMs send 4).
    /// ESP8266 ROMs also send 2, so the caller must already know the chip is ESP32-family.
    /// </summary>
    public static bool LooksLikeStubSync(EspRomResponse sync) => sync.Data.Length == 2;

    public Task<ElrsStubWriteResult> WriteAsync(string portName, int baudRate, string firmwarePath, uint offset,
        OperationReporter reporter, OperationReporter log, CancellationToken ct = default) =>
        WriteAsync(portName, baudRate, File.ReadAllBytes(firmwarePath), offset, reporter, log, ct);

    public async Task<ElrsStubWriteResult> WriteAsync(string portName, int baudRate, byte[] image, uint offset,
        OperationReporter reporter, OperationReporter log, CancellationToken ct = default)
    {
        using ISerialLink link = await Task.Run(() => _rom.LinkFactory.Open(portName, baudRate), ct);
        var reader = new SlipFrameReader();
        int timeout = _rom.Timings.StubCommandTimeoutMs;

        // 1. Handshake and make sure this really is the ELRS stub ----------------------
        EspRomResponse? sync = await _rom.SyncAsync(link, reader, log, ct);
        if (sync is null)
            return new(ElrsStubWriteOutcome.NotApplicable, "немає відповіді на SYNC");
        if (!LooksLikeStubSync(sync))
            return new(ElrsStubWriteOutcome.NotApplicable, $"це ROM bootloader, а не stub ELRS ({sync.Data.Length} байти статусу)");

        // 2. Begin: compressed (like esptool -z / ELRS) with an uncompressed fallback ------
        byte[] compressed = ZlibCompress(image);
        var mode = new WriteMode(EspRomCommand.FlashDeflBegin, EspRomCommand.FlashDeflData, EspRomCommand.FlashDeflEnd, compressed);
        var (outcome, beginDetail) = await BeginAsync(link, reader, mode, image.Length, offset, timeout, ct);

        if (outcome == BeginOutcome.Unsupported)
        {
            log.Debug($"Stub не підтримує стиснений запис ({beginDetail}) — пишу без стиснення.");
            mode = new WriteMode(EspRomCommand.FlashBegin, EspRomCommand.FlashData, EspRomCommand.FlashEnd, image);
            (outcome, beginDetail) = await BeginAsync(link, reader, mode, image.Length, offset, timeout, ct);
        }

        switch (outcome)
        {
            case BeginOutcome.NoResponse:
                return new(ElrsStubWriteOutcome.NotApplicable, "stub не відповів на FLASH_BEGIN");
            case BeginOutcome.Unsupported:
                return new(ElrsStubWriteOutcome.NotApplicable, $"stub не підтримує FLASH_BEGIN ({beginDetail})");
            case BeginOutcome.Rejected:
                return new(ElrsStubWriteOutcome.Failed, $"FLASH_BEGIN відхилено: {beginDetail}");
        }

        byte[] payloadData = mode.Payload;
        int blocks = BlockCount(payloadData.Length);
        log.Info(ReferenceEquals(payloadData, image)
            ? $"Запис через stub ELRS: {image.Length / 1024} КБ..."
            : $"Запис через stub ELRS: {image.Length / 1024} КБ (стиснено до {payloadData.Length / 1024} КБ)...");

        // 3. Data blocks -------------------------------------------------------------
        // No retries: the stub does not track sequence numbers, so a resent block whose
        // first copy was actually written would corrupt the image.
        int lastPercent = -1;
        for (int seq = 0; seq < blocks; seq++)
        {
            ct.ThrowIfCancellationRequested();

            int start = seq * BlockSize;
            int length = Math.Min(BlockSize, payloadData.Length - start);
            byte[] payload = new byte[16 + length];
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0), (uint)length);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), (uint)seq);
            Buffer.BlockCopy(payloadData, start, payload, 16, length);

            EspRomResponse? resp = await CommandAsync(link, reader, mode.DataOp, payload,
                Checksum(payloadData.AsSpan(start, length)), timeout, ct);
            if (resp is null)
                return new(ElrsStubWriteOutcome.Failed, $"stub не відповів на блок {seq + 1}/{blocks}");
            if (resp.StubErrorCode != 0)
                return new(ElrsStubWriteOutcome.Failed, $"блок {seq + 1}/{blocks} відхилено: {Describe(resp.StubErrorCode)}");

            int percent = (seq + 1) * 100 / blocks;
            if (percent != lastPercent)
            {
                reporter.Status($"Запис прошивки ELRS: {percent}% (не вимикайте живлення!)");
                lastPercent = percent;
            }
        }

        // 4. Verify MD5 before committing ---------------------------------------------
        byte[] expected;
        using (var md5 = MD5.Create())
            expected = md5.ComputeHash(image);

        EspRomResponse? md5Resp = await CommandAsync(link, reader, EspRomCommand.FlashMd5,
            Words(offset, (uint)image.Length, 0, 0), 0, timeout, ct);
        if (md5Resp is null || md5Resp.StubErrorCode != 0 || md5Resp.Data.Length < 18)
            return new(ElrsStubWriteOutcome.Failed, "stub не повернув MD5 записаних даних");

        byte[] actual = md5Resp.Data.AsSpan(0, 16).ToArray();
        if (!actual.AsSpan().SequenceEqual(expected))
            return new(ElrsStubWriteOutcome.Failed,
                $"MD5 не збігся (очікувано {EspSlip.ToHex(expected)}, отримано {EspSlip.ToHex(actual)}). Прошивку не застосовано.");

        log.Success("Хеш записаних даних підтверджено (MD5).");

        // 5. END(0) -> commit the OTA image and reboot --------------------------------
        EspRomResponse? endResp = await CommandAsync(link, reader, mode.EndOp, Words(0), 0, timeout, ct);
        if (endResp is null)
            return new(ElrsStubWriteOutcome.Failed, "stub не підтвердив FLASH_END");
        if (endResp.StubErrorCode != 0)
            return new(ElrsStubWriteOutcome.Failed, $"FLASH_END відхилено: {Describe(endResp.StubErrorCode)}");

        return new(ElrsStubWriteOutcome.Success, "запис завершено, приймач перезавантажується");
    }

    private sealed record WriteMode(byte BeginOp, byte DataOp, byte EndOp, byte[] Payload);

    private enum BeginOutcome { Ok, NoResponse, Unsupported, Rejected }

    /// <summary>
    /// BEGIN words: [uncompressed size, block count, block size, offset]. For the deflated
    /// variant the block count refers to the compressed stream, exactly as esptool sends it.
    /// </summary>
    private static async Task<(BeginOutcome, string)> BeginAsync(ISerialLink link, SlipFrameReader reader, WriteMode mode,
        int imageSize, uint offset, int timeout, CancellationToken ct)
    {
        byte[] begin = Words((uint)imageSize, (uint)BlockCount(mode.Payload.Length), BlockSize, offset);
        EspRomResponse? resp = await CommandAsync(link, reader, mode.BeginOp, begin, 0, timeout, ct);
        if (resp is null)
            return (BeginOutcome.NoResponse, "немає відповіді");

        byte err = resp.StubErrorCode;
        if (err is EspCmdNotImplemented or EspInvalidCommand)
            return (BeginOutcome.Unsupported, $"0x{err:X2}");
        return err == 0 ? (BeginOutcome.Ok, "") : (BeginOutcome.Rejected, Describe(err));
    }

    private static int BlockCount(int length) => (length + BlockSize - 1) / BlockSize;

    /// <summary>zlib stream (RFC 1950): what the stub's tinfl expects with TINFL_FLAG_PARSE_ZLIB_HEADER.</summary>
    public static byte[] ZlibCompress(byte[] data)
    {
        using var output = new MemoryStream();
        output.WriteByte(0x78);
        output.WriteByte(0xDA);
        using (var deflate = new System.IO.Compression.DeflateStream(output, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(data, 0, data.Length);

        uint a = 1, b = 0;
        foreach (byte x in data)
        {
            a = (a + x) % 65521;
            b = (b + a) % 65521;
        }
        uint adler = (b << 16) | a;
        output.WriteByte((byte)(adler >> 24));
        output.WriteByte((byte)(adler >> 16));
        output.WriteByte((byte)(adler >> 8));
        output.WriteByte((byte)adler);
        return output.ToArray();
    }

    private static async Task<EspRomResponse?> CommandAsync(ISerialLink link, SlipFrameReader reader, byte opcode,
        byte[] data, uint checksum, int timeoutMs, CancellationToken ct)
    {
        link.Write(EspSlip.BuildCommand(opcode, data, checksum));
        var (response, _) = await EspRomClient.WaitForResponseAsync(link, reader, opcode, timeoutMs, ct);
        return response;
    }

    /// <summary>esptool checksum: XOR of the data bytes, seeded with 0xEF.</summary>
    public static uint Checksum(ReadOnlySpan<byte> data)
    {
        byte c = 0xEF;
        foreach (byte b in data) c ^= b;
        return c;
    }

    private static byte[] Words(params uint[] words)
    {
        byte[] data = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i * 4), words[i]);
        return data;
    }

    private static string Describe(byte code) => code switch
    {
        0x63 => "0x63 (невірний MD5)",
        0xC0 => "0xC0 (невірна довжина даних)",
        0xC1 => "0xC1 (невірна контрольна сума / помилка перевірки образу)",
        EspBadBlockSize => "0xC2 (завеликий блок)",
        EspInvalidCommand => "0xC3 (невірна команда / помилка оновлення)",
        0xC6 => "0xC6 (stub не в режимі запису)",
        0xC7 => "0xC7 (помилка розпакування)",
        0xC8 => "0xC8 (недостатньо даних)",
        0xC9 => "0xC9 (забагато даних / образ не вміщується)",
        _ => $"0x{code:X2}"
    };
}
