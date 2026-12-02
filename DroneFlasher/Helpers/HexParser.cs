using System.Globalization;
using System.IO;

namespace DroneFlasher.Helpers;

public class HexMemoryBlock
{
    public uint Address { get; set; }
    public byte[] Data { get; set; } = [];
}

public class HexFormatException : FormatException
{
    public int LineNumber { get; }

    public HexFormatException(int lineNumber, string message)
        : base($"Intel HEX, рядок {lineNumber}: {message}")
    {
        LineNumber = lineNumber;
    }
}

/// <summary>
/// Intel HEX parser producing contiguous memory segments sorted by address.
/// Records are checksum-validated so a truncated/corrupted file is rejected
/// before anything is erased.
/// </summary>
public static class HexParser
{
    private const int RecordData = 0x00;
    private const int RecordEof = 0x01;
    private const int RecordExtendedSegmentAddress = 0x02;
    private const int RecordStartSegmentAddress = 0x03;
    private const int RecordExtendedLinearAddress = 0x04;
    private const int RecordStartLinearAddress = 0x05;

    public static async Task<List<HexMemoryBlock>> ParseAsync(string hexFilePath, CancellationToken ct = default)
    {
        using var reader = new StreamReader(hexFilePath);
        var lines = new List<string>();
        string? line;
        while ((line = await reader.ReadLineAsync(ct)) != null)
            lines.Add(line);

        return Parse(lines, ct);
    }

    public static List<HexMemoryBlock> Parse(IEnumerable<string> lines, CancellationToken ct = default)
    {
        // Address -> byte. Firmware images are at most a few MB, so this is fine
        // and gives us overlap handling and sorting for free.
        var memory = new SortedDictionary<uint, byte>();
        uint baseAddress = 0;
        int lineNumber = 0;

        foreach (string rawLine in lines)
        {
            ct.ThrowIfCancellationRequested();
            lineNumber++;

            string text = rawLine.Trim();
            if (text.Length == 0 || text[0] != ':')
                continue;

            byte[] record = DecodeRecord(text, lineNumber);
            int byteCount = record[0];
            uint offset = (uint)((record[1] << 8) | record[2]);
            int type = record[3];
            ReadOnlySpan<byte> data = record.AsSpan(4, byteCount);

            switch (type)
            {
                case RecordData:
                    for (int i = 0; i < byteCount; i++)
                        memory[baseAddress + offset + (uint)i] = data[i];
                    break;

                case RecordEof:
                    return BuildBlocks(memory);

                case RecordExtendedSegmentAddress:
                    RequireLength(byteCount, 2, lineNumber);
                    baseAddress = (uint)((data[0] << 8) | data[1]) << 4;
                    break;

                case RecordExtendedLinearAddress:
                    RequireLength(byteCount, 2, lineNumber);
                    baseAddress = (uint)((data[0] << 8) | data[1]) << 16;
                    break;

                case RecordStartSegmentAddress:
                case RecordStartLinearAddress:
                    break; // entry point — not needed for flashing

                default:
                    throw new HexFormatException(lineNumber, $"невідомий тип запису 0x{type:X2}.");
            }
        }

        return BuildBlocks(memory);
    }

    private static byte[] DecodeRecord(string text, int lineNumber)
    {
        if (text.Length < 11 || (text.Length - 1) % 2 != 0)
            throw new HexFormatException(lineNumber, "некоректна довжина запису.");

        var bytes = new byte[(text.Length - 1) / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            if (!byte.TryParse(text.AsSpan(1 + i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
                throw new HexFormatException(lineNumber, "недопустимі символи.");
        }

        int byteCount = bytes[0];
        if (bytes.Length != byteCount + 5)
            throw new HexFormatException(lineNumber, $"оголошено {byteCount} байт даних, фактично {bytes.Length - 5}.");

        byte sum = 0;
        foreach (byte b in bytes) sum += b;
        if (sum != 0)
            throw new HexFormatException(lineNumber, "невірна контрольна сума — файл пошкоджено.");

        return bytes;
    }

    private static void RequireLength(int actual, int expected, int lineNumber)
    {
        if (actual != expected)
            throw new HexFormatException(lineNumber, $"очікувалось {expected} байт даних.");
    }

    private static List<HexMemoryBlock> BuildBlocks(SortedDictionary<uint, byte> memory)
    {
        var blocks = new List<HexMemoryBlock>();
        uint start = 0;
        var current = new List<byte>();

        foreach (var (address, value) in memory)
        {
            if (current.Count > 0 && address != start + (uint)current.Count)
            {
                blocks.Add(new HexMemoryBlock { Address = start, Data = current.ToArray() });
                current.Clear();
            }

            if (current.Count == 0)
                start = address;

            current.Add(value);
        }

        if (current.Count > 0)
            blocks.Add(new HexMemoryBlock { Address = start, Data = current.ToArray() });

        return blocks;
    }
}
