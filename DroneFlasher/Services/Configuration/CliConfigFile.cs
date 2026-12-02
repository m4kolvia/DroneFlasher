using System.Text.RegularExpressions;

namespace DroneFlasher.Services.Configuration;

public enum CliConfigKind
{
    Unknown,
    Diff,
    Dump
}

/// <summary>Firmware identity, from a backup header or from the FC's "version" output.</summary>
public sealed record FirmwareIdentity(string? Firmware, string? Mcu, string? Version, string? BoardName)
{
    /// <summary>"4.5.1" → "4.5": settings are compatible within a minor series only.</summary>
    public string? MinorVersion => Version is null ? null : string.Join('.', Version.Split('.').Take(2));
}

/// <summary>Metadata parsed from a Betaflight/INAV CLI backup ("diff all" / "dump all").</summary>
public sealed record CliConfigFile(CliConfigKind Kind, FirmwareIdentity Identity, bool ResetsToDefaults)
{
    // "# Betaflight / STM32F7X2 (S7X2) 4.5.1 Oct 12 2024 / 06:37:22 (...) MSP API: 1.46"
    private static readonly Regex VersionLine = new(
        @"#\s*(?<fw>Betaflight|INAV|Emuflight)\s*/\s*(?<mcu>\S+)\s*(?:\([^)]*\))?\s*(?<ver>\d+\.\d+(?:\.\d+)?)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // "# board: manufacturer_id: SPBE, board_name: SPEEDYBEEF7V3" or "board_name SPEEDYBEEF7V3"
    private static readonly Regex BoardName = new(
        @"board_name[:\s]+(?<name>[A-Za-z0-9_\-]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static CliConfigFile Parse(IEnumerable<string> lines)
    {
        var list = lines.Select(l => l.Trim()).ToList();

        CliConfigKind kind = CliConfigKind.Unknown;
        foreach (string line in list)
        {
            string body = line.TrimStart('#').Trim();
            if (body.StartsWith("diff", StringComparison.OrdinalIgnoreCase)) { kind = CliConfigKind.Diff; break; }
            if (body.StartsWith("dump", StringComparison.OrdinalIgnoreCase)) { kind = CliConfigKind.Dump; break; }
        }

        bool resets = list.Any(l => l.StartsWith("defaults", StringComparison.OrdinalIgnoreCase));
        if (kind == CliConfigKind.Unknown && resets)
            kind = CliConfigKind.Diff; // "defaults nosave" is the signature of a diff

        return new CliConfigFile(kind, ParseIdentity(string.Join('\n', list)), resets);
    }

    public static FirmwareIdentity ParseIdentity(string text)
    {
        Match v = VersionLine.Match(text ?? string.Empty);
        Match b = BoardName.Match(text ?? string.Empty);

        return new FirmwareIdentity(
            v.Success ? v.Groups["fw"].Value : null,
            v.Success ? v.Groups["mcu"].Value : null,
            v.Success ? v.Groups["ver"].Value : null,
            b.Success ? b.Groups["name"].Value : null);
    }

    /// <summary>Human-readable mismatches between a backup and the connected FC (empty = compatible or unknown).</summary>
    public static List<string> FindMismatches(FirmwareIdentity file, FirmwareIdentity fc)
    {
        var issues = new List<string>();

        if (Differs(file.Firmware, fc.Firmware))
            issues.Add($"прошивка: у файлі {file.Firmware}, на платі {fc.Firmware}");
        if (Differs(file.MinorVersion, fc.MinorVersion))
            issues.Add($"версія: у файлі {file.Version}, на платі {fc.Version}");
        if (Differs(file.Mcu, fc.Mcu))
            issues.Add($"MCU: у файлі {file.Mcu}, на платі {fc.Mcu}");
        if (Differs(file.BoardName, fc.BoardName))
            issues.Add($"плата: у файлі {file.BoardName}, на платі {fc.BoardName}");

        return issues;
    }

    private static bool Differs(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && !a.Equals(b, StringComparison.OrdinalIgnoreCase);
}
