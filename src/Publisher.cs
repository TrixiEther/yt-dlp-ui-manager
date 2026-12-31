using System.Security.Cryptography;

namespace YtDlpManager;

internal static class Publisher
{
    // Public verification key only. The release signing key stays in the publisher's Windows key store.
    internal const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEQFLv1gtkkpJmyR+UHNrEspRp8qAa8eVi+mrKnjZ9o+tUURpbIcEBI66ZjnbdwL4g7fZq2k/X+ssMqYgFZxSvyA==";

    internal static bool Verify(string publicKey, byte[] sums, byte[] signature)
    {
        if (signature.Length != 64) return false;
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
        return verifier.VerifyData(sums, signature, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }
}
