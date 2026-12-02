namespace DroneFlasher.Services.Firmware;

/// <summary>Lightweight polling helper used by auto mode to spot a board already in DFU.</summary>
public class DfuWatcherService
{
    private readonly IDfuUsbClient _usbClient;

    public DfuWatcherService(IDfuUsbClient usbClient)
    {
        _usbClient = usbClient;
    }

    public Task<bool> IsDeviceInDfuModeAsync() => Task.Run(_usbClient.IsDevicePresent);
}
