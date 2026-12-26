using System.Security.Cryptography;
using FancyToolAva.Services;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Paddings;
using Org.BouncyCastle.Crypto.Parameters;

namespace FancyToolAva.Algorithms.Encryption;

public sealed class SM4Encryption : IEncryptionSymmetric
{
    public int KeyBitLength => 128;
    public int IvBitLength => 128;

    public string Encrypt(string input, string? key, string? paddingModeStr, int keyLength,
        string? iv, string? mode, string? outputType = "base64", string? keyIvType = "text") =>
        Transform(input, key, iv, mode, paddingModeStr, outputType, keyIvType, encrypt: true);

    public string Decrypt(string input, string? key, string? paddingModeStr, int keyLength,
        string? iv, string? mode, string? outputType = "base64", string? keyIvType = "text") =>
        Transform(input, key, iv, mode, paddingModeStr, outputType, keyIvType, encrypt: false);

    private static string Transform(string text, string? key, string? iv, string? mode, string? padding,
        string? outputType, string? keyIvType, bool encrypt)
    {
        string kind = mode?.ToUpperInvariant() ?? "ECB";
        if (kind is not ("ECB" or "CBC"))
            throw new ArgumentException(LocalizationRegistry.Get("Encrypt.Msg_InvalidMode", kind));
        if (kind == "CBC" && string.IsNullOrEmpty(iv))
            throw new ArgumentException(LocalizationRegistry.Get("Encrypt.Msg_CbcNeedsIv"));
        IBlockCipherPadding blockPadding = padding?.ToUpperInvariant() switch
        {
            null or "" or "PKCS7" => new Pkcs7Padding(),
            "ISO10126" => new ISO10126d2Padding(),
            "ZEROBYTE" => new ZeroBytePadding(),
            _ => throw new ArgumentException(LocalizationRegistry.Get("Encrypt.Msg_InvalidPadding", padding!))
        };

        byte[] keyBytes = CipherTextEncoding.Decode(key, keyIvType);
        IBufferedCipher cipher;
        try
        {
            byte[] vector = kind == "CBC" ? CipherTextEncoding.Decode(iv, keyIvType) : [];
            if (keyBytes.Length != 16 || kind == "CBC" && vector.Length != 16)
                throw new ArgumentException(LocalizationRegistry.Get("Encrypt.Msg_Sm4Length"));
            var engine = new SM4Engine();
            var parameter = new KeyParameter(keyBytes);
            if (kind == "CBC")
            {
                cipher = new PaddedBufferedBlockCipher(new CbcBlockCipher(engine), blockPadding);
                cipher.Init(encrypt, new ParametersWithIV(parameter, vector));
            }
            else
            {
                cipher = new PaddedBufferedBlockCipher(engine, blockPadding);
                cipher.Init(encrypt, parameter);
            }
        }
        finally { CryptographicOperations.ZeroMemory(keyBytes); }

        byte[] input = encrypt ? CipherTextEncoding.Utf8.GetBytes(text) : CipherTextEncoding.Decode(text, outputType);
        byte[] output = new byte[cipher.GetOutputSize(input.Length)];
        try
        {
            int length = cipher.ProcessBytes(input, 0, input.Length, output, 0);
            length += cipher.DoFinal(output, length);
            // 仅使用库返回的有效区间，不能靠 TrimEnd 去掉合法的结尾空字符。
            return encrypt ? CipherTextEncoding.Encode(output.AsSpan(0, length), outputType)
                : CipherTextEncoding.Utf8.GetString(output, 0, length);
        }
        finally { CryptographicOperations.ZeroMemory(encrypt ? input : output); }
    }
}
