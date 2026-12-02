using System.Buffers.Binary;

namespace DroneFlasher.Services.EspFlasher;

/// <summary>ESP serial ROM loader opcodes (same as esptool).</summary>
public static class EspRomCommand
{
    public const byte FlashBegin = 0x02;
    public const byte FlashData = 0x03;
    public const byte FlashEnd = 0x04;
    public const byte Sync = 0x08;
    public const byte ReadReg = 0x0A;
    public const byte FlashDeflBegin = 0x10;
    public const byte FlashDeflData = 0x11;
    public const byte FlashDeflEnd = 0x12;
    public const byte FlashMd5 = 0x13;
}

public sealed record EspRomResponse(byte Opcode, uint Value, byte[] Data)
{
    /// <summary>
    /// For commands without payload (SYNC, READ_REG) the data is just the status
    /// bytes (2 on ESP8266, 4 on ESP32 ROMs); the first one is 0 on success.
    /// </summary>
    public bool IsSuccess => Data.Length == 0 || Data[0] == 0;

    /// <summary>
    /// Flasher stubs (esptool's and the one built into ELRS ESP32 firmware) end every
    /// response with 2 status bytes: [error flag, error code], after any payload.
    /// </summary>
    public byte StubErrorCode => Data.Length >= 2 && Data[^2] != 0 ? Data[^1] : (byte)0;
}

/// <summary>SLIP framing and packet encoding for the ESP ROM loader protocol.</summary>
public static class EspSlip
{
    public const byte End = 0xC0;
    public const byte Esc = 0xDB;
    public const byte EscEnd = 0xDC;
    public const byte EscEsc = 0xDD;

    public static byte[] Encode(ReadOnlySpan<byte> payload)
    {
        var output = new List<byte>(payload.Length + 8) { End };
        foreach (byte b in payload)
        {
            switch (b)
            {
                case End: output.Add(Esc); output.Add(EscEnd); break;
                case Esc: output.Add(Esc); output.Add(EscEsc); break;
                default: output.Add(b); break;
            }
        }
        output.Add(End);
        return output.ToArray();
    }

    /// <summary>Builds a SLIP-framed command: dir=0x00, op, size(LE16), checksum(LE32), data.</summary>
    public static byte[] BuildCommand(byte opcode, ReadOnlySpan<byte> data, uint checksum = 0)
    {
        byte[] packet = new byte[8 + data.Length];
        packet[0] = 0x00;
        packet[1] = opcode;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), (ushort)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), checksum);
        data.CopyTo(packet.AsSpan(8));
        return Encode(packet);
    }

    public static byte[] BuildSync()
    {
        byte[] data = new byte[36];
        data[0] = 0x07; data[1] = 0x07; data[2] = 0x12; data[3] = 0x20;
        Array.Fill(data, (byte)0x55, 4, 32);
        return BuildCommand(EspRomCommand.Sync, data);
    }

    public static byte[] BuildReadReg(uint address)
    {
        byte[] data = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(data, address);
        return BuildCommand(EspRomCommand.ReadReg, data);
    }

    /// <summary>Parses a de-SLIPed frame; returns null for anything that is not a well-formed response.</summary>
    public static EspRomResponse? TryParseResponse(ReadOnlySpan<byte> frame)
    {
        // Strict form first: [0x01, op, size16, value32, data...].
        EspRomResponse? strict = TryParseAt(frame, 0, allowShortData: true);
        if (strict is not null)
            return strict;

        // Tolerant form: stray bytes that reached the frame before the header (CRSF/
        // Betaflight noise without a separating 0xC0) — look for the response header inside.
        for (int i = 1; i + 8 <= frame.Length; i++)
        {
            EspRomResponse? shifted = TryParseAt(frame, i, allowShortData: false);
            if (shifted is not null)
                return shifted;
        }

        return null;
    }

    private static EspRomResponse? TryParseAt(ReadOnlySpan<byte> frame, int start, bool allowShortData)
    {
        ReadOnlySpan<byte> f = frame[start..];
        if (f.Length < 8 || f[0] != 0x01 || !IsKnownOpcode(f[1]))
            return null;

        int size = BinaryPrimitives.ReadUInt16LittleEndian(f[2..]);
        if (size > 1024)
            return null;

        int available = f.Length - 8;
        if (available < size)
        {
            // The flasher stub built into ELRS ESP32 receiver firmware answers SYNC with
            // size=4 but only 2 status bytes ("01 08 04 00 00000000 00 00"). esptool ignores
            // the size field and uses the bytes it actually got, so do the same — but only
            // for a SLIP-delimited frame with at least the status bytes present.
            if (!allowShortData || available < 2)
                return null;
            size = available;
        }

        uint value = BinaryPrimitives.ReadUInt32LittleEndian(f[4..]);
        return new EspRomResponse(f[1], value, f.Slice(8, size).ToArray());
    }

    // ESP loader opcodes are 0x02..0x14 (ROM) and 0xD0..0xD5 (stub extensions).
    private static bool IsKnownOpcode(byte op) => (op >= 0x02 && op <= 0x14) || (op >= 0xD0 && op <= 0xD5);

    /// <summary>Short hex dump for diagnostics.</summary>
    public static string ToHex(ReadOnlySpan<byte> bytes, int max = 40)
    {
        var sb = new System.Text.StringBuilder();
        int n = Math.Min(bytes.Length, max);
        for (int i = 0; i < n; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(bytes[i].ToString("X2"));
        }
        if (bytes.Length > max) sb.Append($" …(+{bytes.Length - max})");
        return sb.ToString();
    }
}

/// <summary>
/// Incremental SLIP decoder. Bytes outside frames (text the receiver printed before
/// rebooting, Betaflight noise) produce junk frames that simply fail to parse.
/// </summary>
public sealed class SlipFrameReader
{
    private readonly List<byte> _current = new();
    private bool _inFrame;
    private bool _escape;

    public IEnumerable<byte[]> Feed(ReadOnlyMemory<byte> bytes)
    {
        var frames = new List<byte[]>();

        foreach (byte b in bytes.Span)
        {
            if (b == EspSlip.End)
            {
                if (_inFrame && _current.Count > 0)
                    frames.Add(_current.ToArray());

                _current.Clear();
                _inFrame = true; // an END both terminates and (re)starts a frame
                _escape = false;
                continue;
            }

            if (!_inFrame)
                continue;

            if (_escape)
            {
                _current.Add(b switch { EspSlip.EscEnd => EspSlip.End, EspSlip.EscEsc => EspSlip.Esc, _ => b });
                _escape = false;
            }
            else if (b == EspSlip.Esc)
            {
                _escape = true;
            }
            else
            {
                _current.Add(b);
            }
        }

        return frames;
    }
}
