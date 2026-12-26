using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using FancyToolAva.Utils;
using Microsoft.Extensions.Logging;
using Org.BouncyCastle.Utilities.Encoders;

namespace FancyToolAva.Services;

public sealed class FileEncryptionService(ILogger<FileEncryptionService> logger) : IFileEncryptionService
{
    private const int BufferSize = 64 * 1024;

    public Task EncryptFileAsync(string inputFilePath, string outputFilePath, string key, string iv,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default,
        string? keyIvType = "text", bool overwrite = true) =>
        TransformAsync(inputFilePath, outputFilePath, key, iv, keyIvType, true, progress, cancellationToken, overwrite);

    public Task DecryptFileAsync(string inputFilePath, string outputFilePath, string key, string iv,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default,
        string? keyIvType = "text", bool overwrite = true) =>
        TransformAsync(inputFilePath, outputFilePath, key, iv, keyIvType, false, progress, cancellationToken, overwrite);

    private async Task TransformAsync(string inputPath, string outputPath, string key, string iv, string? format,
        bool encrypt, IProgress<double>? progress, CancellationToken ct, bool overwrite)
    {
        ct.ThrowIfCancellationRequested();
        AtomicOutputFile.EnsureDifferentPaths(inputPath, outputPath);
        using var aes = Aes.Create();
        SetKeyAndIv(aes, key, iv, format);
        using var transform = encrypt ? aes.CreateEncryptor() : aes.CreateDecryptor();
        await using var input = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        long length = input.Length;
        if (!encrypt && (length == 0 || length % (aes.BlockSize / 8) != 0))
            throw new InvalidDataException(LocalizationRegistry.Get("FileEnc.Msg_InvalidCiphertext"));

        using var output = new AtomicOutputFile(outputPath, privateFile: true);
        // 读模式会在 EOF 消费最后一个块并校验填充。只有读完、写完且关流成功才能替换目标。
        await using (var source = new CryptoStream(input, transform, CryptoStreamMode.Read, leaveOpen: true))
        await using (var destination = new FileStream(output.TemporaryPath, FileMode.Truncate, FileAccess.Write,
            FileShare.None, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                int read;
                while ((read = await source.ReadAsync(buffer.AsMemory(0, BufferSize), ct).ConfigureAwait(false)) != 0)
                {
                    await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    if (progress != null && length > 0)
                        progress.Report(Math.Min(0.99, (double)input.Position / length));
                }
                await destination.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }
        output.Commit(ct, overwrite);
        progress?.Report(1);
        logger.LogDebug("文件处理完成 {Input} -> {Output}", inputPath, outputPath);
    }

    internal static int ValidateKeyAndIv(string key, string iv, string? format)
    {
        using var aes = Aes.Create();
        SetKeyAndIv(aes, key, iv, format);
        return aes.KeySize;
    }

    private static void SetKeyAndIv(Aes aes, string key, string iv, string? format)
    {
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(iv))
            throw new ArgumentException(LocalizationRegistry.Get("FileEnc.Msg_NeedKeyAndIv"));

        byte[] Decode(string value) => format switch
        {
            "hex" => Hex.Decode(value),
            "text" => Encoding.UTF8.GetBytes(value),
            "base64" => Convert.FromBase64String(value),
            _ => throw new ArgumentException(LocalizationRegistry.Get("FileEnc.Msg_FileFormatError"))
        };

        byte[] keyBytes = Decode(key);
        try
        {
            aes.Key = keyBytes;
            aes.IV = Decode(iv);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }
}
