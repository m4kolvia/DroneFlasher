namespace DroneFlasher.Services.Configuration;

public static class CliCommandFilter
{
    /// <summary>Commands managed by the app itself (batch/save) or that reboot the FC mid-upload.</summary>
    private static readonly HashSet<string> SkippedCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "save", "exit", "reboot", "bl", "bootloader", "batch start", "batch end", "dfu", "msc"
    };

    /// <summary>
    /// Read-only commands sometimes copied into backups together with their output
    /// (e.g. a terminal log starting with "diff all"). Executing them would flood the
    /// response stream and break error attribution for the following commands.
    /// </summary>
    private static readonly string[] SkippedPrefixes =
    [
        "defaults", "diff", "dump", "status", "version", "tasks", "help", "get "
    ];

    public static List<string> GetValidCommands(string[] rawLines)
    {
        return rawLines
            .Select(line => line.Trim())
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Where(line => !line.StartsWith('#'))
            .Where(line => !SkippedCommands.Contains(line))
            .Where(line => !IsSkippedPrefix(line))
            .ToList();
    }

    public const string ResetToDefaultsCommand = "defaults nosave";

    /// <summary>
    /// The exact command sequence to send inside the batch. Like Betaflight Configurator, a backup
    /// that contains a "defaults" line (every "diff"/"diff all" does: "defaults nosave") first
    /// resets the board to defaults, so the result is exactly the configuration in the file and
    /// not the diff layered over whatever was on the board. A plain "defaults" (which would save
    /// and reboot mid-upload) is sent as "defaults nosave"; "save" is sent by the caller at the end.
    /// </summary>
    public static List<string> GetCommandPlan(string[] rawLines)
    {
        var commands = GetValidCommands(rawLines);

        bool resetsToDefaults = rawLines
            .Select(l => l.Trim())
            .Any(l => l.Equals("defaults", StringComparison.OrdinalIgnoreCase)
                   || l.StartsWith("defaults ", StringComparison.OrdinalIgnoreCase));

        if (resetsToDefaults && commands.Count > 0)
            commands.Insert(0, ResetToDefaultsCommand);

        return commands;
    }

    private static bool IsSkippedPrefix(string line) =>
        SkippedPrefixes.Any(prefix =>
            line.Equals(prefix.TrimEnd(), StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith(prefix.EndsWith(' ') ? prefix : prefix + " ", StringComparison.OrdinalIgnoreCase));
}
