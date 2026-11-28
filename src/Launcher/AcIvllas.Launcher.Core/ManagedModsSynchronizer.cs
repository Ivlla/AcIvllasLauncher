using System.Security.Cryptography;
using System.Text.Json;
using AcIvllas.Protocol;

namespace AcIvllas.Launcher.Core;

public sealed class ManagedModsSynchronizer(LauncherApiClient apiClient)
{
    public async Task SyncAsync(string accessToken, string gameDirectory, IEnumerable<Guid> selectedOptionalIds,
        CancellationToken cancellationToken = default)
    {
        var manifest = await apiClient.GetContentManifestAsync(accessToken, cancellationToken);
        var selected = selectedOptionalIds.ToHashSet();
        var approved = manifest.Mods
            .Where(mod => mod.Kind == "required" || (mod.Kind == "optional" && selected.Contains(mod.Id)))
            .ToArray();

        var gameRoot = Path.GetFullPath(gameDirectory);
        var modsDirectory = Path.Combine(gameRoot, "mods");
        Directory.CreateDirectory(modsDirectory);
        var desiredFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var mod in approved)
        {
            if (mod.Kind is not ("required" or "optional"))
                throw new InvalidDataException("The server manifest contains an unknown mod kind.");
            if (mod.Size is <= 0 or > 256L * 1024 * 1024 ||
                !System.Text.RegularExpressions.Regex.IsMatch(mod.Sha256, "^[a-fA-F0-9]{64}$"))
                throw new InvalidDataException("The server manifest contains invalid mod metadata.");

            var fileName = $"acivllas_{mod.Id:N}.jar";
            var destination = Path.Combine(modsDirectory, fileName);
            desiredFiles.Add(fileName);
            var validExisting = false;
            if (File.Exists(destination))
            {
                var info = new FileInfo(destination);
                if (info.Length == mod.Size)
                {
                    await using var stream = File.OpenRead(destination);
                    var existingHash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
                    validExisting = CryptographicOperations.FixedTimeEquals(
                        System.Text.Encoding.ASCII.GetBytes(existingHash),
                        System.Text.Encoding.ASCII.GetBytes(mod.Sha256.ToLowerInvariant()));
                }
            }

            if (!validExisting)
                await apiClient.DownloadVerifiedFileAsync(accessToken, mod.DownloadUrl, destination,
                    mod.Sha256, mod.Size, cancellationToken);
        }

        // Any JAR not present in the administrator's current allow-list is removed from the
        // active mods folder and quarantined outside it. Nothing is silently deleted.
        var quarantineDirectory = Path.Combine(gameRoot, ".acivllas", "quarantine", DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss"));
        foreach (var localJar in Directory.EnumerateFiles(modsDirectory, "*.jar", SearchOption.TopDirectoryOnly))
        {
            if (desiredFiles.Contains(Path.GetFileName(localJar))) continue;
            Directory.CreateDirectory(quarantineDirectory);
            var quarantineName = Path.GetFileName(localJar);
            var quarantinePath = Path.Combine(quarantineDirectory, quarantineName);
            if (File.Exists(quarantinePath))
                quarantinePath = Path.Combine(quarantineDirectory, Guid.NewGuid().ToString("N") + "_" + quarantineName);
            File.Move(localJar, quarantinePath);
        }

        var statePath = Path.Combine(gameRoot, ".acivllas", "managed-mods.json");
        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
        await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(approved.Select(mod => new
        {
            mod.Id, mod.Name, mod.Version, mod.Kind, mod.Sha256, FileName = $"acivllas_{mod.Id:N}.jar"
        }), new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
    }
}
