using System.Security.Cryptography;

namespace FancyToolAva.Algorithms;

public sealed class AESEncryption : PlatformTextCipher
{
    public override int KeyBitLength => 128;
    public override int IvBitLength => 128;
    protected override SymmetricAlgorithm CreateAlgorithm() => Aes.Create();
}
