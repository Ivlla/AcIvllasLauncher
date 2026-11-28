using System.Text.Json;

namespace AcIvllas.Bootstrapper;

public sealed class OptionalModEntry(string fileName, bool isEnabled)
{
    public string FileName { get; } = fileName;
    public string DisplayName => Path.GetFileNameWithoutExtension(FileName);
    public bool IsEnabled { get; set; } = isEnabled;
}

public sealed class OptionalModsManager
{
    private const string ManagedPrefix = "acivllas_optional_";
    private readonly string _sourceDirectory;
    private readonly string _modsDirectory;
    private readonly string _settingsPath;
    private readonly string _manifestPath;

    public OptionalModsManager(string gameDirectory)
    {
        var root = Path.GetFullPath(gameDirectory);
        _sourceDirectory = Path.Combine(root, "optional-mods");
        _modsDirectory = Path.Combine(root, "mods");
        _settingsPath = Path.Combine(root, "acivllas-launcher-mod-settings.json");
        _manifestPath = Path.Combine(root, "acivllas-managed-mods.json");
    }

    public IReadOnlyList<OptionalModEntry> Load()
    {
        Directory.CreateDirectory(_sourceDirectory);
        var enabled = LoadEnabledNames();
        return Directory.EnumerateFiles(_sourceDirectory, "*.jar", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .Select(x => new OptionalModEntry(x!, enabled.Contains(x!)))
            .ToArray();
    }

    public void Apply(IEnumerable<OptionalModEntry> entries)
    {
        var selected = entries.ToArray();
        var enabledNames = selected.Where(x => x.IsEnabled).Select(x => x.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sourceRoot = Path.GetFullPath(_sourceDirectory) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(_sourceDirectory);
        Directory.CreateDirectory(_modsDirectory);

        var previous = LoadManagedFiles();
        var pending = new List<(string Source, string Target, string Name)>();
        foreach (var entry in selected.Where(x => x.IsEnabled))
        {
            if (Path.GetFileName(entry.FileName) != entry.FileName ||
                !entry.FileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid optional mod file name.");

            var source = Path.GetFullPath(Path.Combine(_sourceDirectory, entry.FileName));
            if (!source.StartsWith(sourceRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(source))
                throw new FileNotFoundException("Дополнительный мод не найден.", source);

            var targetName = ManagedPrefix + entry.FileName;
            var target = SafeChildPath(_modsDirectory, targetName);
            if (File.Exists(target) && !previous.Contains(targetName, StringComparer.OrdinalIgnoreCase))
                throw new IOException($"Файл {targetName} уже существует в mods и не принадлежит лаунчеру. Он не будет перезаписан.");
            pending.Add((source, target, targetName));
        }

        var staging = Path.Combine(_modsDirectory, ".acivllas-staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            foreach (var item in pending)
                File.Copy(item.Source, Path.Combine(staging, item.Name), overwrite: false);

            foreach (var oldName in previous)
            {
                var oldPath = SafeChildPath(_modsDirectory, oldName);
                if (File.Exists(oldPath)) File.Delete(oldPath);
            }

            foreach (var item in pending)
                File.Move(Path.Combine(staging, item.Name), item.Target, overwrite: false);

            File.WriteAllText(_manifestPath, JsonSerializer.Serialize(pending.Select(x => x.Name).ToArray(), JsonOptions));
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(enabledNames, JsonOptions));
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    public string GetSourceDirectory()
    {
        Directory.CreateDirectory(_sourceDirectory);
        return _sourceDirectory;
    }

    private HashSet<string> LoadEnabledNames()
    {
        if (!File.Exists(_settingsPath)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var values = JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(_settingsPath), JsonOptions);
            return values ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private List<string> LoadManagedFiles()
    {
        if (!File.Exists(_manifestPath)) return [];
        try
        {
            var files = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_manifestPath), JsonOptions) ?? [];
            if (files.Any(x => !x.StartsWith(ManagedPrefix, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(x) != x))
                throw new InvalidDataException("Managed mod manifest contains an unsafe path.");
            return files;
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Файл списка модов лаунчера повреждён. Проверьте acivllas-managed-mods.json вручную.");
        }
    }

    private static string SafeChildPath(string directory, string fileName)
    {
        if (Path.GetFileName(fileName) != fileName) throw new InvalidDataException("Invalid managed mod path.");
        var root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(directory, fileName));
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Unsafe managed mod path.");
        return full;
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
}
