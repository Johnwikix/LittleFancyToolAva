using System.Buffers;
using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using FancyToolAva.Utils;

namespace FancyToolAva.Cli.Commands;

/// <summary>以固定大小的缓冲区处理文件和管道，不把整个文件转成数组和多份字符串。</summary>
internal static class Base64Commands
{
    private const int BlockSize = 48 * 1024;

    public static Task<int> EncodeAsync(CliContext ctx) => ConvertAsync(ctx, encode: true);
    public static Task<int> DecodeAsync(CliContext ctx) => ConvertAsync(ctx, encode: false);

    private static async Task<int> ConvertAsync(CliContext ctx, bool encode)
    {
        string? output = ctx.Args.Get("--out");
        await using Stream input = ctx.OpenInput();
        if (output is not null) ctx.PrepareOutput(output);
        IAsyncEnumerable<ReadOnlyMemory<byte>> blocks = encode ? ReadBlocks(input, ctx.CancellationToken) : DecodeBlocks(input, ctx);
        if (output is null && ctx.Json) return await WriteJsonAsync(ctx, blocks).ConfigureAwait(false);

        using var destination = output is null ? null : new AtomicOutputFile(output);
        await using (Stream stream = destination is null ? Console.OpenStandardOutput() :
            new FileStream(destination.TemporaryPath, FileMode.Truncate, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            byte[] encoded = encode ? new byte[Base64.GetMaxEncodedToUtf8Length(BlockSize)] : [];
            await foreach (ReadOnlyMemory<byte> block in blocks.ConfigureAwait(false))
            {
                ReadOnlyMemory<byte> bytes = block;
                if (encode)
                {
                    OperationStatus status = Base64.EncodeToUtf8(block.Span, encoded, out _, out int written);
                    if (status != OperationStatus.Done) throw new InvalidDataException(status.ToString());
                    bytes = encoded.AsMemory(0, written);
                }
                await stream.WriteAsync(bytes, ctx.CancellationToken).ConfigureAwait(false);
            }
        }

        if (destination is not null)
        {
            long bytes = new FileInfo(destination.TemporaryPath).Length;
            destination.Commit(ctx.CancellationToken, ctx.Force);
            if (ctx.Json) ctx.WriteJson(new { output, bytes });
            else ctx.Info((ctx.Zh ? "已写入 " : "Wrote ") + output);
        }
        else if (encode)
        {
            // 纯文本结果保持命令行换行约定，二进制标准输出不能多一个字节。
            Console.Out.WriteLine();
        }
        return 0;
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadBlocks(Stream input, [EnumeratorCancellation] CancellationToken ct)
    {
        // 每个非末块都对齐 3 字节，避免短读在中间插入填充字符。
        byte[] buffer = new byte[BlockSize];
        while (true)
        {
            int read = await input.ReadAtLeastAsync(buffer, BlockSize, throwOnEndOfStream: false, ct).ConfigureAwait(false);
            if (read == 0) yield break;
            yield return buffer.AsMemory(0, read);
        }
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> DecodeBlocks(Stream input, CliContext ctx)
    {
        using var reader = new StreamReader(input, Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
            bufferSize: 16 * 1024, leaveOpen: true);
        char[] characters = new char[32 * 1024];
        byte[] decoded = new byte[characters.Length / 4 * 3];
        int carry = 0;
        bool padded = false;
        while (true)
        {
            int read = await reader.ReadAsync(characters.AsMemory(carry), ctx.CancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            int count = carry;
            for (int i = carry; i < carry + read; i++)
            {
                char c = characters[i];
                if (!char.IsWhiteSpace(c)) characters[count++] = c;
            }
            if (padded && count > 0) throw InvalidBase64();
            int complete = count - count % 4;
            if (complete > 0)
            {
                if (!Convert.TryFromBase64Chars(characters.AsSpan(0, complete), decoded, out int written))
                    throw InvalidBase64();
                padded = characters[complete - 1] == '=';
                yield return decoded.AsMemory(0, written);
            }
            carry = count - complete;
            if (carry > 0) Array.Copy(characters, complete, characters, 0, carry);
        }
        if (carry > 0) throw InvalidBase64();

        CliUsageException InvalidBase64() =>
            new(ctx.Zh ? "输入不是有效的 Base64。" : "Input is not valid Base64.");
    }

    private static async Task<int> WriteJsonAsync(CliContext ctx, IAsyncEnumerable<ReadOnlyMemory<byte>> blocks)
    {
        await using Stream stdout = Console.OpenStandardOutput();
        await using var writer = new Utf8JsonWriter(stdout);
        writer.WriteStartObject();
        writer.WritePropertyName("base64");
        Exception? failure = null;
        try
        {
            await foreach (var block in blocks.ConfigureAwait(false))
            {
                writer.WriteBase64StringSegment(block.Span, isFinalSegment: false);
                await writer.FlushAsync(ctx.CancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is CliUsageException or IOException or OperationCanceledException)
        {
            // 流式 JSON 在末块发现错误时仍须结束当前对象，不能再追加第二份 JSON。
            failure = ex;
        }
        writer.WriteBase64StringSegment([], isFinalSegment: true);
        if (failure is not null)
        {
            writer.WriteBoolean("success", false);
            writer.WriteString("error", failure.Message);
        }
        writer.WriteEndObject();
        await writer.FlushAsync().ConfigureAwait(false);
        Console.Out.WriteLine();
        return failure switch
        {
            null => 0,
            CliUsageException => 2,
            OperationCanceledException when ctx.CancellationToken.IsCancellationRequested => 130,
            _ => 1,
        };
    }
}
