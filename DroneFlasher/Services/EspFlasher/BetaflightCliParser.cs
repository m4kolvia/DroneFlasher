using System.Text.RegularExpressions;

namespace DroneFlasher.Services.EspFlasher;

/// <summary>Pure parsing helpers for Betaflight CLI output (unit-testable).</summary>
public static class BetaflightCliParser
{
    /// <summary>SERIAL_PORT_FUNCTION_RX_SERIAL bit in the "serial" command function mask.</summary>
    public const int FunctionRxSerial = 64;

    public static bool HasCliPrompt(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        return text.TrimEnd('\r', '\n', ' ', '\t').EndsWith('#');
    }

    /// <summary>Parses "set rx_uart = UART2" style output (newer firmwares).</summary>
    public static string? TryGetRxUartFromSetting(string output)
    {
        Match match = Regex.Match(output ?? string.Empty, @"(?im)^\s*(?:set\s+)?rx_uart\s*=\s*([A-Za-z0-9]+)", RegexOptions.CultureInvariant);

        if (match.Success && !match.Groups[1].Value.Equals("NONE", StringComparison.OrdinalIgnoreCase))
            return match.Groups[1].Value;

        return null;
    }

    /// <summary>Finds the port whose function mask contains RX_SERIAL in "serial" output, e.g. "serial 1 64 115200 57600 0 115200".</summary>
    public static string? TryGetRxUartFromSerialConfig(string output)
    {
        foreach (string line in (output ?? string.Empty).Split(["\r\n", "\n", "\r"], StringSplitOptions.RemoveEmptyEntries))
        {
            Match match = Regex.Match(line, @"^\s*serial\s+(UART\d+|\d+)\s+(\d+)\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            if (match.Success
                && int.TryParse(match.Groups[2].Value, out int mask)
                && (mask & FunctionRxSerial) == FunctionRxSerial)
            {
                return match.Groups[1].Value;
            }
        }

        return null;
    }

    public static string CleanConsoleText(string input) =>
        new((input ?? string.Empty).Where(c => c == '\r' || c == '\n' || c == '\t' || (c >= 32 && c <= 126)).ToArray());
}
