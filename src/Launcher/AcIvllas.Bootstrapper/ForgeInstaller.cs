using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AcIvllas.Bootstrapper;

public sealed class ForgeInstaller
{
    private const string MinecraftVersion = "1.20.1";
    private const string PromotionsUrl = "https://files.minecraftforge.net/net/minecraftforge/forge/promotions_slim.json";
    private const string MavenBaseUrl = "https://maven.minecraftforge.net/net/minecraftforge/forge/";
    private static readonly HttpClient HttpClient = new()
    {
        Timeout = TimeSpan.FromMinutes(5)
    };

    public string? LastInstallLogPath { get; private set; }

    /// <summary>
    /// Downloads the recommended official Forge installer and runs its supported headless
    /// --installClient action. The installer and target paths are always absolute.
    /// </summary>
    public async Task InstallRecommendedClientAsync(
        string javaExecutable,
        string gameDirectory,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var java = Path.GetFullPath(javaExecutable);
        var game = Path.GetFullPath(gameDirectory);

        JavaRuntimeValidator.EnsureJava17OrNewer(java);
        if (!File.Exists(java) || !string.Equals(Path.GetFileName(java), "java.exe", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("Укажите существующий java.exe.", java);

        Directory.CreateDirectory(game);
        EnsureLauncherProfileExists(game);

        progress?.Report("Получение списка официальных версий Forge...");
        var forgeVersion = await GetRecommendedVersionAsync(cancellationToken);
        var installerName = $"forge-{MinecraftVersion}-{forgeVersion}-installer.jar";
        var cacheDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AcIvllasLauncher", "cache", "forge");
        Directory.CreateDirectory(cacheDirectory);
        var installerPath = Path.Combine(cacheDirectory, installerName);

        if (!IsValidInstaller(installerPath))
        {
            progress?.Report($"Загрузка Forge {forgeVersion} с официального Maven...");
            await DownloadInstallerAsync(forgeVersion, installerPath, cancellationToken);
        }

        progress?.Report($"Установка Forge {forgeVersion} в выбранную папку игры...");
        var startInfo = new ProcessStartInfo
        {
            FileName = java,
            WorkingDirectory = game,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-Djava.awt.headless=true");
        startInfo.ArgumentList.Add("-jar");
        startInfo.ArgumentList.Add(installerPath);
        startInfo.ArgumentList.Add("--installClient");
        startInfo.ArgumentList.Add(game);

        var logDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AcIvllasLauncher", "logs");
        Directory.CreateDirectory(logDirectory);
        LastInstallLogPath = Path.Combine(logDirectory, $"forge-install-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.log");

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить официальный установщик Forge.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(cancellationToken)
                .WaitAsync(TimeSpan.FromMinutes(15), cancellationToken);
        }
        catch (TimeoutException)
        {
            TryKill(process);
            throw new TimeoutException("Установка Forge превысила 15 минут. Подробности находятся в логе: " + LastInstallLogPath);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        var log = new StringBuilder()
            .AppendLine($"Forge: {MinecraftVersion}-{forgeVersion}")
            .AppendLine($"Java: {java}")
            .AppendLine($"Game directory: {game}")
            .AppendLine($"Installer: {installerPath}")
            .AppendLine($"Exit code: {process.ExitCode}")
            .AppendLine()
            .AppendLine("=== stdout ===")
            .AppendLine(stdout)
            .AppendLine("=== stderr ===")
            .AppendLine(stderr)
            .ToString();
        await File.WriteAllTextAsync(LastInstallLogPath, log, new UTF8Encoding(false), cancellationToken);

        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"Официальный установщик Forge завершился с кодом {process.ExitCode}. Лог: {LastInstallLogPath}" +
                Environment.NewLine + GetTail(stdout + Environment.NewLine + stderr));

        if (!new ForgeProfileLauncher().IsInstalled(game))
            throw new InvalidOperationException(
                "Установщик Forge завершился, но профиль 1.20.1 не появился в выбранной папке. Проверьте лог: " +
                LastInstallLogPath);
    }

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

    private static async Task<string> GetRecommendedVersionAsync(CancellationToken cancellationToken)
    {
        using var response = await HttpClient.GetAsync(PromotionsUrl, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        if (!document.RootElement.TryGetProperty("promos", out var promos) ||
            promos.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Forge promotions endpoint returned an unexpected response.");

        var key = MinecraftVersion + "-recommended";
        if (!promos.TryGetProperty(key, out var versionValue))
        {
            key = MinecraftVersion + "-latest";
            if (!promos.TryGetProperty(key, out versionValue))
                throw new InvalidDataException($"Официальный список Forge не содержит сборки для Minecraft {MinecraftVersion}.");
        }

        var version = versionValue.GetString();
        if (string.IsNullOrWhiteSpace(version) ||
            !Regex.IsMatch(version, @"^[0-9]+\.[0-9]+\.[0-9]+$", RegexOptions.CultureInvariant))
            throw new InvalidDataException("Официальный список Forge вернул некорректный номер версии.");

        return version;
    }

    private static async Task DownloadInstallerAsync(
        string forgeVersion,
        string destination,
        CancellationToken cancellationToken)
    {
        var fileName = $"forge-{MinecraftVersion}-{forgeVersion}-installer.jar";
        var url = MavenBaseUrl + $"{MinecraftVersion}-{forgeVersion}/{fileName}";
        var temporaryPath = destination + ".download";

        try
        {
            using var response = await HttpClient.GetAsync(
                url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            if (response.Content.Headers.ContentLength is > 128L * 1024 * 1024)
                throw new InvalidDataException("Forge installer is unexpectedly large.");

            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var output = new FileStream(
                temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await input.CopyToAsync(output, cancellationToken);
            }

            var info = new FileInfo(temporaryPath);
            if (info.Length is <= 0 or > 128L * 1024 * 1024)
                throw new InvalidDataException("Загруженный установщик Forge имеет недопустимый размер.");

            using (var archive = ZipFile.OpenRead(temporaryPath))
            {
                var hasManifest = archive.GetEntry("META-INF/MANIFEST.MF") is not null;
                var hasInstallerEntryPoint = archive.GetEntry("net/minecraftforge/installer/SimpleInstaller.class") is not null;
                if (!hasManifest || !hasInstallerEntryPoint)
                    throw new InvalidDataException("Загруженный файл не похож на официальный установщик Forge.");
            }

            File.Move(temporaryPath, destination, overwrite: true);
        }
        catch
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
            throw;
        }
    }

    private static bool IsValidInstaller(string path)
    {
        if (!File.Exists(path))
            return false;

        try
        {
            using var archive = ZipFile.OpenRead(path);
            return archive.GetEntry("META-INF/MANIFEST.MF") is not null &&
                   archive.GetEntry("net/minecraftforge/installer/SimpleInstaller.class") is not null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void EnsureLauncherProfileExists(string gameDirectory)
    {
        var standardProfile = Path.Combine(gameDirectory, "launcher_profiles.json");
        var microsoftProfile = Path.Combine(gameDirectory, "launcher_profiles_microsoft_store.json");
        if (File.Exists(standardProfile) || File.Exists(microsoftProfile))
            return;

        // The official Forge client installer checks for a launcher profile file before
        // it writes the Forge version. It does not require an authenticated Microsoft profile.
        var temporaryPath = standardProfile + ".acivllas.tmp";
        File.WriteAllText(temporaryPath, "{\"profiles\":{},\"settings\":{}}", new UTF8Encoding(false));
        File.Move(temporaryPath, standardProfile, overwrite: false);
    }

    private static string GetTail(string value)
    {
        const int maxLength = 4000;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[^maxLength..];
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
