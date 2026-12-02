using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DroneFlasher.Services;

public sealed class ElrsDiagnosticsService
{
    private readonly EspFlasherService _espFlasher;
    private readonly BetaflightPassthroughService _passthrough;

    public event Action<string>? OnLogMessage;

    public ElrsDiagnosticsService(
        EspFlasherService espFlasher,
        BetaflightPassthroughService? passthrough = null)
    {
        _espFlasher = espFlasher
            ?? throw new ArgumentNullException(nameof(espFlasher));

        _passthrough = passthrough
            ?? new BetaflightPassthroughService();

        _espFlasher.OnLogMessage += ForwardLog;
        _passthrough.OnLogMessage += ForwardLog;
    }

    public async Task<bool> RunReceiverPreflightAsync(
        string firmwarePath,
        string portName,
        int? fallbackUartId = 1,
        int passthroughBaudRate = 420000,
        CancellationToken cancellationToken = default)
    {
        Log("========== ПОЧАТОК ДІАГНОСТИКИ ELRS ==========");

        // 1. Перевіряємо всі початкові умови.
        Log("[1/8] Перевірка вхідних параметрів.");

        bool inputsValid = true;

        if (string.IsNullOrWhiteSpace(firmwarePath))
        {
            Log("✖ Шлях до BIN-файлу не вказано.");
            inputsValid = false;
        }

        if (string.IsNullOrWhiteSpace(portName))
        {
            Log("✖ COM-порт польотного контролера не вказано.");
            inputsValid = false;
        }

        if (passthroughBaudRate <= 0)
        {
            Log("✖ Швидкість UART повинна бути більшою за 0.");
            inputsValid = false;
        }

        if (fallbackUartId < 0)
        {
            Log("✖ Резервний ID UART не може бути від'ємним.");
            inputsValid = false;
        }

        // Обидві перевірки виконуються незалежно.
        bool esptoolExists = _espFlasher.CheckInstallation();
        bool firmwareExists = _espFlasher.CheckFirmwareFile(firmwarePath);

        if (!inputsValid || !esptoolExists || !firmwareExists)
        {
            Log("✖ Початкові перевірки не пройдено. " +
                "З'єднання з приймачем не розпочинається.");
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();

        // 2. Перевіряємо фактичний запуск esptool.
        Log("[2/8] Перевірка запуску esptool.");

        bool esptoolRuns =
            await _espFlasher.CheckVersionAsync(cancellationToken);

        if (!esptoolRuns)
        {
            Log("✖ esptool не пройшов перевірку запуску.");
            return false;
        }

        Log("✔ esptool запускається.");

        cancellationToken.ThrowIfCancellationRequested();

        // 3. Перевіряємо структуру BIN та цільовий тип чипа.
        Log("[3/8] Аналіз BIN-файлу.");

        var (firmwareValid, firmwareChipType) =
            await _espFlasher.GetFirmwareInfoAsync(
                firmwarePath,
                cancellationToken);

        if (!firmwareValid)
        {
            Log("✖ esptool не зміг прочитати метадані прошивки.");
            return false;
        }

        string firmwareFamily = NormalizeChipFamily(firmwareChipType);

        if (firmwareFamily == "UNKNOWN")
        {
            Log(
                $"✖ Не вдалося визначити тип чипа прошивки. " +
                $"Отримане значення: '{firmwareChipType}'. " +
                "Перевірку сумісності продовжувати небезпечно.");

            return false;
        }

        Log($"✔ Тип чипа прошивки: {firmwareChipType}");
        Log($"✔ Сімейство прошивки: {firmwareFamily}");

        cancellationToken.ThrowIfCancellationRequested();

        // 4. Вмикаємо Betaflight passthrough.
        Log("[4/8] Ініціалізація Betaflight passthrough.");

        bool passthroughOk =
            await _passthrough.EnablePassthroughAsync(
                portName,
                fallbackUartId,
                passthroughBaudRate,
                cancellationToken);

        if (!passthroughOk)
        {
            Log("✖ Не вдалося ініціалізувати passthrough.");
            return false;
        }

        Log("✔ Команду passthrough надіслано.");

        cancellationToken.ThrowIfCancellationRequested();

        // 5. Надсилаємо ініціалізацію bootloader.
        Log("[5/8] Ініціалізація bootloader приймача.");

        string? receiverTarget =
            await _passthrough.EnterReceiverBootloaderAsync(
                portName,
                passthroughBaudRate,
                cancellationToken);

        if (string.IsNullOrWhiteSpace(receiverTarget))
        {
            Log(
                "⚠ Назву приймача не отримано. " +
                "Це ще не доводить відсутність зв'язку. " +
                "Наступний крок — перевірка chip_id.");
        }
        else
        {
            Log($"✔ Отримано відповідь: {receiverTarget}");
        }

        cancellationToken.ThrowIfCancellationRequested();

        // 6. Перевіряємо відповідь фізичного чипа.
        Log("[6/8] Зчитування Hardware Chip ID.");

        var (chipIdOk, hardwareChipType) =
            await _espFlasher.ReadChipIdAsync(
                portName,
                chip: null,
                baudRate: passthroughBaudRate,
                cancellationToken);

        if (!chipIdOk)
        {
            Log(
                "✖ esptool не зміг отримати chip_id. " +
                "Перевірте COM-порт, живлення приймача, " +
                "підключення UART і режим bootloader.");

            return false;
        }

        string hardwareFamily = NormalizeChipFamily(hardwareChipType);

        Log($"Отриманий тип апаратного чипа: {hardwareChipType}");

        if (hardwareFamily == "UNKNOWN")
        {
            Log(
                "✖ Команду chip_id виконано, але тип чипа " +
                "не вдалося розпізнати. Сумісність не підтверджено.");

            return false;
        }

        Log($"Сімейство апаратного чипа: {hardwareFamily}");

        // 7. Перевіряємо сумісність.
        Log("[7/8] Перевірка сумісності.");

        if (!string.Equals(
                firmwareFamily,
                hardwareFamily,
                StringComparison.OrdinalIgnoreCase))
        {
            Log(
                "✖ НЕСУМІСНІСТЬ: " +
                $"прошивка — {firmwareChipType} ({firmwareFamily}), " +
                $"приймач — {hardwareChipType} ({hardwareFamily}).");

            Log("Запис прошивки заборонено.");
            return false;
        }

        Log("✔ Сімейства чипів збігаються.");

        cancellationToken.ThrowIfCancellationRequested();

        // 8. Перевіряємо доступність SPI Flash.
        Log("[8/8] Зчитування SPI Flash ID.");

        bool flashOk = await _espFlasher.ReadFlashIdAsync(
            portName,
            chip: null,
            baudRate: passthroughBaudRate,
            cancellationToken);

        if (!flashOk)
        {
            Log(
                "✖ Не вдалося прочитати SPI Flash ID. " +
                "Діагностику зупинено.");

            return false;
        }

        Log("✔ SPI Flash відповіла.");
        Log("========== ДІАГНОСТИКУ ПРОЙДЕНО ==========");
        Log("✔ Файл прошивки перевірено.");
        Log("✔ Тип чипа визначено.");
        Log("✔ Сумісність підтверджено.");
        Log("✔ Доступність SPI Flash підтверджено.");
        Log("ℹ Запис прошивки НЕ виконувався.");

        return true;
    }

    private static string NormalizeChipFamily(string chipType)
    {
        if (string.IsNullOrWhiteSpace(chipType))
            return "UNKNOWN";

        string compact = Regex.Replace(
            chipType.ToUpperInvariant(),
            @"[^A-Z0-9]",
            string.Empty);

        // ESP8266 та ESP8285 часто визначаються як одне сімейство.
        if (compact.Contains("ESP8266") ||
            compact.Contains("ESP8285"))
        {
            return "ESP8266/ESP8285";
        }

        // Відокремлюємо варіанти ESP32, щоб не вважати,
        // наприклад, ESP32-S3 сумісним із базовим ESP32.
        Match variantMatch = Regex.Match(
            compact,
            @"ESP32(?:S\d{1,2}|C\d{1,2}|H\d{1,2}|P\d{1,2})");

        if (variantMatch.Success)
            return variantMatch.Value;

        // Маркування на кшталт ESP32-D0WD-V3 належить базовому ESP32.
        if (compact.Contains("ESP32"))
            return "ESP32";

        return "UNKNOWN";
    }

    private void ForwardLog(string message)
    {
        OnLogMessage?.Invoke(message);
    }

    private void Log(string message)
    {
        OnLogMessage?.Invoke($"[Diagnostics] {message}");
    }
}