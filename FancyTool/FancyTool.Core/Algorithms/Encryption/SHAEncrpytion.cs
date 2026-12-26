using System.Security.Cryptography;
using System.Text;

namespace FancyToolAva.Algorithms.Encryption;

public class SHAEncrpytion : IEncryptionAbstract
{
    public string Decrypt(string input) => throw new NotSupportedException();

    public string Encrypt(string input, string? upperLowerCase, int outputLength, string? mode)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        Span<byte> hash = stackalloc byte[SHA512.HashSizeInBytes];
        int length = mode?.ToUpperInvariant() switch
        {
            "SHA1" => SHA1.HashData(bytes, hash),
            "SHA384" => SHA384.HashData(bytes, hash),
            "SHA512" => SHA512.HashData(bytes, hash),
            _ => SHA256.HashData(bytes, hash)
        };
        return upperLowerCase == "UPPER" ? Convert.ToHexString(hash[..length]) : Convert.ToHexStringLower(hash[..length]);
    }
}
