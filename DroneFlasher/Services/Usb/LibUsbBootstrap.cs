using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace DroneFlasher.Services.Usb;

public static class LibUsbBootstrap
{
    private static string? _dllPath;

    public static void Initialize()
    {
        if (_dllPath != null)
            return;

        _dllPath = ExtractLibUsb();

#if NETFRAMEWORK
        // LibUsbDotNet imports [DllImport("libusb-1.0")]. On .NET Framework that name already
        // "has an extension" (".0"), so ".dll" is NOT appended and an already-loaded
        // "libusb-1.0.dll" is not matched -> DllNotFoundException in every new UsbContext()
        // (DFU never detected) and a NullReferenceException in UsbContext.Finalize() that kills
        // the process. Load an extensionless copy so the module name is exactly "libusb-1.0".
        string extensionlessPath = Path.Combine(Path.GetDirectoryName(_dllPath)!, "libusb-1.0");
        try
        {
            if (!File.Exists(extensionlessPath) || new FileInfo(extensionlessPath).Length != new FileInfo(_dllPath).Length)
                File.Copy(_dllPath, extensionlessPath, overwrite: true);
        }
        catch (IOException)
        {
            // Locked by another running instance: it is already a valid copy.
        }

        // Trailing dot stops LoadLibrary from appending ".dll".
        NativeLibrary.Load(extensionlessPath + ".");
#else
        NativeLibrary.Load(_dllPath);
#endif
    }

    private static string ExtractLibUsb()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "DroneFlasher", "libusb");
        string dllPath = Path.Combine(tempDirectory, "libusb-1.0.dll");

        Directory.CreateDirectory(tempDirectory);

        Assembly assembly = typeof(LibUsbBootstrap).Assembly;

        string? resourceName =
            assembly
                .GetManifestResourceNames()
                .FirstOrDefault(name =>
                    name.EndsWith(
                        "libusb-1.0.dll",
                        StringComparison.OrdinalIgnoreCase));

        if (resourceName == null)
        {
            throw new FileNotFoundException("Вбудований libusb-1.0.dll не знайдено.");
        }

        using Stream? resourceStream = assembly.GetManifestResourceStream(resourceName);

        if (resourceStream == null)
        {
            throw new FileNotFoundException("Не вдалося прочитати вбудований libusb-1.0.dll.");
        }

        // Reuse an already-extracted copy only if it matches the embedded one
        // (another running instance may hold it locked).
        if (File.Exists(dllPath) && new FileInfo(dllPath).Length == resourceStream.Length)
            return dllPath;

        try
        {
            using FileStream fileStream = new FileStream(dllPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            resourceStream.CopyTo(fileStream);
        }
        catch (IOException) when (File.Exists(dllPath))
        {
            // Locked by another instance — use the existing file.
        }

        return dllPath;
    }
}