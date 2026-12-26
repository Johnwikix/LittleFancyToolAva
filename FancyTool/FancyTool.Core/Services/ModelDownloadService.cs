using System.Net.Http.Headers;
using System.Security.Cryptography;
using FancyToolAva.Utils;
using Microsoft.Extensions.Logging;

namespace FancyToolAva.Services;

public sealed class ModelDownloadException : Exception
{
    public ModelDownloadException(string message) : base(message) { }
    public ModelDownloadException(string message, Exception inner) : base(message, inner) { }
}

public sealed class ModelDownloadService
{
    private readonly HttpClient _http;
    private readonly ILogger<ModelDownloadService> _logger;
    private static readonly TimeSpan PerFileTimeout = TimeSpan.FromMinutes(15);

    public ModelDownloadService(HttpClient http, ILogger<ModelDownloadService> logger)
    {
        _http = http;
        _logger = logger;
        _http.Timeout = PerFileTimeout + TimeSpan.FromSeconds(30);
    }

    /// <summary>
    /// Ensures every entry is present on disk under <paramref name="targetDirectory"/>.
    /// Already-valid files (matching SHA256) are skipped. Missing or invalid files
    /// are downloaded from the mirror first, falling back to the official source.
    /// </summary>
    public async Task EnsureModelsAsync(
        IReadOnlyList<ModelManifestEntry> entries,
        string targetDirectory,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        using var access = await ModelStorage.AcquireAsync(ct).ConfigureAwait(false);
        await EnsureModelsCoreAsync(entries, targetDirectory, progress, ct).ConfigureAwait(false);
    }

    // Resolve the managed root after acquiring access, and retain it through native
    // session creation so validation and inference always open the same files.
    internal async Task<T> UseModelsAsync<T>(IReadOnlyList<ModelManifestEntry> entries,
        Func<string> directory, Func<string, T> use, IProgress<ModelDownloadProgress>? progress, CancellationToken ct)
    {
        using var access = await ModelStorage.AcquireAsync(ct).ConfigureAwait(false);
        string root = directory();
        await EnsureModelsCoreAsync(entries, root, progress, ct).ConfigureAwait(false);
        return use(root);
    }

    private async Task EnsureModelsCoreAsync(IReadOnlyList<ModelManifestEntry> entries,
        string targetDirectory, IProgress<ModelDownloadProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(targetDirectory);

        var failures = new List<string>();
        for (int i = 0; i < entries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = entries[i];
            string finalPath = Path.Combine(targetDirectory, entry.FileName);
            try
            {
                await EnsureOneAsync(entry, finalPath, progress, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to ensure model {File}", entry.FileName);
                failures.Add($"{entry.FileName}: {ex.Message}");
                progress?.Report(new ModelDownloadProgress(
                    entry.FileName, ModelDownloadStage.Failed, 0, null, ex.Message));
            }
        }

        if (failures.Count > 0)
            throw new ModelDownloadException(
                string.Join(Environment.NewLine, failures));
    }

    private async Task EnsureOneAsync(
        ModelManifestEntry entry,
        string finalPath,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken ct)
    {
        if (File.Exists(finalPath) && await MatchesSha256Async(finalPath, entry.Sha256, ct).ConfigureAwait(false))
        {
            progress?.Report(new ModelDownloadProgress(
                entry.FileName, ModelDownloadStage.Done, new FileInfo(finalPath).Length, null));
            return;
        }

        if (entry.BundledRelativePath is { } relativePath)
        {
            string bundled = Path.Combine(AppContext.BaseDirectory, relativePath);
            if (!await MatchesSha256Async(bundled, entry.Sha256, ct).ConfigureAwait(false))
                throw new ModelDownloadException($"Bundled model missing or corrupt: {entry.FileName}");
            using var temporary = new AtomicOutputFile(finalPath);
            progress?.Report(new ModelDownloadProgress(entry.FileName, ModelDownloadStage.Verifying, 0, null));
            await using (var input = File.OpenRead(bundled))
            await using (var output = new FileStream(temporary.TemporaryPath, FileMode.Truncate, FileAccess.Write, FileShare.None))
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            if (!await MatchesSha256Async(temporary.TemporaryPath, entry.Sha256, ct).ConfigureAwait(false))
                throw new ModelDownloadException(LocalizationRegistry.Get("Settings.Msg_ModelVerify", entry.FileName));
            Install(temporary, ct);
            progress?.Report(new ModelDownloadProgress(entry.FileName, ModelDownloadStage.Done, new FileInfo(finalPath).Length, null));
            return;
        }

        var urls = ResolveUrls(entry);

        Exception? lastError = null;
        foreach (var url in urls)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // ResponseHeadersRead 后 HttpClient.Timeout 不再约束响应体读取。
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(PerFileTimeout);
                await DownloadAndVerifyAsync(url, finalPath, entry, progress, deadline.Token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                lastError = new TimeoutException(LocalizationRegistry.Get("Settings.Msg_ModelTimeout", entry.FileName));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Download attempt failed for {Url}", url);
                lastError = ex;
            }
        }

        ct.ThrowIfCancellationRequested();
        throw new ModelDownloadException(LocalizationRegistry.Get("Settings.Msg_ModelDownloadFailed", entry.FileName), lastError!);
    }

    private static IReadOnlyList<string> ResolveUrls(ModelManifestEntry entry)
    {
        // If the user (or launcher) overrides the Hugging Face endpoint via the
        // standard HF_ENDPOINT variable, swap the host on the official URL.
        string? overrideHost = Environment.GetEnvironmentVariable("HF_ENDPOINT");
        var urls = new List<string>(3) { entry.MirrorUrl, entry.SourceUrl };
        if (!string.IsNullOrWhiteSpace(overrideHost))
        {
            string normalized = overrideHost.TrimEnd('/');
            if (entry.SourceUrl.StartsWith("https://huggingface.co/", StringComparison.OrdinalIgnoreCase))
            {
                string path = entry.SourceUrl["https://huggingface.co".Length..];
                urls.Insert(0, normalized + path);
            }
        }
        return urls;
    }

    private async Task DownloadAndVerifyAsync(
        string url,
        string finalPath,
        ModelManifestEntry entry,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken ct)
    {
        progress?.Report(new ModelDownloadProgress(
            entry.FileName, ModelDownloadStage.Connecting, 0, null));

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("FancyTool", "1.1"));

        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new ModelDownloadException(
                $"HTTP {(int)response.StatusCode} from {url}");
        }

        long? total = response.Content.Headers.ContentLength;

        using var output = new AtomicOutputFile(finalPath);
        string tempPath = output.TemporaryPath;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var src = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var dst = new FileStream(
            tempPath, FileMode.Truncate, FileAccess.Write, FileShare.None,
            bufferSize: 64 * 1024, useAsync: true))
        {
            var buffer = new byte[64 * 1024];
            long downloaded = 0;
            int read;
            var lastReport = 0L;
            progress?.Report(new ModelDownloadProgress(
                entry.FileName, ModelDownloadStage.Downloading, 0, total));
            while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                hash.AppendData(buffer.AsSpan(0, read));
                downloaded += read;
                // Throttle progress reports: ~50 Hz cap is wasteful for 33 MB
                // on slow links, so emit at most once per 256 KB.
                if (downloaded - lastReport >= 256 * 1024)
                {
                    lastReport = downloaded;
                    progress?.Report(new ModelDownloadProgress(
                        entry.FileName, ModelDownloadStage.Downloading, downloaded, total));
                }
            }
            await dst.FlushAsync(ct).ConfigureAwait(false);
        }

        progress?.Report(new ModelDownloadProgress(
            entry.FileName, ModelDownloadStage.Verifying, new FileInfo(tempPath).Length, total));

        if (entry.Sha256.Length != 0 && !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), entry.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new ModelDownloadException(
                $"SHA256 mismatch for {entry.FileName} (downloaded from {url}).");
        }

        Install(output, ct);
        progress?.Report(new ModelDownloadProgress(
            entry.FileName, ModelDownloadStage.Done, new FileInfo(finalPath).Length, total));
    }

    private void Install(AtomicOutputFile output, CancellationToken ct)
    {
        string? backup = output.CommitWithBackup(ct);
        if (backup != null)
            _logger.LogWarning("模型与清单不符，已在替换前保留原件 {Backup}", backup);
    }

    private static async Task<bool> MatchesSha256Async(string path, string expected, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(expected)) return true;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return string.Equals(Convert.ToHexString(hash), expected, StringComparison.OrdinalIgnoreCase);
    }
}
