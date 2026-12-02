using System.Globalization;
using System.Text.RegularExpressions;
using DroneFlasher.Infrastructure;

namespace DroneFlasher.Services.EspFlasher;

public sealed record EspWriteRequest(
    string PortName,
    string FirmwarePath,
    EspChipFamily Chip,
    uint FlashOffset,
    int BaudRate,
    bool UseStub,
    bool EsptoolSyncs = false);

/// <summary>Thin, typed wrapper around esptool commands used for ELRS receivers.</summary>
public sealed class EspFlasherService
{
    private static readonly TimeSpan ShortCommandTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromMinutes(4);

    private readonly IEsptoolRunner _runner;

    public EspFlasherService(IEsptoolRunner runner)
    {
        _runner = runner;
    }

    public string EsptoolPath => _runner.ExecutablePath;

    public async Task<bool> CheckVersionAsync(OperationReporter log, CancellationToken ct = default)
    {
        EsptoolResult result = await _runner.RunAsync(["version"], ShortCommandTimeout, line => log.Debug(line), ct);
        return result.Success;
    }

    /// <summary>Uses esptool image_info to determine which chip family a .bin targets.</summary>
    public async Task<EspChipFamily?> GetImageChipAsync(string firmwarePath, OperationReporter log, CancellationToken ct = default)
    {
        EsptoolResult result = await _runner.RunAsync(["image_info", firmwarePath], ShortCommandTimeout, line => log.Debug(line), ct);
        if (!result.Success)
            return null;

        return ParseImageChip(result.Output);
    }

    public static EspChipFamily ParseImageChip(string output)
    {
        Match match = Regex.Match(output ?? string.Empty,
            @"(?im)(?:Detected image type:|Chip ID:\s*\d+\s*\(|Chip is\s+)\s*(ESP[^\r\n() ]+)",
            RegexOptions.CultureInvariant);

        return match.Success ? EspChip.FromName(match.Groups[1].Value) : EspChipFamily.Unknown;
    }

    /// <summary>
    /// Writes the image. The ROM link must already be synced (see <see cref="EspRomClient"/>),
    /// hence --before no_reset_no_sync: esptool skips its own reset/sync, which is what fails
    /// through Betaflight passthrough, and talks to the loader at the passthrough baud directly.
    /// </summary>
    public async Task<EsptoolResult> WriteFlashAsync(EspWriteRequest request, OperationReporter reporter, OperationReporter log, CancellationToken ct = default)
    {
        IReadOnlyList<string> args = BuildWriteFlashArguments(request);
        log.Debug("esptool " + string.Join(' ', args));

        return await _runner.RunAsync(args, WriteTimeout, line =>
        {
            int? percent = TryParseProgress(line);
            if (percent is not null)
                reporter.Status($"Запис ELRS: {percent}% (не вимикайте живлення!)");
            else if (IsNoteworthyOutput(line))
                log.Trace(line);
            else
                log.Debug(line);
        }, ct);
    }

    /// <summary>esptool lines worth showing to the user; everything else is debug detail.</summary>
    private static bool IsNoteworthyOutput(string line) =>
        line.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0
        || line.StartsWith("Chip is", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("Wrote", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("Hash of data", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<string> BuildWriteFlashArguments(EspWriteRequest request)
    {
        var args = new List<string>();

        if (request.Chip != EspChipFamily.Unknown)
        {
            args.Add("--chip");
            args.Add(request.Chip.ToEsptoolName());
        }

        args.AddRange(
        [
            "--port", request.PortName,
            "--baud", request.BaudRate.ToString(CultureInfo.InvariantCulture),
            // EsptoolSyncs: ELRS ESP32 receivers run a flasher stub inside the firmware
            // (serialUpdate). esptool must SYNC itself to detect it ("Stub is already running")
            // and skip uploading its own stub — same as ELRS binary_flash.upload_esp32_bf().
            "--before", request.EsptoolSyncs ? "no_reset" : "no_reset_no_sync",
            // soft_reset is only supported on ESP8266; elsewhere the user power-cycles anyway.
            "--after", request.Chip == EspChipFamily.Esp8266 ? "soft_reset" : "no_reset"
        ]);

        if (!request.UseStub)
            args.Add("--no-stub");

        args.Add("write_flash");
        args.Add("0x" + request.FlashOffset.ToString("X", CultureInfo.InvariantCulture));
        args.Add(request.FirmwarePath);
        return args;
    }

    /// <summary>Parses "Writing at 0x00010000... (45 %)".</summary>
    public static int? TryParseProgress(string line)
    {
        Match match = Regex.Match(line ?? string.Empty, @"Writing at 0x[0-9a-fA-F]+.*?\((\d{1,3})\s*%\)");
        return match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }
}
