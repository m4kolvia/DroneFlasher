namespace DroneFlasher.Services.EspFlasher;

/// <summary>
/// ExpressLRS "reboot to bootloader" request, exactly as sent by the ELRS
/// tooling (python/BFinitPassthrough.py) for CRSF receivers.
/// </summary>
public static class CrsfBootloader
{
    private const byte AddressFlightController = 0xEC;
    private const byte FrameTypeCommand = 0x32;

    /// <summary>
    /// ROM bootloader SYNC "training" payload. ELRS sends it before the CRSF frame so
    /// the ESP ROM auto-baud locks to the passthrough baud rather than to CRSF noise.
    /// </summary>
    public static byte[] BuildRomTrainingSequence()
    {
        byte[] training = new byte[4 + 32];
        training[0] = 0x07;
        training[1] = 0x07;
        training[2] = 0x12;
        training[3] = 0x20;
        Array.Fill(training, (byte)0x55, 4, 32);
        return training;
    }

    /// <summary>[0xEC, len=4, 0x32, 'b', 'l', crc8-dvb-s2(0x32,'b','l')].</summary>
    public static byte[] BuildBootloaderRequest()
    {
        byte[] packet = [AddressFlightController, 0x04, FrameTypeCommand, (byte)'b', (byte)'l', 0x00];
        packet[^1] = Crc8DvbS2(packet.AsSpan(2, 3));
        return packet;
    }

    public static byte Crc8DvbS2(ReadOnlySpan<byte> bytes)
    {
        byte crc = 0;
        foreach (byte value in bytes)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 0x80) != 0 ? (byte)((crc << 1) ^ 0xD5) : (byte)(crc << 1);
        }
        return crc;
    }

    /// <summary>Extracts the target name (e.g. GENERIC_ESP8285_SX127X_900MHZ_RX) the receiver prints back.</summary>
    public static string? ExtractReceiverTarget(string response)
    {
        if (string.IsNullOrWhiteSpace(response)) return null;

        return response
            .Split(["\r\n", "\n", "\r"], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => new string(line.Where(c => c >= 32 && c <= 126).ToArray()).Trim())
            .FirstOrDefault(line => line.Length >= 3
                                    && line.Any(char.IsLetter)
                                    && !line.Equals("bl", StringComparison.OrdinalIgnoreCase));
    }
}
