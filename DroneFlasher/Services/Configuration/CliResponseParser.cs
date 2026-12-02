using static System.StringComparison;

namespace DroneFlasher.Services.Configuration;

public static class CliResponseParser
{
    public static bool ContainsError(string response)
    {
        if (string.IsNullOrWhiteSpace(response)) return false;

        return response.Contains("error", OrdinalIgnoreCase)
            || response.Contains("###", OrdinalIgnoreCase)
            || response.Contains("unknown", OrdinalIgnoreCase)
            || response.Contains("invalid", OrdinalIgnoreCase)
            || response.Contains("failed", OrdinalIgnoreCase)
            || response.Contains("parse error", OrdinalIgnoreCase);
    }

    /// <summary>
    /// Same as <see cref="ContainsError(string)"/> but ignores the CLI's echo of the command
    /// itself, so e.g. "set name = UNKNOWN" or "set osd_..._error..." are not false positives.
    /// </summary>
    public static bool ContainsError(string response, string originalCommand)
    {
        if (string.IsNullOrWhiteSpace(response)) return false;

        var withoutEcho = response
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Select(l => l.StartsWith('#') ? l.TrimStart('#').Trim() : l) // prompt may precede the echo
            .Where(l => !l.Equals(originalCommand.Trim(), OrdinalIgnoreCase));

        return ContainsError(string.Join('\n', withoutEcho));
    }

    /// <summary>Betaflight prints the "# " prompt after every processed line.</summary>
    public static bool EndsWithPrompt(string response)
    {
        if (string.IsNullOrEmpty(response)) return false;
        return response.TrimEnd(' ', '\t', '\r', '\n').EndsWith('#');
    }

    /// <summary>
    /// Betaflight refuses "save" when any command in the batch failed
    /// (e.g. "###ERROR IN save: ... PLEASE FIX ERRORS THEN 'SAVE'###") and does NOT reboot.
    /// </summary>
    public static bool IsSaveRejected(string response)
    {
        if (string.IsNullOrWhiteSpace(response)) return false;
        return response.Contains("ERROR", OrdinalIgnoreCase) && !response.Contains("Rebooting", OrdinalIgnoreCase);
    }

    public static string ExtractCleanError(string response, string originalCommand)
    {
        var lines = response.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrEmpty(l))
            .Where(l => !l.Equals(originalCommand, OrdinalIgnoreCase) && l != "#")
            .Select(l => l.EndsWith(" #", Ordinal) ? l[..^2].TrimEnd() : l)
            .ToList();

        return lines.Count > 0 ? string.Join(" | ", lines) : "ПОМИЛКА CLI";
    }
}
