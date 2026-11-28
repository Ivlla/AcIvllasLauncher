using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AcIvllas.Bootstrapper;

public sealed class ForgeInstaller(HttpClient httpClient)
{
    private static readonly Uri MetadataUri = new("https://maven.minecraftforge.net/net/minecraftforge/forge/maven-metadata.xml");
    private static readonly Uri MinecraftManifestUri = new("https://piston-meta.mojang.com/mc/game/version_manifest_v2.json");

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
        var forgeVersion = document.Descendants("version")
            .Select(x => x.Value)
            .LastOrDefault(x => Regex.IsMatch(x, @"^1\.20\.1-[0-9]+\.[0-9]+\.[0-9]+$"))
            ?? throw new InvalidOperationException("В официальном репозитории Forge не найдена стабильная сборка Minecraft 1.20.1.");

        var installerUri = new Uri($"https://maven.minecraftforge.net/net/minecraftforge/forge/{forgeVersion}/forge-{forgeVersion}-installer.jar");
        var cache = Path.Combine(game, "launcher-cache");
        Directory.CreateDirectory(cache);
        var installerPath = Path.Combine(cache, $"forge-{forgeVersion}-installer.jar");

        progress?.Report($"Загрузка Forge {forgeVersion}...");
        await DownloadFileAsync(installerUri, installerPath, ct);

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

        progress?.Report("Проверка и загрузка файлов Minecraft...");
        await EnsureMinecraftFilesAsync(game, progress, ct);

        var versionsDirectory = Path.Combine(game, "versions");
        var installed = Directory.Exists(versionsDirectory)
            && Directory.GetDirectories(versionsDirectory, "1.20.1-forge-*").Length > 0;
        if (!installed)
            throw new InvalidOperationException("Установщик завершился, но профиль Forge 1.20.1 не найден.");
        progress?.Report($"Forge {forgeVersion} установлен.");
        return forgeVersion;
    }

    private async Task EnsureMinecraftFilesAsync(string game, IProgress<string>? progress, CancellationToken ct)
    {
        using var manifest = JsonDocument.Parse(await httpClient.GetStringAsync(MinecraftManifestUri, ct));
        var version = manifest.RootElement.GetProperty("versions").EnumerateArray()
            .First(x => x.GetProperty("id").GetString() == "1.20.1");
        var versionUrl = version.GetProperty("url").GetString()
            ?? throw new InvalidDataException("Minecraft manifest does not contain version metadata URL.");

        using var versionDocument = JsonDocument.Parse(await httpClient.GetStringAsync(new Uri(versionUrl), ct));
        var root = versionDocument.RootElement;
        var versionDirectory = Path.Combine(game, "versions", "1.20.1");
        Directory.CreateDirectory(versionDirectory);
        var clientJar = Path.Combine(versionDirectory, "1.20.1.jar");
        if (!File.Exists(clientJar))
        {
            var clientUrl = root.GetProperty("downloads").GetProperty("client").GetProperty("url").GetString()
                ?? throw new InvalidDataException("Minecraft client download URL is missing.");
            await DownloadFileAsync(new Uri(clientUrl), clientJar, ct);
        }

        var assetIndex = root.GetProperty("assetIndex");
        var indexId = assetIndex.GetProperty("id").GetString()
            ?? throw new InvalidDataException("Minecraft asset index ID is missing.");
        var indexUrl = assetIndex.GetProperty("url").GetString()
            ?? throw new InvalidDataException("Minecraft asset index URL is missing.");
        var indexPath = Path.Combine(game, "assets", "indexes", indexId + ".json");
        if (!File.Exists(indexPath))
            await DownloadFileAsync(new Uri(indexUrl), indexPath, ct);

        using var indexDocument = JsonDocument.Parse(await File.ReadAllTextAsync(indexPath, ct));
        var objects = indexDocument.RootElement.GetProperty("objects").EnumerateObject()
            .Select(x => x.Value.GetProperty("hash").GetString())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var completed = 0;
        await Parallel.ForEachAsync(objects, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (hash, token) =>
            {
                if (!Regex.IsMatch(hash, "^[a-f0-9]{40}$", RegexOptions.CultureInvariant))
                    throw new InvalidDataException("Minecraft asset index contains an invalid SHA-1.");
                var assetPath = Path.Combine(game, "assets", "objects", hash[..2], hash);
                if (!await HasSha1Async(assetPath, hash, token))
                {
                    var uri = new Uri($"https://resources.download.minecraft.net/{hash[..2]}/{hash}");
                    await DownloadVerifiedAsync(uri, assetPath, hash, token);
                }
                var count = Interlocked.Increment(ref completed);
                if (count % 100 == 0 || count == objects.Length)
                    progress?.Report($"Загрузка ресурсов Minecraft: {count}/{objects.Length}...");
            });
    }

    private async Task DownloadFileAsync(Uri uri, string path, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".download";
        try
        {
            using var response = await httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                await response.Content.CopyToAsync(output, ct);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private async Task DownloadVerifiedAsync(Uri uri, string path, string expectedSha1, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".download";
        try
        {
            using var response = await httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                await response.Content.CopyToAsync(output, ct);
            await using var input = File.OpenRead(temporary);
            var actual = Convert.ToHexString(await SHA1.HashDataAsync(input, ct)).ToLowerInvariant();
            if (!string.Equals(actual, expectedSha1, StringComparison.Ordinal))
                throw new InvalidDataException("Downloaded Minecraft asset failed SHA-1 verification.");
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static async Task<bool> HasSha1Async(string path, string expected, CancellationToken ct)
    {
        if (!File.Exists(path)) return false;
        await using var input = File.OpenRead(path);
        var actual = Convert.ToHexString(await SHA1.HashDataAsync(input, ct)).ToLowerInvariant();
        return string.Equals(actual, expected, StringComparison.Ordinal);
    }

    private static string Tail(string value) => value.Length <= 1800 ? value : value[^1800..];
}
