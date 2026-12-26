using System.Security.Cryptography;
using FancyToolAva.Algorithms;
using FancyToolAva.Algorithms.Encryption;
using FancyToolAva.Utils;
using Org.BouncyCastle.Crypto.Digests;

namespace FancyToolAva.Cli.Commands;

internal static class CryptoCommands
{
    public static void Register(Dictionary<string, Func<CliContext, Task<int>>> map)
    {
        foreach (string group in new[] { "aes", "des", "sm4" })
        {
            map[$"{group} keygen"] = ctx => SymmetricKeygenAsync(ctx, group);
            map[$"{group} encrypt"] = ctx => SymmetricAsync(ctx, group, encrypt: true);
            map[$"{group} decrypt"] = ctx => SymmetricAsync(ctx, group, encrypt: false);
        }

        foreach (string algorithm in new[] { "md5", "sha1", "sha256", "sha384", "sha512", "sm3" })
        {
            string captured = algorithm;
            map[$"hash {captured}"] = ctx => HashAsync(ctx, captured);
        }

        map["base64 encode"] = Base64Commands.EncodeAsync;
        map["base64 decode"] = Base64Commands.DecodeAsync;
    }

    private static IEncryptionSymmetric CreateSymmetric(string group) => group switch
    {
        "aes" => new AESEncryption(),
        "des" => new DESEncryption(),
        "sm4" => new SM4Encryption(),
        _ => throw new ArgumentOutOfRangeException(nameof(group)),
    };

    private static int DefaultKeyLength(string group) => group switch
    {
        "aes" => 128,
        "des" => 64,
        "sm4" => 128,
        _ => 128,
    };

    private static async Task<int> SymmetricKeygenAsync(CliContext ctx, string group)
    {
        IEncryptionSymmetric cipher = CreateSymmetric(group);
        string keyType = ctx.Args.GetChoice("--key-type", "text", "text", "base64", "hex")!;
        int keyLength = ctx.Args.GetInt("--key-length", DefaultKeyLength(group));
        ValidateKeyLength(ctx, group, keyLength);
        string key = ToolMethod.GenerateSymmetricKey(keyLength, keyType);
        string iv = ToolMethod.GenerateSymmetricKey(cipher.IvBitLength, keyType);
        if (ctx.Json)
        {
            ctx.WriteJson(new { algorithm = group.ToUpperInvariant(), keyLength, keyType, key, iv });
        }
        else
        {
            ctx.WriteResult($"Key: {key}\nIV: {iv}");
        }
        await Task.CompletedTask;
        return 0;
    }

    private static async Task<int> SymmetricAsync(CliContext ctx, string group, bool encrypt)
    {
        IEncryptionSymmetric cipher = CreateSymmetric(group);
        string keyType = ctx.Args.GetChoice("--key-type", "text", "text", "base64", "hex")!;
        int keyLength = ctx.Args.GetInt("--key-length", DefaultKeyLength(group));
        ValidateKeyLength(ctx, group, keyLength);
        string mode = ctx.Args.GetChoice("--mode", "CBC", "ECB", "CBC")!;
        string padding = ctx.Args.GetChoice("--padding", "PKCS7",
            group == "sm4" ? ["PKCS7", "ISO10126", "ZEROBYTE"] : ["PKCS7", "Zeros", "None"])!;
        string outputFormat = ctx.Args.GetChoice("--output-format", "base64", "base64", "hex")!;

        string? key = ctx.Args.Get("--key");
        string? iv = ctx.Args.Get("--iv");
        bool generatedKey = false;
        bool generatedIv = false;
        if (string.IsNullOrEmpty(key))
        {
            if (!encrypt) throw new CliUsageException(ctx.Zh ? "解密需要 -k/--key。" : "Decryption requires -k/--key.");
            key = ToolMethod.GenerateSymmetricKey(keyLength, keyType);
            generatedKey = true;
        }
        if (string.IsNullOrEmpty(iv) && mode == "CBC")
        {
            if (!encrypt) throw new CliUsageException(ctx.Zh ? "解密 CBC 密文需要 --iv。" : "CBC decryption requires --iv.");
            iv = ToolMethod.GenerateSymmetricKey(cipher.IvBitLength, keyType);
            generatedIv = true;
        }

        ctx.ReportGeneratedKey(generatedKey ? key : null, generatedIv ? iv : null, keyType);
        string input = await ctx.ReadTextAsync().ConfigureAwait(false);
        string result = encrypt
            ? cipher.Encrypt(input, key, padding, keyLength, iv, mode, outputFormat, keyType)
            : cipher.Decrypt(input, key, padding, keyLength, iv, mode, outputFormat, keyType);

        string? output = ctx.Args.Get("--out");
        await ctx.WriteOutputAsync(result, output, new
        {
            result, output,
            key = generatedKey ? key : null,
            iv = generatedIv ? iv : null,
            keyType, mode, padding, outputFormat,
        }, sensitive: !encrypt).ConfigureAwait(false);
        return 0;
    }

    private static void ValidateKeyLength(CliContext ctx, string group, int keyLength)
    {
        bool valid = group switch
        {
            "aes" => keyLength is 128 or 192 or 256,
            "des" => keyLength == 64,
            "sm4" => keyLength == 128,
            _ => false,
        };
        if (!valid) throw new CliUsageException(ctx.Zh
            ? $"{group.ToUpperInvariant()} 不支持 {keyLength} 位密钥。"
            : $"Unsupported {group.ToUpperInvariant()} key length: {keyLength}");
    }

    private static async Task<int> HashAsync(CliContext ctx, string algorithm)
    {
        int length = ctx.Args.GetInt("--length", 32);
        if (length is not (16 or 32))
            throw new CliUsageException(ctx.Zh ? "MD5 输出长度必须为 16 或 32。" : "--length must be 16 or 32 for MD5.");
        await using Stream input = ctx.OpenInput();
        CancellationToken ct = ctx.CancellationToken;
        byte[] hash = algorithm switch
        {
            "md5" => await MD5.HashDataAsync(input, ct).ConfigureAwait(false),
            "sha1" => await SHA1.HashDataAsync(input, ct).ConfigureAwait(false),
            "sha256" => await SHA256.HashDataAsync(input, ct).ConfigureAwait(false),
            "sha384" => await SHA384.HashDataAsync(input, ct).ConfigureAwait(false),
            "sha512" => await SHA512.HashDataAsync(input, ct).ConfigureAwait(false),
            "sm3" => await HashSm3Async(input, ct).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm)),
        };
        string text = ctx.Args.GetBool("--lower") ? Convert.ToHexStringLower(hash) : Convert.ToHexString(hash);
        if (algorithm == "md5" && length == 16) text = text.Substring(8, 16);
        string? output = ctx.Args.Get("--out");
        await ctx.WriteOutputAsync(text, output, new { algorithm, hash = text, output }).ConfigureAwait(false);
        return 0;
    }

    private static async Task<byte[]> HashSm3Async(Stream input, CancellationToken ct)
    {
        var digest = new SM3Digest();
        byte[] buffer = new byte[64 * 1024];
        int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            digest.BlockUpdate(buffer, 0, read);
        byte[] hash = new byte[digest.GetDigestSize()];
        digest.DoFinal(hash, 0);
        return hash;
    }
}
