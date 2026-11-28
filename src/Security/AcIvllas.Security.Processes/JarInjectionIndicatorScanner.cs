using System.IO.Compression;
using System.Security.Cryptography;

namespace AcIvllas.Security.Processes;

public static class JarInjectionIndicatorScanner
{
    private static readonly string[] KnownInjectorEntries =
    [
        "net/java/n.class",
        "net/java/f.class",
        "net/java/l.class",
        "META-INF/services/java.lang.instrument.ClassFileTransformer"
    ];

    public static IReadOnlyList<InjectionFinding> Scan(string gameDirectory)
    {
        var findings = new List<InjectionFinding>();
        var modsDirectory = Path.Combine(Path.GetFullPath(gameDirectory), "mods");
        if (!Directory.Exists(modsDirectory)) return findings;

        foreach (var path in Directory.EnumerateFiles(modsDirectory, "*.jar", SearchOption.TopDirectoryOnly))
        {
            try
            {
                using var archive = ZipFile.OpenRead(path);
                var manifestEntry = archive.GetEntry("META-INF/MANIFEST.MF");
                var manifest = string.Empty;
                if (manifestEntry is not null)
                {
                    using var reader = new StreamReader(manifestEntry.Open());
                    manifest = reader.ReadToEnd();
                }

                var agentManifest = manifest.Contains("Premain-Class:", StringComparison.OrdinalIgnoreCase) ||
                                    manifest.Contains("Agent-Class:", StringComparison.OrdinalIgnoreCase) ||
                                    manifest.Contains("Launcher-Agent-Class:", StringComparison.OrdinalIgnoreCase);
                var knownEntry = KnownInjectorEntries.Any(entry => archive.GetEntry(entry) is not null);
                if (!agentManifest && !knownEntry) continue;

                using var stream = File.OpenRead(path);
                var sha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                findings.Add(new InjectionFinding("injector_jar_indicator", "high",
                    "JAR contains a Java instrumentation manifest or known injector class indicator. This is a strong review signal, not proof by itself.",
                    $"{Path.GetFileName(path)} sha256={sha}"));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                findings.Add(new InjectionFinding("jar_inspection_failed", "info",
                    $"Could not inspect a JAR in the mods directory ({ex.GetType().Name}).", Path.GetFileName(path)));
            }
        }

        return findings;
    }
}
