using System.IO;

namespace DroneFlasher.Services.Notifications;

/// <summary>
/// Plays the "drone done" / "drone failed" sounds and manages the user's custom files.
/// Custom files are copied into the app data folder, so moving or deleting the
/// original does not break the setting.
/// </summary>
public sealed class SoundNotificationService
{
    public static readonly string[] SupportedExtensions = [".wav", ".mp3", ".wma"];
    public const long MaxFileSizeBytes = 20 * 1024 * 1024;

    private readonly SoundSettingsStore _store;
    private readonly ISoundOutput _output;
    private readonly object _sync = new();

    public SoundSettings Settings { get; private set; }

    public SoundNotificationService(SoundSettingsStore store, ISoundOutput output)
    {
        _store = store;
        _output = output;
        Settings = store.Load();
    }

    public static string FileDialogFilter => "Аудіо (*.wav;*.mp3;*.wma)|*.wav;*.mp3;*.wma";

    /// <summary>Plays the sound for <paramref name="soundEvent"/> if enabled. Never throws.</summary>
    public void Notify(SoundEvent soundEvent)
    {
        SoundEventSettings settings = Settings.For(soundEvent);
        if (!settings.Enabled) return;
        Play(soundEvent);
    }

    /// <summary>Plays regardless of the Enabled flag (used by the "test" button).</summary>
    public void Play(SoundEvent soundEvent)
    {
        try
        {
            SoundEventSettings settings = Settings.For(soundEvent);
            if (!string.IsNullOrWhiteSpace(settings.CustomFilePath) && File.Exists(settings.CustomFilePath))
                _output.PlayFile(settings.CustomFilePath, Settings.Volume, soundEvent);
            else
                _output.PlayDefault(soundEvent);
        }
        catch
        {
            // A sound must never break a flashing run.
        }
    }

    /// <summary>Validates and copies <paramref name="sourcePath"/>, then makes it the sound for the event.</summary>
    public void SetCustomSound(SoundEvent soundEvent, string sourcePath)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("Аудіофайл не знайдено.", sourcePath);

        string extension = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (!SupportedExtensions.Contains(extension))
            throw new InvalidOperationException($"Формат {extension} не підтримується. Використовуйте WAV, MP3 або WMA.");

        if (new FileInfo(sourcePath).Length > MaxFileSizeBytes)
            throw new InvalidOperationException("Файл завеликий (максимум 20 МБ). Для сповіщення достатньо кількох секунд звуку.");

        lock (_sync)
        {
            Directory.CreateDirectory(_store.SoundsFolder);
            // Unique name: the previous file may still be open by the player.
            string target = Path.Combine(_store.SoundsFolder, $"{soundEvent}_{DateTime.Now:yyyyMMddHHmmssfff}{extension}");
            File.Copy(sourcePath, target, overwrite: true);
            DeleteCopies(soundEvent, except: target);

            SoundEventSettings settings = Settings.For(soundEvent);
            settings.CustomFilePath = target;
            settings.CustomFileName = Path.GetFileName(sourcePath);
            settings.Enabled = true;
            _store.Save(Settings);
        }
    }

    public void ResetToDefault(SoundEvent soundEvent)
    {
        lock (_sync)
        {
            DeleteCopies(soundEvent, except: null);
            SoundEventSettings settings = Settings.For(soundEvent);
            settings.CustomFilePath = null;
            settings.CustomFileName = null;
            _store.Save(Settings);
        }
    }

    public void SetEnabled(SoundEvent soundEvent, bool enabled) => Update(() => Settings.For(soundEvent).Enabled = enabled);

    public void SetVolume(double volume) => Update(() => Settings.Volume = Math.Clamp(volume, 0, 1));

    private void Update(Action change)
    {
        lock (_sync)
        {
            change();
            try { _store.Save(Settings); } catch { /* settings are best effort */ }
        }
    }

    private void DeleteCopies(SoundEvent soundEvent, string? except)
    {
        if (!Directory.Exists(_store.SoundsFolder)) return;

        foreach (string path in Directory.GetFiles(_store.SoundsFolder, $"{soundEvent}*"))
        {
            if (string.Equals(path, except, StringComparison.OrdinalIgnoreCase)) continue;
            try { File.Delete(path); } catch { /* still playing; cleaned up next time */ }
        }
    }
}
