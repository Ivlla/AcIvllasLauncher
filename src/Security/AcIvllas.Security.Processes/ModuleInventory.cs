using System.Diagnostics;

namespace AcIvllas.Security.Processes;

public sealed record ModuleRecord(string Name, string? Path);
public sealed record ModuleInventoryResult(int ProcessId, IReadOnlyList<ModuleRecord> Modules, IReadOnlyList<string> Errors);

public static class ModuleInventory
{
    // Collects observable module metadata for the game process only.
    // A module being present is not, by itself, evidence of cheating.
    public static ModuleInventoryResult Collect(int processId)
    {
        var modules = new List<ModuleRecord>();
        var errors = new List<string>();
        try
        {
            using var process = Process.GetProcessById(processId);
            foreach (ProcessModule module in process.Modules)
            {
                try { modules.Add(new ModuleRecord(module.ModuleName, module.FileName)); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                { errors.Add($"module_metadata_unavailable:{ex.GetType().Name}"); }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        { errors.Add($"process_inventory_unavailable:{ex.GetType().Name}"); }
        return new ModuleInventoryResult(processId, modules, errors);
    }
}
