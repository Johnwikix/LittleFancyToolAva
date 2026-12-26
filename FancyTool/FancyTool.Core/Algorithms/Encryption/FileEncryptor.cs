using FancyToolAva.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace FancyToolAva.Algorithms.Encryption;

/// <summary>保留旧接口的文本密钥约定，共用同一套流式处理与文件提交逻辑。</summary>
public class FileEncryptor : IFileEncryption
{
    private readonly FileEncryptionService _files = new(NullLogger<FileEncryptionService>.Instance);

    public Task EncryptFileAsync(string inputFilePath, string outputFilePath, string key, string iv,
        CancellationToken cancellationToken = default) =>
        _files.EncryptFileAsync(inputFilePath, outputFilePath, key, iv, cancellationToken: cancellationToken);

    public Task DecryptFileAsync(string inputFilePath, string outputFilePath, string key, string iv,
        CancellationToken cancellationToken = default) =>
        _files.DecryptFileAsync(inputFilePath, outputFilePath, key, iv, cancellationToken: cancellationToken);
}
