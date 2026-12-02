using System.Text.RegularExpressions;

namespace DroneFlasher.Services.EspFlasher;

public enum EspChipFamily
{
    Unknown,
    Esp8266, // includes ESP8285 (same die with in-package flash)
    Esp32,
    Esp32S2,
    Esp32S3,
    Esp32C3
}

public static class EspChip
{
    /// <summary>esptool CHIP_DETECT_MAGIC_REG_ADDR.</summary>
    public const uint ChipDetectMagicRegister = 0x40001000;

    private static readonly Dictionary<uint, EspChipFamily> MagicValues = new()
    {
        [0xFFF0C101] = EspChipFamily.Esp8266,
        [0x00F01D83] = EspChipFamily.Esp32,
        [0x000007C6] = EspChipFamily.Esp32S2,
        [0x00000009] = EspChipFamily.Esp32S3,
        [0x6921506F] = EspChipFamily.Esp32C3,
        [0x1B31506F] = EspChipFamily.Esp32C3,
        [0x4881606F] = EspChipFamily.Esp32C3,
        [0x4361606F] = EspChipFamily.Esp32C3,
    };

    public static EspChipFamily FromMagic(uint magic) =>
        MagicValues.TryGetValue(magic, out var family) ? family : EspChipFamily.Unknown;

    /// <summary>Normalises esptool names ("ESP8266", "ESP8285", "ESP32-S3", "ESP32-D0WD-V3"...).</summary>
    public static EspChipFamily FromName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return EspChipFamily.Unknown;

        string compact = Regex.Replace(name.ToUpperInvariant(), "[^A-Z0-9]", string.Empty);

        if (compact.Contains("ESP8266") || compact.Contains("ESP8285")) return EspChipFamily.Esp8266;
        if (compact.Contains("ESP32S2")) return EspChipFamily.Esp32S2;
        if (compact.Contains("ESP32S3")) return EspChipFamily.Esp32S3;
        if (compact.Contains("ESP32C3")) return EspChipFamily.Esp32C3;
        if (compact.Contains("ESP32")) return EspChipFamily.Esp32;
        return EspChipFamily.Unknown;
    }

    /// <summary>Value for esptool's --chip argument.</summary>
    public static string ToEsptoolName(this EspChipFamily family) => family switch
    {
        EspChipFamily.Esp8266 => "esp8266",
        EspChipFamily.Esp32 => "esp32",
        EspChipFamily.Esp32S2 => "esp32s2",
        EspChipFamily.Esp32S3 => "esp32s3",
        EspChipFamily.Esp32C3 => "esp32c3",
        _ => "auto"
    };

    public static string ToDisplayName(this EspChipFamily family) => family switch
    {
        EspChipFamily.Esp8266 => "ESP8266/ESP8285",
        EspChipFamily.Esp32 => "ESP32",
        EspChipFamily.Esp32S2 => "ESP32-S2",
        EspChipFamily.Esp32S3 => "ESP32-S3",
        EspChipFamily.Esp32C3 => "ESP32-C3",
        _ => "невідомий"
    };
}
