using System.Net;
using System.Text.Json;
using FancyToolAva.Algorithms;
using FancyToolAva.Algorithms.Encryption;
using FancyToolAva.Models;
using FancyToolAva.Models.ViewStates;
using FancyToolAva.Services;
using FancyToolAva.ViewModels;
using FancyToolAva.Utils;
using Microsoft.Extensions.Logging.Abstractions;

namespace DesktopSmokeTest;

internal static partial class Program
{
    private static async Task StateCases()
    {
        await Case("sm4-roundtrip-utf8", _ =>
        {
            var sm4 = new SM4Encryption();
            foreach (string mode in new[] { "CBC", "ECB" })
            foreach (string text in new[] { "测试\0", "test", new string('A', 16) })
            {
                string cipher = sm4.Encrypt(text, Key, "PKCS7", 128, Iv, mode);
                string plain = sm4.Decrypt(cipher, Key, "PKCS7", 128, Iv, mode);
                Check(plain == text, $"length {plain.Length} != {text.Length}");
            }
            return Task.CompletedTask;
        });
        foreach (IEncryptionSymmetric algorithm in new IEncryptionSymmetric[] { new AESEncryption(), new DESEncryption(), new SM4Encryption() })
        {
            string key = Key[..(algorithm.KeyBitLength / 8)];
            string iv = Iv[..(algorithm.IvBitLength / 8)];
            await Case(algorithm.GetType().Name + "-ecb-without-iv", _ =>
            {
                string cipher = algorithm.Encrypt("text", key, "PKCS7", algorithm.KeyBitLength, null, "ECB");
                Check(algorithm.Decrypt(cipher, key, "PKCS7", algorithm.KeyBitLength, null, "ECB") == "text", "ECB input");
                return Task.CompletedTask;
            });
            await Case(algorithm.GetType().Name + "-cbc-requires-iv", _ =>
            {
                try { algorithm.Encrypt("text", key, "PKCS7", algorithm.KeyBitLength, null, "CBC"); }
                catch (ArgumentException) { return Task.CompletedTask; }
                throw new InvalidOperationException("missing IV not rejected at engine boundary");
            });
            await Case(algorithm.GetType().Name + "-text-roundtrip", _ =>
            {
                foreach (string format in new[] { "base64", "hex" })
                foreach (string mode in new[] { "ECB", "CBC" })
                foreach (string text in new[] { "你好，世界！", "abc\0", "\uFEFFtest", new string('z', 65539) })
                {
                    string cipher = algorithm.Encrypt(text, key, "PKCS7", algorithm.KeyBitLength, iv, mode, format);
                    string result = algorithm.Decrypt(cipher, key, "PKCS7", algorithm.KeyBitLength, iv, mode, format);
                    Check(text == result, $"{format} {mode} {text.Length} chars became {result.Length}");
                }
                return Task.CompletedTask;
            });
        }
        await Case("base64-invalid-input-preserves-text", async _ =>
        {
            var vm = new Base64ViewModel(States(), new Notices()) { InputText = "keep", OutputText = "???" };
            await vm.DecodeCommand.ExecuteAsync(null);
            Check(vm.InputText == "keep", "invalid input replaced previous text");
        });
        await Case("state-unopened-and-unregistered", _ =>
        {
            string path = CreateFile(AppPaths.DataDirectory, "view-states.json",
                """{"ImageConvertView":{"DownscalePercent":10},"FolderCompareView":{"SourceFolder":"old"}}""");
            var states = States();
            states.LoadAll();
            var folder = new FolderCompareViewModel(null!, null!, new Notices(), states);
            Check(folder.SourceFolder == "old", "restore failed");
            folder.SourceFolder = "new";
            states.Unregister(folder);
            states.SaveAll();
            using var saved = JsonDocument.Parse(File.ReadAllText(path));
            Check(saved.RootElement.GetProperty("ImageConvertView").GetProperty("DownscalePercent").GetInt32() == 10,
                "unopened page lost");
            Check(saved.RootElement.GetProperty("FolderCompareView").GetProperty("SourceFolder").GetString() == "new",
                "unregistered page lost");
            return Task.CompletedTask;
        });
        await Case("state-privacy-fresh-default-and-legacy-opt-out", dir =>
        {
            string path = CreateFile(AppPaths.DataDirectory, "view-states.json", "{}");
            var app = new AppObserveModel();
            var current = new ViewStateService(NullLogger<ViewStateService>.Instance, app);
            current.LoadAll();
            var view = new Base64ViewModel(current, new Notices()) { InputText = "fresh-private-text" };
            current.SaveAll();
            Check(!File.ReadAllText(path).Contains("fresh-private-text") && view.InputText == "fresh-private-text",
                "default persisted or mutated the input");

            File.WriteAllText(path, """
                {"SymmetricView":{"AlgoStates":{"AES":{"Key":"secret-key","Iv":"secret-iv","OutputText":"secret-output"}}},
                 "AsymmetricView":{"AlgoStates":{"RSA":{"PrivateKey":"secret-private","PublicKey":"secret-public"}}},
                 "HashView":{"AlgoStates":{"SHA256":{"InputText":"secret-hash"}}},
                 "SerialPortView":{"SendText":"secret-flat","Sessions":[{"SendText":"secret-serial","PortName":"COM42"}]},
                 "TcpServerView":{"SendText":"secret-tcp","Sessions":[{"SendText":"secret-tcp-session"}]},
                 "UdpView":{"SendText":"secret-udp","Sessions":[{"SendText":"secret-udp-session"}]},
                 "Base64View":{"InputText":"secret-base64"},"FolderCompareView":{"SourceFolder":"keep"}}
                """);
            app = new AppObserveModel();
            current = new ViewStateService(NullLogger<ViewStateService>.Instance, app);
            current.LoadAll();
            Check(app.Preferences.RememberToolInputs == true, "legacy inputs silently discarded");
            current.SaveAll();
            Check(File.ReadAllText(path).Contains("secret-private"), "legacy key missing");
            app.Preferences.RememberToolInputs = false;
            current.SaveAll();
            string json = File.ReadAllText(path);
            Check(!json.Contains("secret-") && json.Contains("keep") && json.Contains("COM42"), "privacy toggle did not redact unloaded pages");
            return Task.CompletedTask;
        });
        await Case("state-oversized-text-preserves-keys", dir =>
        {
            string path = CreateFile(AppPaths.DataDirectory, "view-states.json",
                """{"AsymmetricView":{"AlgoStates":{"RSA":{"PrivateKey":"preserve-this-key"}}}}""");
            var app = new AppObserveModel();
            var states = new ViewStateService(NullLogger<ViewStateService>.Instance, app);
            states.LoadAll();
            var view = new Base64ViewModel(states, new Notices()) { InputText = new string('x', 6 * 1024 * 1024) };
            states.SaveAll();
            Check(new FileInfo(path).Length < 5 * 1024 * 1024 && File.ReadAllText(path).Contains("preserve-this-key") &&
                view.InputText.Length == 6 * 1024 * 1024, "large input removed key or changed active view");
            return Task.CompletedTask;
        });
        foreach (bool stale in new[] { false, true })
        await Case(stale ? "state-optout-preserves-newer-instance" : "state-optout-shared-lock-and-continued-use", async _ =>
        {
            string path = CreateFile(AppPaths.DataDirectory, "view-states.json",
                """{"Base64View":{"InputText":"private-input"},"UdpView":{"SendText":"private-message"},"FolderCompareView":{"SourceFolder":"old"}}""");
            string prefs = CreateFile(AppPaths.DataDirectory, "preferences.json", """{"Preferences":{"RememberToolInputs":true}}""");
            var app = new AppObserveModel();
            var files = new FileService(NullLogger<FileService>.Instance);
            var states = new ViewStateService(NullLogger<ViewStateService>.Instance, app);
            var host = new ApplicationHostService(files, app, states, NullLogger<ApplicationHostService>.Instance);
            host.LoadState();
            host.LoadViewStates();
            var active = new Base64ViewModel(states, new Notices());
            Check(active.InputText == "private-input", "test input missing");
            var folder = new FolderCompareViewModel(null!, null!, new Notices(), states);
            var license = ((FancyToolAva.App)Avalonia.Application.Current!).TryGetService<LicenseViewModel>()!;
            using var settings = new SettingsViewModel(app, new Picker(), files, license, new Notices(), host);
            Task leaving;
            using (StateFileLock.Acquire(AppPaths.DataDirectory))
            {
                if (stale)
                {
                    File.WriteAllText(prefs, """{"Preferences":{"RememberToolInputs":true,"ConnectionTimeoutSec":9}}""");
                    File.WriteAllText(path, """{"Base64View":{"InputText":"private-latest"},"FolderCompareView":{"SourceFolder":"newer"}}""");
                }
                settings.RememberInputs = false;
                leaving = settings.StopAsync();
                await Task.Delay(120);
                Check(!leaving.IsCompleted && settings.IsForgettingInputs && !settings.CanModifyStorageSettings,
                    "lock loss or shutdown did not await clear");
            }
            await leaving.WaitAsync(TimeSpan.FromSeconds(3));
            Check(!File.ReadAllText(path).Contains("private-") && active.InputText == "private-input" &&
                  !JsonDocument.Parse(File.ReadAllBytes(prefs)).RootElement.GetProperty("Preferences").GetProperty("RememberToolInputs").GetBoolean(),
                "immediate clear erased active editor or left persisted inputs");

            app.Preferences.ConnectionTimeoutSec = 13;
            folder.SourceFolder = "continued";
            host.SaveState();
            using var saved = JsonDocument.Parse(File.ReadAllBytes(prefs));
            int timeout = saved.RootElement.GetProperty("Preferences").GetProperty("ConnectionTimeoutSec").GetInt32();
            string text = File.ReadAllText(path);
            Check(timeout == (stale ? 9 : 13) && !text.Contains("private-") && text.Contains(stale ? "newer" : "continued"),
                "stale metadata restored or current snapshot incorrectly rejected");
        });
        await Case("state-invalid-json-keeps-original", dir =>
        {
            string path = CreateFile(AppPaths.DataDirectory, "view-states.json", "{invalid");
            var states = States();
            states.LoadAll();
            states.SaveAll();
            Check(File.ReadAllText(path) == "{invalid", "unreadable session overwritten on close");
            string prefsPath = CreateFile(AppPaths.DataDirectory, "preferences.json", "{invalid");
            var preferences = new FileService(NullLogger<FileService>.Instance);
            Check(preferences.LoadState() == null, "invalid preference read");
            try { preferences.SaveState(new AppObserveModel()); }
            catch (IOException) { }
            Check(File.ReadAllText(prefsPath) == "{invalid", "unreadable preferences overwritten");
            return Task.CompletedTask;
        });
        await Case("model-migration-leaves-personal-files", dir =>
        {
            string src = Path.Combine(dir, "custom");
            string dst = Path.Combine(dir, "new");
            string user = CreateFile(src, "personal.txt", "keep");
            string unknown = CreateFile(Path.Combine(src, "sub"), "user.onnx", "keep too");
            string personal = CreateFile(src, ModelManifest.RealEsrgan[0].FileName, "personal image model");
            string personalRife = CreateFile(Path.Combine(src, "Interpolation"), VideoInterpolationService.Models[0].FileName,
                "personal interpolation model");
            var entry = VideoSrModelCatalog.Get(VideoSrModel.Anime4KCnnS).FullPrecision;
            string relative = Path.Combine("VideoSr", entry.FileName);
            Directory.CreateDirectory(Path.Combine(src, "VideoSr"));
            string bundled = Path.Combine(AppContext.BaseDirectory, entry.BundledRelativePath!);
            File.Copy(bundled, Path.Combine(src, relative));
            var copied = ModelStorage.PrepareMigration(src, dst);
            ModelStorage.RemoveOriginals(copied);

            foreach (string file in new[] { user, unknown, personal, personalRife })
            {
                Check(File.Exists(file) && !File.Exists(Path.Combine(dst, Path.GetRelativePath(src, file))),
                    $"unrelated file moved: {file}");
            }
            Check(copied.Count == 1 && !File.Exists(Path.Combine(src, relative)) &&
                File.ReadAllBytes(Path.Combine(dst, relative)).SequenceEqual(File.ReadAllBytes(bundled)), "model missing");
            return Task.CompletedTask;
        });
        await Case("model-construction-is-idle", async dir =>
        {
            AppPaths.InitializeModelsDirectory(dir);
            using var requests = new Requests();
            using var http = new HttpClient(requests);
            using var sr = new SuperResolutionService(NullLogger<SuperResolutionService>.Instance,
                new AppPreferences(), new ModelDownloadService(http, NullLogger<ModelDownloadService>.Instance));
            await Task.Delay(100);
            Check(requests.Paths.Count == 0 && !sr.IsDownloading, $"unexpected background requests={requests.Paths.Count}");
            await Reject(sr.PrepareModelAsync(SuperResolutionModel.SpanClearRealityV1, CancellationToken.None));
            Check(requests.Paths.Count > 0 && requests.Paths.All(x => x.Contains("ClearReality")), "unrequested model download");
            Check(!sr.IsDownloading, "download state stuck");
        });
        await Case("model-download-preserves-neighbour", async dir =>
        {
            string neighbour = CreateFile(dir, "demo.onnx.partial", "user data");
            using var requests = new Requests();
            using var http = new HttpClient(requests);
            var download = new ModelDownloadService(http, NullLogger<ModelDownloadService>.Instance);
            var entry = new ModelManifestEntry("demo.onnx", "https://example.test/model", "https://example.test/mirror", new string('0', 64));
            await Reject(download.EnsureModelsAsync([entry], dir));
            Check(File.Exists(neighbour) && File.ReadAllText(neighbour) == "user data", "existing partial file removed");
        });
    }

    private sealed class Requests : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
