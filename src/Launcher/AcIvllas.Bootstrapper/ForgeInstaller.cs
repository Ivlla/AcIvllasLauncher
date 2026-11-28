using System.Diagnostics;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AcIvllas.Bootstrapper;

public sealed class ForgeInstaller(HttpClient httpClient)
{
    private static readonly Uri MetadataUri = new("https://maven.minecraftforge.net/net/minecraftforge/forge/maven-metadata.xml");

    public async Task<string> InstallForge1201Async(string javaExecutable, string gameDirectory, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var java = Path.GetFullPath(javaExecutable);
        var game = Path.GetFullPath(gameDirectory);
        if (!File.Exists(java) || !string.Equals(Path.GetFileName(java), "java.exe", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("Укажите существующий java.exe.", java);

        Directory.CreateDirectory(game);
        progress?.Report("Получение списка версий Forge...");
        var metadata = await httpClient.GetStringAsync(MetadataUri, ct);
        var document = XDocument.Parse(metadata);
        var versions = document.Descendants("version")
            .Select(x => x.Value)
            .Where(x => x.StartsWith("1.20.1-", StringComparison.Ordinal))
            .ToArray();
        if (versions.Length == 0)
            throw new InvalidOperationException("В официальном репозитории Forge не найдена сборка для Minecraft 1.20.1.");

        var forgeVersion = versions[^1];
        if (!Regex.IsMatch(forgeVersion, @"^1\.20\.1-[0-9]+\.[0-9]+\.[0-9]+$"))
            throw new InvalidOperationException("Репозиторий вернул некорректный номер версии Forge.");

        var installerUri = new Uri($"https://maven.minecraftforge.net/net/minecraftforge/forge/{forgeVersion}/forge-{forgeVersion}-installer.jar");
        var cache = Path.Combine(game, "launcher-cache");
        Directory.CreateDirectory(cache);
        var installerPath = Path.Combine(cache, $"forge-{forgeVersion}-installer.jar");

        progress?.Report($"Загрузка Forge {forgeVersion}...");
        using (var response = await httpClient.GetAsync(installerUri, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            response.EnsureSuccessStatusCode();
            await using var output = new FileStream(installerPath, FileMode.Create, FileAccess.Write, FileShare.None);
            await response.Content.CopyToAsync(output, ct);
        }

        progress?.Report("Установка Forge. Это может занять несколько минут...");
        var startInfo = new ProcessStartInfo
        {
            FileName = java,
            WorkingDirectory = game,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-jar");
        startInfo.ArgumentList.Add(installerPath);
        startInfo.ArgumentList.Add("--installClient");
        startInfo.ArgumentList.Add(game);

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Не удалось запустить установщик Forge.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Установщик Forge завершился с кодом {process.ExitCode}. {Tail(stderr + Environment.NewLine + stdout)}");

        var versionsDirectory = Path.Combine(game, "versions");
        var installed = Directory.Exists(versionsDirectory)
            && Directory.GetDirectories(versionsDirectory, "1.20.1-forge-*").Length > 0;
        if (!installed)
            throw new InvalidOperationException("Установщик завершился, но профиль Forge 1.20.1 не найден.");
        progress?.Report($"Forge {forgeVersion} установлен.");
        return forgeVersion;
    }

    private static string Tail(string value) => value.Length <= 1800 ? value : value[^1800..];
}
