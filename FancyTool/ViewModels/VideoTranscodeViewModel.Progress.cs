using FancyToolAva.Models;
using FancyToolAva.Services;
using FancyToolAva.Utils;

namespace FancyToolAva.ViewModels;

public partial class VideoTranscodeViewModel
{
    /// <summary>进度合并到 UI 队列，完成时同步提交编码器最后一次上报的真实帧数。</summary>
    private sealed class EncodingStatisticsReporter(VideoFileItem item) : IProgress<VideoEncodingProgress>, IDisposable
    {
        private readonly ThrottledProgress<VideoEncodingProgress> _updates =
            new(item.UpdateEncodingStatistics, TimeSpan.FromMilliseconds(50));
        private VideoEncodingProgress? _latest;

        public void Report(VideoEncodingProgress value)
        {
            Volatile.Write(ref _latest, value);
            _updates.Report(value);
        }

        public void PublishLatest() => item.UpdateEncodingStatistics(Volatile.Read(ref _latest));
        public void Dispose() => _updates.Dispose();
    }

    /// <summary>拼接由单个编码会话顺序上报。捕获当前片段索引后合并 UI 更新，预览仍按需写入有界缓冲。</summary>
    private sealed class ConcatProgress : IConcatProgress, IVideoPreviewSink, IProgress<VideoEncodingProgress>, IDisposable
    {
        private readonly VideoTranscodeViewModel _owner;
        private readonly VideoFileItem[] _items;
        private readonly MediaBatch _batch;
        private readonly ThrottledProgress<(int Index, double Total, double Local)> _updates;
        private readonly ThrottledProgress<(int Index, VideoEncodingProgress Value)> _statistics;
        private IVideoPreviewSink? _preview;
        private int _index;
        private double _start;
        private double _duration;

        public ConcatProgress(VideoTranscodeViewModel owner, VideoFileItem[] items, MediaBatch batch)
        {
            _owner = owner;
            _items = items;
            _batch = batch;
            _updates = new(PublishProgress, TimeSpan.FromMilliseconds(50));
            _statistics = new(update =>
            {
                if (!_batch.Cancelled) _items[update.Index].UpdateEncodingStatistics(update.Value);
            }, TimeSpan.FromMilliseconds(50));
        }

        public void BeginSegment(int index, double start, double duration)
        {
            _index = index;
            _start = start;
            _duration = duration;
            _preview = new ProgressPreviewSink(_owner, _items[index]);
            Report(start);
        }

        public void Report(double value)
        {
            double local = _duration > 0 ? Math.Clamp((value - _start) / _duration, 0, 1) : 0;
            _updates.Report((_index, value, local));
        }

        private void PublishProgress((int Index, double Total, double Local) update)
        {
            if (_batch.Cancelled || _owner.IsStopping) return;
            var target = _items[update.Index];
            if (_owner._concatSegment != update.Index + 1)
            {
                if (_owner._concatSegment > 0) _items[_owner._concatSegment - 1].Status = FileStatus.Pending;
                _owner._concatSegment = update.Index + 1;
                target.Status = FileStatus.Converting;
                _owner.SelectedFileItem = target;
            }
            target.Progress = update.Local;
            _owner.ConversionProgress = Math.Clamp(update.Total, _owner.ConversionProgress, 1);
            _owner.RefreshBatchProgressText();
        }

        public void Report(VideoEncodingProgress value) => _statistics.Report((_index, value));

        public bool WantsFrame => _preview?.WantsFrame == true;
        public void Publish(ReadOnlySpan<byte> pixels, int width, int height, double positionSeconds) =>
            _preview?.Publish(pixels, width, height, positionSeconds);
        public void Report(VideoPreviewFrame frame) => _preview?.Report(frame);

        public void Dispose()
        {
            _updates.Dispose();
            _statistics.Dispose();
            _preview = null;
        }
    }
}
