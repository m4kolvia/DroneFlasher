using System.IO;
using System.Text.Json;

namespace DroneFlasher.Services.Notifications;

public enum SoundEvent
{
    /// <summary>The whole job for one drone finished (every selected step: firmware / config / ELRS).</summary>
    DroneCompleted,

    /// <summary>The job stopped with an error — the drone could not be flashed/configured.</summary>
    DroneFailed
}

public sealed class SoundEventSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>Copied user file inside the app's sounds folder; null = default Windows sound.</summary>
    public string? CustomFilePath { get; set; }

    /// <summary>Original file name, for display.</summary>
    public string? CustomFileName { get; set; }
}

public sealed class SoundSettings
{
    public double Volume { get; set; } = 0.8;
    public SoundEventSettings Completed { get; set; } = new();
    public SoundEventSettings Failed { get; set; } = new();

    public SoundEventSettings For(SoundEvent soundEvent) =>
        soundEvent == SoundEvent.DroneCompleted ? Completed : Failed;
}

/// <summary>Persists <see cref="SoundSettings"/> as JSON next to the theme settings.</summary>
public sealed class SoundSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string Folder { get; }
    public string SoundsFolder => Path.Combine(Folder, "Sounds");
    private string SettingsPath => Path.Combine(Folder, "sound-settings.json");

    public SoundSettingsStore(string? folder = null)
    {
        Folder = folder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DroneFlasher");
    }

    public SoundSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
                return JsonSerializer.Deserialize<SoundSettings>(File.ReadAllText(SettingsPath)) ?? new SoundSettings();
        }
        catch
        {
            // Corrupt settings must never break the app — fall back to defaults.
        }
        return new SoundSettings();
    }

    public void Save(SoundSettings settings)
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, JsonOptions));
    }
}
