using System.IO;
using DroneFlasher.Constants;

namespace DroneFlasher.Services.Firmware;

public record DfuStatusInfo(byte Status, uint PollTimeoutMs, byte State, byte StringIndex)
{
    public DfuState DfuState => (DfuState)State;
    public DfuStatusCode StatusCode => (DfuStatusCode)Status;
    public bool IsOk => Status == (byte)DfuStatusCode.Ok;

    public override string ToString() => $"State={DfuState}({State}), Status={StatusCode}({Status}), PollTimeout={PollTimeoutMs} мс";
}

/// <summary>
/// Raw class/interface control transfers to an opened, claimed DFU interface.
/// Implementations are synchronous and may block up to their transfer timeout.
/// </summary>
public interface IDfuTransport : IDisposable
{
    /// <summary>Host-to-device class request. Returns the number of bytes sent; throws on USB error.</summary>
    int ControlOut(byte request, ushort value, byte[] data);

    /// <summary>Device-to-host class request. Returns the number of bytes received; throws on USB error.</summary>
    int ControlIn(byte request, ushort value, byte[] buffer);

    /// <summary>Issues a USB port reset. The transport is unusable afterwards.</summary>
    void ResetDevice();
}

/// <summary>Finds and opens the STM32 DFU bootloader (0483:DF11).</summary>
public interface IDfuUsbClient
{
    bool IsDevicePresent();

    /// <summary>Opens the device, claims the DFU interface and selects the internal-flash alt setting.</summary>
    IDfuTransport Open();
}

public class DfuProtocolException : IOException
{
    public DfuStatusInfo? LastStatus { get; }

    public DfuProtocolException(string message, DfuStatusInfo? lastStatus = null, Exception? inner = null)
        : base(message, inner)
    {
        LastStatus = lastStatus;
    }
}
