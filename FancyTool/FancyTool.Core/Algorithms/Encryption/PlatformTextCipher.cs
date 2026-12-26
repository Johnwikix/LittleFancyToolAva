using System.Security.Cryptography;
using System.Text;
using FancyToolAva.Services;
using Org.BouncyCastle.Utilities.Encoders;

namespace FancyToolAva.Algorithms;

/// <summary>桌面和 CLI 对称文本转换共用的编码边界。文件转换走独立的流式服务。</summary>
internal static class CipherTextEncoding
{
    // 直接处理 UTF-8 字节，不用会探测并吞掉开头 U+FEFF 的 StreamReader。
    internal static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    internal static byte[] Decode(string? data, string? format) => format switch
    {
        "hex" => Hex.Decode(data ?? string.Empty),
        "base64" => Convert.FromBase64String(data ?? string.Empty),
        "text" => Utf8.GetBytes(data ?? string.Empty),
        _ => throw new ArgumentException(LocalizationRegistry.Get("Encrypt.Msg_InvalidFormat", format ?? ""))
    };

    internal static string Encode(ReadOnlySpan<byte> bytes, string? format) => format switch
    {
        "base64" => Convert.ToBase64String(bytes),
        "hex" => Convert.ToHexStringLower(bytes),
        _ => throw new ArgumentException(LocalizationRegistry.Get("Encrypt.Msg_InvalidFormat", format ?? ""))
    };
}

/// <summary>复用平台库的单次转换接口，避免为一段文本打开多层流并复制输出。</summary>
public abstract class PlatformTextCipher : IEncryptionSymmetric
{
    public abstract int KeyBitLength { get; }
    public abstract int IvBitLength { get; }
    protected abstract SymmetricAlgorithm CreateAlgorithm();

    public string Encrypt(string input, string? key = null, string? paddingMode = "PKCS7", int keyLength = 128,
        string? iv = null, string? mode = null, string? outputType = "base64", string? keyIvType = "text") =>
        Transform(input, key, iv, paddingMode, mode, outputType, keyIvType, encrypt: true);

    public string Decrypt(string input, string? key = null, string? paddingMode = "PKCS7", int keyLength = 128,
        string? iv = null, string? mode = null, string? outputType = "base64", string? keyIvType = "text") =>
        Transform(input, key, iv, paddingMode, mode, outputType, keyIvType, encrypt: false);

    private string Transform(string text, string? key, string? iv, string? paddingMode, string? mode,
        string? outputType, string? keyIvType, bool encrypt)
    {
        if (string.IsNullOrEmpty(key)) throw new ArgumentException(LocalizationRegistry.Get("Encrypt.Msg_KeyMissing"));
        if (mode is not ("ECB" or "CBC"))
            throw new ArgumentException(LocalizationRegistry.Get("Encrypt.Msg_InvalidMode", mode ?? ""));
        if (mode == "CBC" && string.IsNullOrEmpty(iv))
            throw new ArgumentException(LocalizationRegistry.Get("Encrypt.Msg_CbcNeedsIv"));
        var padding = paddingMode switch
        {
            null or "" or "PKCS7" => PaddingMode.PKCS7,
            "Zeros" => PaddingMode.Zeros,
            "None" => PaddingMode.None,
            _ => throw new ArgumentException(LocalizationRegistry.Get("Encrypt.Msg_InvalidPadding", paddingMode))
        };
        using var algorithm = CreateAlgorithm();
        byte[] keyBytes = CipherTextEncoding.Decode(key, keyIvType);
        try { algorithm.Key = keyBytes; }
        finally { CryptographicOperations.ZeroMemory(keyBytes); }
        byte[] vector = mode == "CBC" ? CipherTextEncoding.Decode(iv, keyIvType) : [];
        byte[] input = encrypt ? CipherTextEncoding.Utf8.GetBytes(text) : CipherTextEncoding.Decode(text, outputType);
        byte[]? result = null;
        try
        {
            result = (encrypt, mode) switch
            {
                (true, "CBC") => algorithm.EncryptCbc(input, vector, padding),
                (false, "CBC") => algorithm.DecryptCbc(input, vector, padding),
                (true, _) => algorithm.EncryptEcb(input, padding),
                _ => algorithm.DecryptEcb(input, padding)
            };
            return encrypt ? CipherTextEncoding.Encode(result, outputType) : CipherTextEncoding.Utf8.GetString(result);
        }
        finally
        {
            if (encrypt) CryptographicOperations.ZeroMemory(input);
            else if (result != null) CryptographicOperations.ZeroMemory(result);
        }
    }
}
