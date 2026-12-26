using System.Text;
using System.Text.Json;
using FancyToolAva.Models;
using FancyToolAva.Services;
using FancyToolAva.Utils;

namespace FancyToolAva.Cli.Commands;

internal static class FileCommands
{
    public static void Register(Dictionary<string, Func<CliContext, Task<int>>> map)
    {
        map["file encrypt"] = ctx => FileCryptoAsync(ctx, encrypt: true);
        map["file decrypt"] = ctx => FileCryptoAsync(ctx, encrypt: false);
        map["file keygen"] = KeygenAsync;
        map["file compare"] = CompareAsync;
    }

    private static int KeyLength(CliContext ctx)
    {
        int bits = ctx.Args.GetInt("--key-length", 128);
        if (bits is not (128 or 192 or 256))
            throw new CliUsageException(ctx.Zh ? "密钥长度必须为 128、192 或 256 位。" : "--key-length must be 128, 192, or 256.");
        return bits;
    }

    private static async Task<int> KeygenAsync(CliContext ctx)
    {
        string keyType = ctx.Args.GetChoice("--key-type", "hex", "text", "base64", "hex")!;
        string key = ToolMethod.GenerateSymmetricKey(KeyLength(ctx), keyType);
        string iv = ToolMethod.GenerateSymmetricKey(128, keyType);
        string json = JsonSerializer.Serialize(new { Key = key, Iv = iv, Format = keyType });
        string? path = ctx.Args.Get("--out");
        if (path is not null)
            await ctx.WriteFileAsync(path, json, sensitive: true).ConfigureAwait(false);
        ctx.WriteResult(ctx.Json || path is null ? json : path);
        return 0;
    }

    private static Task<int> FileCryptoAsync(CliContext ctx, bool encrypt)
    {
        var batch = new CliBatch(ctx, allowImplicitOutput: true);
        string? key = ctx.Args.Get("--key");
        string? iv = ctx.Args.Get("--iv");
        string keyType = "hex";
        int keyLength = KeyLength(ctx);
        if (ctx.Args.Get("--key-file") is { } keyFile)
        {
            (key, iv, keyType) = ReadKeyFile(ctx, keyFile);
            if (ctx.Args.Get("--key-type") is { } requested && !requested.Equals(keyType, StringComparison.OrdinalIgnoreCase))
                throw new CliUsageException(ctx.Zh ? "--key-type 与密钥文件格式不一致。" : "--key-type does not match the key file.");
        }
        else
        {
            keyType = ctx.Args.GetChoice("--key-type", keyType, "text", "base64", "hex")!;
        }

        if (!encrypt && (key is null || iv is null))
            throw new CliUsageException(ctx.Zh ? "解密需要同时指定 -k 和 --iv，或提供 --key-file。" : "Decryption requires both -k and --iv, or --key-file.");
        string? generatedKey = key is null ? ToolMethod.GenerateSymmetricKey(keyLength, keyType) : null;
        string? generatedIv = iv is null ? ToolMethod.GenerateSymmetricKey(128, keyType) : null;
        key ??= generatedKey!;
        iv ??= generatedIv!;
        // 整批共享一组密钥，扫描和创建任何输出前只预检一次。
        int actualLength;
        try
        {
            actualLength = FileEncryptionService.ValidateKeyAndIv(key, iv, keyType);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or IOException or System.Security.Cryptography.CryptographicException)
        {
            throw new CliUsageException(ctx.Zh ? "密钥或 IV 的格式、长度无效。" : "Invalid key or IV format or length.");
        }
        if (ctx.Args.Has("--key-length") && keyLength != actualLength)
            throw new CliUsageException(ctx.Zh ? "--key-length 与密钥长度不一致。" : "--key-length does not match the key.");
        ctx.ReportGeneratedKey(generatedKey, generatedIv, keyType);
        var service = ctx.Get<IFileEncryptionService>();
        return batch.RunAsync(input => DefaultOutputName(input, encrypt), (input, output, progress) =>
            encrypt
                ? service.EncryptFileAsync(input, output, key, iv, progress, ctx.CancellationToken, keyType, batch.Overwrite)
                : service.DecryptFileAsync(input, output, key, iv, progress, ctx.CancellationToken, keyType, batch.Overwrite),
            key: generatedKey, iv: generatedIv, keyType: generatedKey is null && generatedIv is null ? null : keyType);
    }

    private static string DefaultOutputName(string name, bool encrypt)
    {
        if (encrypt) return name + ".enc";
        if (!name.EndsWith(".enc", StringComparison.OrdinalIgnoreCase) || name[..^4] is "" or "." or "..")
            return name + ".dec";
        return name[..^4];
    }

    private static (string Key, string Iv, string Format) ReadKeyFile(CliContext ctx, string path)
    {
        using FileStream file = File.OpenRead(path);
        if (file.Length > 1024 * 1024)
            throw new CliUsageException(ctx.Zh ? "密钥文件过大。" : "Key file is too large.");
        using var reader = new StreamReader(file);
        using var document = JsonDocument.Parse(reader.ReadToEnd());
        JsonElement root = document.RootElement;
        string? Read(string name)
        {
            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                    return property.Value.GetString();
            }
            return null;
        }
        string? key = Read("Key");
        string? iv = Read("Iv");
        // GUI / file keygen 使用 Format，file encrypt --json 的回执使用 keyType。
        string format = (Read("Format") ?? Read("KeyType"))?.ToLowerInvariant() ?? "hex";
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(iv))
            throw new CliUsageException(ctx.Zh ? "密钥文件中需要 Key 和 Iv。" : "Key file must contain Key and Iv.");
        if (format is not ("text" or "base64" or "hex"))
            throw new CliUsageException(ctx.Zh ? "密钥文件中的 Format 无效。" : "Invalid Format in key file.");
        return (key, iv, format);
    }

    private static async Task<int> CompareAsync(CliContext ctx)
    {
        string source = ctx.Args.Require("--source", ctx.Zh ? "需要 -s/--source。" : "-s/--source is required.");
        string target = ctx.Args.Require("--target", ctx.Zh ? "需要 -d/--target。" : "-d/--target is required.");
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);
        if (!Directory.Exists(target)) throw new DirectoryNotFoundException(target);
        bool useMusic = ctx.Args.GetBool("--music-title");
        bool useHash = ctx.Args.GetBool("--hash") || (!useMusic && !ctx.Args.Has("--hash"));
        if (!useHash && !useMusic)
            throw new CliUsageException(ctx.Zh ? "至少启用一种比较方式。" : "Select at least one comparison method.");
        string? csvPath = ctx.Args.Get("--csv");
        bool replaceCsv = false;
        if (csvPath is not null)
        {
            replaceCsv = ctx.Force && File.Exists(csvPath);
            if (replaceCsv && (FilePathIdentity.IsInsideDirectory(source, csvPath) || FilePathIdentity.IsInsideDirectory(target, csvPath)))
                throw new CliUsageException(ctx.Zh
                    ? "CSV 输出不能覆盖参与比较的文件。"
                    : "CSV output cannot overwrite a file in either comparison directory.");
            ctx.PrepareOutput(csvPath);
        }
        var service = ctx.Get<IFolderCompareService>();
        List<FolderCompareResult> results = await service.CompareFoldersAsync(
            source, target, useHash, useMusic, ctx.ProgressReporter, ctx.CancellationToken).ConfigureAwait(false);
        ctx.ProgressDone();

        // 先提交 CSV。写入错误时 stdout 只能有一个错误对象，不能先报成功再输出第二份 JSON。
        if (csvPath is not null)
            await WriteCsvAsync(ctx, csvPath, results, replaceCsv).ConfigureAwait(false);

        if (ctx.Json)
        {
            await ctx.WriteJsonAsync(results.Select(r => new
            {
                relativePath = r.RelativePath,
                state = r.State.ToString(),
                sourceDetail = r.SourceDetail,
                targetDetail = r.TargetDetail,
            })).ConfigureAwait(false);
        }
        else
        {
            foreach (var group in results.CountBy(r => r.State))
                Console.Out.WriteLine($"{group.Key}: {group.Value}");
            Console.Out.WriteLine();
            foreach (FolderCompareResult result in results)
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                if (result.State == CompareState.Match) continue;
                Console.Out.Write($"{result.State}  {result.RelativePath}");
                if (!string.IsNullOrEmpty(result.SourceDetail)) Console.Out.Write("  <- " + result.SourceDetail);
                if (!string.IsNullOrEmpty(result.TargetDetail)) Console.Out.Write("  -> " + result.TargetDetail);
                Console.Out.WriteLine();
            }
        }
        return results.Any(r => r.State == CompareState.Error) ? 1 : 0;
    }

    private static async Task WriteCsvAsync(CliContext ctx, string path, List<FolderCompareResult> results, bool replaceCsv)
    {
        using var output = new AtomicOutputFile(path);
        await using (var writer = new StreamWriter(output.TemporaryPath, append: false, new UTF8Encoding(false), 32768))
        {
            await writer.WriteLineAsync("relativePath,state,sourceDetail,targetDetail").ConfigureAwait(false);
            foreach (FolderCompareResult row in results)
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                string line = $"{Csv(row.RelativePath)},{row.State},{Csv(row.SourceDetail)},{Csv(row.TargetDetail)}";
                await writer.WriteLineAsync(line).ConfigureAwait(false);
            }
        }
        // 首次检查时不存在的目标只允许新增。替换已有 CSV 时再次检查目录链接是否改变。
        bool overwrite = replaceCsv &&
            !FilePathIdentity.IsInsideDirectory(ctx.Args.Get("--source")!, path) &&
            !FilePathIdentity.IsInsideDirectory(ctx.Args.Get("--target")!, path);
        output.Commit(ctx.CancellationToken, overwrite);
        ctx.Info((ctx.Zh ? "CSV 已写入 " : "CSV written to ") + path);
    }

    private static string Csv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value.AsSpan().IndexOfAny(",\"\n\r") < 0) return value;
        return '"' + value.Replace("\"", "\"\"", StringComparison.Ordinal) + '"';
    }
}
