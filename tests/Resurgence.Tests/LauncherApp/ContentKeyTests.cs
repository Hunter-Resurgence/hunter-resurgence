using System.Security.Cryptography;
using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

/// <summary>The import of <c>content_key</c> and the check of a list's signature with fixed data: no key is made at run time, so it also runs where the platform cannot make one (Wine).</summary>
public sealed class ContentKeyTests
{
    // Invented for this test (openssl, P-256) and used nowhere else; the private key was thrown away. The signature is DER, over SHA-256 of List.
    const string Key = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEnnZ49L1ER9tI9VG/gq5Yr38XbV3iQ29S7OrR0mQ8w5HSEXMBiX+rlFJM0GXN8nC6Z5oVM7tmEvbSLmJJcOOVUA==";
    const string Signature = "MEQCIF71oq6yD2DOm2XP9YsMCBZ4L1ACwkG74mw78nJHBLjrAiAJOMp+8HZcf/okzYgK6BtusGl+X0lThBUHBkgNWkkNWw==";
    static byte[] List() => """{"packages":[]}"""u8.ToArray();

    /// <summary>The call <see cref="ContentPackages.SyncAsync"/> makes for a downloaded list.</summary>
    static bool Verifies(byte[] list, byte[] signature)
    {
        using var key = ContentPackages.ParseKey(Key);
        Assert.NotNull(key);
        return key.VerifyData(list, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    }

    [Fact]
    public void AFixedContentKeyVerifiesItsListsSignature() => Assert.True(Verifies(List(), Convert.FromBase64String(Signature)));

    [Fact]
    public void AListWithOneByteChangedDoesNotVerify()
    {
        var list = List();
        list[^1] ^= 1;
        Assert.False(Verifies(list, Convert.FromBase64String(Signature)));
    }

    [Fact]
    public void ASignatureWithOneByteChangedDoesNotVerify()
    {
        var signature = Convert.FromBase64String(Signature);
        signature[^1] ^= 1;
        Assert.False(Verifies(List(), signature));
    }
}
