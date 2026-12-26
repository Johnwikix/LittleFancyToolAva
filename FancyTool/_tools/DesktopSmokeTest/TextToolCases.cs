using Avalonia.Threading;
using FancyToolAva.Algorithms;
using FancyToolAva.Algorithms.Encryption;
using FancyToolAva.Models.ViewStates;
using FancyToolAva.Services;
using FancyToolAva.ViewModels;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace DesktopSmokeTest;

internal static partial class Program
{
    private static int MeasureText()
    {
        Console.WriteLine($"runtime={Environment.Version} os={Environment.OSVersion} processors={Environment.ProcessorCount}");
        var base64 = new Base64Encryption();
        var md5 = new Md5Encryption();
        var sha = new SHAEncrpytion();
        foreach (int size in new[] { 32, 1024 * 1024 })
        {
            string source = new('a', size);
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(source));
            int count = size < 1024 ? 50_000 : 12;
            Measure("encode", () => base64.Encrypt(source));
            Measure("decode", () => base64.Decrypt(encoded));
            Measure("md5-format", () => md5.Encrypt(source, "UPPER", 16));
            Measure("sha-format", () => sha.Encrypt(source, "lower", 0, "SHA256"));

            void Measure(string name, Func<string> run)
            {
                string result = run();
                for (int i = 0; i < Math.Min(count, 10_000); i++) result = run();
                for (int trial = 1; trial <= 3; trial++)
                {
                    GC.Collect();
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    long start = Stopwatch.GetTimestamp();
                    for (int i = 0; i < count; i++) result = run();
                    var elapsed = Stopwatch.GetElapsedTime(start);
                    long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                    Console.WriteLine($"{name} size={size} trial={trial} count={count} bytesPerCall={(double)bytes / count:F3} elapsedMs={elapsed.TotalMilliseconds:F3} resultChars={result.Length}");
                }
                GC.KeepAlive(result);
            }
        }
        return 0;
    }

    private static async Task TextToolCases()
    {
        await Case("text-base64-utf8-retry-and-empty-guards", async _ =>
        {
            var notices = new TextNotices();
            var vm = new Base64ViewModel(States(), notices);
            Check(!vm.EncodeCommand.CanExecute(null) && !vm.DecodeCommand.CanExecute(null), "empty commands enabled");
            await vm.EncodeCommand.ExecuteAsync(null);
            await vm.DecodeCommand.ExecuteAsync(null);
            vm.InputText = "keep";
            foreach (string invalid in new[] { "?", "  \t\r\n", "/w==" })
            {
                vm.OutputText = invalid;
                await vm.DecodeCommand.ExecuteAsync(null);
                Check(vm.InputText == "keep" && vm.OutputText == invalid, "bad text replaced input");
            }
            vm.InputText = "\ud800";
            await vm.EncodeCommand.ExecuteAsync(null);
            Check(notices.Warnings == 3 && notices.Errors == 1 && vm.OutputText == "/w==", "bad UTF-8 not reported");
            const string expected = "\uFEFF中文\r\n👋\0";
            vm.InputText = expected;
            await vm.EncodeCommand.ExecuteAsync(null);
            Check(vm.OutputText == Convert.ToBase64String(Encoding.UTF8.GetBytes(expected)), "wrong encoding");
            vm.InputText = string.Empty;
            vm.OutputText = " \t" + vm.OutputText + "\n";
            await vm.DecodeCommand.ExecuteAsync(null);
            Check(vm.InputText == expected && !vm.IsBusy, "round trip");
            ((IViewState)vm).RestoreState(new Base64ViewState { InputText = null! });
            Check(vm.InputText.Length == 0 && vm.OutputText.Length == 0, "restore left stale output");
            await vm.StopAsync();
        });

        await Case("text-preview-whole-input-and-clear", async _ =>
        {
            var notices = new TextNotices();
            var vm = new Base64ViewModel(States(), notices);
            int crossThread = 0;
            vm.PropertyChanged += (_, _) => { if (!Dispatcher.UIThread.CheckAccess()) crossThread++; };
            vm.Output.PropertyChanged += (_, _) => { if (!Dispatcher.UIThread.CheckAccess()) crossThread++; };
            vm.Input.EditableText = new string('a', 4096);
            Check(!vm.Input.IsPreview, "preview enabled at the editable limit");
            await vm.EncodeCommand.ExecuteAsync(null);
            Check(vm.Output.IsPreview && vm.OutputText == Convert.ToBase64String(Encoding.UTF8.GetBytes(vm.InputText)), "pooled encoding");
            vm.InputText = "";
            await vm.DecodeCommand.ExecuteAsync(null);
            Check(vm.Input.EditableText.Length == 4096, "pooled decoding");
            vm.Input.EditableText += "b";
            Check(vm.Input.IsPreview, "preview not enabled above the limit");
            vm.Input.ClearCommand.Execute(null);
            string edge = new string('a', 255);
            string source = edge + "🙂" + new string('中', 1_500_000) + "🙂" + edge;
            vm.Input.EditableText = source;
            Check(vm.Input.IsPreview && vm.Input.Preview.Length <= 520 && vm.Input.EditableText.Length == 0, "preview boundary");
            Check(!vm.Input.Preview.Contains('\ufffd') && vm.Input.CopyAllCommand.CanExecute(null) &&
                vm.Input.ReplaceAllCommand.CanExecute(null) && vm.Input.ClearCommand.CanExecute(null), "preview actions");
            Check(new UTF8Encoding(false, true).GetByteCount(vm.Input.Preview) > 0, "broken preview surrogate");
            vm.Input.EditableText = "late textbox binding";
            Check(vm.InputText == source, "preview overwrote original");
            await vm.EncodeCommand.ExecuteAsync(null);
            Check(vm.Output.IsPreview && vm.OutputText == Convert.ToBase64String(Encoding.UTF8.GetBytes(source)), "encoded preview instead of source");
            vm.Input.ClearCommand.Execute(null);
            Check(!vm.Input.IsPreview && !vm.Input.ClearCommand.CanExecute(null) && !vm.EncodeCommand.CanExecute(null), "clear preview");
            await vm.DecodeCommand.ExecuteAsync(null);
            Check(vm.InputText == source && vm.Input.IsPreview, "decoded partial result");
            vm.Output.ClearCommand.Execute(null);
            vm.Input.ClearCommand.Execute(null);
            vm.Input.EditableText = "edited";
            await vm.EncodeCommand.ExecuteAsync(null);
            Check(!vm.Output.IsPreview && vm.Output.EditableText == "ZWRpdGVk", "normal edit after preview");
            Check(crossThread == 0 && notices.Errors + notices.Warnings == 0, "off-thread publish or unexpected warning");
            await vm.StopAsync();
            Check(!vm.EncodeCommand.CanExecute(null), "encode available on shutdown");
        });

        await Case("text-hash-formats-option-switch-and-restore", async _ =>
        {
            var vm = new HashEncryptionViewModel(States(), new TextNotices());
            Check(!vm.EncryptCommand.CanExecute(null), "empty hash enabled");
            vm.InputText = "输入 🔒";
            byte[] bytes = Encoding.UTF8.GetBytes(vm.InputText);
            string full = Convert.ToHexString(MD5.HashData(bytes));
            await vm.EncryptCommand.ExecuteAsync(null);
            Check(vm.OutputText == full, "MD5 format");
            vm.CaseIndex = 1;
            vm.CaseIndex = -1;
            vm.SelectedOutputLength = 16;
            vm.SelectedOutputLength = null;
            Check(vm.OutputText == "" && vm.SelectedOutputLength == 16 && vm.CaseIndex == 1, "MD5 stale digest or selection");
            await vm.EncryptCommand.ExecuteAsync(null);
            string shortHash = full.Substring(8, 16).ToLowerInvariant();
            Check(vm.OutputText == shortHash, "16-character compatibility");
            vm.AlgorithmIndex = 1;
            vm.AlgorithmIndex = -1;
            vm.AlgorithmIndex = int.MaxValue;
            Check(vm.AlgorithmIndex == 1 && vm.InputText == "输入 🔒" && vm.OutputText == "", "algorithm selection");
            foreach (string mode in new[] { "SHA1", "SHA256", "SHA384", "SHA512" })
            {
                vm.SelectedMode = mode;
                vm.SelectedMode = null;
                await vm.EncryptCommand.ExecuteAsync(null);
                byte[] digest = mode switch
                {
                    "SHA1" => SHA1.HashData(bytes),
                    "SHA256" => SHA256.HashData(bytes),
                    "SHA384" => SHA384.HashData(bytes),
                    _ => SHA512.HashData(bytes)
                };
                Check(vm.OutputText == Convert.ToHexString(digest), "format mismatch " + mode);
            }
            IEncryptionAbstract sha = new SHAEncrpytion();
            Check(sha.Encrypt(vm.InputText) == Convert.ToHexStringLower(SHA256.HashData(bytes)), "null mode default");
            vm.AlgorithmIndex = 2;
            await vm.EncryptCommand.ExecuteAsync(null);
            Check(vm.OutputText.Length == 64 && !vm.IsModeVisible && !vm.IsOutputLengthVisible, "SM3 selection");
            vm.InputText = "changed";
            Check(vm.OutputText == "", "stale digest after edit");
            vm.AlgorithmIndex = 0;
            Check(vm.OutputText == shortHash && vm.SelectedOutputLength == 16 && vm.CaseIndex == 1, "lost MD5 state");
            var restored = new HashEncryptionViewModel(States(), new TextNotices());
            ((IViewState)restored).RestoreState(((IViewState)vm).CaptureState());
            Check(restored.InputText == vm.InputText && restored.OutputText == shortHash, "lost hash during restore");
            ((IViewState)restored).RestoreState(new HashEncryptionViewState
            {
                AlgorithmIndex = int.MinValue,
                AlgoStates = new() { ["MD5"] = new() { InputText = null!, OutputText = "unrelated", CaseIndex = -1, SelectedOutputLength = 999 } }
            });
            Check(restored.AlgorithmIndex == 0 && restored.SelectedOutputLength == 32 && restored.CaseIndex == 0 &&
                restored.InputText == "" && restored.OutputText == "", "malformed hash options");
            ((IViewState)restored).RestoreState(new HashEncryptionViewState
            {
                AlgoStates = new() { ["MD5"] = new() { InputText = "saved", OutputText = new string('A', 100_000), SelectedOutputLength = 32 } }
            });
            Check(restored.InputText == "saved" && restored.OutputText == "", "oversized digest restored");
        });

        await Case("text-symmetric-manual-key-invalid-cbc-retry", async _ =>
        {
            var notices = new TextNotices();
            var vm = new SymmetricEncryptionViewModel(new AESEncryption(), new DESEncryption(), new SM4Encryption(), notices, States())
            {
                Key = Key, Iv = Iv, InputText = "\uFEFF应用\n💡\0", EncryptModeIndex = 1, OutputTypeIndex = 1
            };
            string expected = vm.InputText;
            vm.SelectedKeyLength = 256;
            vm.SelectedKeyLength = null;
            vm.EncryptModeIndex = -1;
            vm.OutputTypeIndex = -1;
            Check(vm.Key == Key && vm.Iv == Iv && vm.SelectedKeyLength == 256 && vm.EncryptModeIndex == 1 && vm.OutputTypeIndex == 1, "manual key or selection overwritten");
            vm.SelectedKeyLength = 128;
            vm.OutputText = "keep";
            vm.Iv = "";
            await vm.EncryptCommand.ExecuteAsync(null);
            vm.Iv = Iv;
            vm.Key = "";
            await vm.EncryptCommand.ExecuteAsync(null);
            vm.Key = "invalid";
            await vm.EncryptCommand.ExecuteAsync(null);
            Check(vm.OutputText == "keep" && notices.Warnings == 2 && notices.Errors == 1, "bad key/IV not reported");
            vm.Key = Key;
            await vm.EncryptCommand.ExecuteAsync(null);
            string encrypted = vm.OutputText;
            Check(encrypted != "keep" && encrypted.All(Uri.IsHexDigit), "valid retry");
            vm.OutputText = "invalid hex";
            await vm.DecryptCommand.ExecuteAsync(null);
            Check(vm.InputText == expected && notices.Errors == 2, "invalid ciphertext replaced input");
            vm.OutputText = encrypted;
            vm.InputText = "";
            await vm.DecryptCommand.ExecuteAsync(null);
            Check(vm.InputText == expected, "AES round trip");
            foreach (int index in new[] { 1, 2 })
            {
                vm.AlgorithmIndex = index;
                vm.AlgorithmIndex = -1;
                vm.KeyIvTypeIndex = 2;
                vm.KeyIvTypeIndex = -1;
                vm.GenerateNewKeyCommand.Execute(null);
                Check(vm.AlgorithmIndex == index && vm.Key.Length == vm.KeyBitLength / 4 && vm.KeyIvTypeIndex == 2, "generated format");
                await vm.EncryptCommand.ExecuteAsync(null);
                vm.InputText = "";
                await vm.DecryptCommand.ExecuteAsync(null);
                Check(vm.InputText == expected, "symmetric round trip " + index);
            }
            vm.AlgorithmIndex = 0;
            Check(vm.Key == Key && vm.Iv == Iv && vm.OutputText == encrypted, "lost saved key");
            var copy = new SymmetricEncryptionViewModel(new AESEncryption(), new DESEncryption(), new SM4Encryption(), notices, States());
            ((IViewState)copy).RestoreState(((IViewState)vm).CaptureState());
            Check(copy.Key == Key && copy.Iv == Iv && copy.SelectedKeyLength == 128 && copy.InputText == expected, "key replaced on restore");
            ((IViewState)copy).RestoreState(new SymmetricEncryptionViewState
            {
                AlgorithmIndex = -1,
                AlgoStates = new() { ["AES"] = new() { Key = Key, Iv = null!, KeyIvTypeIndex = 4, OutputTypeIndex = -1, EncryptModeIndex = 9, SelectedPadding = "bad" } }
            });
            Check(copy.Key == Key && copy.Iv == "" && copy.KeyIvTypeIndex == 0 && copy.OutputTypeIndex == 0 &&
                copy.EncryptModeIndex == 0 && copy.SelectedPadding == "PKCS7", "malformed symmetric options");
        });

        await Case("text-asymmetric-default-manual-generate-retry", async _ =>
        {
            var notices = new TextNotices();
            var vm = new AsymmetricEncryptionViewModel(States(), notices) { InputText = "例子 📎" };
            ((IViewState)vm).RestoreState(new AsymmetricEncryptionViewState
            {
                AlgoStates = new() { ["RSA"] = new() { InputText = vm.InputText, PublicKey = null!, SelectedKeyLength = 1 } }
            });
            Check(vm.SelectedKeyLength == 2048 && vm.PublicKey == "" && vm.PrivateKey == "", "default or unsolicited generation");
            string expected = vm.InputText;
            await vm.EncryptCommand.ExecuteAsync(null);
            Check(notices.Warnings == 1 && vm.OutputText.Length == 0, "missing key warning");
            vm.SelectedKeyFormat = "PKCS#8";
            vm.SelectedKeyFormat = null;
            vm.SelectedPadding = "OaepSHA256";
            await vm.GenerateKeyPairCommand.ExecuteAsync(null);
            string pub = vm.PublicKey;
            string priv = vm.PrivateKey;
            Check(pub.Contains("BEGIN PUBLIC KEY") && priv.Contains("BEGIN PRIVATE KEY"), "generated wrong key format");
            await vm.EncryptCommand.ExecuteAsync(null);
            string encrypted = vm.OutputText;
            vm.OutputText = "???";
            await vm.DecryptCommand.ExecuteAsync(null);
            Check(notices.Errors == 1 && vm.InputText == expected && vm.PrivateKey == priv, "invalid ciphertext replaced input");
            vm.OutputText = encrypted;
            vm.InputText = "";
            await vm.DecryptCommand.ExecuteAsync(null);
            Check(vm.InputText == expected, "RSA round trip");
            vm.AlgorithmIndex = 1;
            vm.AlgorithmIndex = -1;
            Check(vm.IsModeVisible && !vm.IsKeyFormatVisible && vm.PrivateKey == "" && vm.PublicKey == "", "cross-algorithm keys");
            await vm.GenerateKeyPairCommand.ExecuteAsync(null);
            foreach (string mode in vm.Modes)
            {
                vm.SelectedMode = mode;
                vm.SelectedMode = null;
                await vm.EncryptCommand.ExecuteAsync(null);
                vm.InputText = "";
                await vm.DecryptCommand.ExecuteAsync(null);
                Check(vm.InputText == expected, "SM2 round trip " + mode);
            }
            vm.AlgorithmIndex = 0;
            Check(vm.PublicKey == pub && vm.PrivateKey == priv && vm.OutputText == encrypted, "lost RSA state");
            await vm.StopAsync();
            await vm.GenerateKeyPairCommand.ExecuteAsync(null);
            Check(vm.PrivateKey == priv && !vm.EncryptCommand.CanExecute(null), "post-stop generation");
        });

        foreach (bool shutdown in new[] { false, true })
            await Case(shutdown ? "text-stop-awaits-worker" : "text-late-result-cannot-overwrite-edit", async _ =>
            {
                using var blocked = new DeferredTextCipher { FailOnRelease = shutdown };
                var notices = new TextNotices();
                var vm = new SymmetricEncryptionViewModel(blocked, new DESEncryption(), new SM4Encryption(), notices, States())
                {
                    InputText = "original", OutputText = "previous"
                };
                Task started = vm.EncryptCommand.ExecuteAsync(null);
                try
                {
                    await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(vm.IsBusy && !vm.GenerateNewKeyCommand.CanExecute(null) && !vm.DecryptCommand.CanExecute(null), "busy commands");
                    await vm.DecryptCommand.ExecuteAsync(null);
                    Check(blocked.Calls == 1, "secondary command ran while busy");
                    if (shutdown)
                    {
                        Task first = vm.StopAsync();
                        Task second = vm.StopAsync();
                        Check(!first.IsCompleted && !second.IsCompleted && !vm.EncryptCommand.CanExecute(null), "shutdown did not wait");
                        blocked.Release.Set();
                        await Task.WhenAll(first, second);
                    }
                    else
                    {
                        vm.AlgorithmIndex = 1;
                        vm.AlgorithmIndex = 0;
                        vm.InputText = "edited";
                    }
                }
                finally
                {
                    blocked.Release.Set();
                    await started;
                }
                Check(!vm.IsBusy && vm.OutputText == "previous" && notices.Errors == 0, "late result published");
                if (!shutdown) Check(vm.EncryptCommand.CanExecute(null) && vm.InputText == "edited", "edit lost");
                await vm.StopAsync();
                await vm.EncryptCommand.ExecuteAsync(null);
                Check(blocked.Calls == 1 && !vm.EncryptCommand.CanExecute(null), "new work after stop");
            });
    }

    private sealed class TextNotices : INotificationService
    {
        public int Warnings { get; private set; }
        public int Errors { get; private set; }

        public void ShowError(string message)
        {
            Check(Dispatcher.UIThread.CheckAccess() && message.Length > 0, "empty/off-thread error");
            Errors++;
        }

        public void ShowWarn(string message)
        {
            Check(Dispatcher.UIThread.CheckAccess() && message.Length > 0, "empty/off-thread warning");
            Warnings++;
        }

        public void ShowInfo(string message) { }
        public void ShowSuccess(string message) { }
    }

    // 只控制线程调度。各算法的真实成功、失败和重试由上面的用例覆盖。
    private sealed class DeferredTextCipher : IEncryptionSymmetric, IDisposable
    {
        public int KeyBitLength => 128;
        public int IvBitLength => 128;
        public int Calls;
        public bool FailOnRelease { get; init; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();

        public string Encrypt(string input, string? key, string? paddingMode, int keyLength,
            string? iv, string? mode, string? outputType, string? keyIvType)
        {
            Check(!Dispatcher.UIThread.CheckAccess(), "worker ran on dispatcher");
            Interlocked.Increment(ref Calls);
            Started.TrySetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            if (FailOnRelease) throw new InvalidOperationException("late error");
            return "late";
        }

        public string Decrypt(string input, string? key, string? paddingMode, int keyLength,
            string? iv, string? mode, string? outputType, string? keyIvType) =>
            Encrypt(input, key, paddingMode, keyLength, iv, mode, outputType, keyIvType);

        public void Dispose() => Release.Dispose();
    }
}
