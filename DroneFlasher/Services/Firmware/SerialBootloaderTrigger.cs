using System.IO.Ports;
using DroneFlasher.Infrastructure;

namespace DroneFlasher.Services.Firmware;

/// <summary>
/// Reboots a Betaflight/INAV flight controller into the STM32 ROM DFU bootloader
/// via the CLI ("#" to enter CLI, then "bl"). The byte sequence and timings are
/// unchanged from the original, proven implementation.
/// </summary>
public static class SerialBootloaderTrigger
{
    /// <returns>True if the command was sent. A failure is not fatal: the board may already be in DFU.</returns>
    public static async Task<bool> RebootToBootloaderAsync(string portName, OperationReporter? log = null, CancellationToken ct = default)
    {
        try
        {
            using var port = new SerialPort(portName, 115200)
            {
                ReadTimeout = 1000,
                WriteTimeout = 1000,
                DtrEnable = true,
                RtsEnable = true,
                NewLine = "\r\n"
            };

            port.Open();
            await Task.Delay(150, ct);

            port.DiscardInBuffer();
            port.DiscardOutBuffer();

            port.Write("#");
            await Task.Delay(150, ct);

            port.Write("bl\r\n");
            await Task.Delay(700, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The port usually vanishes mid-write because the FC already rebooted — that is fine.
            log?.Debug($"Команда bl: {ex.Message}");
            return false;
        }
    }
}
