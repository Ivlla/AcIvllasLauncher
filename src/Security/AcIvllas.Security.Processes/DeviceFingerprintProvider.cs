using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using System.Runtime.InteropServices;

namespace AcIvllas.Security.Processes;

public sealed record DeviceFingerprint(string Hash, int SignalCount);

public static class DeviceFingerprintProvider
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformation(
        string rootPathName, System.Text.StringBuilder? volumeNameBuffer, int volumeNameSize,
        out uint volumeSerialNumber, out uint maximumComponentLength, out uint fileSystemFlags,
        System.Text.StringBuilder? fileSystemNameBuffer, int fileSystemNameSize);

    public static DeviceFingerprint Create()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Device fingerprinting is supported only on Windows.");

        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        var machineGuid = key?.GetValue("MachineGuid") as string;
        if (string.IsNullOrWhiteSpace(machineGuid))
            throw new InvalidOperationException("Windows MachineGuid is unavailable.");

        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory);
        if (string.IsNullOrWhiteSpace(systemRoot) ||
            !GetVolumeInformation(systemRoot, null, 0, out var volumeSerial, out _, out _, null, 0))
            throw new InvalidOperationException("System volume identifier is unavailable.");

        // Raw identifiers never leave the device; only this one-way digest is sent to the server.
        var material = $"acivllas:device:v1|{machineGuid.Trim().ToLowerInvariant()}|{volumeSerial:X8}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
        return new DeviceFingerprint(hash, 2);
    }
}
