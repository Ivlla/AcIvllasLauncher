using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AcIvllas.Bootstrapper;

public sealed class ForgeProfileLauncher
{
    public string? LastLogPath { get; private set; }

    // Features exposed by this launcher when evaluating conditional client.json arguments.
    private static readonly IReadOnlyDictionary<string, bool> LauncherFeatures =
        new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["is_demo_user"] = false,
            ["has_custom_resolution"] = true,
            ["has_quick_plays_support"] = true,
            ["is_quick_play_singleplayer"] = false,
            ["is_quick_play_multiplayer"] = false,
            ["is_quick_play_realms"] = false
        };

    public Process Start(string javaExecutable, string gameDirectory, string playerName)
    {
        if (string.IsNullOrWhiteSpace(playerName) || playerName.Length > 16 ||
            playerName.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
            throw new ArgumentException("Ник должен содержать 1–16 латинских букв, цифр или подчёркиваний.", nameof(playerName));

        var game = Path.GetFullPath(gameDirectory);
        var java = Path.GetFullPath(javaExecutable);
        JavaRuntimeValidator.EnsureJava17OrNewer(java);
        if (!File.Exists(java)) throw new FileNotFoundException("Java не найдена.", java);
        var profilePath = FindForgeProfile(game);
        using var forgeDocument = JsonDocument.Parse(File.ReadAllText(profilePath));
        var forge = forgeDocument.RootElement;
        var versionId = GetString(forge, "id") ?? throw new InvalidDataException("В профиле отсутствует id.");
        var parentId = GetString(forge, "inheritsFrom");
        if (string.IsNullOrWhiteSpace(parentId)) throw new InvalidDataException("Forge profile does not inherit a Minecraft version.");

        var parentPath = Path.Combine(game, "versions", parentId, parentId + ".json");
        if (!File.Exists(parentPath)) throw new FileNotFoundException("Не найден базовый профиль Minecraft. Переустановите Forge.", parentPath);
        using var parentDocument = JsonDocument.Parse(File.ReadAllText(parentPath));
        var baseProfile = parentDocument.RootElement;

        var clientJar = Path.Combine(game, "versions", parentId, parentId + ".jar");
        if (!File.Exists(clientJar)) throw new FileNotFoundException("Не найден клиент Minecraft. Запустите установщик Forge повторно.", clientJar);

        var libraries = new List<string>();
        AddLibraries(baseProfile, game, libraries);
        AddLibraries(forge, game, libraries);

        // Forge's patched client JAR carries the Minecraft module. Do not put the
        // vanilla versions/<minecraftVersion>/<minecraftVersion>.jar on the launch
        // classpath: SecureJarHandler can discover it as the extra module _1._20._1.
        var forgeClientJar = FindForgePatchedClientJar(game, parentId, libraries);
        var launchClasspath = BuildLaunchClasspath(libraries, forgeClientJar, clientJar);

        var nativesDirectory = Path.Combine(game, "natives", versionId);
        Directory.CreateDirectory(nativesDirectory);
        ExtractNatives(baseProfile, game, nativesDirectory);
        ExtractNatives(forge, game, nativesDirectory);

        var assetIndex = TryGetProperty(forge, "assetIndex", out var forgeIndex) ? forgeIndex :
            TryGetProperty(baseProfile, "assetIndex", out var baseIndex) ? baseIndex : default;
        if (assetIndex.ValueKind != JsonValueKind.Object || !assetIndex.TryGetProperty("id", out var indexId))
            throw new InvalidDataException("В профиле не указан asset index.");
        var assetIndexId = indexId.GetString() ?? GetString(forge, "assets") ?? GetString(baseProfile, "assets") ?? "legacy";
        var assetIndexPath = Path.Combine(game, "assets", "indexes", assetIndexId + ".json");
        if (!File.Exists(assetIndexPath))
            throw new FileNotFoundException("Не найдены игровые assets. Установщик Forge должен завершить загрузку ресурсов.", assetIndexPath);

        var uuid = OfflineUuid(playerName);
        var substitutions = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["${auth_player_name}"] = playerName,
            ["${version_name}"] = versionId,
            ["${game_directory}"] = game,
            ["${assets_root}"] = Path.Combine(game, "assets"),
            ["${assets_index_name}"] = assetIndexId,
            ["${auth_uuid}"] = uuid,
            ["${auth_access_token}"] = "0",
            ["${clientid}"] = "",
            ["${auth_xuid}"] = "",
            ["${user_type}"] = "legacy",
            ["${version_type}"] = GetString(baseProfile, "type") ?? "release",
            ["${user_properties}"] = "{}",
            ["${natives_directory}"] = nativesDirectory,
            ["${launcher_name}"] = "AcIvllasLauncher",
            ["${launcher_version}"] = "1.0",
            ["${library_directory}"] = Path.Combine(game, "libraries"),
            ["${classpath_separator}"] = Path.PathSeparator.ToString(),
            ["${classpath}"] = launchClasspath,
            // Minecraft 1.20+ adds these launcher substitutions to its game arguments.
            ["${resolution_width}"] = "854",
            ["${resolution_height}"] = "480",
            ["${quickPlayPath}"] = Path.Combine("quickPlay", "log.json"),
            ["${quickPlaySingleplayer}"] = "",
            ["${quickPlayMultiplayer}"] = "",
            ["${quickPlayRealms}"] = ""
        };

        var startInfo = new ProcessStartInfo
        {
            FileName = java,
            WorkingDirectory = game,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        AddArguments(baseProfile, "jvm", substitutions, startInfo.ArgumentList);
        AddArguments(forge, "jvm", substitutions, startInfo.ArgumentList);

        // Forge's module path must not contain the vanilla version JAR. If it does,
        // Java derives an automatic module name such as "_1._20._1", which collides
        // with Forge's transformed "minecraft" module because both export net.minecraft.*.
        // Keep the patched Forge client JAR on the regular -cp below, but remove the vanilla JAR from -p/--module-path.
        RemoveClientJarFromModulePath(startInfo.ArgumentList, clientJar);

        AddLoggingArgument(forge, baseProfile, game, substitutions, startInfo.ArgumentList);
        if (!startInfo.ArgumentList.Any(x => x.StartsWith("-Xmx", StringComparison.Ordinal)))
            startInfo.ArgumentList.Add("-Xmx2G");
        if (!startInfo.ArgumentList.Any(x => x.StartsWith("-Djava.library.path=", StringComparison.Ordinal)))
            startInfo.ArgumentList.Add("-Djava.library.path=" + nativesDirectory);
        startInfo.ArgumentList.Add("-cp");
        startInfo.ArgumentList.Add(launchClasspath);

        var mainClass = GetString(forge, "mainClass") ?? GetString(baseProfile, "mainClass")
            ?? throw new InvalidDataException("В профиле отсутствует mainClass.");
        startInfo.ArgumentList.Add(mainClass);
        AddArguments(baseProfile, "game", substitutions, startInfo.ArgumentList);
        AddArguments(forge, "game", substitutions, startInfo.ArgumentList);

        // The launcher currently opens the main menu, not a Quick Play target.
        // Remove optional profile arguments that are irrelevant in this mode.
        NormalizeGameArguments(startInfo.ArgumentList, substitutions);

        Directory.CreateDirectory(Path.Combine(game, "quickPlay"));

        if (!startInfo.ArgumentList.Contains("--username"))
        {
            startInfo.ArgumentList.Add("--username"); startInfo.ArgumentList.Add(playerName);
            startInfo.ArgumentList.Add("--version"); startInfo.ArgumentList.Add(versionId);
            startInfo.ArgumentList.Add("--gameDir"); startInfo.ArgumentList.Add(game);
            startInfo.ArgumentList.Add("--assetsDir"); startInfo.ArgumentList.Add(Path.Combine(game, "assets"));
            startInfo.ArgumentList.Add("--assetIndex"); startInfo.ArgumentList.Add(assetIndexId);
            startInfo.ArgumentList.Add("--uuid"); startInfo.ArgumentList.Add(uuid);
            startInfo.ArgumentList.Add("--accessToken"); startInfo.ArgumentList.Add("0");
            startInfo.ArgumentList.Add("--userType"); startInfo.ArgumentList.Add("legacy");
            startInfo.ArgumentList.Add("--versionType"); startInfo.ArgumentList.Add("release");
        }

        var logDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AcIvllasLauncher", "logs");
        Directory.CreateDirectory(logDirectory);
        LastLogPath = Path.Combine(logDirectory, $"minecraft-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.log");

        var writer = new StreamWriter(
            new FileStream(LastLogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite),
            new UTF8Encoding(false))
        {
            AutoFlush = true
        };
        var writerLock = new object();
        var remainingStreams = 2;

        void WriteLog(string prefix, string? line)
        {
            if (line is null)
            {
                if (Interlocked.Decrement(ref remainingStreams) == 0)
                {
                    lock (writerLock)
                    {
                        writer.Flush();
                        writer.Dispose();
                    }
                }
                return;
            }

            lock (writerLock)
                writer.WriteLine($"[{DateTimeOffset.Now:O}] {prefix}{line}");
        }

        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };
        process.OutputDataReceived += (_, args) => WriteLog("", args.Data);
        process.ErrorDataReceived += (_, args) => WriteLog("[stderr] ", args.Data);

        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Не удалось запустить Minecraft.");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return process;
        }
        catch
        {
            lock (writerLock)
                writer.Dispose();
            process.Dispose();
            throw;
        }
    }

    public bool IsInstalled(string gameDirectory)
    {
        var game = Path.GetFullPath(gameDirectory);
        try
        {
            _ = FindForgeProfile(game);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static string FindForgeProfile(string game)
    {
        var versions = Path.Combine(game, "versions");
        if (!Directory.Exists(versions)) throw new DirectoryNotFoundException("Папка versions не найдена. Сначала установите Forge.");
        var profile = Directory.GetDirectories(versions, "1.20.1-forge-*")
            .Select(x => Path.Combine(x, Path.GetFileName(x) + ".json"))
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        return profile ?? throw new FileNotFoundException("Не найден установленный профиль Forge для Minecraft 1.20.1.");
    }

    private static void AddLibraries(JsonElement profile, string game, List<string> result)
    {
        if (!profile.TryGetProperty("libraries", out var libs) || libs.ValueKind != JsonValueKind.Array) return;
        foreach (var library in libs.EnumerateArray())
        {
            if (!IsAllowed(library)) continue;
            JsonElement artifact = default;
            var hasArtifact = library.TryGetProperty("downloads", out var downloads) &&
                              downloads.ValueKind == JsonValueKind.Object &&
                              downloads.TryGetProperty("artifact", out artifact) &&
                              artifact.ValueKind == JsonValueKind.Object;
            var relative = hasArtifact ? GetString(artifact, "path") : null;
            relative ??= MavenCoordinateToPath(GetString(library, "name"));
            if (string.IsNullOrWhiteSpace(relative))
                throw new InvalidDataException("Forge profile contains a library without a resolvable Maven path.");
            var libraryRoot = Path.GetFullPath(Path.Combine(game, "libraries"));
            var full = Path.GetFullPath(Path.Combine(libraryRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(libraryRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unsafe library path.");
            if (!File.Exists(full)) throw new FileNotFoundException("Не найдена библиотека Minecraft/Forge: " + relative, full);
            if (!result.Contains(full, StringComparer.OrdinalIgnoreCase)) result.Add(full);
        }
    }

    private static void ExtractNatives(JsonElement profile, string game, string destination)
    {
        if (!profile.TryGetProperty("libraries", out var libs) || libs.ValueKind != JsonValueKind.Array) return;
        foreach (var library in libs.EnumerateArray())
        {
            if (!IsAllowed(library) || !library.TryGetProperty("natives", out var natives) ||
                !natives.TryGetProperty("windows", out var classifierValue)) continue;
            var classifier = classifierValue.GetString()?.Replace("${arch}", Environment.Is64BitOperatingSystem ? "64" : "32");
            if (classifier is null || !library.TryGetProperty("downloads", out var downloads) ||
                !downloads.TryGetProperty("classifiers", out var classifiers) ||
                !classifiers.TryGetProperty(classifier, out var native) ||
                !native.TryGetProperty("path", out var pathValue)) continue;
            var relative = pathValue.GetString();
            if (string.IsNullOrWhiteSpace(relative)) continue;
            var libraryRoot = Path.GetFullPath(Path.Combine(game, "libraries"));
            var archive = Path.GetFullPath(Path.Combine(libraryRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!archive.StartsWith(libraryRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unsafe native library path.");
            if (!File.Exists(archive)) throw new FileNotFoundException("Не найдена native-библиотека: " + relative, archive);
            using var zip = ZipFile.OpenRead(archive);
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(entry.Name)) continue;
                var target = Path.GetFullPath(Path.Combine(destination, entry.FullName));
                if (!target.StartsWith(Path.GetFullPath(destination) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Unsafe native archive entry.");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
            }
        }
    }

    private static bool IsAllowed(JsonElement item)
    {
        if (!item.TryGetProperty("rules", out var rules)) return true;
        var allowed = false;
        foreach (var rule in rules.EnumerateArray())
        {
            var matches = true;
            if (rule.TryGetProperty("os", out var os) &&
                os.TryGetProperty("name", out var name) &&
                name.GetString() is { } osName && osName != "windows") matches = false;
            if (rule.TryGetProperty("os", out os) &&
                os.TryGetProperty("arch", out var arch) &&
                arch.GetString() is { } archName &&
                !((archName == "x86_64" && Environment.Is64BitOperatingSystem) ||
                  (archName == "x86" && !Environment.Is64BitOperatingSystem))) matches = false;
            // Minecraft client.json uses feature rules as well as OS rules.
            // Unknown features are not enabled by this launcher.
            if (matches && rule.TryGetProperty("features", out var features) &&
                features.ValueKind == JsonValueKind.Object)
            {
                foreach (var feature in features.EnumerateObject())
                {
                    if (feature.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                        !LauncherFeatures.TryGetValue(feature.Name, out var enabled) ||
                        enabled != feature.Value.GetBoolean())
                    {
                        matches = false;
                        break;
                    }
                }
            }

            if (matches && rule.TryGetProperty("action", out var action))
                allowed = action.GetString() == "allow";
        }
        return allowed;
    }

    private static void AddLoggingArgument(
        JsonElement forge,
        JsonElement baseProfile,
        string gameDirectory,
        Dictionary<string, string> substitutions,
        System.Collections.Generic.IList<string> output)
    {
        var logging = TryGetProperty(forge, "logging", out var forgeLogging)
            ? forgeLogging
            : TryGetProperty(baseProfile, "logging", out var baseLogging) ? baseLogging : default;

        if (logging.ValueKind != JsonValueKind.Object ||
            !TryGetProperty(logging, "client", out var client) ||
            !TryGetProperty(client, "file", out var file))
            return;

        var id = GetString(file, "id");
        var argument = GetString(client, "argument");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(argument))
            return;

        var configPath = Path.GetFullPath(Path.Combine(gameDirectory, "assets", "log_configs", id));
        var logRoot = Path.GetFullPath(Path.Combine(gameDirectory, "assets", "log_configs")) +
                      Path.DirectorySeparatorChar;
        if (!configPath.StartsWith(logRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(configPath))
            return;

        substitutions["${path}"] = configPath;
        AddValue(argument, substitutions, output);
    }

    private static string? MavenCoordinateToPath(string? coordinate)
    {
        if (string.IsNullOrWhiteSpace(coordinate))
            return null;

        var extension = "jar";
        var at = coordinate.IndexOf('@');
        if (at >= 0)
        {
            extension = coordinate[(at + 1)..];
            coordinate = coordinate[..at];
        }

        var parts = coordinate.Split(':');
        if (parts.Length is < 3 or > 4 || parts.Any(string.IsNullOrWhiteSpace))
            return null;

        var group = parts[0].Replace('.', '/');
        var artifact = parts[1];
        var version = parts[2];
        var classifier = parts.Length == 4 ? "-" + parts[3] : string.Empty;
        return $"{group}/{artifact}/{version}/{artifact}-{version}{classifier}.{extension}";
    }

    private static void AddArguments(JsonElement profile, string kind, Dictionary<string, string> substitutions, System.Collections.Generic.IList<string> output)
    {
        if (!profile.TryGetProperty("arguments", out var arguments) ||
            !arguments.TryGetProperty(kind, out var values) || values.ValueKind != JsonValueKind.Array) return;
        foreach (var item in values.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
                AddValue(item.GetString()!, substitutions, output);
            else if (item.ValueKind == JsonValueKind.Object && IsAllowed(item) &&
                     item.TryGetProperty("value", out var value))
            {
                if (value.ValueKind == JsonValueKind.String) AddValue(value.GetString()!, substitutions, output);
                else if (value.ValueKind == JsonValueKind.Array)
                    foreach (var entry in value.EnumerateArray())
                        if (entry.ValueKind == JsonValueKind.String) AddValue(entry.GetString()!, substitutions, output);
            }
        }
    }

    private static void NormalizeGameArguments(
        System.Collections.Generic.IList<string> arguments,
        Dictionary<string, string> substitutions)
    {
        // Quick Play is not exposed by this launcher. Remove both the option and its
        // following value so unsupported placeholders cannot reach Forge's argument parser.
        RemoveOptionAndValue(arguments, "--quickPlayPath");
        RemoveOptionAndValue(arguments, "--quickPlaySingleplayer");
        RemoveOptionAndValue(arguments, "--quickPlayMultiplayer");
        RemoveOptionAndValue(arguments, "--quickPlayRealms");

        // This launcher uses an offline player identity, never a demo account.
        RemoveFlag(arguments, "--demo");

        // The launcher has no resolution selector yet. Use a valid fixed resolution
        // instead of forwarding unresolved profile placeholders to Forge.
        RemoveOptionAndValue(arguments, "--width");
        RemoveOptionAndValue(arguments, "--height");
        arguments.Add("--width");
        arguments.Add("854");
        arguments.Add("--height");
        arguments.Add("480");

        // Resolve every remaining token, not just tokens encountered in a particular
        // profile shape. Fail before starting Java if a version profile adds an unknown
        // placeholder; this is much easier to diagnose than a Forge early-window crash.
        for (var i = 0; i < arguments.Count; i++)
        {
            var value = arguments[i];
            foreach (var substitution in substitutions)
                value = value.Replace(substitution.Key, substitution.Value, StringComparison.Ordinal);

            var unresolved = Regex.Match(value, @"\$\{[^}]+\}");
            if (unresolved.Success)
                throw new InvalidDataException(
                    $"Не удалось подставить параметр запуска Minecraft '{unresolved.Value}'. " +
                    "Обновите AcIvllas Launcher или проверьте профиль игры.");

            arguments[i] = value;
        }
    }

    private static string FindForgePatchedClientJar(
        string game,
        string minecraftVersion,
        IReadOnlyCollection<string> libraries)
    {
        static bool IsForgePatchedClientJar(string path)
        {
            var fileName = Path.GetFileName(path);
            return fileName.StartsWith("forge-", StringComparison.OrdinalIgnoreCase) &&
                   fileName.EndsWith("-client.jar", StringComparison.OrdinalIgnoreCase);
        }

        var candidates = libraries.Where(IsForgePatchedClientJar).ToList();
        var libraryRoot = Path.Combine(game, "libraries");
        var forgeRoot = Path.Combine(libraryRoot, "net", "minecraftforge", "forge");
        var minecraftClientRoot = Path.Combine(libraryRoot, "net", "minecraft", "client");

        if (Directory.Exists(forgeRoot))
            candidates.AddRange(Directory.EnumerateFiles(forgeRoot, "forge-*-client.jar", SearchOption.AllDirectories));

        var selected = candidates
            .Where(File.Exists)
            .Where(path => path.Contains(minecraftVersion, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();

        return selected ?? throw new FileNotFoundException(
            $"Не найден подготовленный Forge client JAR для Minecraft {minecraftVersion}. " +
            "Переустановите Forge через установщик AcIvllas Launcher.");
    }

    private static string BuildLaunchClasspath(
        IEnumerable<string> libraries,
        string forgeClientJar,
        string vanillaClientJar)
    {
        var entries = libraries
            // The client-*-srg.jar is discovered separately by Forge's MinecraftLocator.
            // Putting it on the process classpath creates a second automatic module named
            // "client", which split-packages with Forge's "minecraft" module.
            .Where(path => !PathsEqual(path, vanillaClientJar))
            .Where(path =>
            {
                var fileName = Path.GetFileName(path);
                return !(fileName.StartsWith("client-", StringComparison.OrdinalIgnoreCase) &&
                         fileName.EndsWith("-srg.jar", StringComparison.OrdinalIgnoreCase));
            })
            // Use the Forge patched client JAR (Automatic-Module-Name: minecraft),
            // not the separately discovered client-*-srg.jar.
            .Append(forgeClientJar)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return string.Join(Path.PathSeparator, entries);
    }

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static void RemoveClientJarFromModulePath(
        System.Collections.Generic.IList<string> arguments,
        string clientJar)
    {
        var fullClientJar = Path.GetFullPath(clientJar);

        for (var i = 0; i < arguments.Count; i++)
        {
            if (arguments[i] is "-p" or "--module-path")
            {
                if (i + 1 < arguments.Count)
                    arguments[i + 1] = RemoveModulePathEntry(arguments[i + 1], fullClientJar);
                i++;
                continue;
            }

            const string modulePathPrefix = "--module-path=";
            if (arguments[i].StartsWith(modulePathPrefix, StringComparison.Ordinal))
            {
                var value = arguments[i][modulePathPrefix.Length..];
                arguments[i] = modulePathPrefix + RemoveModulePathEntry(value, fullClientJar);
            }
        }
    }

    private static string RemoveModulePathEntry(string modulePath, string fullClientJar)
    {
        var entries = modulePath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var filtered = entries.Where(entry =>
        {
            try
            {
                return !string.Equals(
                    Path.GetFullPath(entry),
                    fullClientJar,
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                // Leave malformed or non-filesystem module path entries untouched.
                return true;
            }
        });

        return string.Join(Path.PathSeparator, filtered);
    }

    private static void RemoveFlag(System.Collections.Generic.IList<string> arguments, string option)
    {
        for (var i = arguments.Count - 1; i >= 0; i--)
            if (string.Equals(arguments[i], option, StringComparison.Ordinal))
                arguments.RemoveAt(i);
    }

    private static void RemoveOptionAndValue(System.Collections.Generic.IList<string> arguments, string option)
    {
        for (var i = arguments.Count - 1; i >= 0; i--)
        {
            if (!string.Equals(arguments[i], option, StringComparison.Ordinal))
                continue;

            arguments.RemoveAt(i);
            if (i < arguments.Count && !arguments[i].StartsWith("--", StringComparison.Ordinal))
                arguments.RemoveAt(i);
        }
    }

    private static void AddValue(string value, Dictionary<string, string> substitutions, System.Collections.Generic.IList<string> output)
    {
        foreach (var pair in substitutions) value = value.Replace(pair.Key, pair.Value, StringComparison.Ordinal);
        output.Add(value);
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool TryGetProperty(JsonElement element, string property, out JsonElement value) =>
        element.TryGetProperty(property, out value);

    private static string OfflineUuid(string username)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + username));
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x30);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true).ToString("N");
    }
}
