using FancyToolAva.Models;
using FancyToolAva.Services;
using FancyToolAva.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;

namespace DesktopSmokeTest;

internal static partial class Program
{
    private sealed class BackupPrompt : IDialogService
    {
        public FileKeyBackupChoice Choice { get; set; } = FileKeyBackupChoice.AlreadySaved;
        public int Requests { get; private set; }

        public Task<TResult?> ShowDialogAsync<TResult>(object viewModel) where TResult : class =>
            throw new NotSupportedException();

        public async Task<FileKeyBackupChoice> ConfirmFileKeyBackupAsync()
        {
            Requests++;
            await Task.Yield();
            return Choice;
        }
    }

    private static async Task KeyBackupCases()
    {
        await Case("file-key-backup-cancel-export-retry-and-reimport", async dir =>
        {
            string source = CreateFile(dir, "input.json", "original");
            string target = Path.Combine(dir, "backup.json");
            var picker = new Picker { Source = target };
            var prompt = new BackupPrompt { Choice = FileKeyBackupChoice.Cancel };
            using var vm = new FileEncryptionViewModel(Files, picker, new Notices(), States(), prompt)
                { OutputDirectory = dir };
            vm.FileItems.Add(new(source));
            await vm.StartEncryptCommand.ExecuteAsync(null);
            Check(!vm.IsBusy && prompt.Requests == 1 && Directory.GetFiles(dir).Length == 1, "cancel started a batch");
            prompt.Choice = FileKeyBackupChoice.Export;
            await vm.StartEncryptCommand.ExecuteAsync(null);
            Check(prompt.Requests == 2 && Directory.GetFiles(dir).Length == 1, "canceling picker started a batch");
            picker.SavePath = source;
            await vm.StartEncryptCommand.ExecuteAsync(null);
            Check(prompt.Requests == 3 && File.ReadAllText(source) == "original" && Directory.GetFiles(dir).Length == 1,
                "key export replaced a queued input");
            picker.SavePath = target;
            await vm.StartEncryptCommand.ExecuteAsync(null);
            Check(prompt.Requests == 4 && File.Exists(target) && vm.CompletedCount == 1, "export did not precede encryption");
            var encrypted = vm.FileItems[0].OutputPath!;
            var bytes = File.ReadAllBytes(encrypted);
            picker.SavePath = encrypted;
            await vm.ExportKeyIvCommand.ExecuteAsync(null);
            Check(File.ReadAllBytes(encrypted).SequenceEqual(bytes), "key export replaced completed output");
            vm.GenerateKeyCommand.Execute(null);
            prompt.Choice = FileKeyBackupChoice.Cancel;
            await vm.StartEncryptCommand.ExecuteAsync(null);
            Check(prompt.Requests == 5 && vm.CompletedCount == 1 && vm.FileItems[0].OutputPath == encrypted,
                "new key skipped confirmation or canceled confirmation erased results");
            await vm.ImportKeyIvCommand.ExecuteAsync(null);
            await Files.DecryptFileAsync(encrypted, Path.Combine(dir, "clear"), vm.Key, vm.Iv, keyIvType: "hex");
            Check(File.ReadAllText(Path.Combine(dir, "clear")) == "original", "backup cannot restore output");
            await vm.StartEncryptCommand.ExecuteAsync(null);
            Check(prompt.Requests == 5 && vm.CompletedCount == 1 && vm.FileItems[0].OutputPath != encrypted,
                "already imported key asked for backup");
            vm.Key = vm.Key[0] == '0' ? "1" + vm.Key[1..] : "0" + vm.Key[1..];
            await vm.StartEncryptCommand.ExecuteAsync(null);
            Check(prompt.Requests == 6, "manual key edit bypassed confirmation");
        });
        await Case("file-key-backup-preserves-failed-decrypt-resume", async dir =>
        {
            var prompt = new BackupPrompt { Choice = FileKeyBackupChoice.Cancel };
            using var vm = new FileEncryptionViewModel(Files, new Picker(), new Notices(), States(), prompt)
                { OutputDirectory = dir, KeyIvTypeIndex = 0, Key = Key, Iv = Iv };
            string input = Path.Combine(dir, "abc.enc");
            vm.FileItems.Add(new(input));
            await vm.StartDecryptCommand.ExecuteAsync(null);
            string? error = vm.FileItems[0].ErrorMessage;
            Check(prompt.Requests == 0 && vm.FailedCount == 1 && !string.IsNullOrEmpty(error), "decrypt required backup");
            await vm.StartEncryptCommand.ExecuteAsync(null);
            Check(prompt.Requests == 1 && vm.FailedCount == 1 && vm.FileItems[0].ErrorMessage == error && vm.HasUnfinished,
                "backup cancellation disturbed failed decrypt");
            await Files.EncryptFileAsync(CreateFile(dir, "text", "OK"), input, Key, Iv);
            await vm.ResumeCommand.ExecuteAsync(null);
            Check(prompt.Requests == 1 && vm.CompletedCount == 1 && File.ReadAllText(Path.Combine(dir, "abc")) == "OK",
                "backup cancellation changed direction");
        });
    }

    private static async Task BatchCases()
    {
        await KeyBackupCases();
        await Case("revocation-preparation-drains-file-write", async dir =>
        {
            string source = CreateFile(dir, "source", new string('A', 2 * 1024 * 1024));
            string input = Path.Combine(dir, "input.enc");
            string target = CreateFile(dir, "prior", "keep");
            await Files.EncryptFileAsync(source, input, Key, Iv);
            using var paused = new PausedFiles();
            using var cts = new CancellationTokenSource();
            var decrypt = Task.Run(async () =>
            {
                try { await Files.DecryptFileAsync(input, target, Key, Iv, paused, cts.Token); }
                catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            });
            await paused.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            bool locked = false;
            bool saved = false;
            Task prepare;
            try
            {
                prepare = LicenseSessionRestarter.PrepareAsync(() => locked = true, () =>
                {
                    cts.Cancel();
                    return decrypt;
                }, () => saved = decrypt.IsCompleted && !Directory.EnumerateFiles(dir, ".ft-*").Any());
                Check(locked && cts.IsCancellationRequested && !saved && !prepare.IsCompleted, "revoked window was not locked immediately");
            }
            finally { paused.Release.Set(); }
            await prepare;
            await decrypt;
            Check(saved && File.ReadAllText(target) == "keep", "saved before cleanup or replaced user file");
        });
        await Case("revocation-preparation-bounded-and-failure-isolated", async dir =>
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool started = false;
            bool saved = false;
            var task = LicenseSessionRestarter.PrepareAsync(() => throw new IOException("window closed"),
                () => { started = true; return gate.Task; }, () => saved = true);
            try
            {
                Check(started && !task.IsCompleted, "blocking cleanup was skipped");
                await task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(saved && !gate.Task.IsCompleted, "cleanup timeout was not bounded");
            }
            finally { gate.TrySetResult(); }
        });
        await Case("file-key-options-preserve-user-values", async dir =>
        {
            string path = Path.Combine(dir, "export.json");
            using var vm = new FileEncryptionViewModel(Files, new Picker { Source = path, SavePath = path }, new Notices(), States(), new BackupPrompt())
            {
                KeyIvTypeIndex = 0, Key = Key, Iv = Iv
            };
            vm.KeyLengthIndex = 2;
            vm.KeyIvTypeIndex = 1;
            vm.KeyIvTypeIndex = 0;
            Check(vm.Key == Key && vm.Iv == Iv, "changing options replaced a typed key");
            await vm.ExportKeyIvCommand.ExecuteAsync(null);
            vm.GenerateKeyCommand.Execute(null);
            Check(vm.Key.Length == 32 && vm.Iv.Length == 16, "explicit generation ignored selections");
            await vm.ImportKeyIvCommand.ExecuteAsync(null);
            Check(vm.Key == Key && vm.Iv == Iv && vm.KeyLengthIndex == 0 && vm.KeyIvTypeIndex == 0, "import failed");
            vm.KeyLengthIndex = 1;
            vm.KeyIvTypeIndex = 2;
            Check(vm.Key == Key && vm.Iv == Iv, "changing options replaced an imported key");
            File.WriteAllText(path, """{"Key":"bad","Iv":"bad","Format":"unknown"}""");
            await vm.ImportKeyIvCommand.ExecuteAsync(null);
            Check(vm.Key == Key && vm.Iv == Iv && !vm.IsBusy, "invalid input replaced a previous key");
        });
        await Case("batch-resume-does-not-repeat-completed-files", async dir =>
        {
            string input = CreateFile(dir, "first", "first");
            string missing = Path.Combine(dir, "second");
            string output = Directory.CreateDirectory(Path.Combine(dir, "output")).FullName;
            using var vm = CreateBatch(Files, output);
            vm.FileItems.Add(new(input));
            vm.FileItems.Add(new(missing));
            await vm.StartEncryptCommand.ExecuteAsync(null);
            Check(vm.CompletedCount == 1 && vm.FailedCount == 1 && vm.HasUnfinished &&
                vm.ResumeCommand.CanExecute(null), "partial failure summary");
            string first = vm.FileItems[0].OutputPath!;
            Check(vm.FileItems[1].ErrorMessage?.Length > 0 && File.Exists(first), "missing details");
            File.WriteAllText(missing, "second");
            await vm.ResumeCommand.ExecuteAsync(null);
            Check(vm.CompletedCount == 1 && vm.FailedCount == 0 && !vm.HasUnfinished &&
                vm.FileItems[0].OutputPath == first && Directory.GetFiles(output).Length == 2, "retry duplicated success");
            foreach (var row in vm.FileItems)
            {
                await Files.DecryptFileAsync(row.OutputPath!, row.OutputPath + ".plain", Key, Iv);
                Check(File.ReadAllText(row.OutputPath + ".plain") == File.ReadAllText(row.FilePath), "retry content");
            }
        });

        foreach (bool stop in new[] { false, true })
            await Case(stop ? "batch-exit-drains-inflight" : "batch-cancel-and-resume", async dir =>
            {
                using var gate = new PausedFiles();
                using var vm = CreateBatch(gate, dir);
                vm.FileItems.Add(new(CreateFile(dir, "input", new string('a', 128 * 1024))));
                Task run = vm.StartEncryptCommand.ExecuteAsync(null);
                await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Task? stopping = null;
                try
                {
                    Check(vm.IsBusy && vm.FileItems[0].IsLocked && !vm.ClearListCommand.CanExecute(null)
                        && !vm.StartDecryptCommand.CanExecute(null), "working queue can be mutated");
                    Check(Directory.EnumerateFiles(dir, ".ft-*").Any(), "no staged output");
                    if (stop)
                    {
                        stopping = vm.StopAsync();
                        Check(!stopping.IsCompleted && !vm.StopAsync().IsCompleted, "shutdown preceded underlying I/O");
                    }
                    else vm.CancelCommand.Execute(null);
                    Check(!run.IsCompleted && vm.IsBusy && !vm.CancelCommand.CanExecute(null),
                        "cancel reported completion before the underlying operation stopped");
                }
                finally { gate.Release.Set(); }
                if (stopping != null) await stopping;
                await run;
                Check(Directory.GetFiles(dir).Length == 1 && !vm.IsBusy && !vm.FileItems[0].IsLocked,
                    "staged output survived cancellation");
                if (stop)
                    Check(!vm.AddFilesCommand.CanExecute(null) && !vm.ResumeCommand.CanExecute(null), "accepted after stop");
                else
                {
                    Check(vm.ResumeCommand.CanExecute(null), "retry disabled");
                    await vm.ResumeCommand.ExecuteAsync(null);
                    Check(vm.CompletedCount == 1 && File.Exists(vm.FileItems[0].OutputPath), "cancel recovery failed");
                }
            });

        await Case("image-sr-failure-preserves-request-and-retries", async dir =>
        {
            AppPaths.InitializeModelsDirectory(Path.Combine(dir, "models"));
            using var requests = new Requests();
            using var http = new HttpClient(requests);
            using var sr = new SuperResolutionService(NullLogger<SuperResolutionService>.Instance,
                new AppPreferences(), new ModelDownloadService(http, NullLogger<ModelDownloadService>.Instance));
            using var vm = new ImageConvertViewModel(Images, sr, new Picker(), new Notices(), States())
            {
                OutputFolder = Directory.CreateDirectory(Path.Combine(dir, "out")).FullName,
                FormatIndex = 1,
                IsSuperResolutionEnabled = true
            };
            vm.FileItems.Add(new(MakeImage(dir)));
            await vm.StartConvertCommand.ExecuteAsync(null);
            Check(vm.CompletedCount == 0 && vm.IsSuperResolutionEnabled && vm.HasUnfinished &&
                vm.FailedCount == 1 && vm.FileItems[0].ErrorMessage?.Length > 0 &&
                Directory.GetFiles(vm.OutputFolder).Length == 0 && requests.Paths.Count > 0, "failure hidden or SR silently bypassed");
            vm.IsSuperResolutionEnabled = false;
            await vm.ResumeCommand.ExecuteAsync(null);
            Check(vm.CompletedCount == 1 && vm.FailedCount == 0 && !vm.HasUnfinished, "retry without SR");
        });
        await Case("batch-scan-duplicate-and-missing", async dir =>
        {
            string item = CreateFile(Path.Combine(dir, "source"), "item", "data");
            using var vm = CreateBatch(Files, dir);
            vm.AddDroppedPaths([dir, item, Path.Combine(dir, "missing")]);
            while (vm.IsBusy) await Task.Delay(5);
            Check(vm.Rows.Count == 1 && vm.FileItems.Single().FilePath == item, "scan duplicate or missing");
            vm.Rows[0].RemoveCommand.Execute(null);
            Check(!vm.HasRows && !vm.StartEncryptCommand.CanExecute(null), "remove left queue runnable");
        });
    }

    private static FileEncryptionViewModel CreateBatch(IFileEncryptionService service, string folder) =>
        new(service, new Picker(), new Notices(), States(), new BackupPrompt())
        {
            OutputDirectory = folder,
            KeyIvTypeIndex = 0,
            Key = Key,
            Iv = Iv
        };

    // 在真实流式写入完成一块以后挂起回调，模拟退出时底层尚未返回。
    private sealed class PausedFiles : IFileEncryptionService, IProgress<double>, IDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();

        public void Report(double value)
        {
            Entered.TrySetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("checkpoint");
        }

        public Task EncryptFileAsync(string inputFilePath, string outputFilePath, string key, string iv,
            IProgress<double>? progress = null, CancellationToken cancellationToken = default,
            string? keyIvType = "text", bool overwrite = true) =>
            Files.EncryptFileAsync(inputFilePath, outputFilePath, key, iv, this, cancellationToken, keyIvType, overwrite);

        public Task DecryptFileAsync(string inputFilePath, string outputFilePath, string key, string iv,
            IProgress<double>? progress = null, CancellationToken cancellationToken = default,
            string? keyIvType = "text", bool overwrite = true) => throw new NotSupportedException();

        public void Dispose() => Release.Dispose();
    }
}
