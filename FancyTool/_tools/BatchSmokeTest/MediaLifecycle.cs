using Avalonia.Threading;
using FancyToolAva.Models;
using FancyToolAva.Models.ViewStates;
using FancyToolAva.Services;
using FancyToolAva.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;

namespace BatchSmokeTest;

internal static partial class Program
{
    private static void VmMediaLifecycle(AudioConvertService audio, VideoTranscodeService video, string workDir)
    {
        string Dir(string name) => Directory.CreateDirectory(Path.Combine(workDir, name)).FullName;
        Run("ffmpeg-lazy-shared-validation", () =>
        {
            using var library = new FfmpegService(NullLogger<FfmpegService>.Instance);
            int events = 0;
            library.AvailabilityChanged += (_, _) => Interlocked.Increment(ref events);
            Check(!library.IsAvailable && library.VersionInfo == null, "constructor loaded native library");
            var validations = Enumerable.Range(0, 16).Select(_ => library.ValidateAsync()).ToArray();
            Pump(Task.WhenAll(validations));
            Check(validations.All(task => task.Result) && events == 1, "validation was not shared");
            Check(library.ValidateEncoder("LIBX264") && library.AvailableAudioEncoders.Contains("aac"), "encoder enumeration");
            library.Dispose();
            Check(!library.ValidateAsync().GetAwaiter().GetResult() && !library.IsAvailable, "disposed validation");
        });

        Run("vm-audio-planning-failure-retry-and-notification-thread", () =>
        {
            string root = Dir("media-retry");
            string sub = Directory.CreateDirectory(Path.Combine(root, "bad")).FullName;
            WriteSineWav(Path.Combine(root, "one.wav"), 44100, 1, 0.1);
            WriteSineWav(Path.Combine(sub, "two.wav"), 44100, 1, 0.1);
            var messages = new FakeNotifs();
            using var vm = new AudioConvertViewModel(audio, new FakeFfmpeg(), new FakeDialogs(), messages, new FakeViewState());
            int wrongThread = 0;
            void CheckThread()
            {
                if (!Dispatcher.UIThread.CheckAccess()) Interlocked.Increment(ref wrongThread);
            }
            vm.PropertyChanged += (_, _) => CheckThread();
            vm.FileItems.CollectionChanged += (_, _) => CheckThread();
            vm.AddDroppedPaths([root]);
            WaitFor(() => vm.FileItems.Count == 2, 10_000, "audio retry input");
            foreach (var item in vm.FileItems) item.PropertyChanged += (_, _) => CheckThread();

            vm.OutputFolder = Dir("media-retry-out");
            File.WriteAllText(Path.Combine(vm.OutputFolder, "bad"), "preserve");
            Pump(vm.StartConvertCommand.ExecuteAsync(null));
            Check(!vm.IsBusy && vm.CompletedCount == 1 && vm.FailedCount == 1, "planning error lost successes or stuck busy");
            Check(vm.FileItems.Count(item => item.Status == FileStatus.Failed && item.ErrorMessage != null) == 1,
                "per-file planning error detail");
            Check(File.ReadAllText(Path.Combine(vm.OutputFolder, "bad")) == "preserve", "conflicting file overwritten");
            vm.OutputFolder = Path.Combine(root, "missing");
            Pump(vm.StartConvertCommand.ExecuteAsync(null));
            Check(messages.ErrorCount == 1 && !vm.IsBusy && vm.StartConvertCommand.CanExecute(null), "top-level failure recovery");

            vm.OutputFolder = Dir("media-retry-fixed");
            Pump(vm.StartConvertCommand.ExecuteAsync(null));
            Check(vm.CompletedCount == 2 && vm.FailedCount == 0 && vm.ConversionProgress == 1, "retry count");
            Check(vm.FileItems.All(item => item.Progress == 1 && item.Status == FileStatus.Completed && item.ErrorMessage == null),
                "old error survived retry");
            Check(messages.SuccessCount == 1 && messages.WarningCount == 1, "partial and success notifications");
            Check(wrongThread == 0, "off-thread property notification");
        });

        Run("vm-video-concat-failure-cancel-and-retry", () =>
        {
            string root = Dir("media-concat");
            WriteTestAvi(Path.Combine(root, "first.avi"), 160, 120, 10, 1);
            WriteTestAvi(Path.Combine(root, "second.avi"), 160, 120, 10, 1);
            var messages = new FakeNotifs();
            using var vm = new VideoTranscodeViewModel(video, new FakeFfmpeg(), new FakeDialogs(), messages,
                new FakeViewState(), new AppPreferences());
            vm.AddDroppedPaths([root]);
            WaitFor(() => vm.FileItems.Count == 2, 10_000, "concat input");
            vm.OutputFolder = Dir("media-concat-out");
            vm.IsConcatMode = true;
            vm.FileItems[1].TrimStartSeconds = 0.01;
            vm.FileItems[1].TrimEndSeconds = 0.02;
            Pump(vm.StartTranscodeCommand.ExecuteAsync(null));
            Check(!vm.IsBusy && vm.CompletedCount == 0 && vm.FailedCount == 2, "partial concat advertised as a complete file");
            Check(messages.ErrorCount == 1 && !Directory.EnumerateFiles(vm.OutputFolder).Any(), "concat failure retained output");
            vm.FileItems[1].TrimStartSeconds = 0;
            vm.FileItems[1].TrimEndSeconds = null;
            Task cancelled = vm.StartTranscodeCommand.ExecuteAsync(null);
            Check(!vm.TogglePauseCommand.CanExecute(null), "concat should not allow pause");
            vm.TogglePauseCommand.Execute(null);
            Check(!vm.IsPaused, "direct pause bypassed guard");
            vm.StopTranscodeCommand.Execute(null);
            Pump(cancelled);
            Check(vm.CompletedCount == 0 && vm.FailedCount == 0 && messages.InfoCount == 1, "concat cancelled counts");
            Check(vm.FileItems.All(item => item.Status == FileStatus.Pending && item.Progress == 0), "cancelled concat statuses");
            vm.IsTwoPassEnabled = true;
            vm.SelectedRateControl = "Bitrate";
            Pump(vm.StartTranscodeCommand.ExecuteAsync(null));
            string output = Directory.GetFiles(vm.OutputFolder, "*.mp4").Single();
            Check(video.ProbeAsync(output).GetAwaiter().GetResult()?.DurationMs is >= 1900 and <= 2200, "concat output duration");
            Check(vm.CompletedCount == 2 && vm.ConversionProgress == 1 && vm.FailedCount == 0, "concat retry counts");
            Check(vm.FileItems.All(item => item.Status == FileStatus.Completed && item.ErrorMessage == null), "concat retry statuses");
        });

        Run("vm-late-ffmpeg-bounded-probes-and-clear", () =>
        {
            var library = new FakeFfmpeg(available: false);
            var service = new DelayedAudio();
            var messages = new FakeNotifs();
            using var vm = new AudioConvertViewModel(service, library, new FakeDialogs(), messages, new FakeViewState());
            string root = Dir("media-probes");
            for (int i = 0; i < 24; i++) WriteSineWav(Path.Combine(root, $"{i}.wav"), 44100, 1, 0.05);
            vm.AddDroppedPaths([root]);
            WaitFor(() => vm.FileItems.Count == 24, 10_000, "probe input");
            Check(!vm.StartConvertCommand.CanExecute(null) && service.ProbeTokens.Count == 0, "started before ffmpeg");
            Pump(Task.Run(library.SetReady));
            Check(vm.StartConvertCommand.CanExecute(null), "availability did not enable command");
            int count = service.ProbeTokens.Count;
            Check(count is > 0 and <= 4, "probe concurrency");
            var snapshot = vm.FileItems.ToArray();
            vm.ClearListCommand.Execute(null);
            Check(service.ProbeTokens.All(token => token.IsCancellationRequested), "in-flight probes not cancelled");
            service.ReleaseProbes.SetResult();
            Pump(Task.Delay(30));
            Check(service.ProbeTokens.Count == count && snapshot.All(item => item.ProbeInfo == null),
                "probe delivered into detached row or new work after clear");
            vm.AddDroppedPaths([root]);
            vm.StopConvertCommand.Execute(null);
            WaitFor(() => !vm.IsBusy, 10_000, "scan stop");
            Check(vm.FileItems.Count == 0, "cancelled scan re-added entries");

            static IEnumerable<string> BrokenScan()
            {
                yield return "invalid.wav";
                throw new IOException("drop provider failed");
            }
            vm.AddDroppedPaths(BrokenScan());
            WaitFor(() => !vm.IsBusy, 10_000, "scan failure recovery");
            Check(messages.ErrorCount == 1 && vm.FileItems.Count == 0, "unobserved drag error");
        });

        Run("vm-navigation-suspends-probes-and-shutdown-waits", () =>
        {
            var service = new DelayedAudio();
            using var vm = new AudioConvertViewModel(service, new FakeFfmpeg(), new FakeDialogs(), new FakeNotifs(), new FakeViewState());
            string root = Dir("media-navigation");
            for (int i = 0; i < 16; i++) WriteSineWav(Path.Combine(root, $"file-{i}.wav"), 44100, 1, 0.05);
            vm.AddDroppedPaths([root]);
            ((IViewLifecycle)vm).OnNavigatedFrom();
            WaitFor(() => vm.FileItems.Count == 16, 10_000, "background scan");
            Check(service.ProbeTokens.Count == 0, "background page launched more probes");
            ((IViewLifecycle)vm).OnNavigatedTo();
            Check(service.ProbeTokens.Count > 0 && vm.FileItems.Count == 16, "navigation did not restore queue");
            Task first = vm.StopAsync();
            Task second = vm.StopAsync();
            Check(!first.IsCompleted && !second.IsCompleted, "shutdown returned before native probes finished");
            service.ReleaseProbes.SetResult();
            Pump(Task.WhenAll(first, second));
            Check(vm.FileItems.All(item => item.ProbeInfo == null), "late probe published at shutdown");
            Check(!vm.AddFilesCommand.CanExecute(null) && !vm.StartConvertCommand.CanExecute(null), "shutdown accepted new work");
        });

        Run("vm-shutdown-drains-native-temp-before-dispose", () =>
        {
            string root = Dir("media-shutdown");
            string target = Dir("media-shutdown-out");
            WriteSineWav(Path.Combine(root, "drain.wav"), 44100, 2, 2);
            var service = new BlockNativeProgress(audio);
            using var vm = new AudioConvertViewModel(service, new FakeFfmpeg(), new FakeDialogs(), new FakeNotifs(), new FakeViewState());
            vm.OutputFolder = target;
            vm.AddDroppedPaths([root]);
            WaitFor(() => vm.FileItems.Count == 1, 10_000, "native input");
            Task run = vm.StartConvertCommand.ExecuteAsync(null);
            Task stopping;
            try
            {
                WaitFor(() => service.Started.Task.IsCompleted, 10_000, "native progress");
                Check(Directory.EnumerateFiles(target, ".ft-*.tmp*").Any(), "native staging file expected");
                ((IViewLifecycle)vm).OnNavigatedFrom();
                ((IViewLifecycle)vm).OnNavigatedTo();
                Check(vm.IsBusy && !service.Token.IsCancellationRequested, "navigation cancelled a running transcode");
                stopping = vm.StopAsync();
                Check(service.Token.IsCancellationRequested && !stopping.IsCompleted, "stop did not await actual native drain");
            }
            finally
            {
                service.Release.TrySetResult();
            }
            Pump(stopping);
            Check(!vm.IsBusy && !Directory.EnumerateFiles(target).Any(), "shutdown left staging files");
            Pump(run);
            Pump(vm.StopAsync());
        });

        foreach (bool dispose in new[] { false, true })
        {
            Run(dispose ? "vm-dispose-awaits-running-work" : "vm-stop-while-paused-ignores-late-progress", () =>
            {
                var service = new DelayedAudio();
                service.ReleaseProbes.SetResult();
                var messages = new FakeNotifs();
                using var vm = new AudioConvertViewModel(service, new FakeFfmpeg(), new FakeDialogs(), messages, new FakeViewState());
                string root = Dir(dispose ? "media-dispose" : "media-stop");
                for (int i = 0; i < 12; i++) WriteSineWav(Path.Combine(root, $"{i}.wav"), 44100, 1, 0.05);
                vm.AddDroppedPaths([root]);
                WaitFor(() => vm.FileItems.Count == 12, 10_000, "pause input");
                Task run = vm.StartConvertCommand.ExecuteAsync(null);
                WaitFor(() => service.Conversions.Count > 0, 10_000, "in-flight task");
                int started = service.Conversions.Count;
                Check(started < 12, "no pending work");
                vm.TogglePauseCommand.Execute(null);
                vm.FileItems[0].RemoveCommand.Execute(null);
                vm.ClearListCommand.Execute(null);
                Check(vm.IsPaused && vm.FileItems.Count == 12, "guarded mutation during conversion");
                if (dispose) vm.Dispose();
                else vm.StopConvertCommand.Execute(null);
                Check(vm.IsBusy && !run.IsCompleted, "cancel completed before native drain");
                Check(service.Conversions.All(entry => entry.Token.IsCancellationRequested), "token not propagated");
                service.ReleaseConversions.SetResult();
                Pump(run);
                Check(service.Conversions.Count == started && !vm.IsBusy && !vm.IsPaused, "cancellation dispatched more work");
                Check(vm.CompletedCount == 0 && vm.FailedCount == 0 && vm.ConversionProgress == 0, "cancelled counts");
                Check(messages.InfoCount == (dispose ? 0 : 1), "notification after disposal");
                if (dispose)
                {
                    Check(!vm.StartConvertCommand.CanExecute(null), "disposed command available");
                    return;
                }
                var late = service.Conversions[0].Reporter;
                Pump(vm.StartConvertCommand.ExecuteAsync(null));
                late.Report(0.25);
                Dispatcher.UIThread.RunJobs();
                Check(vm.FileItems.All(item => item.Status == FileStatus.Completed && item.Progress == 1),
                    "late progress changed committed state");
            });
        }
    }

    /// <summary>仅在首个进度回调设置测试屏障，编码与写盘调用真实进程内 FFmpeg。</summary>
    private sealed class BlockNativeProgress(AudioConvertService service) : IAudioConvertService, IProgress<double>
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Token { get; private set; }

        public Task<AudioProbeInfo?> ProbeAsync(string inputPath, CancellationToken ct = default) =>
            service.ProbeAsync(inputPath, ct);

        public Task ConvertAsync(string inputPath, string outputPath, AudioConvertOptions options,
            IProgress<double>? progress = null, CancellationToken ct = default)
        {
            Token = ct;
            return service.ConvertAsync(inputPath, outputPath, options, this, ct);
        }

        public void Report(double value)
        {
            if (value >= 1 || !Started.TrySetResult()) return;
            if (!Release.Task.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("native progress barrier");
        }
    }

    /// <summary>模拟取消信号已到达但原生调用仍需时间收尾的边界。实际格式和写盘另走真实 FFmpeg。</summary>
    private sealed class DelayedAudio : IAudioConvertService
    {
        public readonly TaskCompletionSource ReleaseProbes = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ReleaseConversions = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<CancellationToken> ProbeTokens { get; } = [];
        public List<(CancellationToken Token, IProgress<double> Reporter)> Conversions { get; } = [];

        public async Task<AudioProbeInfo?> ProbeAsync(string inputPath, CancellationToken ct = default)
        {
            ProbeTokens.Add(ct);
            await ReleaseProbes.Task.ConfigureAwait(false);
            return new AudioProbeInfo(inputPath, "pcm", 44100, 1, 16, 706, 50, false);
        }

        public async Task ConvertAsync(string inputPath, string outputPath, AudioConvertOptions options,
            IProgress<double>? progress = null, CancellationToken ct = default)
        {
            Check(!options.OverwriteOutput, "UI enabled overwriting an occupied path");
            Conversions.Add((ct, progress!));
            progress!.Report(0.4);
            await ReleaseConversions.Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            progress.Report(1);
        }
    }
}
