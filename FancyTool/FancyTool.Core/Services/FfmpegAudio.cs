using FFmpeg.AutoGen;

namespace FancyToolAva.Services;

/// <summary>独立音频转换和视频音轨共用的编码器能力对齐策略。</summary>
internal static unsafe class FfmpegAudio
{
    /// <summary>把采样率对齐到编码器支持表中最接近的一档；编码器未声明则原样返回。</summary>
    internal static int SnapRateToEncoder(AVCodecContext* encCtx, AVCodec* encoder, int rate)
    {
        // wmav2 没有向 FFmpeg 声明支持表，但编码时最高只接受 48 kHz。
        if (encoder->id == AVCodecID.AV_CODEC_ID_WMAV2) rate = Math.Min(rate, 48000);
        void* cfg = null;
        int count = 0;
        int ret = ffmpeg.avcodec_get_supported_config(encCtx, encoder,
            AVCodecConfig.AV_CODEC_CONFIG_SAMPLE_RATE, 0, &cfg, &count);
        if (ret < 0 || cfg == null || count <= 0) return rate;
        int* rates = (int*)cfg;
        int best = 0, bestDiff = int.MaxValue;
        for (int i = 0; i < count; i++)
        {
            int diff = Math.Abs(rates[i] - rate);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = rates[i];
            }
        }
        return best != 0 ? best : rate;
    }

    /// <summary>所选采样格式不在编码器支持表时改用其首选格式（如构建差异导致的 s16/fltp 变化）。</summary>
    internal static AVSampleFormat AlignSampleFormat(AVCodecContext* encCtx, AVCodec* encoder, AVSampleFormat want)
    {
        void* cfg = null;
        int count = 0;
        int ret = ffmpeg.avcodec_get_supported_config(encCtx, encoder,
            AVCodecConfig.AV_CODEC_CONFIG_SAMPLE_FORMAT, 0, &cfg, &count);
        if (ret < 0 || cfg == null || count <= 0) return want;
        AVSampleFormat* fmts = (AVSampleFormat*)cfg;
        for (int i = 0; i < count; i++)
            if (fmts[i] == want) return want;
        return fmts[0];
    }

    // 优先使用当前布局或同声道数布局；不支持多声道的编码器（如 MP3）回退到立体声/单声道，
    // 由 swresample 实际下混，不能只改输入帧的标签。
    internal static void SetEncoderChannelLayout(AVCodecContext* encCtx, AVCodec* encoder, AVCodecContext* decoder)
    {
        // 不在 av_channel_layout_uninit 后读取声道数。已知的 5.1(side) 等布局沿用输入声道位置。
        if (decoder->ch_layout.order == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE)
            FfmpegFile.Check(ffmpeg.av_channel_layout_copy(&encCtx->ch_layout, &decoder->ch_layout), "av_channel_layout_copy");
        else
            ffmpeg.av_channel_layout_default(&encCtx->ch_layout, Math.Max(1, decoder->ch_layout.nb_channels));
        void* config = null;
        int count = 0;
        int ret = ffmpeg.avcodec_get_supported_config(encCtx, encoder,
            AVCodecConfig.AV_CODEC_CONFIG_CHANNEL_LAYOUT, 0, &config, &count);
        if (ret < 0 || config == null || count <= 0) return;
        AVChannelLayout* layouts = (AVChannelLayout*)config;
        AVChannelLayout* selected = null;
        int channels = encCtx->ch_layout.nb_channels;
        for (int i = 0; i < count; i++)
        {
            if (ffmpeg.av_channel_layout_compare(&encCtx->ch_layout, &layouts[i]) == 0) return;
            int candidateChannels = layouts[i].nb_channels;
            if (candidateChannels == channels ||
                (candidateChannels <= Math.Min(2, channels) &&
                 (selected == null || candidateChannels > selected->nb_channels)))
                selected = &layouts[i];
        }
        if (selected == null)
            throw new InvalidOperationException(LocalizationRegistry.Get("Common.Msg_FfmpegFailed", "AVChannelLayout"));
        ffmpeg.av_channel_layout_uninit(&encCtx->ch_layout);
        FfmpegFile.Check(ffmpeg.av_channel_layout_copy(&encCtx->ch_layout, selected), "av_channel_layout_copy");
    }
}
