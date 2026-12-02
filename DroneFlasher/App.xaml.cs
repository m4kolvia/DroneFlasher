using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using DroneFlasher.Configuration;
using DroneFlasher.Infrastructure.Serial;
using DroneFlasher.Services.Configuration;
using DroneFlasher.Services.EspFlasher;
using DroneFlasher.Services.Firmware;
using DroneFlasher.Services.Notifications;
using DroneFlasher.Services.Pipeline;
using DroneFlasher.Services.Usb;
using DroneFlasher.ViewModels;
using DroneFlasher.Views;
using Microsoft.Extensions.DependencyInjection;

namespace DroneFlasher;

public partial class App : Application
{
    public static IServiceProvider ServiceProvider { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        // ВАЖЛИВО: Знаходимо і жорстко закриваємо завислі копії програми
        Process currentProcess = Process.GetCurrentProcess();
        Process[] runningProcesses = Process.GetProcessesByName(currentProcess.ProcessName);

        foreach (Process process in runningProcesses)
        {
            if (process.Id != currentProcess.Id)
            {
                try
                {
                    process.Kill();
                    process.WaitForExit(2000); // Чекаємо до 2 секунд на завершення
                }
                catch
                {
                    // Ігноруємо, якщо процес вже закрився або недоступний
                }
            }
        }

        this.DispatcherUnhandledException += App_DispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;

        LibUsbBootstrap.Initialize();

        base.OnStartup(e);

        var services = new ServiceCollection();
        ConfigureServices(services);
        ServiceProvider = services.BuildServiceProvider();

        var mainWindow = ServiceProvider.GetRequiredService<MainWindow>();
        mainWindow.Show();
    }

    /// <summary>Composition root. Every service is a singleton except the window/view model.</summary>
    public static void ConfigureServices(IServiceCollection services)
    {
        // Infrastructure
        services.AddSingleton<FlightControllerUsbSignatures>();
        services.AddSingleton<ISerialLinkFactory, SerialPortLinkFactory>();

        // USB / ports
        services.AddSingleton<FlightControllerWatcherService>();

        // STM32 firmware (DFU)
        services.AddSingleton<IDfuUsbClient, DfuUsbClient>();
        services.AddSingleton(sp => new DfuService(sp.GetRequiredService<IDfuUsbClient>()));
        services.AddSingleton<DfuWatcherService>();

        // Betaflight configuration
        services.AddSingleton<ConfigurationService>();
        services.AddSingleton<ConfigBackupService>();

        // ExpressLRS receiver
        services.AddSingleton<IEsptoolRunner>(_ => new EsptoolRunner(EsptoolBootstrap.DefaultPath));
        services.AddSingleton<EspFlasherService>();
        services.AddSingleton<BetaflightPassthroughService>();
        services.AddSingleton(sp => new EspRomClient(sp.GetRequiredService<ISerialLinkFactory>()));
        services.AddSingleton<ElrsFlashService>();

        // Notifications
        services.AddSingleton(_ => new SoundSettingsStore());
        services.AddSingleton<ISoundOutput, WpfSoundOutput>();
        services.AddSingleton<SoundNotificationService>();

        // Orchestration + UI
        services.AddSingleton<FlashPipeline>();
        services.AddTransient<MainViewModel>();
        services.AddTransient<MainWindow>();
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash(e.Exception, "UI Thread");
        e.Handled = true;
    }

    private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        LogCrash(e.ExceptionObject as Exception, "AppDomain");
    }

    private void LogCrash(Exception? ex, string source)
    {
        if (ex == null) return;

        string logFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "crash_log.txt");

        string errorText = $"[{DateTime.Now}] Critical Error ({source}):\n" +
                           $"Error: {ex.Message}\n\n" +
                           $"Call Stack:\n{ex.StackTrace}\n";

        if (ex.InnerException != null)
        {
            errorText += $"\nInner Error:\n{ex.InnerException.Message}\n{ex.InnerException.StackTrace}\n";
        }

        try
        {
            File.AppendAllText(logFile, errorText + new string('-', 40) + "\n");

            MessageBox.Show(errorText, "Fatal Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch
        {
        }
    }
}