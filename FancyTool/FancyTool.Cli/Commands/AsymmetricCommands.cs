using FancyToolAva.Algorithms.Encryption;
using FancyToolAva.Utils;
using Serilog;

namespace FancyToolAva.Cli.Commands;

internal static class AsymmetricCommands
{
    private static readonly RSAEncryption Rsa = new();
    private static readonly SM2Encryption Sm2 = new();

    public static void Register(Dictionary<string, Func<CliContext, Task<int>>> map)
    {
        map["rsa keygen"] = ctx => KeygenAsync(ctx, rsa: true);
        map["rsa encrypt"] = ctx => RsaTextAsync(ctx, encrypt: true);
        map["rsa decrypt"] = ctx => RsaTextAsync(ctx, encrypt: false);
        map["rsa file-encrypt"] = ctx => RsaFileAsync(ctx, encrypt: true);
        map["rsa file-decrypt"] = ctx => RsaFileAsync(ctx, encrypt: false);
        map["sm2 keygen"] = ctx => KeygenAsync(ctx, rsa: false);
        map["sm2 encrypt"] = ctx => Sm2TextAsync(ctx, encrypt: true);
        map["sm2 decrypt"] = ctx => Sm2TextAsync(ctx, encrypt: false);
    }

    private static int RsaKeyLength(CliContext ctx)
    {
        int bits = ctx.Args.GetInt("--key-length", 2048);
        if (bits is not (1024 or 2048 or 4096))
            throw new CliUsageException(ctx.Zh ? "RSA 密钥长度必须为 1024、2048 或 4096 位。" : "RSA key length must be 1024, 2048, or 4096.");
        return bits;
    }

    private static async Task<int> KeygenAsync(CliContext ctx, bool rsa)
    {
        string algorithm = rsa ? "RSA" : "SM2";
        int? keyLength = rsa ? RsaKeyLength(ctx) : null;
        string? format = rsa ? ctx.Args.GetChoice("--format", "PKCS#1", "PKCS#1", "PKCS#8") : null;
        string? outDir = ctx.Args.Get("--out-dir");
        string? publicPath = null;
        string? privatePath = null;
        if (outDir is not null)
        {
            string prefix = ctx.Args.Get("--prefix") ?? (rsa ? "rsa" : "sm2");
            if (prefix is "." or ".." || prefix.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                prefix.Contains('/') || prefix.Contains('\\'))
                throw new CliUsageException(ctx.Zh ? "--prefix 必须是文件名前缀，不能包含路径。" : "--prefix must be a file name prefix, not a path.");
            string extension = rsa ? ".pem" : ".txt";
            publicPath = Path.Combine(outDir, prefix + "-public" + extension);
            privatePath = Path.Combine(outDir, prefix + "-private" + extension);
            ctx.PrepareOutput(publicPath);
            ctx.PrepareOutput(privatePath);
        }
        else if (ctx.Args.Has("--prefix"))
        {
            throw new CliUsageException(ctx.Zh ? "--prefix 需要 --out-dir。" : "--prefix requires --out-dir.");
        }

        (string publicKey, string privateKey) = rsa ? Rsa.GenerateKeyPair(keyLength!.Value, format!) : Sm2.GenerateKeyPair();
        if (publicPath is not null && privatePath is not null)
        {
            await SavePairAsync(ctx, publicPath, publicKey, privatePath, privateKey).ConfigureAwait(false);
            if (ctx.Json)
                ctx.WriteJson(new { algorithm, keyLength, format, publicKeyPath = publicPath, privateKeyPath = privatePath });
            else
                ctx.WriteResult($"Public: {publicPath}\nPrivate: {privatePath}");
            return 0;
        }

        if (ctx.Json) ctx.WriteJson(new { algorithm, keyLength, format, publicKey, privateKey });
        else if (rsa) ctx.WriteResult($"----- PUBLIC KEY -----\n{publicKey}\n----- PRIVATE KEY -----\n{privateKey}");
        else ctx.WriteResult($"Public: {publicKey}\nPrivate: {privateKey}");
        return 0;
    }

    private static async Task SavePairAsync(CliContext ctx, string publicPath, string publicKey, string privatePath, string privateKey)
    {
        // 同一对密钥的并发 --force 必须串行提交。独占新建，绝不接管或清理已有文件。
        using var pairLock = new FileStream(privatePath + ".lock", FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        using var publicOutput = new AtomicOutputFile(publicPath);
        using var privateOutput = new AtomicOutputFile(privatePath, privateFile: true);
        await File.WriteAllTextAsync(publicOutput.TemporaryPath, publicKey, ctx.CancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(privateOutput.TemporaryPath, privateKey, ctx.CancellationToken).ConfigureAwait(false);
        ctx.CancellationToken.ThrowIfCancellationRequested();

        // 两个路径不能一次改名。提交中间不响应取消，第二步失败时恢复第一步替换的文件。
        string? backup = null;
        if (ctx.Force && File.Exists(publicPath))
        {
            backup = publicOutput.TemporaryPath + ".backup";
            File.Replace(publicOutput.TemporaryPath, publicPath, backup);
        }
        else
        {
            publicOutput.Commit(overwrite: false);
        }
        try
        {
            privateOutput.Commit(overwrite: ctx.Force);
        }
        catch (IOException ex)
        {
            RollbackPublicKey(ex);
            throw;
        }
        catch (UnauthorizedAccessException ex)
        {
            RollbackPublicKey(ex);
            throw;
        }
        if (backup is not null)
        {
            try { File.Delete(backup); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "无法清理密钥备份 {Backup}", backup);
                ctx.Error((ctx.Zh ? "无法清理旧公钥备份 " : "Could not remove previous public key backup: ") + backup);
            }
        }

        void RollbackPublicKey(Exception cause)
        {
            try
            {
                if (!string.Equals(File.ReadAllText(publicPath), publicKey, StringComparison.Ordinal))
                    throw new IOException(ctx.Zh ? "公钥文件在写入期间发生了变化。" : "Public key file changed during the operation.");
                if (backup is null) File.Delete(publicPath);
                else File.Move(backup, publicPath, overwrite: true);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                throw new IOException((ctx.Zh ? "无法还原公钥文件 " : "Unable to restore public key file: ") +
                    $"{publicPath} {backup} - {failure.Message}", cause);
            }
        }
    }

    private static async Task<int> RsaTextAsync(CliContext ctx, bool encrypt)
    {
        string padding = ctx.Args.GetChoice("--padding", "Pkcs1",
            "Pkcs1", "OaepSHA1", "OaepSHA256", "OaepSHA384", "OaepSHA512")!;
        int keyLength = RsaKeyLength(ctx);
        string key = await ReadKeyTextAsync(ctx).ConfigureAwait(false);
        string input = await ctx.ReadTextAsync().ConfigureAwait(false);
        string result = encrypt
            ? Rsa.Encrypt(input, key, padding, keyLength)
            : Rsa.Decrypt(input, key, padding, keyLength);
        await ctx.WriteOutputAsync(result, ctx.Args.Get("--out"), sensitive: !encrypt).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> RsaFileAsync(CliContext ctx, bool encrypt)
    {
        string input = ctx.Args.Require("--input", ctx.Zh ? "需要 -i/--input。" : "-i/--input is required.");
        string output = ctx.Args.Require("--out", ctx.Zh ? "需要 -o/--out。" : "-o/--out is required.");
        int keyLength = RsaKeyLength(ctx);
        if (!File.Exists(input)) throw new FileNotFoundException(null, input);
        string key = await ReadKeyTextAsync(ctx).ConfigureAwait(false);
        ctx.PrepareOutput(output);
        if (encrypt)
            await Rsa.EncryptFileAsync(input, output, key, keyLength, ctx.CancellationToken, ctx.Force).ConfigureAwait(false);
        else
            await Rsa.DecryptFileAsync(input, output, key, keyLength, ctx.CancellationToken, ctx.Force).ConfigureAwait(false);
        if (ctx.Json) ctx.WriteJson(new { input, output, bytes = new FileInfo(output).Length });
        else ctx.WriteResult(output);
        return 0;
    }

    private static async Task<int> Sm2TextAsync(CliContext ctx, bool encrypt)
    {
        string key = await ReadKeyTextAsync(ctx).ConfigureAwait(false);
        string mode = ctx.Args.GetChoice("--mode", "C1C2C3", "C1C2C3", "C1C3C2")!;
        string input = await ctx.ReadTextAsync().ConfigureAwait(false);
        string result = encrypt ? Sm2.Encrypt(input, key, mode) : Sm2.Decrypt(input, key, mode);
        await ctx.WriteOutputAsync(result, ctx.Args.Get("--out"), sensitive: !encrypt).ConfigureAwait(false);
        return 0;
    }

    private static async Task<string> ReadKeyTextAsync(CliContext ctx)
    {
        if (ctx.Args.Get("--key-value") is { } inline) return inline;
        string value = ctx.Args.Require("--key", ctx.Zh ? "需要 -k/--key 或 --key-value。" : "Provide -k/--key or --key-value.");
        if (!File.Exists(value)) return value;
        if (ctx.Args.Get("--out") is { } output)
            AtomicOutputFile.EnsureDifferentPaths(value, output);
        if (new FileInfo(value).Length > 1024 * 1024)
            throw new CliUsageException(ctx.Zh ? "密钥文件过大。" : "Key file is too large.");
        return await File.ReadAllTextAsync(value, ctx.CancellationToken).ConfigureAwait(false);
    }
}
