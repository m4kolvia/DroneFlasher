using System.Buffers.Binary;
using DroneFlasher.Infrastructure.Serial;
using DroneFlasher.Services.EspFlasher;

namespace DroneFlasher.Tests.Fakes;

/// <summary>
/// Simulates an ESP ROM loader behind Betaflight passthrough. It can ignore the first N
/// SYNCs (chip still rebooting) and inject garbage + "invalid command" responses for
/// other opcodes — the exact pattern that made stock esptool abort with
/// UnsupportedCommandError(0x8) in the field.
/// </summary>
public sealed class FakeEspRomLink : ISerialLink, ISerialLinkFactory
{
    private readonly Queue<byte> _rx = new();
    private readonly SlipFrameReader _reader = new();

    public uint MagicValue { get; set; } = 0xFFF0C101; // ESP8266
    public int IgnoreFirstSyncs { get; set; }
    public bool InjectInvalidResponses { get; set; }
    public bool Dead { get; set; }
    public bool AnswersSync { get; set; } = true;

    /// <summary>Emulates the stub built into ELRS ESP32 firmware (src/lib/SerialUpdate).</summary>
    public bool ElrsStub { get; set; }
    /// <summary>Stop answering after this many FLASH_DATA blocks (simulates a dropped link).</summary>
    public int? StubDiesAfterBlocks { get; set; }
    public List<byte> StubWritten { get; } = new();
    public bool StubCommitted { get; private set; }
    /// <summary>False = older stub without FLASH_DEFL_* support.</summary>
    public bool StubSupportsDeflate { get; set; } = true;
    public bool StubUsedDeflate { get; private set; }
    private readonly List<byte> _stubCompressed = new();
    public int StubBlocksReceived { get; private set; }
    private bool _stubInFlashMode;

    public int SyncsReceived { get; private set; }
    public int ReadRegsReceived { get; private set; }
    public bool Disposed { get; private set; }

    public ISerialLink Open(string portName, int baudRate)
    {
        Disposed = false;
        return this;
    }

    public void Write(byte[] data)
    {
        foreach (byte[] frame in _reader.Feed(data))
        {
            if (Dead || frame.Length < 8 || frame[0] != 0x00) continue;
            byte op = frame[1];

            if (InjectInvalidResponses)
            {
                Enqueue(System.Text.Encoding.ASCII.GetBytes("\r\nGENERIC_ESP8285\r\n")); // leftover text
                Enqueue(Response(0x00, 0, [0x01, 0x05]));                               // "invalid command" for a different op
            }

            if (op == EspRomCommand.Sync)
            {
                SyncsReceived++;
                if (!AnswersSync || SyncsReceived <= IgnoreFirstSyncs) continue;
                for (int i = 0; i < 8; i++) Enqueue(Response(EspRomCommand.Sync, 0, [0x00, 0x00]));
            }
            else if (op == EspRomCommand.ReadReg)
            {
                ReadRegsReceived++;
                uint address = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(8));
                uint value = address == EspChip.ChipDetectMagicRegister ? MagicValue : 0;
                Enqueue(Response(EspRomCommand.ReadReg, value, [0x00, 0x00]));
            }
            else if (ElrsStub)
            {
                HandleStubCommand(op, frame);
            }
        }
    }

    private void HandleStubCommand(byte op, byte[] frame)
    {
        int len = BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(2));
        uint checksum = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(4));
        byte[] data = frame.AsSpan(8, len).ToArray();
        uint W(int i) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i * 4));

        switch (op)
        {
            case EspRomCommand.FlashDeflBegin when !StubSupportsDeflate:
                Enqueue(Response(op, 0, [0x01, 0xFF]));
                return;

            case EspRomCommand.FlashBegin:
            case EspRomCommand.FlashDeflBegin:
                if (len == 16 && W(2) > 0x1000) { Enqueue(Response(op, 0, [0x01, 0xC2])); return; }
                _stubInFlashMode = true;
                StubUsedDeflate = op == EspRomCommand.FlashDeflBegin;
                StubWritten.Clear();
                _stubCompressed.Clear();
                Enqueue(Response(op, 0, [0x00, 0x00]));
                return;

            case EspRomCommand.FlashData:
            case EspRomCommand.FlashDeflData:
                if (StubDiesAfterBlocks is int n && StubBlocksReceived >= n) return;
                StubBlocksReceived++;
                if (!_stubInFlashMode) { Enqueue(Response(op, 0, [0x01, 0xC6])); return; }
                byte[] block = data.AsSpan(16).ToArray();
                if (W(0) != block.Length) { Enqueue(Response(op, 0, [0x01, 0xC0])); return; }
                if (ElrsStubFlasher.Checksum(block) != checksum) { Enqueue(Response(op, 0, [0x01, 0xC1])); return; }
                if (op == EspRomCommand.FlashDeflData) _stubCompressed.AddRange(block);
                else StubWritten.AddRange(block);
                Enqueue(Response(op, 0, [0x00, 0x00]));
                return;

            case EspRomCommand.FlashMd5:
                if (StubUsedDeflate) InflateCompressed();
                using (var md5 = System.Security.Cryptography.MD5.Create())
                    Enqueue(Response(op, 0, [.. md5.ComputeHash(StubWritten.ToArray()), 0x00, 0x00]));
                return;

            case EspRomCommand.FlashEnd:
            case EspRomCommand.FlashDeflEnd:
                StubCommitted = true;
                Enqueue(Response(op, 0, [0x00, 0x00]));
                return;

            default:
                Enqueue(Response(op, 0, [0x01, 0xFF]));
                return;
        }
    }

    private void InflateCompressed()
    {
        // zlib: 2-byte header, raw deflate, 4-byte Adler-32.
        using var input = new MemoryStream(_stubCompressed.ToArray(), 2, _stubCompressed.Count - 2);
        using var inflate = new System.IO.Compression.DeflateStream(input, System.IO.Compression.CompressionMode.Decompress);
        using var output = new MemoryStream();
        inflate.CopyTo(output);
        StubWritten.Clear();
        StubWritten.AddRange(output.ToArray());
    }

    public int Read(byte[] buffer, int timeoutMs)
    {
        int n = 0;
        while (n < buffer.Length && _rx.Count > 0)
            buffer[n++] = _rx.Dequeue();
        return n;
    }

    public void DiscardInput() => _rx.Clear();

    public void Dispose() => Disposed = true;

    private void Enqueue(byte[] bytes)
    {
        foreach (byte b in bytes) _rx.Enqueue(b);
    }

    private static byte[] Response(byte op, uint value, byte[] data)
    {
        byte[] packet = new byte[8 + data.Length];
        packet[0] = 0x01;
        packet[1] = op;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), (ushort)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), value);
        data.CopyTo(packet, 8);
        return EspSlip.Encode(packet);
    }
}
