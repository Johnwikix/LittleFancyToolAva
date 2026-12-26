using System.Diagnostics;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace FancyToolAva.Services;

/// <summary>本地文件解复用器。取消回调的句柄覆盖打开、探测、读取和关闭的整个原生生命周期。</summary>
internal sealed unsafe class FfmpegInput : IDisposable
{
    private sealed record InterruptState(CancellationToken Token, long Deadline);

    // FFmpeg 只持有函数指针，委托必须始终有托管根。
    private static readonly AVIOInterruptCB_callback Interrupt = static opaque =>
    {
        var state = (InterruptState)GCHandle.FromIntPtr((nint)opaque).Target!;
        return state.Token.IsCancellationRequested || Stopwatch.GetTimestamp() >= state.Deadline ? 1 : 0;
    };

    private GCHandle _interruptState;
    private AVFormatContext* _context;
    public AVFormatContext* Context => _context;

    public FfmpegInput(string path, CancellationToken ct, int timeoutSeconds = 0,
        int probeBytes = 0, int analyzeSeconds = 0)
    {
        ct.ThrowIfCancellationRequested();
        AVFormatContext* context = null;
        AVDictionary* options = null;
        try
        {
            context = ffmpeg.avformat_alloc_context();
            if (context == null) throw new OutOfMemoryException();
            if (timeoutSeconds > 0 || ct.CanBeCanceled)
            {
                long deadline = timeoutSeconds > 0
                    ? Stopwatch.GetTimestamp() + timeoutSeconds * Stopwatch.Frequency : long.MaxValue;
                _interruptState = GCHandle.Alloc(new InterruptState(ct, deadline));
                context->interrupt_callback = new AVIOInterruptCB
                {
                    callback = Interrupt,
                    opaque = (void*)GCHandle.ToIntPtr(_interruptState)
                };
            }
            if (probeBytes > 0) context->probesize = probeBytes;
            if (analyzeSeconds > 0) context->max_analyze_duration = analyzeSeconds * ffmpeg.AV_TIME_BASE;
            FfmpegFile.Check(ffmpeg.av_dict_set(&options, "protocol_whitelist", "file", 0), "protocol_whitelist");
            int result = ffmpeg.avformat_open_input(&context, path, null, &options);
            ct.ThrowIfCancellationRequested();
            if (result < 0)
                throw FFmpegNative.CreateException(result, LocalizationRegistry.Get("VideoTranscode.Msg_OpenFailed", path));
            result = ffmpeg.avformat_find_stream_info(context, null);
            ct.ThrowIfCancellationRequested();
            if (result < 0)
                throw FFmpegNative.CreateException(result, LocalizationRegistry.Get("VideoTranscode.Msg_ReadStreamInfoFailed", path));
            _context = context;
        }
        catch
        {
            if (context != null) ffmpeg.avformat_close_input(&context);
            if (_interruptState.IsAllocated) _interruptState.Free();
            throw;
        }
        finally
        {
            ffmpeg.av_dict_free(&options);
        }
    }

    public void Dispose()
    {
        AVFormatContext* context = _context;
        _context = null;
        if (context != null) ffmpeg.avformat_close_input(&context);
        if (_interruptState.IsAllocated) _interruptState.Free();
    }
}

/// <summary>操作和错误码独立存放，调用者无需解析本地化文案判断原生错误。</summary>
internal sealed class FfmpegOperationException(string operation, int code)
    : InvalidOperationException($"{LocalizationRegistry.Get("Common.Msg_FfmpegFailed", operation)} (FFmpeg {code}, {FFmpegNative.GetErrorString(code)})")
{
    public string Operation { get; } = operation;
    public int ErrorCode { get; } = code;
}

/// <summary>统一处理文件模式 FFmpeg 错误，避免将写盘错误或解码失败当作流结束。</summary>
internal static unsafe class FfmpegFile
{
    private const int Again = -11;

    internal static void Check(int result, string operation)
    {
        if (result < 0)
            throw new FfmpegOperationException(operation, result);
    }

    internal static bool Received(int result, string operation)
    {
        if (result >= 0) return true;
        if (result == Again || result == ffmpeg.AVERROR_EOF) return false;
        Check(result, operation);
        return false;
    }

    internal static void CheckPacket(AVPacket* packet)
    {
        if ((packet->flags & ffmpeg.AV_PKT_FLAG_CORRUPT) != 0)
            Check(ffmpeg.AVERROR_INVALIDDATA, "AV_PKT_FLAG_CORRUPT");
    }

    internal static void CheckFrame(AVFrame* frame)
    {
        if ((frame->flags & ffmpeg.AV_FRAME_FLAG_CORRUPT) != 0 || frame->decode_error_flags != 0)
            Check(ffmpeg.AVERROR_INVALIDDATA, "avcodec_receive_frame");
    }

    internal static void CheckRead(int result, AVFormatContext* input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // 部分解复用器在底层读取失败时返回 EOF，pb 仍保留实际错误。
        if (input->pb != null && input->pb->error != ffmpeg.AVERROR_EOF)
            Check(input->pb->error, "avio_read");
        if (result != ffmpeg.AVERROR_EOF) Check(result, "av_read_frame");
    }

    internal static void Finish(AVFormatContext* output)
    {
        Check(ffmpeg.av_write_trailer(output), "av_write_trailer");
        if (output->pb == null || (output->oformat->flags & ffmpeg.AVFMT_NOFILE) != 0) return;
        // avio_closep 会刷新缓冲并置空 pb，失败时仍由外层释放封装器并清理临时文件。
        Check(output->pb->error, "avio_write");
        Check(ffmpeg.avio_closep(&output->pb), "avio_closep");
    }
}
