using FFmpeg.AutoGen;

namespace FancyToolAva.Services;

/// <summary>音频转换、视频转码和拼接共用的分帧器。编码器和封装器由调用方持有。</summary>
internal sealed unsafe class AudioFrameFeeder : IDisposable
{
    internal delegate void PacketWriter(AVPacket* packet);

    private readonly AVCodecContext* _encoder;
    private readonly AVFormatContext* _output;
    private readonly AVStream* _stream;
    private readonly int _capacity;
    private AVFrame* _frame;
    private AVPacket* _packet;
    private int _filled;
    private long _nextPts;

    public bool HasPackets { get; private set; }
    public PacketWriter? QueuePacket { get; set; }

    public AudioFrameFeeder(AVCodecContext* encoder, AVFormatContext* output, AVStream* stream)
    {
        _encoder = encoder;
        _output = output;
        _stream = stream;
        _capacity = Math.Max(0, encoder->frame_size);
        try
        {
            _packet = ffmpeg.av_packet_alloc();
            if (_packet == null) throw new OutOfMemoryException();
            if (_capacity == 0) return;
            _frame = ffmpeg.av_frame_alloc();
            if (_frame == null) throw new OutOfMemoryException();
            _frame->format = (int)encoder->sample_fmt;
            _frame->sample_rate = encoder->sample_rate;
            _frame->nb_samples = _capacity;
            FfmpegFile.Check(ffmpeg.av_channel_layout_copy(&_frame->ch_layout, &encoder->ch_layout), "av_channel_layout_copy");
            FfmpegFile.Check(ffmpeg.av_frame_get_buffer(_frame, 0), "av_frame_get_buffer");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>定位到新片段首样本。分帧缓冲里可能还保留上一段的尾部，不能把它整体移到下一段。</summary>
    public void SetStartSeconds(double seconds)
    {
        long target = (long)Math.Round(seconds * _encoder->sample_rate);
        if (_filled > 0 && target > _nextPts + _filled)
        {
            int padding = (int)Math.Min(_capacity - _filled, target - _nextPts - _filled);
            FfmpegFile.Check(ffmpeg.av_samples_set_silence(_frame->extended_data, _filled, padding,
                _encoder->ch_layout.nb_channels, _encoder->sample_fmt), "av_samples_set_silence");
            _filled += padding;
            if (_filled == _capacity) EmitBufferedFrame();
        }
        _nextPts = Math.Max(_nextPts, target - _filled);
    }

    public void Push(AVFrame* source)
    {
        if (_capacity == 0)
        {
            source->pts = _nextPts;
            _nextPts += source->nb_samples;
            Send(source);
            return;
        }

        int offset = 0;
        while (offset < source->nb_samples)
        {
            // 编码器可能保留上一帧引用。可写时复用缓冲，否则交由 FFmpeg 复制分离。
            if (_filled == 0)
                FfmpegFile.Check(ffmpeg.av_frame_make_writable(_frame), "av_frame_make_writable");
            int count = Math.Min(source->nb_samples - offset, _capacity - _filled);
            FfmpegFile.Check(ffmpeg.av_samples_copy(_frame->extended_data, source->extended_data, _filled, offset,
                count, _encoder->ch_layout.nb_channels, _encoder->sample_fmt), "av_samples_copy");
            _filled += count;
            offset += count;
            if (_filled == _capacity) EmitBufferedFrame();
        }
    }

    private void EmitBufferedFrame()
    {
        _frame->nb_samples = _filled;
        _frame->pts = _nextPts;
        _nextPts += _filled;
        Send(_frame);
        _filled = 0;
    }

    public void Flush()
    {
        if (_filled > 0) EmitBufferedFrame();
        Send(null);
    }

    private void Send(AVFrame* frame)
    {
        FfmpegFile.Check(ffmpeg.avcodec_send_frame(_encoder, frame), "avcodec_send_frame/audio");
        while (FfmpegFile.Received(ffmpeg.avcodec_receive_packet(_encoder, _packet), "avcodec_receive_packet/audio"))
        {
            ffmpeg.av_packet_rescale_ts(_packet, _encoder->time_base, _stream->time_base);
            _packet->stream_index = _stream->index;
            if (QueuePacket is { } queue) queue(_packet);
            else FfmpegFile.Check(ffmpeg.av_interleaved_write_frame(_output, _packet), "av_interleaved_write_frame/audio");
            HasPackets = true;
            ffmpeg.av_packet_unref(_packet);
        }
    }

    public void Dispose()
    {
        AVFrame* frame = _frame;
        AVPacket* packet = _packet;
        _frame = null;
        _packet = null;
        ffmpeg.av_frame_free(&frame);
        ffmpeg.av_packet_free(&packet);
    }
}
