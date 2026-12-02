using System.Diagnostics;
using System.IO.Ports;
using System.Management;
using DroneFlasher.Configuration;
using LibUsbDotNet.LibUsb;

namespace DroneFlasher.Services.Usb;

/// <summary>A matched COM port with the device description, for logging what auto mode reacted to.</summary>
public sealed record FlightControllerPort(string Port, string Caption, string PnpId);

/// <summary>Finds flight-controller virtual COM ports and tracks their (re)appearance.</summary>
public class FlightControllerWatcherService
{
    private const string PortsClassGuid = "{4d36e978-e325-11ce-bfc1-08002be10318}";

    /// <summary>USB vendors that indicate "a drone is still plugged in" (FC, DFU, USB-UART bridges).</summary>
    private static readonly ushort[] KnownVendorIds =
    [
        0x0483, // STM32 (VCP + DFU)
        0x2E3C, // Artery AT32
        0x1A86, // CH340
        0x10C4, // CP210x
        0x0403  // FTDI
    ];

    private readonly string[] _signatures;

    public FlightControllerWatcherService(FlightControllerUsbSignatures options)
    {
        _signatures = options.AllowedSignatures;
    }

    public virtual List<string> GetFlightControllerPorts() =>
        GetFlightControllerPortDetails().Select(p => p.Port).ToList();

    /// <summary>
    /// Matched ports that are actually usable right now: the PnP device reports no problem
    /// (ConfigManagerErrorCode 0 — excludes disconnected/"phantom" entries) and Windows really
    /// has the COM port open for business (listed by SerialPort.GetPortNames()).
    /// </summary>
    public virtual List<FlightControllerPort> GetFlightControllerPortDetails()
    {
        var matched = new List<FlightControllerPort>();

        try
        {
            var livePorts = new HashSet<string>(SerialPort.GetPortNames(), StringComparer.OrdinalIgnoreCase);

            using var searcher = new ManagementObjectSearcher(
                $"SELECT PNPDeviceID, Caption, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE ClassGuid=\"{PortsClassGuid}\"");

            foreach (var device in searcher.Get())
            {
                string pnpId = device["PNPDeviceID"]?.ToString() ?? string.Empty;
                string caption = device["Caption"]?.ToString() ?? string.Empty;

                if (!_signatures.Any(sig => pnpId.Contains(sig, StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (device["ConfigManagerErrorCode"] is uint errorCode && errorCode != 0)
                    continue;

                string? port = ExtractComPort(caption);
                if (port != null && livePorts.Contains(port))
                    matched.Add(new FlightControllerPort(port, caption, pnpId));
            }
        }
        catch
        {
            // WMI hiccups are transient; callers poll.
        }

        return matched;
    }

    public Task<string[]> GetFlightControllerPortsAsync(CancellationToken ct = default) =>
        Task.Run(() => GetFlightControllerPorts().ToArray(), ct);

    public Task<FlightControllerPort[]> GetFlightControllerPortDetailsAsync(CancellationToken ct = default) =>
        Task.Run(() => GetFlightControllerPortDetails().ToArray(), ct);

    /// <summary>Polls until an FC COM port is present; returns the most recently listed one or null.</summary>
    public virtual async Task<string?> WaitForPortAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        await Task.Delay(500, ct);
        var sw = Stopwatch.StartNew();

        while (sw.Elapsed < timeout)
        {
            string[] ports = await GetFlightControllerPortsAsync(ct);
            if (ports.Length > 0)
                return ports[^1];

            await Task.Delay(350, ct);
        }

        return null;
    }

    /// <summary>Waits (up to <paramref name="timeout"/>) for <paramref name="portName"/> to disappear, e.g. after "save".</summary>
    public virtual async Task WaitForPortToDisappearAsync(string portName, TimeSpan timeout, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (!SerialPort.GetPortNames().Contains(portName, StringComparer.OrdinalIgnoreCase))
                return;
            await Task.Delay(50, ct);
        }
    }

    public virtual bool IsAnyKnownUsbDevicePresent()
    {
        try
        {
            using var context = new UsbContext();
            using var deviceList = context.List();
            return deviceList.Any(d => KnownVendorIds.Contains((ushort)d.VendorId));
        }
        catch
        {
            return false;
        }
    }

    public static string? ExtractComPort(string caption)
    {
        int start = caption.LastIndexOf("(COM", StringComparison.OrdinalIgnoreCase);
        if (start == -1) return null;

        int end = caption.IndexOf(')', start);
        if (end == -1) return null;

        return caption.Substring(start + 1, end - start - 1).Trim();
    }
}
