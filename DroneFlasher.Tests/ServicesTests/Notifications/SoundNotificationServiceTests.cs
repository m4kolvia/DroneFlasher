using DroneFlasher.Services.Notifications;

namespace DroneFlasher.Tests.ServicesTests.Notifications;

public class SoundNotificationServiceTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "df-sound-tests-" + Guid.NewGuid());
    private readonly FakeOutput _output = new();

    private sealed class FakeOutput : ISoundOutput
    {
        public List<string> Played { get; } = new();
        public void PlayFile(string path, double volume, SoundEvent fallback) => Played.Add($"file:{Path.GetFileName(path)}@{volume:F1}");
        public void PlayDefault(SoundEvent soundEvent) => Played.Add($"default:{soundEvent}");
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private SoundNotificationService Create() => new(new SoundSettingsStore(_folder), _output);

    private string CreateAudioFile(string name)
    {
        Directory.CreateDirectory(_folder);
        string path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }

    [Fact]
    public void Notify_NoCustomSound_PlaysDefaultForEachEvent()
    {
        var service = Create();

        service.Notify(SoundEvent.DroneCompleted);
        service.Notify(SoundEvent.DroneFailed);

        Assert.Equal(["default:DroneCompleted", "default:DroneFailed"], _output.Played);
    }

    [Fact]
    public void SetCustomSound_CopiesFileAndPlaysItForThatEventOnly()
    {
        var service = Create();
        string source = CreateAudioFile("beep.mp3");

        service.SetCustomSound(SoundEvent.DroneCompleted, source);
        File.Delete(source); // the copy must survive the original being removed

        service.Notify(SoundEvent.DroneCompleted);
        service.Notify(SoundEvent.DroneFailed);

        Assert.StartsWith("file:DroneCompleted_", _output.Played[0]);
        Assert.Equal("default:DroneFailed", _output.Played[1]);
        Assert.Equal("beep.mp3", service.Settings.Completed.CustomFileName);
    }

    [Fact]
    public void Settings_ArePersistedAcrossInstances()
    {
        var first = Create();
        first.SetCustomSound(SoundEvent.DroneFailed, CreateAudioFile("alarm.wav"));
        first.SetEnabled(SoundEvent.DroneCompleted, false);
        first.SetVolume(0.3);

        var second = Create();
        second.Notify(SoundEvent.DroneCompleted); // disabled → silent
        second.Notify(SoundEvent.DroneFailed);

        var played = Assert.Single(_output.Played);
        Assert.StartsWith("file:DroneFailed_", played);
        Assert.EndsWith("@0.3", played);
    }

    [Fact]
    public void Play_IgnoresEnabledFlag_ForTestButton()
    {
        var service = Create();
        service.SetEnabled(SoundEvent.DroneFailed, false);

        service.Play(SoundEvent.DroneFailed);

        Assert.Single(_output.Played);
    }

    [Fact]
    public void ResetToDefault_RemovesCopyAndFallsBackToDefault()
    {
        var service = Create();
        service.SetCustomSound(SoundEvent.DroneCompleted, CreateAudioFile("a.wav"));

        service.ResetToDefault(SoundEvent.DroneCompleted);
        service.Notify(SoundEvent.DroneCompleted);

        Assert.Equal("default:DroneCompleted", Assert.Single(_output.Played));
        Assert.Empty(Directory.GetFiles(Path.Combine(_folder, "Sounds"), "DroneCompleted*"));
    }

    [Fact]
    public void SetCustomSound_UnsupportedFormat_Throws()
    {
        var service = Create();
        Assert.Throws<InvalidOperationException>(() => service.SetCustomSound(SoundEvent.DroneCompleted, CreateAudioFile("x.ogg")));
    }

    [Fact]
    public void Load_CorruptSettingsFile_FallsBackToDefaults()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "sound-settings.json"), "{ not json");

        var service = Create();

        Assert.True(service.Settings.Completed.Enabled);
        Assert.Null(service.Settings.Failed.CustomFilePath);
    }
}
