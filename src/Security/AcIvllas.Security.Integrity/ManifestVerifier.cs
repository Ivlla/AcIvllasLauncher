using System.Security.Cryptography;

namespace AcIvllas.Security.Integrity;

// Verifies the exact manifest bytes against a pinned ECDSA P-256 public key.
// The public key is not secret. The signing private key must never ship with the launcher.
public static class ManifestVerifier
{
    public static bool Verify(ReadOnlySpan<byte> manifestBytes, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> subjectPublicKeyInfo)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(subjectPublicKeyInfo, out var bytesRead);
        if (bytesRead != subjectPublicKeyInfo.Length) return false;
        return ecdsa.VerifyData(manifestBytes, signature, HashAlgorithmName.SHA256);
    }
}
