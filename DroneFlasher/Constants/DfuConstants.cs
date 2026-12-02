namespace DroneFlasher.Constants;

/// <summary>USB DFU 1.1 / ST DfuSe protocol constants (see ST AN3156).</summary>
public static class DfuConstants
{
    public const ushort StmDfuVid = 0x0483;
    public const ushort StmDfuPid = 0xDF11;

    public const int DfuInterface = 0;
    public const int DfuAltSettingInternalFlash = 0;

    // Class-specific requests.
    public const byte DFU_DETACH = 0x00;
    public const byte DFU_DNLOAD = 0x01;
    public const byte DFU_UPLOAD = 0x02;
    public const byte DFU_GETSTATUS = 0x03;
    public const byte DFU_CLRSTATUS = 0x04;
    public const byte DFU_GETSTATE = 0x05;
    public const byte DFU_ABORT = 0x06;

    // DfuSe commands sent with DFU_DNLOAD and wBlockNum = 0.
    public const byte DFUSE_CMD_SET_ADDRESS = 0x21;
    public const byte DFUSE_CMD_ERASE = 0x41;

    /// <summary>DfuSe data blocks start at wBlockNum = 2 (0 = command, 1 = reserved).</summary>
    public const ushort DfuSeFirstDataBlock = 2;

    /// <summary>wTransferSize reported by STM32 system bootloaders.</summary>
    public const int TransferBlockSize = 2048;
    public const uint DefaultBaseAddress = 0x08000000;
}

/// <summary>DFU device states (USB DFU 1.1, table 6.1).</summary>
public enum DfuState : byte
{
    AppIdle = 0,
    AppDetach = 1,
    DfuIdle = 2,
    DnloadSync = 3,
    DnBusy = 4,
    DnloadIdle = 5,
    ManifestSync = 6,
    Manifest = 7,
    ManifestWaitReset = 8,
    UploadIdle = 9,
    Error = 10
}

/// <summary>DFU bStatus codes (USB DFU 1.1, table 6.2).</summary>
public enum DfuStatusCode : byte
{
    Ok = 0x00,
    ErrTarget = 0x01,
    ErrFile = 0x02,
    ErrWrite = 0x03,
    ErrErase = 0x04,
    ErrCheckErased = 0x05,
    ErrProg = 0x06,
    ErrVerify = 0x07,
    ErrAddress = 0x08,
    ErrNotDone = 0x09,
    ErrFirmware = 0x0A,
    ErrVendor = 0x0B,
    ErrUsbReset = 0x0C,
    ErrPowerOnReset = 0x0D,
    ErrUnknown = 0x0E,
    ErrStalledPkt = 0x0F
}
