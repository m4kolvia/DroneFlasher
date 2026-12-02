#if NETFRAMEWORK
// Polyfills for the "lite" .NET Framework 4.8 build (Framework is built into Windows 10/11).
// They reproduce the small subset of modern .NET APIs used by the app so the same source
// compiles for both net10.0-windows and net48. Nothing here is compiled into the .NET 10 build.
global using DroneFlasher.Infrastructure;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DroneFlasher.Infrastructure
{

internal static class Net48Polyfills
{
    extension(Math)
    {
        public static int Clamp(int value, int min, int max) => value < min ? min : value > max ? max : value;
        public static long Clamp(long value, long min, long max) => value < min ? min : value > max ? max : value;
        public static double Clamp(double value, double min, double max) => value < min ? min : value > max ? max : value;
        public static float Clamp(float value, float min, float max) => value < min ? min : value > max ? max : value;
        public static byte Clamp(byte value, byte min, byte max) => value < min ? min : value > max ? max : value;
    }

    extension(Array)
    {
        public static void Fill<T>(T[] array, T value)
        {
            for (int i = 0; i < array.Length; i++) array[i] = value;
        }

        public static void Fill<T>(T[] array, T value, int startIndex, int count)
        {
            for (int i = startIndex; i < startIndex + count; i++) array[i] = value;
        }
    }

    extension(string)
    {
        public static string Join(char separator, IEnumerable<string> values) => string.Join(separator.ToString(), values);
        public static string Join(char separator, params string[] values) => string.Join(separator.ToString(), values);
    }

    extension(File)
    {
        public static Task<string[]> ReadAllLinesAsync(string path, CancellationToken ct = default) =>
            Task.Run(() => File.ReadAllLines(path), ct);

        public static Task<string> ReadAllTextAsync(string path, CancellationToken ct = default) =>
            Task.Run(() => File.ReadAllText(path), ct);

        public static Task WriteAllTextAsync(string path, string contents, CancellationToken ct = default) =>
            Task.Run(() => File.WriteAllText(path, contents), ct);

        public static void Move(string source, string destination, bool overwrite)
        {
            if (overwrite && File.Exists(destination))
                File.Delete(destination);
            File.Move(source, destination);
        }
    }

    extension(byte)
    {
        public static bool TryParse(ReadOnlySpan<char> s, NumberStyles style, IFormatProvider provider, out byte result) =>
            byte.TryParse(s.ToString(), style, provider, out result);
    }

    extension(string s)
    {
        public bool StartsWith(char c) => s.Length > 0 && s[0] == c;
        public bool EndsWith(char c) => s.Length > 0 && s[s.Length - 1] == c;
        public bool Contains(char c) => s.IndexOf(c) >= 0;
    }

    public static void Deconstruct<TKey, TValue>(this KeyValuePair<TKey, TValue> pair, out TKey key, out TValue value)
    {
        key = pair.Key;
        value = pair.Value;
    }

    public static Task<string?> ReadLineAsync(this TextReader reader, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return reader.ReadLineAsync()!;
    }

    public static void ReadExactly(this Stream stream, Span<byte> buffer)
    {
        byte[] temp = new byte[buffer.Length];
        stream.ReadExactly(temp);
        temp.CopyTo(buffer);
    }

    public static void ReadExactly(this Stream stream, byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = stream.Read(buffer, offset, buffer.Length - offset);
            if (read == 0) throw new EndOfStreamException();
            offset += read;
        }
    }

    public static Task WaitForExitAsync(this Process process, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => tcs.TrySetResult(true);
        if (process.HasExited) tcs.TrySetResult(true);
        CancellationTokenRegistration reg = ct.Register(() => tcs.TrySetCanceled(ct));
        return tcs.Task.ContinueWith(t => { reg.Dispose(); return t; }, TaskScheduler.Default).Unwrap();
    }

    /// <summary>Kills the process; with <paramref name="entireProcessTree"/> also its children (esptool.exe is a PyInstaller launcher with a child).</summary>
    public static void Kill(this Process process, bool entireProcessTree)
    {
        if (entireProcessTree)
        {
            try
            {
                using var taskkill = Process.Start(new ProcessStartInfo("taskkill", $"/T /F /PID {process.Id}")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
                taskkill?.WaitForExit(5000);
            }
            catch (Win32Exception) { /* fall through to plain Kill */ }
        }

        if (!process.HasExited)
            process.Kill();
    }

    /// <summary>Quotes arguments the same way <c>ProcessStartInfo.ArgumentList</c> does on .NET.</summary>
    public static string JoinArguments(IEnumerable<string> arguments)
    {
        var sb = new StringBuilder();
        foreach (string arg in arguments)
        {
            if (sb.Length > 0) sb.Append(' ');
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0)
            {
                sb.Append(arg);
                continue;
            }

            sb.Append('"');
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"') sb.Append('\\', backslashes * 2 + 1);
                else sb.Append('\\', backslashes);
                backslashes = 0;
                sb.Append(c);
            }
            sb.Append('\\', backslashes * 2);
            sb.Append('"');
        }
        return sb.ToString();
    }
}

}

namespace System.Runtime.InteropServices
{
/// <summary>Minimal stand-in for NativeLibrary (not available on .NET Framework).</summary>
internal static class NativeLibrary
{
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryW(string path);

    public static IntPtr Load(string path)
    {
        IntPtr handle = LoadLibraryW(path);
        if (handle == IntPtr.Zero)
            throw new DllNotFoundException($"Не вдалося завантажити {path} (Win32 error {Marshal.GetLastWin32Error()}).");
        return handle;
    }
}
}
#endif
