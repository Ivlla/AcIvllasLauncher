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

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(uint providerSignature, uint firmwareTableId, IntPtr firmwareTableBuffer, uint bufferSize);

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

        var firmwareUuid = TryReadSmbiosSystemUuid();
        // Raw identifiers never leave the device; only this one-way digest is sent to the server.
        var material = $"acivllas:device:v1|{machineGuid.Trim().ToLowerInvariant()}|{volumeSerial:X8}|{firmwareUuid ?? "unavailable"}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
        return new DeviceFingerprint(hash, firmwareUuid is null ? 2 : 3);
    }

    private static string? TryReadSmbiosSystemUuid()
    {
        const uint RawSmbiosProvider = 0x52534D42;
        var required = GetSystemFirmwareTable(RawSmbiosProvider, 0, IntPtr.Zero, 0);
        if (required is < 9 or > 1024 * 1024) return null;
        var buffer = Marshal.AllocHGlobal((int)required);
        try
        {
            var written = GetSystemFirmwareTable(RawSmbiosProvider, 0, buffer, required);
            if (written < 9 || written > required) return null;
            var bytes = new byte[(int)written];
            Marshal.Copy(buffer, bytes, 0, (int)written);
            var tableLength = BitConverter.ToUInt32(bytes, 4);
            var end = Math.Min(bytes.Length, 8L + tableLength);
            var offset = 8;
            while (offset + 4 <= end)
            {
                var type = bytes[offset];
                var length = bytes[offset + 1];
                if (length < 4 || offset + length > end) break;
                if (type == 1 && length >= 24)
                {
                    var uuid = bytes.AsSpan(offset + 8, 16).ToArray();
                    if (uuid.Any(value => value != 0) && uuid.Any(value => value != 0xFF))
                        return Convert.ToHexString(uuid).ToLowerInvariant();
                }
                offset += length;
                while (offset + 1 < end && !(bytes[offset] == 0 && bytes[offset + 1] == 0)) offset++;
                offset += 2;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException or OverflowException) { }
        finally { Marshal.FreeHGlobal(buffer); }
        return null;
    }
}
