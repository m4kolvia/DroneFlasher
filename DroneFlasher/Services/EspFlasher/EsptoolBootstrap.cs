using System.IO;
using System.Reflection;

namespace DroneFlasher.Services.EspFlasher;

/// <summary>Extracts the embedded esptool.exe to %TEMP%\DroneFlasher\Tools.</summary>
public static class EsptoolBootstrap
{
    private static readonly object SyncRoot = new();

    public static string DefaultPath { get; } = Path.Combine(Path.GetTempPath(), "DroneFlasher", "Tools", "esptool.exe");

    public static string Initialize()
    {
        lock (SyncRoot)
        {
            Assembly assembly = typeof(EsptoolBootstrap).Assembly;
            string resourceName = assembly.GetManifestResourceNames()
                .FirstOrDefault(name => name.EndsWith("esptool.exe", StringComparison.OrdinalIgnoreCase))
                ?? throw new FileNotFoundException("Вбудований ресурс esptool.exe не знайдено.");

            using Stream resource = assembly.GetManifestResourceStream(resourceName)
                ?? throw new FileNotFoundException($"Не вдалося прочитати ресурс: {resourceName}");

            if (resource.Length == 0)
                throw new InvalidDataException("Вбудований esptool.exe порожній.");

            // Re-extract when the bundled version changed (size differs), not only when missing.
            if (File.Exists(DefaultPath) && new FileInfo(DefaultPath).Length == resource.Length)
                return DefaultPath;

            Directory.CreateDirectory(Path.GetDirectoryName(DefaultPath)!);
            string tempPath = DefaultPath + ".tmp";

            try
            {
                using (var file = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    resource.CopyTo(file);

                File.Move(tempPath, DefaultPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }

            return DefaultPath;
        }
    }
}
