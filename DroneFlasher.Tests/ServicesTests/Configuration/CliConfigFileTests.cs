using DroneFlasher.Services.Configuration;

namespace DroneFlasher.Tests.ServicesTests.Configuration;

public class CliConfigFileTests
{
    private static readonly string[] DiffAll =
    [
        "# diff all",
        "",
        "# version",
        "# Betaflight / STM32F7X2 (S7X2) 4.5.1 Oct 12 2024 / 06:37:22 (77d01ba3b) MSP API: 1.46",
        "# config rev: 1b5a3f2",
        "# board: manufacturer_id: SPBE, board_name: SPEEDYBEEF7V3",
        "",
        "# start the command batch",
        "batch start",
        "",
        "# reset configuration to default settings",
        "defaults nosave",
        "",
        "board_name SPEEDYBEEF7V3",
        "set name = UNKNOWN",
        "feature -AIRMODE",
        "profile 0",
        "set p_pitch = 50",
        "save"
    ];

    [Fact]
    public void Parse_DiffAll_DetectsKindVersionAndBoard()
    {
        var file = CliConfigFile.Parse(DiffAll);

        Assert.Equal(CliConfigKind.Diff, file.Kind);
        Assert.True(file.ResetsToDefaults);
        Assert.Equal("Betaflight", file.Identity.Firmware);
        Assert.Equal("STM32F7X2", file.Identity.Mcu);
        Assert.Equal("4.5.1", file.Identity.Version);
        Assert.Equal("4.5", file.Identity.MinorVersion);
        Assert.Equal("SPEEDYBEEF7V3", file.Identity.BoardName);
    }

    [Fact]
    public void Parse_Dump_DetectsDumpKind()
    {
        var file = CliConfigFile.Parse(["# dump all", "# Betaflight / STM32F405 (S405) 4.4.3 Jan 1 2024", "set x = 1"]);
        Assert.Equal(CliConfigKind.Dump, file.Kind);
        Assert.False(file.ResetsToDefaults);
    }

    [Fact]
    public void Parse_PlainCommands_IsUnknownWithoutIdentity()
    {
        var file = CliConfigFile.Parse(["set x = 1", "feature AIRMODE"]);
        Assert.Equal(CliConfigKind.Unknown, file.Kind);
        Assert.Null(file.Identity.Version);
    }

    [Fact]
    public void FindMismatches_SamePatchSeriesAndBoard_IsCompatible()
    {
        var file = new FirmwareIdentity("Betaflight", "STM32F7X2", "4.5.1", "SPEEDYBEEF7V3");
        var board = CliConfigFile.ParseIdentity(
            "# Betaflight / STM32F7X2 (S7X2) 4.5.2 Mar 1 2025 / 10:00:00 (abc) MSP API: 1.46\r\n# board: manufacturer_id: SPBE, board_name: SPEEDYBEEF7V3\r\n# ");

        Assert.Empty(CliConfigFile.FindMismatches(file, board));
    }

    [Fact]
    public void FindMismatches_DifferentBoardAndMinorVersion_ReportsBoth()
    {
        var file = new FirmwareIdentity("Betaflight", "STM32F7X2", "4.5.1", "SPEEDYBEEF7V3");
        var board = new FirmwareIdentity("Betaflight", "STM32F7X2", "4.4.3", "MATEKF722");

        var issues = CliConfigFile.FindMismatches(file, board);

        Assert.Equal(2, issues.Count);
        Assert.Contains(issues, i => i.Contains("4.4.3"));
        Assert.Contains(issues, i => i.Contains("MATEKF722"));
    }

    [Fact]
    public void Filter_DropsBatchDefaultsSaveAndPastedReadOnlyCommands()
    {
        string[] lines = [.. DiffAll, "diff all", "dump", "version", "status", "dfu", "msc"];

        var commands = CliCommandFilter.GetValidCommands(lines);

        Assert.Equal(["board_name SPEEDYBEEF7V3", "set name = UNKNOWN", "feature -AIRMODE", "profile 0", "set p_pitch = 50"], commands);
    }

    [Fact]
    public void CommandPlan_Diff_StartsWithDefaultsNosaveThenFileCommands()
    {
        var plan = CliCommandFilter.GetCommandPlan(DiffAll);

        Assert.Equal(
            ["defaults nosave", "board_name SPEEDYBEEF7V3", "set name = UNKNOWN", "feature -AIRMODE", "profile 0", "set p_pitch = 50"],
            plan);
    }

    [Fact]
    public void CommandPlan_PlainDefaults_IsSentAsNosaveToAvoidRebootMidUpload()
    {
        var plan = CliCommandFilter.GetCommandPlan(["defaults", "set x = 1", "save"]);
        Assert.Equal(["defaults nosave", "set x = 1"], plan);
    }

    [Fact]
    public void CommandPlan_DumpWithoutDefaults_IsUnchanged()
    {
        string[] dump = ["# dump all", "set x = 1", "feature AIRMODE"];
        Assert.Equal(CliCommandFilter.GetValidCommands(dump), CliCommandFilter.GetCommandPlan(dump));
    }

    [Fact]
    public void CommandPlan_OnlyDefaultsAndComments_HasNothingToSend()
    {
        Assert.Empty(CliCommandFilter.GetCommandPlan(["# comment", "defaults nosave", "save"]));
    }

    [Fact]
    public void ContainsError_IgnoresEchoOfCommandWithErrorLikeWords()
    {
        // Old behaviour flagged this as an error because the echoed value contains "UNKNOWN".
        Assert.False(CliResponseParser.ContainsError("set name = UNKNOWN\r\n# ", "set name = UNKNOWN"));
        Assert.True(CliResponseParser.ContainsError("set foo = 1\r\n###ERROR IN set: INVALID NAME: foo###\r\n# ", "set foo = 1"));
    }

    [Theory]
    [InlineData("save\r\nSaving\r\nRebooting", false)]
    [InlineData("save\r\n###ERROR IN save: PLEASE FIX ERRORS THEN 'SAVE'###\r\n# ", true)]
    [InlineData("", false)]
    public void IsSaveRejected_DetectsBetaflightBatchErrorRefusal(string response, bool expected) =>
        Assert.Equal(expected, CliResponseParser.IsSaveRejected(response));
}
