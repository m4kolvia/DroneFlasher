using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DroneFlasher.Helpers;
using DroneFlasher.Infrastructure;
using DroneFlasher.Models;
using DroneFlasher.Services.Configuration;
using DroneFlasher.Services.EspFlasher;
using DroneFlasher.Services.Firmware;
using DroneFlasher.Services.Notifications;
using DroneFlasher.Services.Pipeline;
using DroneFlasher.Services.Usb;
using Microsoft.Win32;

namespace DroneFlasher.ViewModels;

/// <summary>
/// UI state and commands. All device work is delegated to <see cref="FlashPipeline"/>
/// and the individual services; this class only decides *when* to run them.
/// </summary>
public class MainViewModel : BaseViewModel
{
    private const int MaxLogEntries = 1500;
    private const string AwaitingDfuDevice = "DFU_DEVICE";

    private readonly FlashPipeline _pipeline;
    private readonly DfuService _dfuService;
    private readonly DfuWatcherService _dfuWatcher;
    private readonly FlightControllerWatcherService _fcWatcher;
    private readonly ElrsFlashService _elrsService;
    private readonly EspFlasherService _espFlasher;
    private readonly SoundNotificationService? _sounds;
    private readonly ConfigBackupService? _configBackup;

    private readonly DispatcherTimer _scanTimer;
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private CancellationTokenSource? _runCts;
    private string? _deviceAwaitingDisconnect;
    private bool _isScanning;
    private bool _finalStatusSet; // ignore late Progress<string> posts once a run has a final status

    /// <summary>
    /// Auto mode starts only after a device has been seen on this many consecutive scans
    /// (500 ms apart). A USB device that blips for a moment (re-enumeration after USB
    /// power-saving, a flaky cable, a phantom COM entry) must never start a flash.
    /// </summary>
    internal const int StableScansRequired = 3;
    private const string DfuDetectionKey = "\u0000DFU";
    private string? _pendingDetection;
    private int _pendingDetectionCount;

    /// <summary>What the console shows (debug detail filtered out unless <see cref="ShowDebugLog"/>).</summary>
    public ObservableCollection<LogEntry> LogEntries { get; } = new();

    /// <summary>Everything, including debug detail — this is what "Копіювати" puts on the clipboard.</summary>
    private readonly List<LogEntry> _allLogEntries = new();

    public ICommand CopyLogCommand { get; }
    public ICommand ClearLogCommand { get; }
    public ICommand SelectDumpCommand { get; }
    public ICommand SelectFirmwareCommand { get; }
    public ICommand SelectElrsCommand { get; }
    public ICommand ClearFirmwareCommand { get; }
    public ICommand ClearDumpCommand { get; }
    public ICommand ClearElrsCommand { get; }
    public ICommand ManualFlashCommand { get; }
    public ICommand ToggleAutoFlashCommand { get; }
    public ICommand TestDfuCommand { get; }
    public ICommand RunDiagnosticsCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand ReadDiffCommand { get; }

    public MainViewModel(
        FlashPipeline pipeline,
        DfuService dfuService,
        DfuWatcherService dfuWatcherService,
        FlightControllerWatcherService fcWatcherService,
        ElrsFlashService elrsService,
        EspFlasherService espFlasher,
        SoundNotificationService? sounds = null,
        ConfigBackupService? configBackup = null)
    {
        _sounds = sounds;
        _configBackup = configBackup;
        _pipeline = pipeline;
        _dfuService = dfuService;
        _dfuWatcher = dfuWatcherService;
        _fcWatcher = fcWatcherService;
        _elrsService = elrsService;
        _espFlasher = espFlasher;

        _scanTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _scanTimer.Tick += ScanTimer_Tick;

        CopyLogCommand = new RelayCommand(_ => CopyEntireLog());
        ClearLogCommand = new RelayCommand(_ => ClearLog());
        SelectFirmwareCommand = new RelayCommand(_ => SelectFile(p => FirmwarePath = p, "HEX files (*.hex)|*.hex"));
        SelectDumpCommand = new RelayCommand(_ => SelectFile(p => DumpPath = p, "Конфігурація Betaflight (*.txt;*.diff;*.dump;*.cli)|*.txt;*.diff;*.dump;*.cli|All files (*.*)|*.*"));
        SelectElrsCommand = new RelayCommand(_ => SelectFile(p => ElrsPath = p, "BIN files (*.bin)|*.bin"));
        ClearFirmwareCommand = new RelayCommand(_ => FirmwarePath = string.Empty, _ => !string.IsNullOrEmpty(FirmwarePath));
        ClearDumpCommand = new RelayCommand(_ => DumpPath = string.Empty, _ => !string.IsNullOrEmpty(DumpPath));
        ClearElrsCommand = new RelayCommand(_ => ElrsPath = string.Empty, _ => !string.IsNullOrEmpty(ElrsPath));
        ManualFlashCommand = new RelayCommand(async _ => await ExecuteManualFlashAsync(), _ => !IsBusy);
        ToggleAutoFlashCommand = new RelayCommand(_ => IsAutoFlashEnabled = !IsAutoFlashEnabled);
        TestDfuCommand = new RelayCommand(async _ => await ExecuteTestDfuAsync(), _ => !IsBusy);
        RunDiagnosticsCommand = new RelayCommand(async _ => await ExecuteElrsDiagnosticsAsync(), _ => !IsBusy);
        CancelCommand = new RelayCommand(_ => _runCts?.Cancel(), _ => IsBusy);
        ReadDiffCommand = new RelayCommand(async _ => await ExecuteReadDiffAsync(), _ => !IsBusy && _configBackup is not null);
    }

    /// <summary>One-time startup work (kept out of the constructor so the VM is cheap to create and test).</summary>
    public async Task InitializeAsync()
    {
        AddLog("[STARTUP] Перевірка esptool.exe...", LogLevel.Gray);
        try
        {
            string path = await Task.Run(EsptoolBootstrap.Initialize);
            bool ok = await _espFlasher.CheckVersionAsync(OperationReporter.Null);
            AddLog(ok ? $"[STARTUP] ✓ esptool готовий ({new FileInfo(path).Length:N0} байт)." : "[STARTUP] ✖ esptool.exe не вдалося запустити.",
                ok ? LogLevel.Success : LogLevel.Error);
        }
        catch (Exception ex)
        {
            AddLog($"[STARTUP] ✖ Помилка підготовки esptool: {ex.Message}", LogLevel.Error);
        }
    }

    #region Bindable properties

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetField(ref _isBusy, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    private string _statusText = "Очікування налаштувань...";
    public string StatusText
    {
        get => _statusText;
        set => SetField(ref _statusText, value);
    }

    private Brush _statusBrush = Brushes.Gray;
    public Brush StatusBrush
    {
        get => _statusBrush;
        set => SetField(ref _statusBrush, value);
    }

    private bool _showDebugLog;
    /// <summary>"Детально": also show raw tool output and protocol traces in the console.</summary>
    public bool ShowDebugLog
    {
        get => _showDebugLog;
        set
        {
            if (!SetField(ref _showDebugLog, value)) return;
            LogEntries.Clear();
            foreach (LogEntry entry in _allLogEntries.Where(IsVisible))
                LogEntries.Add(entry);
        }
    }

    private bool _isAutoFlashEnabled;
    public bool IsAutoFlashEnabled
    {
        get => _isAutoFlashEnabled;
        set
        {
            if (!SetField(ref _isAutoFlashEnabled, value)) return;

            _deviceAwaitingDisconnect = null;
            ValidateAndSetStatus();

            ResetPendingDetection();
            if (value) _scanTimer.Start();
            else _scanTimer.Stop();
        }
    }

    private string _firmwarePath = string.Empty;
    public string FirmwarePath
    {
        get => _firmwarePath;
        set => SetPath(ref _firmwarePath, value);
    }

    private string _dumpPath = string.Empty;
    public string DumpPath
    {
        get => _dumpPath;
        set => SetPath(ref _dumpPath, value);
    }

    private string _elrsPath = string.Empty;
    public string ElrsPath
    {
        get => _elrsPath;
        set => SetPath(ref _elrsPath, value);
    }

    private void SetPath(ref string field, string? value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        string sanitized = value?.Trim().Trim('"') ?? string.Empty;
        if (!SetField(ref field, sanitized, name)) return;

        if (IsAutoFlashEnabled && !IsBusy && string.IsNullOrEmpty(_deviceAwaitingDisconnect))
            ValidateAndSetStatus();

        CommandManager.InvalidateRequerySuggested();
    }

    private FlashJob CurrentJob => new(FirmwarePath, DumpPath, ElrsPath);

    #endregion

    #region Operations

    /// <summary>Runs <paramref name="operation"/> exclusively with busy state, cancellation and uniform error reporting.</summary>
    private async Task RunExclusiveAsync(Func<OperationReporter, CancellationToken, Task> operation, string failurePrefix, Action? onFailure = null)
    {
        if (!await _runLock.WaitAsync(0)) return;

        IsBusy = true;
        ClearLog();
        _runCts = new CancellationTokenSource();
        _finalStatusSet = false;

        var reporter = new OperationReporter(
            new Progress<string>(msg => { if (!_finalStatusSet) UpdateStatus(msg, Brushes.Orange); }),
            new Progress<LogEntry>(AddLogEntry));

        try
        {
            await operation(reporter, _runCts.Token);
        }
        catch (OperationCanceledException)
        {
            SetFinalStatus("Операцію скасовано.", Brushes.Orange);
            AddLog("[PIPELINE] Скасовано користувачем.", LogLevel.Warning);
            _deviceAwaitingDisconnect = null;
        }
        catch (Exception ex)
        {
            SetFinalStatus($"{failurePrefix}: {ex.Message}", Brushes.IndianRed);
            AddLog($"[PIPELINE] ✖ {ex.Message}", LogLevel.Error);
            _deviceAwaitingDisconnect = null;
            onFailure?.Invoke();
        }
        finally
        {
            _runCts.Dispose();
            _runCts = null;
            IsBusy = false;
            _runLock.Release();
        }
    }

    /// <param name="trigger">Why auto mode started (logged after the console is cleared, so it stays visible).</param>
    private Task ExecutePipelineAsync(string? portName, params LogEntry[] trigger) => RunExclusiveAsync(async (reporter, ct) =>
    {
        foreach (LogEntry entry in trigger)
            AddLogEntry(entry);

        FlashJob job = CurrentJob;
        if (job.IsEmpty)
        {
            SetFinalStatus("Оберіть файл для роботи!", Brushes.Orange);
            return;
        }

        PipelineResult result = await _pipeline.RunAsync(job, portName, reporter, ct);

        if (IsAutoFlashEnabled)
        {
            SetFinalStatus("ГОТОВО! ВІД'ЄДНАЙТЕ ПРИСТРІЙ", result.HasWarnings ? Brushes.Gold : Brushes.LimeGreen);
            _deviceAwaitingDisconnect = result.LastPortName ?? AwaitingDfuDevice;
        }
        else
        {
            SetFinalStatus(result.Summary, result.HasWarnings ? Brushes.Gold : Brushes.LimeGreen);
            _deviceAwaitingDisconnect = null;
        }

        AddLog("[PIPELINE] " + result.Summary, result.HasWarnings ? LogLevel.Warning : LogLevel.Success);
        _sounds?.Notify(SoundEvent.DroneCompleted);
    }, "ЗБІЙ", onFailure: OnPipelineFailed);

    /// <summary>
    /// A drone that failed must not be retried in a loop by auto mode (with an error sound every
    /// cycle): wait until it is unplugged, exactly like after a success.
    /// </summary>
    private void OnPipelineFailed()
    {
        _sounds?.Notify(SoundEvent.DroneFailed);

        if (IsAutoFlashEnabled)
        {
            _deviceAwaitingDisconnect = AwaitingDfuDevice;
            AddLog("[AUTO] Від'єднайте цей дрон — наступний буде оброблено після підключення.", LogLevel.Warning);
        }
    }

    private async Task ExecuteManualFlashAsync()
    {
        if (IsBusy) return;
        bool resumeTimer = IsAutoFlashEnabled;
        _scanTimer.Stop();

        try
        {
            string[] ports = await _fcWatcher.GetFlightControllerPortsAsync();
            if (ports.Length > 0)
            {
                await ExecutePipelineAsync(ports[0]);
                return;
            }

            if (CurrentJob.HasFirmware && await _dfuWatcher.IsDeviceInDfuModeAsync())
            {
                await ExecutePipelineAsync(portName: null);
                return;
            }

            UpdateStatus("Помилка: дрон не знайдено (перевірте підключення)!", Brushes.IndianRed);
        }
        finally
        {
            if (resumeTimer && IsAutoFlashEnabled) _scanTimer.Start();
        }
    }

    private Task ExecuteTestDfuAsync() => RunExclusiveAsync(async (reporter, ct) =>
    {
        UpdateStatus("Пошук COM-порту...", Brushes.Orange);
        string? port = (await _fcWatcher.GetFlightControllerPortsAsync(ct)).FirstOrDefault();
        if (port is null)
        {
            SetFinalStatus("✖ COM-порт не знайдено", Brushes.IndianRed);
            return;
        }

        bool ready = await _dfuService.EnterBootloaderAndWaitAsync(port, reporter, ct);
        SetFinalStatus(ready ? "✔ Тест успішний" : "✖ Тест не пройдено", ready ? Brushes.LimeGreen : Brushes.IndianRed);
    }, "Збій тесту");

    private Task ExecuteElrsDiagnosticsAsync() => RunExclusiveAsync(async (reporter, ct) =>
    {
        string? port = (await _fcWatcher.GetFlightControllerPortsAsync(ct)).FirstOrDefault();
        if (port is null)
        {
            SetFinalStatus("ELRS: COM-порт польотного контролера не знайдено.", Brushes.IndianRed);
            AddLog("[ELRS] Під'єднайте FC через USB та закрийте Betaflight Configurator.", LogLevel.Error);
            return;
        }

        ElrsFlashResult result = await _elrsService.RunAsync(port, ElrsPath, new ElrsFlashOptions { WriteFirmware = false }, reporter, ct);
        SetFinalStatus(result.Message, result.Success ? Brushes.LimeGreen : Brushes.IndianRed);
    }, "Помилка діагностики ELRS");

    /// <summary>
    /// "diff all" from the connected FC into a file the user picks. Independent of the job
    /// files and of auto mode: it never touches DumpPath, and in auto mode the board is
    /// marked as handled so it is not flashed right after the backup.
    /// </summary>
    private Task ExecuteReadDiffAsync() => RunExclusiveAsync(async (reporter, ct) =>
    {
        var log = reporter.WithPrefix("DIFF");

        UpdateStatus("Пошук польотного контролера...", Brushes.Orange);
        string? port = (await _fcWatcher.GetFlightControllerPortsAsync(ct)).FirstOrDefault();
        if (port is null)
        {
            SetFinalStatus("✖ Польотний контролер не знайдено (USB, не DFU).", Brushes.IndianRed);
            log.Error("Під'єднайте FC через USB та закрийте Betaflight Configurator.");
            return;
        }

        if (IsAutoFlashEnabled)
            _deviceAwaitingDisconnect = port;

        ConfigBackup backup = await _configBackup!.ReadDiffAsync(port, log, ct);
        FirmwareIdentity id = backup.Identity;
        log.Success($"Налаштування прочитано: {backup.LineCount} рядків" +
                    (id.Version is null ? "." : $" ({id.Firmware} {id.Version} / {id.BoardName ?? id.Mcu})."));

        if (IsAutoFlashEnabled)
        {
            // "exit" reboots the FC; its USB port briefly disappears. Stay busy until it is back,
            // otherwise auto mode would see a "new" drone and start flashing it.
            UpdateStatus("Очікування перезавантаження FC...", Brushes.Orange);
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }

        var dialog = new SaveFileDialog
        {
            Title = "Зберегти налаштування борту (diff all)",
            FileName = backup.SuggestedFileName(DateTime.Now),
            Filter = "Конфігурація Betaflight (*.txt)|*.txt|All files (*.*)|*.*",
            DefaultExt = ".txt"
        };

        if (dialog.ShowDialog() != true)
        {
            SetFinalStatus("Збереження diff скасовано.", Brushes.Orange);
            log.Warn("Файл не збережено.");
            return;
        }

        File.WriteAllText(dialog.FileName, backup.Text, new System.Text.UTF8Encoding(false));
        log.Success($"Збережено: {dialog.FileName}");
        SetFinalStatus("✔ Налаштування борту збережено", Brushes.LimeGreen);
    }, "Помилка читання diff");

    private async void ScanTimer_Tick(object? sender, EventArgs e)
    {
        if (_isScanning || IsBusy || !IsAutoFlashEnabled) return;
        _isScanning = true;

        try
        {
            FlashJob job = CurrentJob;

            if (!string.IsNullOrEmpty(_deviceAwaitingDisconnect))
            {
                if (await Task.Run(_fcWatcher.IsAnyKnownUsbDevicePresent))
                    return;

                _deviceAwaitingDisconnect = null;
                AddLog("[AUTO] Попередній борт фізично від'єднано.", LogLevel.Gray);
                ValidateAndSetStatus();
                return;
            }

            if (job.IsEmpty)
            {
                ResetPendingDetection();
                return;
            }

            if (job.HasFirmware && await _dfuWatcher.IsDeviceInDfuModeAsync())
            {
                if (!IsStableDetection(DfuDetectionKey)) return;

                ResetPendingDetection();
                await ExecutePipelineAsync(null,
                    new LogEntry("[AUTO] Виявлено борт у режимі DFU (STM32 DFU, VID 0483 / PID DF11)!", LogLevel.Success));
                return;
            }

            FlightControllerPort[] ports = await _fcWatcher.GetFlightControllerPortDetailsAsync();
            if (ports.Length == 0)
            {
                ResetPendingDetection();
                return;
            }

            FlightControllerPort fc = ports[0];
            if (!IsStableDetection(fc.Port)) return;

            ResetPendingDetection();
            await ExecutePipelineAsync(fc.Port,
                new LogEntry($"[AUTO] Виявлено польотник на {fc.Port}: {fc.Caption}", LogLevel.Success),
                new LogEntry($"[AUTO] PnP ID: {fc.PnpId}", LogLevel.Debug));
        }
        catch (Exception ex)
        {
            AddLog($"[AUTO] Помилка сканування: {ex.Message}", LogLevel.Gray);
        }
        finally
        {
            _isScanning = false;
        }
    }

    /// <summary>True once <paramref name="key"/> has been seen on <see cref="StableScansRequired"/> scans in a row.</summary>
    internal bool IsStableDetection(string key)
    {
        if (_pendingDetection == key)
            _pendingDetectionCount++;
        else
        {
            _pendingDetection = key;
            _pendingDetectionCount = 1;
        }

        return _pendingDetectionCount >= StableScansRequired;
    }

    private void ResetPendingDetection()
    {
        _pendingDetection = null;
        _pendingDetectionCount = 0;
    }

    #endregion

    #region Helpers

    private void ValidateAndSetStatus()
    {
        bool anyText = !string.IsNullOrWhiteSpace(FirmwarePath) || !string.IsNullOrWhiteSpace(DumpPath) || !string.IsNullOrWhiteSpace(ElrsPath);

        if (!CurrentJob.IsEmpty)
            UpdateStatus("Автозапуск: очікування дрона...", Brushes.DodgerBlue);
        else if (anyText)
            UpdateStatus("Помилка: файл не знайдено!", Brushes.IndianRed);
        else
            UpdateStatus("Оберіть файли для прошивки/конфігурації!", Brushes.Orange);
    }

    private void CopyEntireLog()
    {
        IEnumerable<LogEntry> entries = _allLogEntries.Count > 0 ? _allLogEntries : LogEntries;
        try { Clipboard.SetText(string.Join(Environment.NewLine, entries.Select(e => e.Text))); }
        catch { /* clipboard busy */ }
    }

    private static void SelectFile(Action<string> setPath, string filter)
    {
        var dialog = new OpenFileDialog { Filter = filter };
        if (dialog.ShowDialog() == true) setPath(dialog.FileName);
    }

    private void AddLog(string message, LogLevel level) => AddLogEntry(new LogEntry(message, level));

    private void AddLogEntry(LogEntry entry)
    {
        _allLogEntries.Add(entry);
        if (_allLogEntries.Count > MaxLogEntries * 4) _allLogEntries.RemoveAt(0);

        if (!IsVisible(entry)) return;
        LogEntries.Add(entry);
        if (LogEntries.Count > MaxLogEntries) LogEntries.RemoveAt(0);
    }

    private bool IsVisible(LogEntry entry) => ShowDebugLog || entry.Level != LogLevel.Debug;

    private void ClearLog()
    {
        _allLogEntries.Clear();
        LogEntries.Clear();
    }

    private void SetFinalStatus(string message, Brush brush)
    {
        _finalStatusSet = true;
        UpdateStatus(message, brush);
    }

    private void UpdateStatus(string message, Brush brush)
    {
        StatusText = message;
        StatusBrush = brush;
    }

    #endregion
}
