using DroneFlasher.Services.EspFlasher;

namespace DroneFlasher.Tests.ServicesTests.EspFlasher;

public class EspProtocolTests
{
    // ------------------------------------------------------------ CRSF

    [Fact]
    public void BootloaderRequest_MatchesExpressLrsReferenceBytes()
    {
        // ExpressLRS python/BFinitPassthrough.py: [0xEC, 0x04, 0x32, 0x62, 0x6c, 0x0A]
        Assert.Equal(new byte[] { 0xEC, 0x04, 0x32, 0x62, 0x6C, 0x0A }, CrsfBootloader.BuildBootloaderRequest());
    }

    [Fact]
    public void RomTrainingSequence_IsSyncPayload()
    {
        byte[] seq = CrsfBootloader.BuildRomTrainingSequence();
        Assert.Equal(36, seq.Length);
        Assert.Equal(new byte[] { 0x07, 0x07, 0x12, 0x20 }, seq[..4]);
        Assert.All(seq[4..], b => Assert.Equal(0x55, b));
    }

    [Theory]
    [InlineData("bl\r\nGENERIC_ESP8285_SX127X_900MHZ_RX\r\n", "GENERIC_ESP8285_SX127X_900MHZ_RX")]
    [InlineData("\u0001\u0002\r\n", null)]
    [InlineData("", null)]
    public void ExtractReceiverTarget_FindsTargetLine(string response, string? expected)
    {
        Assert.Equal(expected, CrsfBootloader.ExtractReceiverTarget(response));
    }

    // ------------------------------------------------------------ SLIP

    [Fact]
    public void Slip_EncodeThenDecode_RoundTripsSpecialBytes()
    {
        byte[] payload = [0x01, 0xC0, 0xDB, 0x02];
        byte[] encoded = EspSlip.Encode(payload);

        Assert.Equal(new byte[] { 0xC0, 0x01, 0xDB, 0xDC, 0xDB, 0xDD, 0x02, 0xC0 }, encoded);

        var frames = new SlipFrameReader().Feed(encoded).ToList();
        Assert.Equal(payload, Assert.Single(frames));
    }

    [Fact]
    public void SlipReader_HandlesFramesSplitAcrossReadsAndLeadingGarbage()
    {
        byte[] frame = EspSlip.BuildSync();
        byte[] stream = [.. "hello"u8.ToArray(), .. frame];
        var reader = new SlipFrameReader();

        var first = reader.Feed(stream.AsMemory(0, 10)).ToList();
        var second = reader.Feed(stream.AsMemory(10)).ToList();

        Assert.Empty(first);
        byte[] decoded = Assert.Single(second);
        Assert.Equal(EspRomCommand.Sync, decoded[1]);
        Assert.Equal(8 + 36, decoded.Length);
    }

    [Fact]
    public void TryParseResponse_RejectsCommandsAndShortFrames()
    {
        Assert.Null(EspSlip.TryParseResponse([0x00, 0x08, 0, 0, 0, 0, 0, 0]));
        Assert.Null(EspSlip.TryParseResponse([0x01, 0x08]));

        var response = EspSlip.TryParseResponse([0x01, 0x0A, 0x02, 0x00, 0x01, 0xC1, 0xF0, 0xFF, 0x00, 0x00]);
        Assert.NotNull(response);
        Assert.Equal(0xFFF0C101u, response!.Value);
        Assert.True(response.IsSuccess);
    }

    [Fact]
    public void TryParseResponse_AcceptsElrsEsp32StubSyncWithShortData()
    {
        // Captured on hardware (ELRS ESP32-C3 RX via BF passthrough): size=4, only 2 status bytes.
        var response = EspSlip.TryParseResponse([0x01, 0x08, 0x04, 0x00, 0, 0, 0, 0, 0x00, 0x00]);

        Assert.NotNull(response);
        Assert.Equal(EspRomCommand.Sync, response!.Opcode);
        Assert.True(response.IsSuccess);
    }

    [Fact]
    public void TryParseResponse_RejectsShortDataWithoutStatusBytes()
    {
        Assert.Null(EspSlip.TryParseResponse([0x01, 0x08, 0x04, 0x00, 0, 0, 0, 0, 0x00]));
    }

    // ------------------------------------------------------------ chips

    [Theory]
    [InlineData(0xFFF0C101u, EspChipFamily.Esp8266)]
    [InlineData(0x00F01D83u, EspChipFamily.Esp32)]
    [InlineData(0x00000009u, EspChipFamily.Esp32S3)]
    [InlineData(0x1B31506Fu, EspChipFamily.Esp32C3)]
    [InlineData(0x12345678u, EspChipFamily.Unknown)]
    public void FromMagic_MapsKnownChips(uint magic, EspChipFamily expected) =>
        Assert.Equal(expected, EspChip.FromMagic(magic));

    [Theory]
    [InlineData("ESP8266", EspChipFamily.Esp8266)]
    [InlineData("ESP8285", EspChipFamily.Esp8266)]
    [InlineData("ESP32-S3", EspChipFamily.Esp32S3)]
    [InlineData("ESP32-D0WD-V3", EspChipFamily.Esp32)]
    [InlineData("GENERIC_ESP8285_SX127X_900MHZ_RX", EspChipFamily.Esp8266)]
    [InlineData("", EspChipFamily.Unknown)]
    public void FromName_NormalisesEsptoolAndTargetNames(string name, EspChipFamily expected) =>
        Assert.Equal(expected, EspChip.FromName(name));

    // ------------------------------------------------------------ Betaflight CLI

    [Fact]
    public void BetaflightCli_FindsRxSerialUartFromSerialCommand()
    {
        const string output = "serial\r\nserial 20 1 115200 57600 0 115200\r\nserial 0 0 115200 57600 0 115200\r\nserial 1 64 115200 57600 0 115200\r\n\r\n# ";
        Assert.Equal("1", BetaflightCliParser.TryGetRxUartFromSerialConfig(output));
        Assert.True(BetaflightCliParser.HasCliPrompt(output));
    }

    [Fact]
    public void BetaflightCli_NoRxSerial_ReturnsNull()
    {
        Assert.Null(BetaflightCliParser.TryGetRxUartFromSerialConfig("serial 0 1 115200 57600 0 115200"));
        Assert.Null(BetaflightCliParser.TryGetRxUartFromSetting("set rx_uart = NONE"));
    }

    // ------------------------------------------------------------ esptool command line

    [Fact]
    public void WriteFlashArguments_Esp8266_SkipEsptoolSyncAndSoftReset()
    {
        var args = EspFlasherService.BuildWriteFlashArguments(
            new EspWriteRequest("COM7", @"C:\fw\rx.bin", EspChipFamily.Esp8266, 0x0, 420000, UseStub: true));

        Assert.Equal(
            ["--chip", "esp8266", "--port", "COM7", "--baud", "420000", "--before", "no_reset_no_sync", "--after", "soft_reset", "write_flash", "0x0", @"C:\fw\rx.bin"],
            args);
    }

    [Fact]
    public void WriteFlashArguments_Esp32NoStub_UsesAppOffsetAndNoReset()
    {
        var args = EspFlasherService.BuildWriteFlashArguments(
            new EspWriteRequest("COM7", "rx.bin", EspChipFamily.Esp32, 0x10000, 420000, UseStub: false));

        Assert.Contains("--no-stub", args);
        Assert.Equal("no_reset", args[args.ToList().IndexOf("--after") + 1]);
        Assert.Equal("0x10000", args[^2]);
    }

    [Theory]
    [InlineData("Writing at 0x00010000... (45 %)", 45)]
    [InlineData("Writing at 0x0008c000... (100 %)", 100)]
    [InlineData("Wrote 554878 bytes", null)]
    public void TryParseProgress_ParsesEsptoolProgressLines(string line, int? expected) =>
        Assert.Equal(expected, EspFlasherService.TryParseProgress(line));

    [Theory]
    [InlineData("esptool.py v4.8.1\nImage version: 1\nDetected image type: ESP8266\n", EspChipFamily.Esp8266)]
    [InlineData("Detected image type: ESP32-S3\n", EspChipFamily.Esp32S3)]
    [InlineData("nothing useful", EspChipFamily.Unknown)]
    public void ParseImageChip_ReadsImageInfoOutput(string output, EspChipFamily expected) =>
        Assert.Equal(expected, EspFlasherService.ParseImageChip(output));

    // ------------------------------------------------------------ image inspection

    [Fact]
    public void Inspect_RejectsGzipAndNonEspFiles_AcceptsEspImage()
    {
        string gz = Path.GetTempFileName(), junk = Path.GetTempFileName(), esp = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(gz, [0x1F, 0x8B, .. new byte[100]]);
            File.WriteAllBytes(junk, [0x00, .. new byte[100]]);
            File.WriteAllBytes(esp, [0xE9, .. new byte[100]]);

            Assert.Contains("gzip", EspFirmwareImage.Inspect(gz).Error);
            Assert.False(EspFirmwareImage.Inspect(junk).IsValid);
            Assert.True(EspFirmwareImage.Inspect(esp).IsValid);
        }
        finally
        {
            File.Delete(gz); File.Delete(junk); File.Delete(esp);
        }
    }

    [Theory]
    [InlineData(EspChipFamily.Esp8266, false, 0x0u)]
    [InlineData(EspChipFamily.Esp32, false, 0x10000u)]
    [InlineData(EspChipFamily.Esp32, true, 0x0u)]
    public void GetFlashOffset_DependsOnChipAndImageLayout(EspChipFamily chip, bool merged, uint expected) =>
        Assert.Equal(expected, EspFirmwareImage.GetFlashOffset(chip, merged));
}
