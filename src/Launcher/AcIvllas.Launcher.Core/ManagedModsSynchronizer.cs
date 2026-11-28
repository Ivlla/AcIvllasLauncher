using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using AcIvllas.Protocol;

namespace AcIvllas.Launcher.Core;

public sealed class ManagedModsSynchronizer(LauncherApiClient apiClient)
{
    private async Task SyncBuildAsync(string accessToken, string gameDirectory, ManagedBuildManifest build,
        CancellationToken cancellationToken)
    {
        if (build.Size is <= 0 or > 512L * 1024 * 1024 ||
            !System.Text.RegularExpressions.Regex.IsMatch(build.Sha256, "^[a-fA-F0-9]{64}$"))
            throw new InvalidDataException("The server build manifest contains invalid metadata.");

        var gameRoot = Path.GetFullPath(gameDirectory);
        var stateDirectory = Path.Combine(gameRoot, ".acivllas");
        var markerPath = Path.Combine(stateDirectory, "build.json");
        var archivePath = Path.Combine(stateDirectory, "downloads", build.Id.ToString("N") + ".zip");
        EnsureNoReparsePoints(gameRoot, archivePath);
        var cacheValid = false;
        if (File.Exists(archivePath) && new FileInfo(archivePath).Length == build.Size)
        {
            await using var cached = File.OpenRead(archivePath);
            var cachedHash = Convert.ToHexString(await SHA256.HashDataAsync(cached, cancellationToken)).ToLowerInvariant();
            cacheValid = string.Equals(cachedHash, build.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        if (!cacheValid)
            await apiClient.DownloadVerifiedFileAsync(accessToken, build.DownloadUrl, archivePath,
                build.Sha256, build.Size, cancellationToken);

        // Re-apply the verified package on every launch so local edits to managed game files
        // are not silently carried into a new session.
        var rootPrefix = gameRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using (var archive = ZipFile.OpenRead(archivePath))
        {
            if (archive.Entries.Count is 0 or > 100000)
                throw new InvalidDataException("The published build has an invalid number of entries.");
            long expandedSize = 0;
            foreach (var entry in archive.Entries)
            {
                var relative = entry.FullName.Replace('\\', '/');
                if (relative.StartsWith('/') || relative.Contains(':') ||
                    relative.Split('/').Any(part => part is ".." or "."))
                    throw new InvalidDataException("The published build contains an unsafe path.");
                var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
                if (unixType == 0xA000)
                    throw new InvalidDataException("The published build contains a symbolic link.");
                expandedSize = checked(expandedSize + entry.Length);
                if (expandedSize > 8L * 1024 * 1024 * 1024)
                    throw new InvalidDataException("The expanded build exceeds 8 GiB.");

                if (relative.Equals("mods", StringComparison.OrdinalIgnoreCase) ||
                    relative.StartsWith("mods/", StringComparison.OrdinalIgnoreCase) ||
                    relative.Equals(".acivllas", StringComparison.OrdinalIgnoreCase) ||
                    relative.StartsWith(".acivllas/", StringComparison.OrdinalIgnoreCase))
                    continue;

                var destination = Path.GetFullPath(Path.Combine(gameRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
                if (!destination.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The published build attempts to write outside the game directory.");
                if (relative.EndsWith('/'))
                {
                    Directory.CreateDirectory(destination);
                    continue;
                }

                EnsureNoReparsePoints(gameRoot, destination);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                EnsureNoReparsePoints(gameRoot, destination);
                await using var input = entry.Open();
                await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await input.CopyToAsync(output, cancellationToken);
            }
        }

        Directory.CreateDirectory(stateDirectory);
        await File.WriteAllTextAsync(markerPath, JsonSerializer.Serialize(new
        {
            build.Id, build.Version, build.Sha256, InstalledAt = DateTimeOffset.UtcNow
        }), cancellationToken);
    }

    public async Task SyncAsync(string accessToken, string gameDirectory, IEnumerable<Guid> selectedOptionalIds,
        CancellationToken cancellationToken = default)
    {
        var manifest = await apiClient.GetContentManifestAsync(accessToken, cancellationToken);
        await SyncBuildAsync(accessToken, gameDirectory, manifest.Build, cancellationToken);
        var selected = selectedOptionalIds.ToHashSet();
        var approved = manifest.Mods
            .Where(mod => mod.Kind == "required" || (mod.Kind == "optional" && selected.Contains(mod.Id)))
            .ToArray();

        var gameRoot = Path.GetFullPath(gameDirectory);
        var modsDirectory = Path.Combine(gameRoot, "mods");
        EnsureNoReparsePoints(gameRoot, modsDirectory);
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
            EnsureNoReparsePoints(gameRoot, destination);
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
        EnsureNoReparsePoints(gameRoot, quarantineDirectory);
        foreach (var localJar in Directory.EnumerateFiles(modsDirectory, "*.jar", SearchOption.TopDirectoryOnly))
        {
            if (desiredFiles.Contains(Path.GetFileName(localJar))) continue;
            Directory.CreateDirectory(quarantineDirectory);
            var quarantineName = Path.GetFileName(localJar);
            var quarantinePath = Path.Combine(quarantineDirectory, quarantineName);
            EnsureNoReparsePoints(gameRoot, quarantinePath);
            if (File.Exists(quarantinePath))
                quarantinePath = Path.Combine(quarantineDirectory, Guid.NewGuid().ToString("N") + "_" + quarantineName);
            File.Move(localJar, quarantinePath);
            try
            {
                await using var quarantined = File.OpenRead(quarantinePath);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(quarantined, cancellationToken)).ToLowerInvariant();
                await apiClient.ReportSecurityEventAsync(accessToken, "unapproved_mod_quarantined",
                    new { fileName = quarantineName, sha256 = hash }, cancellationToken);
            }
            catch (HttpRequestException) { }
        }

        var statePath = Path.Combine(gameRoot, ".acivllas", "managed-mods.json");
        EnsureNoReparsePoints(gameRoot, statePath);
        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
        await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(approved.Select(mod => new
        {
            mod.Id, mod.Name, mod.Version, mod.Kind, mod.Sha256, FileName = $"acivllas_{mod.Id:N}.jar"
        }), new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
    }

    private static void EnsureNoReparsePoints(string gameRoot, string path)
    {
        var root = Path.GetFullPath(gameRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(path);
        var current = fullPath;
        while (current.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("A symbolic link or reparse point was found in the managed game path.");
            var parent = Path.GetDirectoryName(current);
            if (parent is null || string.Equals(parent, gameRoot, StringComparison.OrdinalIgnoreCase)) break;
            current = parent;
        }
    }
}
