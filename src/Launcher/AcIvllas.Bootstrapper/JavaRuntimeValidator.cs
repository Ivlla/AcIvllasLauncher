using System.Diagnostics;
using System.Text.RegularExpressions;

namespace AcIvllas.Bootstrapper;

public static class JavaRuntimeValidator
{
    public static void EnsureJava17OrNewer(string javaExecutable)
    {
        var java = Path.GetFullPath(javaExecutable);
        if (!File.Exists(java) || !string.Equals(Path.GetFileName(java), "java.exe", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("Укажите существующий java.exe.", java);

        var startInfo = new ProcessStartInfo
        {
            FileName = java,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-version");

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось проверить версию Java.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(10_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Проверка Java превысила 10 секунд.");
        }

        var output = stdoutTask.GetAwaiter().GetResult() + Environment.NewLine + stderrTask.GetAwaiter().GetResult();
        var match = Regex.Match(output, @"version\s+""(?<major>[0-9]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success || !int.TryParse(match.Groups["major"].Value, out var major))
            throw new InvalidOperationException("Не удалось определить версию Java. Укажи Java 17 или новее.");
        if (major < 17)
            throw new InvalidOperationException($"Обнаружена Java {major}. Для Minecraft Forge 1.20.1 требуется Java 17 или новее.");
    }
}
