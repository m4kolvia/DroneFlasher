using DroneFlasher.Services.Configuration;

namespace DroneFlasher.Tests.ServicesTests.Configuration;

public class ConfigBackupServiceTests
{
    private const string RawDiff =
        "diff all\r\n" +
        "\r\n" +
        "# version\r\n" +
        "# Betaflight / STM32F7X2 (S7X2) 4.5.1 Oct 12 2024 / 06:37:22 (77d01ba3b) MSP API: 1.46\r\n" +
        "# config rev: 1a2b3c4\r\n" +
        "\r\n" +
        "# board_name SPEEDYBEEF7V3\r\n" +
        "\r\n" +
        "# master\r\n" +
        "set gyro_lpf1_static_hz = 0\r\n" +
        "\r\n" +
        "# \r\n";

    [Fact]
    public void CleanDiffOutput_RemovesEchoAndTrailingPrompt()
    {
        string text = ConfigBackupService.CleanDiffOutput(RawDiff);

        Assert.StartsWith("# diff all\r\n\r\n# version\r\n", text);
        Assert.EndsWith("set gyro_lpf1_static_hz = 0\r\n", text);
        Assert.Single(text.Split("\r\n"), l => l.Contains("diff all"));
    }

    [Fact]
    public void CleanDiffOutput_HandlesPromptBeforeEchoAndLfOnly()
    {
        string text = ConfigBackupService.CleanDiffOutput("# diff all\n# version\nset a = 1\n#");

        Assert.Equal("# diff all\r\n\r\n# version\r\nset a = 1\r\n", text);
    }

    [Fact]
    public void CleanDiffOutput_EmptyResponse_IsEmpty()
    {
        Assert.Equal(string.Empty, ConfigBackupService.CleanDiffOutput("diff all\r\n# "));
    }

    [Fact]
    public void SuggestedFileName_UsesBoardAndVersion()
    {
        string text = ConfigBackupService.CleanDiffOutput(RawDiff);
        var backup = new ConfigBackup(text, CliConfigFile.ParseIdentity(text), 5);

        Assert.Equal("SPEEDYBEEF7V3_4.5.1_20261129_1530.txt", backup.SuggestedFileName(new DateTime(2026, 11, 29, 15, 30, 0)));
    }

    [Fact]
    public void SavedDiff_IsRecognisedAsDiffByTheRestoreParser()
    {
        string text = ConfigBackupService.CleanDiffOutput(RawDiff);

        Assert.Equal(CliConfigKind.Diff, CliConfigFile.Parse(text.Split("\r\n")).Kind);
    }
}
