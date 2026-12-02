using DroneFlasher.Constants;
using LibUsbDotNet.LibUsb;
using LibUsbDotNet.Main;

namespace DroneFlasher.Services.Firmware;

/// <summary>libusb-backed implementation of <see cref="IDfuUsbClient"/>.</summary>
public sealed class DfuUsbClient : IDfuUsbClient
{
    /// <summary>
    /// Long enough to cover a GETSTATUS issued while the chip is busy erasing a sector
    /// (dfu-util uses the same 5 s value).
    /// </summary>
    public const int ControlTimeoutMs = 5000;

    public bool IsDevicePresent()
    {
        try
        {
            using var context = new UsbContext();
            using var deviceList = context.List();
            return deviceList.Any(IsStmDfu);
        }
        catch
        {
            return false;
        }
    }

    public IDfuTransport Open() => LibUsbDfuTransport.Open();

    internal static bool IsStmDfu(IUsbDevice d) =>
        d.VendorId == DfuConstants.StmDfuVid && d.ProductId == DfuConstants.StmDfuPid;

    private sealed class LibUsbDfuTransport : IDfuTransport
    {
        private readonly UsbContext _context;
        private readonly UsbDeviceCollection _list;
        private readonly IUsbDevice _device;
        private bool _claimed;
        private bool _disposed;

        private LibUsbDfuTransport(UsbContext context, UsbDeviceCollection list, IUsbDevice device)
        {
            _context = context;
            _list = list;
            _device = device;
        }

        public static LibUsbDfuTransport Open()
        {
            var context = new UsbContext();
            UsbDeviceCollection? list = null;
            LibUsbDfuTransport? transport = null;

            try
            {
                list = context.List();
                IUsbDevice device = list.FirstOrDefault(IsStmDfu)
                    ?? throw new InvalidOperationException("STM32 Bootloader 0483:DF11 не знайдено.");

                transport = new LibUsbDfuTransport(context, list, device);

                if (!device.IsOpen)
                    device.Open();

                // Process-wide in LibUsbDotNet; only the DFU path issues control transfers.
                UsbDevice.ControlTransferTimeout = ControlTimeoutMs;

                if (!device.ClaimInterface(DfuConstants.DfuInterface))
                    throw new InvalidOperationException(
                        "Не вдалося захопити DFU interface 0. Перевірте, що для STM32 BOOTLOADER встановлено драйвер WinUSB (Zadig).");

                transport._claimed = true;

                // Alt setting 0 = "@Internal Flash". Most bootloaders default to it, but be explicit.
                try { device.SetAltInterface(DfuConstants.DfuAltSettingInternalFlash); } catch { /* optional */ }

                return transport;
            }
            catch
            {
                if (transport != null) transport.Dispose();
                else { list?.Dispose(); context.Dispose(); }
                throw;
            }
        }

        public int ControlOut(byte request, ushort value, byte[] data)
        {
            var setup = new UsbSetupPacket(
                (byte)(UsbCtrlFlags.RequestType_Class | UsbCtrlFlags.Recipient_Interface | UsbCtrlFlags.Direction_Out),
                request, value, DfuConstants.DfuInterface, (ushort)data.Length);

            return _device.ControlTransfer(setup, data, 0, data.Length);
        }

        public int ControlIn(byte request, ushort value, byte[] buffer)
        {
            var setup = new UsbSetupPacket(
                (byte)(UsbCtrlFlags.RequestType_Class | UsbCtrlFlags.Recipient_Interface | UsbCtrlFlags.Direction_In),
                request, value, DfuConstants.DfuInterface, (ushort)buffer.Length);

            return _device.ControlTransfer(setup, buffer, 0, buffer.Length);
        }

        public void ResetDevice()
        {
            _claimed = false; // the device handle is gone after a reset
            _device.ResetDevice();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (_claimed)
            {
                try { _device.ReleaseInterface(DfuConstants.DfuInterface); } catch { /* device may have left */ }
            }

            try { if (_device.IsOpen) _device.Close(); } catch { /* ignore */ }
            try { _list.Dispose(); } catch { /* ignore */ }
            try { _context.Dispose(); } catch { /* ignore */ }
        }
    }
}
