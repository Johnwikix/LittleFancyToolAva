using System.Security.Cryptography;
using System.Text;

namespace FancyToolAva.Algorithms.Encryption;

public class Md5Encryption : IEncryptionAbstract
{
    public string Decrypt(string input) => throw new NotSupportedException();

    public string Encrypt(string input, string? useUpperCase = "UPPER", int outputLength = 16, string? mode = null)
    {
        Span<byte> hash = stackalloc byte[MD5.HashSizeInBytes];
        MD5.HashData(Encoding.UTF8.GetBytes(input), hash);
        // 沿用旧版 16 字符格式，只输出完整十六进制文本的第 9 至 24 个字符。
        ReadOnlySpan<byte> selected = outputLength == 16 ? hash.Slice(4, 8) : hash;
        return useUpperCase == "UPPER" ? Convert.ToHexString(selected) : Convert.ToHexStringLower(selected);
    }
}
