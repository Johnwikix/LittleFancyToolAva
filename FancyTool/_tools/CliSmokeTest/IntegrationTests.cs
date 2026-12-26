using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace CliSmokeTest;

internal static partial class Program
{
    private static async Task MediaTestsAsync()
    {
        // 仅生成本地静音 PCM 和纯色位图，离线验证真实编码器及输出尺寸。
        using (var wave = new BinaryWriter(File.Create(Local("silence.wav"))))
        {
            wave.Write("RIFF"u8);
            wave.Write(16000 + 36);
            wave.Write("WAVEfmt "u8);
            wave.Write(16);
            wave.Write((short)1);
            wave.Write((short)1);
            wave.Write(16000);
            wave.Write(32000);
            wave.Write((short)2);
            wave.Write((short)16);
            wave.Write("data"u8);
            wave.Write(16000);
            wave.Write(new byte[16000]);
        }
        using (var image = new BinaryWriter(File.Create(Local("large.bmp"))))
        {
            const int bytes = 2048 * 64 * 3;
            image.Write("BM"u8);
            image.Write(54 + bytes);
            image.Write(0);
            image.Write(54);
            image.Write(40);
            image.Write(2048);
            image.Write(64);
            image.Write((short)1);
            image.Write((short)24);
            image.Write(new byte[24 + bytes]);
        }
        await TestAsync("real audio negative gain", async () =>
        {
            Result result = await RunAsync("audio", "convert", "-i", "silence.wav", "-o", "audio/out.wav", "--gain-db", "-3.5", "--json");
            result.Expect();
            Check((bool)result.Json["success"]! && File.Exists(Local("audio/out.wav")), "missing audio");
            Result probe = await RunAsync("audio", "probe", "-i", "audio/out.wav", "--json");
            probe.Expect();
            Check((int)probe.Json["sampleRate"]! == 16000, "wrong sample rate");
        });
        await TestAsync("image Base64 to full-size PNG", async () =>
        {
            (await RunAsync("image", "base64", "-i", "large.bmp", "-o", "large.b64")).Expect();
            (await RunAsync("image", "from-base64", "-i", "large.b64", "-o", "large.png")).Expect();
            byte[] png = File.ReadAllBytes(Local("large.png"));
            Check(BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)) == 2048, "preview unexpectedly downscaled image");
        });
        foreach (string format in new[] { "jpg", "png", "bmp", "webp", "tiff", "gif", "dds", "jxl", "ico" })
        {
            await TestAsync($"image {format} encode and read back", async () =>
            {
                string file = "formats/output." + format;
                (await RunAsync("image", "convert", "-i", "large.bmp", "-o", file, "--json")).Expect();
                string decoded = "formats/decoded-" + format + ".png";
                (await RunAsync("image", "convert", "-i", file, "-o", decoded)).Expect();
                byte[] png = File.ReadAllBytes(Local(decoded));
                Check(BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)) == (format == "ico" ? 256 : 2048), "unexpected width");
                Check(BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)) == (format == "ico" ? 256 : 64), "unexpected height");
            });
        }
        await TestAsync("image batch reports every item in order", async () =>
        {
            Result result = await RunAsync("image", "convert", "-i", "missing.png", "-i", "large.bmp", "-i", "large.bmp",
                "--out-dir", "images", "--format", "png", "--max-dimension", "64", "--json");
            result.Expect(1);
            JsonArray items = result.Json["results"]!.AsArray();
            Check(items.Count == 3 && items[0]!["error"] is not null && (bool)items[1]!["success"]!, "missing or misordered results");
            Check(items[1]!["output"]!.ToString() != items[2]!["output"]!.ToString(), "output collision");
        });
        foreach ((string group, string command, string output) in new[]
                 { ("image", "convert", "a.png"), ("video", "transcode", "a.mkv"), ("audio", "convert", "a.wav") })
        {
            await TestAsync($"{group} missing file JSON", async () =>
            {
                Result result = await RunAsync(group, command, "-i", "missing", "-o", output, "--json");
                result.Expect(1);
                Check(result.Json["error"] is not null && !(bool)result.Json["success"]!, "unstructured failure");
            });
        }
        await TestAsync("video transcode, probe and protected preview", async () =>
        {
            (await RunAsync("video", "transcode", "-i", "large.bmp", "-o", "clip.mp4", "--audio-codec", "none", "--json")).Expect();
            Result probe = await RunAsync("video", "probe", "-i", "clip.mp4", "--json");
            probe.Expect();
            Check((int)probe.Json["width"]! == 2048, "wrong video size");
            File.WriteAllText(Local("preview.png"), "keep");
            Result conflict = await RunAsync("video", "preview", "-i", "clip.mp4", "-o", "preview.png", "--json");
            Check(conflict.ExitCode != 0 && File.ReadAllText(Local("preview.png")) == "keep", "preview replaced prior output");
            (await RunAsync("video", "preview", "-i", "clip.mp4", "-o", "preview.png", "--force", "--json")).Expect();
        });
        await TestAsync("FFmpeg native validation and encoder lists", async () =>
        {
            Result result = await RunAsync("ffmpeg", "info", "--json");
            result.Expect();
            Check((bool)result.Json["available"]! && result.Json["videoEncoders"]!.AsArray().Count > 0 &&
                result.Json["audioEncoders"]!.AsArray().Count > 0, "FFmpeg validation incomplete");
        });
        await TestAsync("video GIF defaults and ordered concat loop counts", async () =>
        {
            (await RunAsync("video", "transcode", "-i", "clip.mp4", "-o", "clip.gif", "--json")).Expect();
            Check(File.ReadAllBytes(Local("clip.gif")).AsSpan().StartsWith("GIF"u8), "not a GIF");
            Result concat = await RunAsync("video", "concat", "--segment", "clip.mp4;2", "--segment", "clip.mp4",
                "--loop-count", "1", "-o", "merged.mp4", "--audio-codec", "none", "--json");
            concat.Expect();
            JsonArray segments = concat.Json["segments"]!.AsArray();
            Check((int)segments[0]!["loopCount"]! == 2 && (int)segments[1]!["loopCount"]! == 1, "wrong segment arguments");
            Result probe = await RunAsync("video", "probe", "-i", "merged.mp4", "--json");
            probe.Expect();
            Check((int)probe.Json["frameCount"]! == 3, "concat frame count differs");
        });
        await TestAsync("concat rejects malformed timing", async () =>
        {
            foreach (string segment in new[] { "large.bmp;abc", "large.bmp;0", "large.bmp;1;2;1", "large.bmp;1;NaN", "large.bmp;1;2;3;4" })
            {
                (await RunAsync("video", "concat", "--segment", segment, "-o", "bad.mp4", "--json")).Expect(2);
                Check(!File.Exists(Local("bad.mp4")), "invalid segment produced output");
            }
        });
    }

    private static async Task PreferenceTestsAsync()
    {
        string preferences = Local("data/preferences.json");
        Directory.CreateDirectory(Local("data"));
        await TestAsync("model directory survives a second invocation", async () =>
        {
            File.WriteAllText(preferences, """{"Preferences":{"Language":"en-US","Custom":[1,2,3]}}""");
            (await RunAsync("models", "dir", "--set", "custom-models", "--json")).Expect();
            Result list = await RunAsync("models", "list", "--json");
            list.Expect();
            Check(list.Json["modelDirectory"]!.ToString() == Local("custom-models"), "model root ignored on next launch");
            Check(JsonNode.Parse(File.ReadAllText(preferences))!["Preferences"]!["Custom"]!.AsArray().Count == 3, "lost unrelated preferences");
            (await RunAsync("models", "dir", "--reset")).Expect();
            Result cleared = await RunAsync("models", "dir", "--json");
            Check(cleared.Json["modelDirectory"]!.ToString() == Local("data/Models").Replace('/', Path.DirectorySeparatorChar), "reset failed");
        });
        await TestAsync("shared preference write lock and retry", async () =>
        {
            string before = File.ReadAllText(preferences);
            using (new FileStream(Local("data/.state.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                Result blocked = await RunAsync("models", "dir", "--set", "contested-models", "--json");
                blocked.Expect(1);
                Check(blocked.Json["error"] is not null, "missing conflict details");
                Check(File.ReadAllText(preferences) == before, "overwrote locked preferences");
            }
            (await RunAsync("models", "dir", "--set", "contested-models", "--json")).Expect();
            (await RunAsync("models", "dir", "--reset")).Expect();
        });
        await TestAsync("offline bundled model installation, recovery and mixed errors", async () =>
        {
            Result installed = await RunAsync("models", "install", "--video-sr", "all", "--dir", "bundled-models", "--json");
            installed.Expect();
            string root = Local("bundled-models/VideoSr");
            string[] files = Directory.GetFiles(root, "*.onnx");
            Check(files.Length == 10, "incomplete packaged graphs");
            string model = Path.Combine(root, "anime4k_upscale_cnn_s_fp32.onnx");
            byte[] good = File.ReadAllBytes(model);
            File.WriteAllBytes(model, []);
            (await RunAsync("models", "install", "--video-sr", "anime4k-cnn-s", "--dir", "bundled-models")).Expect();
            Check(good.SequenceEqual(File.ReadAllBytes(model)), "damaged bundled model not repaired");
            Directory.CreateDirectory(Local("incomplete/VideoSr/anime4k_upscale_cnn_s_fp32.onnx"));
            Result mixed = await RunAsync("models", "install", "--video-sr", "all", "--dir", "incomplete", "--json");
            mixed.Expect(1);
            Check((int)mixed.Json["failed"]! == 1 && mixed.Json["installed"]!.AsArray().Count == 5, "missing per-model state");
            Check(File.Exists(Local("incomplete/VideoSr/ravu_lite_r3_fp32.onnx")), "later valid models skipped");
        });
        await TestAsync("bad model directory and conflicting flags preserve preferences", async () =>
        {
            File.WriteAllText(preferences, """{"Preferences":{"Language":"zh-CN"}}""");
            string before = File.ReadAllText(preferences);
            Result badPath = await RunAsync("models", "dir", "--set", "input.bin");
            Check(badPath.ExitCode != 0 && File.ReadAllText(preferences) == before, "file accepted as a directory");
            (await RunAsync("models", "dir", "--set", "new", "--reset")).Expect(2);
            Check(File.ReadAllText(preferences) == before, "conflicting switches modified preferences");
        });
        await TestAsync("malformed preferences untouched", async () =>
        {
            File.WriteAllText(preferences, "{broken");
            Result result = await RunAsync("models", "dir", "--set", "new", "--json");
            Check(result.ExitCode != 0 && File.ReadAllText(preferences) == "{broken", "malformed file silently reset");
        });
        File.WriteAllText(preferences, "{}");
    }

    private static async Task SkillTestsAsync()
    {
        string agents = Local("home/.qoder-cn/AGENTS.md");
        string skill = Local("home/.qoder-cn/skills/fancy-tool/SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(agents)!);
        await TestAsync("AGENTS.md managed block preserves unrelated bytes", async () =>
        {
            File.WriteAllText(agents, "# 用户文档  \n\n    缩进段落   ", new UTF8Encoding(true));
            byte[] original = File.ReadAllBytes(agents);
            (await RunAsync("skill", "install", "--agent", "qoder", "--agents-md", "--lang", "zh")).Expect();
            (await RunAsync("skill", "install", "--agent", "qoder", "--agents-md", "--lang", "en")).Expect();
            (await RunAsync("skill", "uninstall", "--agent", "qoder", "--agents-md")).Expect();
            Check(original.SequenceEqual(File.ReadAllBytes(agents)), "BOM, line endings or whitespace lost");
        });
        await TestAsync("malformed managed block cannot swallow user text", async () =>
        {
            const string original = "<!-- BEGIN FANCY-TOOL CLI (managed by FancyTool) -->\r\nKeep these notes.";
            File.WriteAllText(agents, original);
            Result result = await RunAsync("skill", "install", "--agent", "qoder", "--agents-md", "--json");
            result.Expect(1);
            Check(result.Json.AsArray().Count == 2, "partial results missing");
            await RunAsync("skill", "uninstall", "--agent", "qoder", "--agents-md");
            Check(File.ReadAllText(agents) == original, "lost text after unmatched marker");
        });
        await TestAsync("manually edited generated skill preserved", async () =>
        {
            (await RunAsync("skill", "install", "--agent", "qoder", "--force")).Expect();
            File.AppendAllText(skill, "Personal content\r\n");
            string original = File.ReadAllText(skill);
            Result refresh = await RunAsync("skill", "install", "--agent", "qoder", "--json");
            refresh.Expect(1);
            Check(File.ReadAllText(skill) == original, "edited skill overwritten");
            Result remove = await RunAsync("skill", "uninstall", "--agent", "qoder", "--json");
            remove.Expect(1);
            Check(File.ReadAllText(skill) == original, "edited skill removed");
        });
        await TestAsync("duplicate markers and invalid UTF-8 are preserved", async () =>
        {
            const string start = "<!-- BEGIN FANCY-TOOL CLI (managed by FancyTool) -->";
            const string end = "<!-- END FANCY-TOOL CLI (managed by FancyTool) -->";
            foreach (byte[] content in new byte[][]
                { Encoding.UTF8.GetBytes($"{start}\n{start}\nNotes\n{end}\n"), [0xFF, 0xFE, 0x00, 0x74] })
            {
                File.WriteAllBytes(agents, content);
                Result result = await RunAsync("skill", "install", "--agent", "qoder", "--agents-md", "--force", "--json");
                result.Expect(1);
                Check(File.ReadAllBytes(agents).SequenceEqual(content), "malformed document overwritten");
            }
        });
        await TestAsync("unchanged skill refresh and sibling preservation", async () =>
        {
            string sibling = Path.Combine(Path.GetDirectoryName(skill)!, "my-notes.md");
            File.WriteAllText(sibling, "keep");
            Result unchanged = await RunAsync("skill", "install", "--agent", "qoder", "--json");
            unchanged.Expect();
            Check(!(bool)unchanged.Json.AsArray()[0]!["changed"]!, "identical skill was rewritten");
            (await RunAsync("skill", "uninstall", "--agent", "qoder")).Expect();
            Check(File.ReadAllText(sibling) == "keep", "uninstall removed unrelated user files");
        });
        await TestAsync("partial skill failure does not skip next target", async () =>
        {
            Directory.CreateDirectory(Local("home"));
            File.WriteAllText(Local("home/.cursor"), "blocked");
            Result result = await RunAsync("skill", "install", "--agent", "cursor,codex", "--json");
            result.Expect(1);
            JsonArray items = result.Json.AsArray();
            Check(items.Count == 2 && !(bool)items[0]!["success"]! && (bool)items[1]!["success"]!, "missing per-target state");
            Check(File.Exists(Local("home/.codex/skills/fancy-tool/SKILL.md")), "valid target skipped");
        });
    }

    private static async Task NetworkTestsAsync()
    {
        foreach (IPAddress address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
        {
            if (address.Equals(IPAddress.IPv6Loopback) && !Socket.OSSupportsIPv6) continue;
            await TestAsync($"UDP {address} loopback", async () =>
            {
                using var receiver = new UdpClient(new IPEndPoint(address, 0));
                string port = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port.ToString();
                Result result = await RunAsync("udp", "send", "--host", address.ToString(), "--port", port,
                    "--data", "41 00 ff", "--hex", "--json");
                result.Expect();
                UdpReceiveResult received = await receiver.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Check(received.Buffer.AsSpan().SequenceEqual(new byte[] { 65, 0, 255 }), "wrong UDP payload");
            });
        }
    }
}
