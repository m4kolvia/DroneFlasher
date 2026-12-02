using System.Buffers.Binary;
using DroneFlasher.Constants;
using DroneFlasher.Services.Firmware;

namespace DroneFlasher.Tests.Fakes;

/// <summary>
/// Behavioural model of the STM32 system-bootloader DfuSe state machine (AN3156):
/// DNLOAD → dfuDNLOAD-SYNC → (GETSTATUS) dfuDNBUSY → (GETSTATUS) dfuDNLOAD-IDLE,
/// commands on wBlockNum 0, data on wBlockNum ≥ 2 relative to the address pointer,
/// UPLOAD from dfuIDLE, zero-length DNLOAD + GETSTATUS = leave.
/// </summary>
public sealed class FakeStm32Dfu : IDfuUsbClient, IDfuTransport
{
    public const uint FlashBase = 0x08000000;
    public const int FlashSize = 256 * 1024;

    public byte[] Flash { get; } = Enumerable.Repeat((byte)0x00, FlashSize).ToArray(); // "not erased"
    public DfuState State { get; set; } = DfuState.DfuIdle;
    public DfuStatusCode Status { get; set; } = DfuStatusCode.Ok;
    public uint AddressPointer { get; private set; }
    public bool Present { get; set; } = true;
    public bool MassErased { get; private set; }
    public uint? LeftToAddress { get; private set; }
    public int OpenCount { get; private set; }
    public int ResetCount { get; private set; }

    /// <summary>Number of GETSTATUS calls that should throw (simulates a chip deaf while erasing).</summary>
    public int StallGetStatusDuringErase { get; set; }

    /// <summary>When true the device stays enumerated after "leave" until USB reset.</summary>
    public bool StayAfterLeave { get; set; }

    /// <summary>When true a USB reset does not make the device go away.</summary>
    public bool IgnoreReset { get; set; }

    /// <summary>Corrupts a byte at this flash offset after programming (for verify tests).</summary>
    public int? CorruptOffset { get; set; }

    public List<string> Trace { get; } = new();

    private byte[]? _pendingCommand;
    private ushort _pendingBlock;
    private bool _leavePending;
    private bool _erasing;

    // ---------------------------------------------------------------- IDfuUsbClient
    public bool IsDevicePresent() => Present;

    public IDfuTransport Open()
    {
        if (!Present) throw new InvalidOperationException("not present");
        OpenCount++;
        return this;
    }

    // ---------------------------------------------------------------- IDfuTransport
    public int ControlOut(byte request, ushort value, byte[] data)
    {
        Trace.Add($"OUT {request:X2} v={value} len={data.Length}");

        switch (request)
        {
            case DfuConstants.DFU_DNLOAD:
                if (State is not (DfuState.DfuIdle or DfuState.DnloadIdle))
                    return Fail(DfuStatusCode.ErrStalledPkt);

                if (data.Length == 0)
                {
                    _leavePending = true;
                    State = DfuState.ManifestSync;
                    return 0;
                }

                _pendingBlock = value;
                _pendingCommand = data;
                State = DfuState.DnloadSync;
                return data.Length;

            case DfuConstants.DFU_CLRSTATUS:
                Status = DfuStatusCode.Ok;
                State = DfuState.DfuIdle;
                return 0;

            case DfuConstants.DFU_ABORT:
                if (State != DfuState.Error) State = DfuState.DfuIdle;
                return 0;

            default:
                throw new NotSupportedException($"request {request}");
        }
    }

    public int ControlIn(byte request, ushort value, byte[] buffer)
    {
        switch (request)
        {
            case DfuConstants.DFU_GETSTATUS:
                return GetStatus(buffer);

            case DfuConstants.DFU_UPLOAD:
                if (State is not (DfuState.DfuIdle or DfuState.UploadIdle) || value < 2)
                {
                    Fail(DfuStatusCode.ErrStalledPkt);
                    throw new IOException("STALL");
                }

                long offset = AddressPointer - FlashBase + (long)(value - 2) * DfuConstants.TransferBlockSize;
                Array.Copy(Flash, offset, buffer, 0, buffer.Length);
                State = DfuState.UploadIdle;
                return buffer.Length;

            default:
                throw new NotSupportedException($"request {request}");
        }
    }

    public void ResetDevice()
    {
        ResetCount++;
        if (!IgnoreReset) Present = false;
    }

    public void Dispose() { }

    // ---------------------------------------------------------------- state machine
    private int GetStatus(byte[] buffer)
    {
        if (_erasing && StallGetStatusDuringErase > 0)
        {
            StallGetStatusDuringErase--;
            throw new IOException("LIBUSB_ERROR_TIMEOUT");
        }

        if (_leavePending)
        {
            _leavePending = false;
            LeftToAddress = AddressPointer;
            State = DfuState.Manifest;
            WriteStatus(buffer);
            if (!StayAfterLeave) Present = false;
            return buffer.Length;
        }

        switch (State)
        {
            case DfuState.DnloadSync:
                State = DfuState.DnBusy;
                _erasing = _pendingBlock == 0 && _pendingCommand is [DfuConstants.DFUSE_CMD_ERASE];
                WriteStatus(buffer, pollTimeout: 5);
                return buffer.Length;

            case DfuState.DnBusy:
                _erasing = false;
                Execute();
                break;
        }

        WriteStatus(buffer);
        return buffer.Length;
    }

    private void Execute()
    {
        byte[] data = _pendingCommand!;
        _pendingCommand = null;
        State = DfuState.DnloadIdle;

        if (_pendingBlock == 0)
        {
            switch (data[0])
            {
                case DfuConstants.DFUSE_CMD_SET_ADDRESS:
                    AddressPointer = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1));
                    Trace.Add($"SET_ADDRESS 0x{AddressPointer:X8}");
                    return;

                case DfuConstants.DFUSE_CMD_ERASE when data.Length == 1:
                    Array.Fill(Flash, (byte)0xFF);
                    MassErased = true;
                    Trace.Add("MASS_ERASE");
                    return;

                default:
                    Fail(DfuStatusCode.ErrTarget);
                    return;
            }
        }

        if (!MassErased) { Fail(DfuStatusCode.ErrCheckErased); return; }

        long offset = AddressPointer - FlashBase + (long)(_pendingBlock - 2) * DfuConstants.TransferBlockSize;
        if (offset < 0 || offset + data.Length > FlashSize) { Fail(DfuStatusCode.ErrAddress); return; }

        Array.Copy(data, 0, Flash, offset, data.Length);
        if (CorruptOffset is int c && c >= offset && c < offset + data.Length)
            Flash[c] ^= 0xFF;
    }

    private int Fail(DfuStatusCode code)
    {
        Status = code;
        State = DfuState.Error;
        return 0;
    }

    private void WriteStatus(byte[] buffer, uint pollTimeout = 0)
    {
        buffer[0] = (byte)Status;
        buffer[1] = (byte)pollTimeout;
        buffer[2] = (byte)(pollTimeout >> 8);
        buffer[3] = (byte)(pollTimeout >> 16);
        buffer[4] = (byte)State;
        buffer[5] = 0;
    }
}
