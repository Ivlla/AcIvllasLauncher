using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using System.Runtime.InteropServices;

namespace AcIvllas.Security.Processes;

public sealed record DeviceFingerprint(string Hash, string MachineGuidHash, string VolumeSerialHash, string? SmbiosUuidHash, int SignalCount);

public static partial class DeviceFingerprintProvider
{
[LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
[return: MarshalAs(UnmanagedType.Bool)]
private static partial bool GetVolumeInformation(
        string rootPathName, IntPtr volumeNameBuffer, int volumeNameSize,
        out uint volumeSerialNumber, out uint maximumComponentLength, out uint fileSystemFlags,
        IntPtr fileSystemNameBuffer, int fileSystemNameSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetSystemFirmwareTable(uint providerSignature, uint firmwareTableId, IntPtr firmwareTableBuffer, uint bufferSize);

    public static DeviceFingerprint Create()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Device fingerprinting is supported only on Windows.");

        // Always read the 64-bit registry view; a 32-bit process would otherwise be redirected and miss MachineGuid.
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        var machineGuid = key?.GetValue("MachineGuid") as string;
        if (string.IsNullOrWhiteSpace(machineGuid))
            throw new InvalidOperationException("Не удалось прочитать идентификатор Windows (MachineGuid).");

        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory);
        if (string.IsNullOrWhiteSpace(systemRoot) ||
            !GetVolumeInformation(systemRoot, IntPtr.Zero, 0, out var volumeSerial, out _, out _, IntPtr.Zero, 0))
            throw new InvalidOperationException("Не удалось прочитать серийный номер системного диска.");

        var firmwareUuid = TryReadSmbiosSystemUuid();
        // Each signal is hashed locally; raw identifiers never leave the device.
        var machineHash = HashSignal("machine-guid", machineGuid.Trim().ToLowerInvariant());
        var volumeHash = HashSignal("system-volume", volumeSerial.ToString("X8"));
        var firmwareHash = firmwareUuid is null ? null : HashSignal("smbios-system-uuid", firmwareUuid);
        var material = $"acivllas:device:v2|{machineHash}|{volumeHash}|{firmwareHash ?? "unavailable"}";
        var fingerprintHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
        return new DeviceFingerprint(fingerprintHash, machineHash, volumeHash, firmwareHash, firmwareHash is null ? 2 : 3);
    }

    private static string HashSignal(string label, string value)
    {
        var material = $"acivllas:device-signal:v1|{label}|{value}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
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
