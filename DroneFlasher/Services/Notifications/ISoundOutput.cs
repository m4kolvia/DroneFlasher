using System.Media;
using System.Windows;
using System.Windows.Media;

namespace DroneFlasher.Services.Notifications;

/// <summary>Actual audio output; abstracted so notification logic is unit-testable.</summary>
public interface ISoundOutput
{
    void PlayFile(string path, double volume, SoundEvent fallback);
    void PlayDefault(SoundEvent soundEvent);
}

/// <summary>
/// WPF <see cref="MediaPlayer"/> playback (wav / mp3 / wma). Falls back to the Windows
/// system sound if the file cannot be decoded, so the user is never left without a signal.
/// </summary>
public sealed class WpfSoundOutput : ISoundOutput
{
    private MediaPlayer? _player; // must stay referenced while playing

    public void PlayFile(string path, double volume, SoundEvent fallback)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            PlayDefault(fallback);
            return;
        }

        dispatcher.BeginInvoke(() =>
        {
            try
            {
                _player?.Close();

                var player = new MediaPlayer { Volume = Math.Clamp(volume, 0, 1) };
                player.MediaFailed += (_, _) => PlayDefault(fallback);
                player.MediaEnded += (_, _) => player.Close();
                player.Open(new Uri(path, UriKind.Absolute));
                player.Play();
                _player = player;
            }
            catch
            {
                PlayDefault(fallback);
            }
        });
    }

    public void PlayDefault(SoundEvent soundEvent)
    {
        try
        {
            (soundEvent == SoundEvent.DroneFailed ? SystemSounds.Hand : SystemSounds.Asterisk).Play();
        }
        catch
        {
            // no audio device — nothing to do
        }
    }
}
