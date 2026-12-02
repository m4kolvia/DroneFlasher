using DroneFlasher.Infrastructure;
using DroneFlasher.Services.EspFlasher;
using DroneFlasher.Tests.Fakes;

namespace DroneFlasher.Tests.ServicesTests.EspFlasher;

public class ElrsFlashServiceTests : IDisposable
{
    private readonly string _firmware;

    public ElrsFlashServiceTests()
    {
        _firmware = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.bin");
        File.WriteAllBytes(_firmware, [0xE9, .. new byte[1024]]);
    }

    public void Dispose() => File.Delete(_firmware);

    private sealed class FakeRunner : IEsptoolRunner
    {
        public string ExecutablePath => "esptool.exe";
        public string ImageType { get; set; } = "ESP8266";
        public Queue<bool> WriteResults { get; } = new();
        public List<IReadOnlyList<string>> Calls { get; } = new();

        public Task<EsptoolResult> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, Action<string>? onLine, CancellationToken ct)
        {
            Calls.Add(arguments);
            return Task.FromResult(arguments[0] switch
            {
                "version" => new EsptoolResult(true, 0, "4.8.1", false),
                "image_info" => new EsptoolResult(true, 0, $"Detected image type: {ImageType}", false),
                _ when arguments.Contains("write_flash") => WriteResults.Count == 0 || WriteResults.Dequeue()
                    ? new EsptoolResult(true, 0, "Hash of data verified.", false)
                    : new EsptoolResult(false, 2, "A fatal error occurred", false),
                _ => throw new InvalidOperationException(string.Join(' ', arguments))
            });
        }
    }

    private sealed class FakePassthrough : BetaflightPassthroughService
    {
        public bool PassthroughOk { get; set; } = true;
        public int BootloaderRequests { get; private set; }
        public Action<int>? OnBootloaderRequest { get; set; }

        public override Task<bool> EnablePassthroughAsync(string portName, int? fallbackUartId, int baudRate, OperationReporter log, CancellationToken ct = default) =>
            Task.FromResult(PassthroughOk);

        public override Task<string?> RequestReceiverBootloaderAsync(string portName, int baudRate, OperationReporter log, CancellationToken ct = default)
        {
            BootloaderRequests++;
            OnBootloaderRequest?.Invoke(BootloaderRequests);
            return Task.FromResult<string?>("GENERIC_ESP8285_SX127X_900MHZ_RX");
        }
    }

    private static readonly ElrsFlashOptions FastOptions = new() { RebootSettleDelay = TimeSpan.Zero };

    private (ElrsFlashService Service, FakeRunner Runner, FakePassthrough Passthrough, FakeEspRomLink Rom) Create()
    {
        var runner = new FakeRunner();
        var passthrough = new FakePassthrough();
        var rom = new FakeEspRomLink();
        var service = new ElrsFlashService(new EspFlasherService(runner), passthrough, new EspRomClient(rom, EspRomTimings.Fast));
        return (service, runner, passthrough, rom);
    }

    private static IReadOnlyList<string>? WriteCall(FakeRunner runner, int index = 0) =>
        runner.Calls.Where(c => c.Contains("write_flash")).ElementAtOrDefault(index);

    [Fact]
    public async Task Run_HappyPath_WritesOnceWithNoResetNoSync()
    {
        var (service, runner, passthrough, _) = Create();

        var result = await service.RunAsync("COM5", _firmware, FastOptions, OperationReporter.Null);

        Assert.True(result.Success, result.Message);
        Assert.Equal(ElrsFlashStage.Done, result.Stage);
        Assert.Equal(EspChipFamily.Esp8266, result.Chip);
        Assert.Equal(1, passthrough.BootloaderRequests);

        var write = Assert.Single(runner.Calls, c => c.Contains("write_flash"));
        Assert.Contains("no_reset_no_sync", write);
        Assert.DoesNotContain(runner.Calls, c => c.Contains("chip_id") || c.Contains("flash_id"));
    }

    [Fact]
    public async Task Run_Esp32C3ElrsStub_WritesNativelyWithoutEsptool()
    {
        var (service, runner, _, rom) = Create();
        runner.ImageType = "ESP32-C3";
        rom.MagicValue = 0x1B31506F;
        rom.ElrsStub = true;

        var result = await service.RunAsync("COM5", _firmware, FastOptions, OperationReporter.Null);

        Assert.True(result.Success, result.Message);
        Assert.Equal(EspChipFamily.Esp32C3, result.Chip);
        Assert.True(rom.StubCommitted);
        Assert.Equal(File.ReadAllBytes(_firmware), rom.StubWritten.ToArray());
        Assert.Null(WriteCall(runner));
    }

    [Fact]
    public async Task Run_Esp32C3ElrsStubDiesMidWrite_FailsWithoutCommitOrEsptool()
    {
        var (service, runner, _, rom) = Create();
        runner.ImageType = "ESP32-C3";
        rom.MagicValue = 0x1B31506F;
        rom.ElrsStub = true;
        rom.StubDiesAfterBlocks = 0;

        var result = await service.RunAsync("COM5", _firmware, FastOptions, OperationReporter.Null);

        Assert.False(result.Success);
        Assert.Equal(ElrsFlashStage.Write, result.Stage);
        Assert.False(rom.StubCommitted);
        Assert.Null(WriteCall(runner));
    }

    [Fact]
    public async Task Run_Esp32WithoutElrsStub_FallsBackToEsptool()
    {
        var (service, runner, _, rom) = Create();
        runner.ImageType = "ESP32-C3";
        rom.MagicValue = 0x1B31506F;

        var result = await service.RunAsync("COM5", _firmware, FastOptions, OperationReporter.Null);

        Assert.True(result.Success, result.Message);
        Assert.NotNull(WriteCall(runner));
    }

    [Fact]
    public async Task Run_FirstWriteFails_RetriesWithoutStub()
    {
        var (service, runner, _, _) = Create();
        runner.WriteResults.Enqueue(false);
        runner.WriteResults.Enqueue(true);

        var result = await service.RunAsync("COM5", _firmware, FastOptions, OperationReporter.Null);

        Assert.True(result.Success, result.Message);
        Assert.DoesNotContain("--no-stub", WriteCall(runner, 0)!);
        Assert.Contains("--no-stub", WriteCall(runner, 1)!);
    }

    [Fact]
    public async Task Run_ReceiverIgnoresFirstBootloaderRequest_RetriesAndFlashes()
    {
        var (service, runner, passthrough, rom) = Create();
        rom.Dead = true;
        passthrough.OnBootloaderRequest = n => rom.Dead = n < 3; // enters bootloader on the 3rd request

        var result = await service.RunAsync("COM5", _firmware, FastOptions, OperationReporter.Null);

        Assert.True(result.Success, result.Message);
        Assert.Equal(3, passthrough.BootloaderRequests);
        Assert.NotNull(WriteCall(runner));
    }

    [Fact]
    public async Task Run_RomSilent_GivesUpAfterConfiguredAttempts()
    {
        var (service, runner, passthrough, rom) = Create();
        rom.Dead = true;

        var result = await service.RunAsync("COM5", _firmware, FastOptions with { BootloaderAttempts = 2 }, OperationReporter.Null);

        Assert.False(result.Success);
        Assert.Equal(2, passthrough.BootloaderRequests);
        Assert.Null(WriteCall(runner));
    }

    [Fact]
    public async Task Run_ChipMismatch_NeverWrites()
    {
        var (service, runner, _, rom) = Create();
        runner.ImageType = "ESP32";
        rom.MagicValue = 0xFFF0C101; // hardware is ESP8266

        var result = await service.RunAsync("COM5", _firmware, FastOptions, OperationReporter.Null);

        Assert.False(result.Success);
        Assert.Equal(ElrsFlashStage.Compatibility, result.Stage);
        Assert.Null(WriteCall(runner));
    }

    [Fact]
    public async Task Run_RomSilent_FailsAtHandshakeWithoutWriting()
    {
        var (service, runner, _, rom) = Create();
        rom.Dead = true;

        var result = await service.RunAsync("COM5", _firmware, FastOptions, OperationReporter.Null);

        Assert.False(result.Success);
        Assert.Equal(ElrsFlashStage.RomHandshake, result.Stage);
        Assert.Null(WriteCall(runner));
    }

    [Fact]
    public async Task Run_DiagnosticsOnly_StopsBeforeWrite()
    {
        var (service, runner, _, _) = Create();

        var result = await service.RunAsync("COM5", _firmware, FastOptions with { WriteFirmware = false }, OperationReporter.Null);

        Assert.True(result.Success, result.Message);
        Assert.Null(WriteCall(runner));
    }

    [Fact]
    public async Task Run_InvalidImage_FailsValidationBeforeTouchingFc()
    {
        var (service, _, passthrough, _) = Create();
        File.WriteAllBytes(_firmware, [0x1F, 0x8B, .. new byte[200]]);

        var result = await service.RunAsync("COM5", _firmware, FastOptions, OperationReporter.Null);

        Assert.False(result.Success);
        Assert.Equal(ElrsFlashStage.Validation, result.Stage);
        Assert.Equal(0, passthrough.BootloaderRequests);
    }
}
