using System.Buffers;
using System.Text;

namespace FancyToolAva.Algorithms;

/// <summary>该工具往返 UTF-8 文本，二进制数据不能替换为 U+FFFD 后伪装成有效的解码结果。</summary>
public class Base64Encryption : IEncryptionCode
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    public string Encrypt(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        int length = Utf8.GetByteCount(input);
        byte[]? rented = null;
        Span<byte> bytes = length <= 512 ? stackalloc byte[length] : Rent(length, out rented);
        try
        {
            int written = Utf8.GetBytes(input, bytes);
            return Convert.ToBase64String(bytes[..written]);
        }
        finally
        {
            Return(bytes, rented);
        }
    }

    public string Decrypt(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        int length = input.Length / 4 * 3;
        byte[]? rented = null;
        Span<byte> bytes = length <= 512 ? stackalloc byte[length] : Rent(length, out rented);
        try
        {
            if (!Convert.TryFromBase64Chars(input, bytes, out int written)) throw new FormatException();
            return Utf8.GetString(bytes[..written]);
        }
        finally
        {
            Return(bytes, rented);
        }
    }

    private static Span<byte> Rent(int length, out byte[]? rented)
    {
        // 大于 4 MiB 的偶发粘贴按实际长度申请，避免长期留在共享池中。
        rented = length <= 4 * 1024 * 1024 ? ArrayPool<byte>.Shared.Rent(length) : null;
        return (rented ?? GC.AllocateUninitializedArray<byte>(length)).AsSpan(0, length);
    }

    private static void Return(Span<byte> bytes, byte[]? rented)
    {
        bytes.Clear();
        if (rented != null) ArrayPool<byte>.Shared.Return(rented);
    }
}
