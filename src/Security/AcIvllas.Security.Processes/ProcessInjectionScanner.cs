using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace AcIvllas.Security.Processes;

public sealed record InjectionFinding(string Code, string Severity, string Message, string? ModulePath);

public static class ProcessInjectionScanner
{
    private static readonly string[] AgentSwitches = ["-javaagent:", "-agentpath:", "-agentlib:", "-Xbootclasspath:"];
    private static readonly string[] RiskyDirectories =
    [
        Path.GetTempPath(),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } home ? Path.Combine(home, "Downloads") : string.Empty,
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
    ];

    public static IReadOnlyList<InjectionFinding> Scan(Process target)
    {
        var findings = new List<InjectionFinding>();
        try
        {
            var args = target.StartInfo.Arguments ?? string.Empty;
            foreach (var option in AgentSwitches)
            {
                if (args.Contains(option, StringComparison.OrdinalIgnoreCase))
                    findings.Add(new InjectionFinding("java_agent_argument", "high",
                        $"Minecraft was launched with a Java instrumentation option ({option}). Review this before allowing the session.", null));
            }

            foreach (ProcessModule module in target.Modules)
            {
                var path = module.FileName;
                if (string.IsNullOrWhiteSpace(path)) continue;
                var fullPath = Path.GetFullPath(path);
                foreach (var directory in RiskyDirectories)
                {
                    if (string.IsNullOrWhiteSpace(directory)) continue;
                    var normalized = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    if (fullPath.StartsWith(normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        findings.Add(new InjectionFinding("module_loaded_from_user_writable_location", "warning",
                            "A native module was loaded from a user-writable temporary/download location. This can be legitimate; it is not proof of injection.", fullPath));
                        break;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
        {
            findings.Add(new InjectionFinding("module_inventory_unavailable", "info",
                "The launcher could not inspect the Minecraft process module list: " + ex.GetType().Name, null));
        }

        return findings
            .GroupBy(x => (x.Code, x.ModulePath))
            .Select(x => x.First())
            .ToArray();
    }
}
