using System.Diagnostics;

namespace AcIvllas.Bootstrapper;

public sealed record GameLaunchPlan(string JavaExecutable, string GameDirectory, IReadOnlyList<string> Arguments);

public static class GameProcessLauncher
{
    public static Process Start(GameLaunchPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var java = Path.GetFullPath(plan.JavaExecutable);
        var gameDirectory = Path.GetFullPath(plan.GameDirectory);
        if (!File.Exists(java)) throw new FileNotFoundException("Configured Java executable was not found.", java);
        if (!Directory.Exists(gameDirectory)) throw new DirectoryNotFoundException(gameDirectory);
        if (!string.Equals(Path.GetFileName(java), "java.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only java.exe is accepted by the Windows bootstrapper.");

        var startInfo = new ProcessStartInfo
        {
            FileName = java,
            WorkingDirectory = gameDirectory,
            UseShellExecute = false,
            CreateNoWindow = false
        };
        foreach (var argument in plan.Arguments)
        {
            if (argument is null || argument.Contains('\0')) throw new ArgumentException("Invalid process argument.", nameof(plan));
            startInfo.ArgumentList.Add(argument);
        }
        return Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start the Java process.");
    }
}
