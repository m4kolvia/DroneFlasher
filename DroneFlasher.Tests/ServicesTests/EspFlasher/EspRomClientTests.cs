using DroneFlasher.Services.EspFlasher;
using DroneFlasher.Tests.Fakes;

namespace DroneFlasher.Tests.ServicesTests.EspFlasher;

public class EspRomClientTests
{
    private static EspRomClient Client(FakeEspRomLink link) => new(link, EspRomTimings.Fast);

    [Fact]
    public async Task ConnectAndDetect_HealthyRom_DetectsEsp8266()
    {
        var link = new FakeEspRomLink();

        var result = await Client(link).ConnectAndDetectAsync("COM1", 420000);

        Assert.True(result.Connected);
        Assert.Equal(EspChipFamily.Esp8266, result.Chip);
        Assert.True(link.Disposed, "port must be released before esptool runs");
    }

    [Fact]
    public async Task ConnectAndDetect_InvalidCommandResponsesAndGarbage_AreIgnored()
    {
        // Field failure reproduction: stray "invalid command" replies + text before SYNC is answered.
        var link = new FakeEspRomLink { InjectInvalidResponses = true, IgnoreFirstSyncs = 3 };

        var result = await Client(link).ConnectAndDetectAsync("COM1", 420000);

        Assert.True(result.Connected);
        Assert.Equal(EspChipFamily.Esp8266, result.Chip);
        Assert.True(link.SyncsReceived >= 4);
    }

    [Fact]
    public async Task ConnectAndDetect_StubThatIgnoresSync_StillConnectsViaReadReg()
    {
        var link = new FakeEspRomLink { AnswersSync = false, MagicValue = 0x00F01D83 };

        var result = await Client(link).ConnectAndDetectAsync("COM1", 420000);

        Assert.True(result.Connected);
        Assert.Equal(EspChipFamily.Esp32, result.Chip);
    }

    [Fact]
    public async Task ConnectAndDetect_NoResponse_ReportsNotConnected()
    {
        var link = new FakeEspRomLink { Dead = true };

        var result = await Client(link).ConnectAndDetectAsync("COM1", 420000);

        Assert.False(result.Connected);
        Assert.Equal(EspChipFamily.Unknown, result.Chip);
    }
}
