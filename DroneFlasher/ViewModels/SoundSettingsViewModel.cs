using System.Windows.Input;
using DroneFlasher.Helpers;
using DroneFlasher.Services.Notifications;

namespace DroneFlasher.ViewModels;

/// <summary>One row in the sound settings: "drone completed" or "drone failed".</summary>
public sealed class SoundEventViewModel : BaseViewModel
{
    private readonly SoundNotificationService _service;
    private readonly Func<string?> _pickFile;
    private readonly Action<string, string> _showError;

    public SoundEvent Event { get; }
    public string Title { get; }
    public string Description { get; }

    public ICommand SelectFileCommand { get; }
    public ICommand ResetCommand { get; }
    public ICommand TestCommand { get; }

    public SoundEventViewModel(SoundEvent soundEvent, string title, string description, SoundNotificationService service, Func<string?> pickFile, Action<string, string> showError)
    {
        Event = soundEvent;
        Title = title;
        Description = description;
        _service = service;
        _pickFile = pickFile;
        _showError = showError;

        SelectFileCommand = new RelayCommand(_ => SelectFile());
        ResetCommand = new RelayCommand(_ => Reset(), _ => HasCustomSound);
        TestCommand = new RelayCommand(_ => _service.Play(Event));
    }

    private SoundEventSettings Settings => _service.Settings.For(Event);

    public bool IsEnabled
    {
        get => Settings.Enabled;
        set
        {
            if (Settings.Enabled == value) return;
            _service.SetEnabled(Event, value);
            OnPropertyChanged();
        }
    }

    public bool HasCustomSound => !string.IsNullOrWhiteSpace(Settings.CustomFilePath);

    public string SoundName => HasCustomSound
        ? Settings.CustomFileName ?? "Власний звук"
        : "Стандартний звук Windows";

    private void SelectFile()
    {
        string? path = _pickFile();
        if (path is null) return;

        try
        {
            _service.SetCustomSound(Event, path);
            Refresh();
        }
        catch (Exception ex)
        {
            _showError("Не вдалося встановити звук", ex.Message);
        }
    }

    private void Reset()
    {
        _service.ResetToDefault(Event);
        Refresh();
    }

    private void Refresh()
    {
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(HasCustomSound));
        OnPropertyChanged(nameof(SoundName));
        CommandManager.InvalidateRequerySuggested();
    }
}

public sealed class SoundSettingsViewModel : BaseViewModel
{
    private readonly SoundNotificationService _service;

    public SoundEventViewModel Completed { get; }
    public SoundEventViewModel Failed { get; }

    public SoundSettingsViewModel(SoundNotificationService service, Func<string?> pickFile, Action<string, string> showError)
    {
        _service = service;

        Completed = new SoundEventViewModel(SoundEvent.DroneCompleted,
            "Дрон готовий",
            "Коли всі вибрані етапи для одного дрона (прошивка / конфігурація / ELRS) завершено.",
            service, pickFile, showError);

        Failed = new SoundEventViewModel(SoundEvent.DroneFailed,
            "Помилка",
            "Коли дрон не вдалося прошити чи налаштувати і процес зупинився.",
            service, pickFile, showError);
    }

    public double Volume
    {
        get => _service.Settings.Volume;
        set
        {
            if (Math.Abs(_service.Settings.Volume - value) < 0.001) return;
            _service.SetVolume(value);
            OnPropertyChanged();
        }
    }
}
