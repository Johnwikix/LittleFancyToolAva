using System.Security.Cryptography;

namespace FancyToolAva.Algorithms;

public sealed class DESEncryption : PlatformTextCipher
{
    public override int KeyBitLength => 64;
    public override int IvBitLength => 64;
    protected override SymmetricAlgorithm CreateAlgorithm() => DES.Create();
}
