using System.IO;
using System.Reflection;

namespace DroneFlasher.Services;

public static class EmbeddedToolService
{
    private const string ResourceName =
        "DroneFlasher.Tools.esptool.exe";

    public static string ExtractEsptool()
    {
        string tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "DroneFlasher",
            "Tools");

        Directory.CreateDirectory(tempDirectory);

        string outputPath = Path.Combine(
            tempDirectory,
            "esptool.exe");

        using Stream? resource = Assembly
            .GetExecutingAssembly()
            .GetManifestResourceStream(ResourceName);

        if (resource is null)
        {
            throw new FileNotFoundException(
                $"Вбудований ресурс не знайдено: {ResourceName}");
        }

        using var file = new FileStream(
            outputPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None);

        resource.CopyTo(file);

        return outputPath;
    }
}