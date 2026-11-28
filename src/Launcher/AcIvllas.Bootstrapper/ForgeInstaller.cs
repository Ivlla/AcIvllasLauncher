using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace AcIvllas.Bootstrapper;

public sealed class ForgeInstaller
{
    public Process StartOfficialInstaller(string javaExecutable, string installerJar)
    {
        var java = Path.GetFullPath(javaExecutable);
        var installer = Path.GetFullPath(installerJar);
        JavaRuntimeValidator.EnsureJava17OrNewer(java);
        if (!File.Exists(java) || !string.Equals(Path.GetFileName(java), "java.exe", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("Укажите существующий java.exe.", java);
        if (!File.Exists(installer))
            throw new FileNotFoundException("Файл установщика Forge не найден.", installer);
        if (!Regex.IsMatch(Path.GetFileName(installer), @"^forge-1\.20\.1-[0-9]+\.[0-9]+\.[0-9]+-installer\.jar$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new InvalidDataException("Выбери официальный установщик Forge именно для Minecraft 1.20.1.");

        var startInfo = new ProcessStartInfo
        {
            FileName = java,
            WorkingDirectory = Path.GetDirectoryName(installer)!,
            UseShellExecute = false,
            CreateNoWindow = false
        };
        startInfo.ArgumentList.Add("-jar");
        startInfo.ArgumentList.Add(installer);
        return Process.Start(startInfo) ?? throw new InvalidOperationException("Не удалось открыть установщик Forge.");
    }
}
