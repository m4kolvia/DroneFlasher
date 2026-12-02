using System.IO;

namespace DroneFlasher.Services.EspFlasher;

/// <summary>Fast, esptool-independent sanity checks of an ELRS .bin before touching hardware.</summary>
public static class EspFirmwareImage
{
    public const byte EspImageMagic = 0xE9;
    public const int Esp32PartitionTableOffset = 0x8000;
    public const uint Esp32AppOffset = 0x10000;

    public sealed record Inspection(bool IsValid, string? Error, bool IsMergedEsp32Image, long Length);

    public static Inspection Inspect(string path)
    {
        if (!File.Exists(path))
            return new Inspection(false, "BIN-файл прошивки не знайдено.", false, 0);

        using var stream = File.OpenRead(path);
        long length = stream.Length;
        if (length < 64)
            return new Inspection(false, "BIN-файл порожній або занадто малий.", false, length);

        Span<byte> header = stackalloc byte[2];
        stream.ReadExactly(header);

        if (header[0] == 0x1F && header[1] == 0x8B)
            return new Inspection(false, "Файл стиснутий gzip (.bin.gz). Розпакуйте його у .bin перед прошиванням.", false, length);

        if (header[0] != EspImageMagic)
            return new Inspection(false, $"Це не образ прошивки ESP (перший байт 0x{header[0]:X2}, очікувалось 0x{EspImageMagic:X2}).", false, length);

        bool merged = false;
        if (length > Esp32PartitionTableOffset + 2)
        {
            stream.Position = Esp32PartitionTableOffset;
            Span<byte> partitionMagic = stackalloc byte[2];
            stream.ReadExactly(partitionMagic);
            merged = partitionMagic[0] == 0xAA && partitionMagic[1] == 0x50;
        }

        return new Inspection(true, null, merged, length);
    }

    /// <summary>
    /// ESP8266/8285: ELRS images are complete images flashed at 0x0.
    /// ESP32 family: a merged image (bootloader+partitions+app) goes to 0x0,
    /// an application-only image goes to 0x10000.
    /// </summary>
    public static uint GetFlashOffset(EspChipFamily chip, bool isMergedImage) => chip switch
    {
        EspChipFamily.Esp8266 => 0x0,
        EspChipFamily.Unknown => 0x0,
        _ => isMergedImage ? 0x0u : Esp32AppOffset
    };
}
