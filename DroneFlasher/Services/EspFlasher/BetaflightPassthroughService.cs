using System.Diagnostics;
using System.IO.Ports;
using System.Text;
using DroneFlasher.Infrastructure;

namespace DroneFlasher.Services.EspFlasher;

/// <summary>
/// Starts Betaflight serial passthrough to the receiver UART and sends the
/// ExpressLRS reboot-to-bootloader request. Never writes firmware.
/// </summary>
public class BetaflightPassthroughService
{
    private const int BetaflightCliBaudRate = 115200;
    private const int DefaultReceiverUartId = 1; // legacy identifier 1 = UART2
    private static readonly TimeSpan CliTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReceiverResponseTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Opens the FC VCP, enters CLI, detects the Serial-RX UART when possible, then
    /// runs "serialpassthrough". If the CLI does not answer, passthrough may already be
    /// active — the following ROM handshake decides whether the link works.
    /// </summary>
    public virtual async Task<bool> EnablePassthroughAsync(string portName, int? fallbackUartId, int baudRate, OperationReporter log, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(portName))
        {
            log.Error("COM-порт польотного контролера не вибрано.");
            return false;
        }

        try
        {
            using var serial = CreateSerialPort(portName, BetaflightCliBaudRate);
            log.Info($"Відкриваю {portName} для Betaflight CLI ({BetaflightCliBaudRate} baud)...");
            serial.Open();
            serial.DiscardInBuffer();
            serial.DiscardOutBuffer();

            serial.Write("#");
            string prompt = await ReadUntilCliPromptAsync(serial, CliTimeout, ct);

            if (!BetaflightCliParser.HasCliPrompt(prompt))
            {
                log.Warn("CLI не відповів. Можливо, passthrough уже активний — перевіримо зв'язок з ESP.");
                return true;
            }

            string? uart = BetaflightCliParser.TryGetRxUartFromSetting(await ExecuteCliCommandAsync(serial, "get rx_uart", ct))
                        ?? BetaflightCliParser.TryGetRxUartFromSerialConfig(await ExecuteCliCommandAsync(serial, "serial", ct));

            if (uart is null)
            {
                int fallback = fallbackUartId ?? DefaultReceiverUartId;
                uart = fallback.ToString();
                log.Warn($"UART Serial RX не визначено автоматично. Резервний ID {fallback} (зазвичай UART{fallback + 1}).");
            }
            else
            {
                log.Info($"UART для Serial RX: {uart}.");
            }

            string command = $"serialpassthrough {uart} {baudRate}";
            log.Info($"CLI: {command}");
            serial.Write(command + "\r\n");

            // Betaflight switches to forwarding and never returns to the prompt.
            await Task.Delay(250, ct);
            string reply = BetaflightCliParser.CleanConsoleText(serial.ReadExisting()).Trim();
            if (reply.Length > 0)
                log.Debug("Betaflight: " + reply.Replace("\r\n", " | ").Replace("\n", " | "));

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            log.Error($"Помилка Betaflight passthrough: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Sends the ROM training bytes followed by the CRSF "bl" frame and returns the target
    /// name the receiver prints before rebooting (null if none — not conclusive).
    /// </summary>
    public virtual async Task<string?> RequestReceiverBootloaderAsync(string portName, int baudRate, OperationReporter log, CancellationToken ct = default)
    {
        try
        {
            using var serial = CreateSerialPort(portName, baudRate);
            log.Info($"Запит bootloader приймача через {portName} @ {baudRate}...");
            serial.Open();
            serial.DiscardInBuffer();
            serial.DiscardOutBuffer();

            byte[] training = CrsfBootloader.BuildRomTrainingSequence();
            serial.Write(training, 0, training.Length);
            serial.BaseStream.Flush();
            await Task.Delay(200, ct);

            byte[] request = CrsfBootloader.BuildBootloaderRequest();
            serial.Write(request, 0, request.Length);
            serial.BaseStream.Flush();

            string response = await ReadReceiverResponseAsync(serial, ReceiverResponseTimeout, ct);
            return CrsfBootloader.ExtractReceiverTarget(response);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            log.Warn($"Запит bootloader приймача: {ex.Message}");
            return null;
        }
    }

    private static SerialPort CreateSerialPort(string portName, int baudRate) => new(portName, baudRate, Parity.None, 8, StopBits.One)
    {
        ReadTimeout = 100,
        WriteTimeout = 1500,
        NewLine = "\n",
        DtrEnable = false,
        RtsEnable = false,
        Encoding = Encoding.ASCII
    };

    private static async Task<string> ExecuteCliCommandAsync(SerialPort serial, string command, CancellationToken ct)
    {
        serial.DiscardInBuffer();
        serial.Write(command + "\r\n");
        return await ReadUntilCliPromptAsync(serial, CliTimeout, ct);
    }

    private static async Task<string> ReadUntilCliPromptAsync(SerialPort serial, TimeSpan timeout, CancellationToken ct)
    {
        var buffer = new StringBuilder();
        var sw = Stopwatch.StartNew();

        while (sw.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            if (serial.BytesToRead > 0)
            {
                buffer.Append(serial.ReadExisting());
                if (BetaflightCliParser.HasCliPrompt(buffer.ToString()))
                    break;
            }
            await Task.Delay(20, ct);
        }

        return buffer.ToString();
    }

    private static async Task<string> ReadReceiverResponseAsync(SerialPort serial, TimeSpan timeout, CancellationToken ct)
    {
        var buffer = new StringBuilder();
        var sw = Stopwatch.StartNew();

        while (sw.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            if (serial.BytesToRead > 0)
            {
                buffer.Append(serial.ReadExisting());
                if (buffer.ToString().Contains('\n'))
                    break;
            }
            await Task.Delay(20, ct);
        }

        return BetaflightCliParser.CleanConsoleText(buffer.ToString());
    }
}
