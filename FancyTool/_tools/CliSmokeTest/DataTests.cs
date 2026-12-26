using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace CliSmokeTest;

internal static partial class Program
{
    private static async Task ArgumentTestsAsync()
    {
        await TestAsync("group and leaf help", async () =>
        {
            Result group = await RunAsync("hash");
            group.Expect();
            Check(group.Text.Contains("sha256"), "missing group commands");
            Result help = await RunAsync("--lang", "en", "help", "hash", "sha256");
            help.Expect();
            Check(help.Text.Contains("--stdin") && help.Text.Contains("--force"), "missing switches");
        });
        string[][] invalid =
        [
            ["--unknown"],
            ["help", "hash", "bogus"],
            ["hash", "sha256", "--invalid"],
            ["hash", "sha256", "-t", "abc", "def"],
            ["hash", "sha256", "-t", "abc", "-o"],
            ["hash", "sha256", "-t", "abc", "--force=typo"],
            ["hash", "sha256", "-t", "abc", "--stdin"],
            ["hash", "sha256", "-t", "abc", "--text=def"],
            ["hash", "md5", "-t", "abc", "--length"],
            ["--lang", "unknown", "serial", "list"],
            ["image", "convert", "-i", "missing"],
            ["video", "transcode", "-i", "missing", "-o", "a.mp4", "--out-dir", "b"],
            ["video", "transcode", "-i", "missing", "-o", "a.mp4", "--fps", "NaN"],
            ["video", "concat", "-o", "a.mp4", "--loop-count", "2", "--segment", "missing"],
            ["audio", "convert", "-i", "missing", "-o", "a.wav", "--gain-db=Infinity"],
            ["audio", "convert", "-i", "missing", "-o", "a.wav", "--gain-db", "31"],
            ["video", "concat", "-o", "a.mp4", "--segment", "missing", "--sr"],
            ["video", "concat", "-o", "a.mp4", "--segment", "missing", "--interpolate", "rife"],
            ["video", "transcode", "-i", "missing", "-o", "a.mp4", "--fps", "1001"],
            ["video", "transcode", "-i", "missing", "-o", "a.mp4", "--interpolation-model", "rife425"],
            ["video", "transcode", "-i", "missing", "-o", "a.mp4", "--interpolation-multiplier", "4"],
            ["video", "transcode", "-i", "missing", "-o", "a.mp4", "--sr-scale", "2"],
            ["image", "convert", "-i", "missing", "-o", "a.png", "--sr-scale", "4"],
            ["image", "convert", "-i", "missing", "-o", "a.ico", "--ico-size", "17"],
            ["audio", "convert", "-i", "missing", "-o", "a.mp3", "--enhance"],
            ["audio", "convert", "-i", "missing", "-o", "a.wav", "--upsample", "2"],
            ["udp", "bind", "--port", "0"],
            ["udp", "bind", "--port", "8888", "--bind", "invalid"],
            ["udp", "bind", "--port", "8888", "--multicast-port", "9999"],
            ["tcp", "client", "--port", "8888", "--host", "127.0.0.1", "--duration", "-1"],
            ["tcp", "server", "--port", "8888", "--send", "zz", "--hex"],
            ["linktest", "tcp-client", "--host", "127.0.0.1", "--port", "9999", "--chunk-size", "-1"],
            ["linktest", "udp-client", "--host", "127.0.0.1", "--port", "9999", "--duration", "0"],
            ["skill", "install", "--agent", ",,"],
        ];
        foreach (string[] command in invalid)
        {
            await TestAsync("usage " + string.Join(" ", command), async () =>
            {
                Result result = await RunAsync([.. command, "--json"]);
                result.Expect(2);
                Check(result.Json["error"] is not null, "missing structured error");
            });
        }
        await TestAsync("file-not-found retains input name", async () =>
        {
            Result result = await RunAsync("hash", "sha256", "-i", "absent.bin", "--json");
            result.Expect(1);
            Check(result.Json["error"]!.ToString().Contains("absent.bin"), "missing input path");
        });
    }

    private static async Task DataTestsAsync()
    {
        var random = new Random(19);
        byte[] input = new byte[256 * 1024 + 7];
        random.NextBytes(input);
        File.WriteAllBytes(Local("input.bin"), input);
        string base64 = Convert.ToBase64String(input);
        await TestAsync("binary stdin hashing", async () =>
        {
            Result result = await RunWithInputAsync(input, "hash", "sha256", "--stdin");
            result.Expect();
            Check(result.Text == Convert.ToHexString(SHA256.HashData(input)), "stdin hash differs from bytes");
        });
        await TestAsync("SM3 file and stdin agree", async () =>
        {
            Result file = await RunAsync("hash", "sm3", "-i", "input.bin");
            Result pipe = await RunWithInputAsync(input, "hash", "sm3", "--stdin");
            file.Expect();
            pipe.Expect();
            Check(file.Text == pipe.Text, "stdin hash differs from file");
        });
        await TestAsync("hash --json plus -o and nested folder", async () =>
        {
            Result result = await RunAsync("hash", "sha256", "-i", "input.bin", "-o", "hashes/sha.txt", "--json");
            result.Expect();
            Check(File.ReadAllText(Local("hashes/sha.txt")) == result.Json["hash"]!.ToString(), "hash file differs");
        });
        await TestAsync("same input/output blocked even with --force", async () =>
        {
            File.WriteAllText(Local("keep"), "retain me");
            Result result = await RunAsync("hash", "sha256", "-i", "keep", "-o", "./keep", "--force");
            Check(result.ExitCode != 0 && File.ReadAllText(Local("keep")) == "retain me", "source replaced");
        });
        await TestAsync("protected output and explicit replacement", async () =>
        {
            File.WriteAllText(Local("prior.txt"), "retain me");
            Result result = await RunAsync("base64", "encode", "-t", "abc", "-o", "prior.txt");
            Check(result.ExitCode != 0 && File.ReadAllText(Local("prior.txt")) == "retain me", "overwrote existing output");
            (await RunAsync("base64", "encode", "-t", "abc", "-o", "prior.txt", "--force")).Expect();
            Check(File.ReadAllText(Local("prior.txt")) == "YWJj", "explicit replacement failed");
        });
        await TestAsync("Base64 stream file, stdin and stdout", async () =>
        {
            Result encode = await RunWithInputAsync(input, "base64", "encode", "--stdin", "-o", "input.b64", "--json");
            encode.Expect();
            Check(File.ReadAllText(Local("input.b64")) == base64, "encoder broke chunk boundary");
            Check(encode.Json["output"]!.ToString() == "input.b64", "missing file metadata");
            Result decode = await RunAsync("base64", "decode", "-i", "input.b64");
            decode.Expect();
            Check(input.AsSpan().SequenceEqual(decode.Output), "decoder did not write raw bytes");
        });
        await TestAsync("Base64 padding, BOM and whitespace", async () =>
        {
            string spaced = string.Join(" \r\n", base64.Chunk(47).Select(chunk => new string(chunk)));
            File.WriteAllText(Local("whitespace.txt"), spaced, new UTF8Encoding(true));
            (await RunAsync("base64", "decode", "-i", "whitespace.txt", "-o", "restored.bin")).Expect();
            Check(input.AsSpan().SequenceEqual(File.ReadAllBytes(Local("restored.bin"))), "decoded contents differ");
            foreach (string text in new[] { "", "eA==", "eHk=", "eHl6" })
            {
                Result result = await RunAsync("base64", "decode", "--text=" + text);
                result.Expect();
                Check(result.Output.AsSpan().SequenceEqual(Convert.FromBase64String(text)), "padding mismatch");
            }
        });
        await TestAsync("invalid Base64 preserves destination", async () =>
        {
            foreach (string suffix in new[] { "!", "=", "A", "YQ==YQ==", "A===" })
            {
                File.WriteAllText(Local("good.bin"), "good");
                string invalid = new string('A', 150000) + suffix;
                Result result = await RunWithInputAsync(Encoding.ASCII.GetBytes(invalid),
                    "base64", "decode", "--stdin", "-o", "good.bin", "--force", "--json");
                result.Expect(2);
                Check(result.Json["error"] is not null, "missing decode error");
                Check(File.ReadAllText(Local("good.bin")) == "good", "invalid data replaced a good file");
            }
        });
        await TestAsync("JSON result with explicit file and generated IV never echoes supplied key", async () =>
        {
            const string key = "abcdefghijklmnop";
            Result result = await RunAsync("aes", "encrypt", "-t", "abc", "-k", key, "--json", "-o", "cipher.txt");
            result.Expect();
            Check(!result.Error.Contains(key) && !result.Text.Contains(key), "supplied secret echoed");
            Check(result.Json["iv"] is not null && File.ReadAllText(Local("cipher.txt")) == result.Json["result"]!.ToString(), "missing output or IV");
        });
        await TestAsync("no accidental key generation in quiet mode", async () =>
        {
            (await RunAsync("file", "encrypt", "-i", "input.bin", "-o", "lost.enc", "-q")).Expect(2);
            Check(!File.Exists(Local("lost.enc")), "unrecoverable ciphertext written");
        });
    }

    private static async Task FileTestsAsync()
    {
        await TestAsync("generated file key round-trip and mixed batch errors", async () =>
        {
            Result encrypt = await RunAsync("file", "encrypt", "-i", "absent.bin", "-i", "input.bin", "--out-dir", "batch", "-q", "--json");
            encrypt.Expect(1);
            JsonNode root = encrypt.Json;
            JsonArray results = root["results"]!.AsArray();
            Check(results.Count == 2 && (int)root["failed"]! == 1 && results[0]!["error"] is not null, "missing failure details");
            Check((bool)results[1]!["success"]!, "valid item not processed");
            Check(root["key"] is not null && root["iv"] is not null && root["keyType"] is not null, "lost generated key");
            (await RunAsync("file", "decrypt", "-i", results[1]!["output"]!.ToString(), "-o", "roundtrip.bin",
                "--key=" + root["key"], "--iv=" + root["iv"], "--key-type", root["keyType"]!.ToString())).Expect();
            Check(File.ReadAllBytes(Local("roundtrip.bin")).SequenceEqual(File.ReadAllBytes(Local("input.bin"))), "decrypted file differs");
        });
        await TestAsync("failed decryption preserves target and key file", async () =>
        {
            (await RunAsync("file", "keygen", "-o", "key.json")).Expect();
            byte[] oldKey = File.ReadAllBytes(Local("key.json"));
            File.WriteAllText(Local("bad.enc"), "bad");
            File.WriteAllText(Local("target.bin"), "keep");
            Result result = await RunAsync("file", "decrypt", "-i", "bad.enc", "--key-file", "key.json", "-o", "target.bin", "--force");
            result.Expect(1);
            Check(File.ReadAllText(Local("target.bin")) == "keep", "failed decryption changed target");
            Result overwrite = await RunAsync("file", "encrypt", "-i", "input.bin", "--key-file", "key.json", "-o", "key.json", "--force");
            Check(overwrite.ExitCode != 0 && oldKey.SequenceEqual(File.ReadAllBytes(Local("key.json"))), "key file replaced");
        });
        await TestAsync("RSA round-trip, sidecar and failure recovery", async () =>
        {
            (await RunAsync("rsa", "keygen", "--out-dir", "keys")).Expect();
            byte[] data = File.ReadAllBytes(Local("input.bin"))[..600];
            File.WriteAllBytes(Local("short.bin"), data);
            File.WriteAllText(Local("result.rsa.tmp"), "keep");
            (await RunAsync("rsa", "file-encrypt", "-i", "short.bin", "-k", "keys/rsa-public.pem", "-o", "result.rsa")).Expect();
            Check(File.ReadAllText(Local("result.rsa.tmp")) == "keep", "existing .tmp consumed");
            (await RunAsync("rsa", "file-decrypt", "-i", "result.rsa", "-k", "keys/rsa-private.pem", "-o", "decoded.bin")).Expect();
            Check(data.SequenceEqual(File.ReadAllBytes(Local("decoded.bin"))), "RSA round-trip differs");
            File.WriteAllBytes(Local("truncated.rsa"), File.ReadAllBytes(Local("result.rsa"))[..^1]);
            (await RunAsync("rsa", "file-decrypt", "-i", "truncated.rsa", "-k", "keys/rsa-private.pem", "-o", "decoded.bin", "--force")).Expect(1);
            Check(data.SequenceEqual(File.ReadAllBytes(Local("decoded.bin"))), "failed write changed target");
        });
        await TestAsync("key pair prefix remains in output folder", async () =>
        {
            Result result = await RunAsync("sm2", "keygen", "--out-dir", "keypair", "--prefix", "../escaped");
            result.Expect(2);
            Check(!File.Exists(Local("escaped-private.txt")), "wrote outside requested directory");
        });
        await TestAsync("partial key pair never committed if second path is blocked", async () =>
        {
            Directory.CreateDirectory(Local("blocked/sm2-private.txt"));
            File.WriteAllText(Local("blocked/sm2-public.txt"), "keep");
            Result result = await RunAsync("sm2", "keygen", "--out-dir", "blocked", "--force");
            Check(result.ExitCode != 0 && File.ReadAllText(Local("blocked/sm2-public.txt")) == "keep", "pair partially replaced");
        });
        await TestAsync("CSV output failure yields one JSON error and keeps existing data", async () =>
        {
            Directory.CreateDirectory(Local("left"));
            Directory.CreateDirectory(Local("right"));
            File.WriteAllText(Local("left/original.txt"), "keep");
            Result result = await RunAsync("file", "compare", "-s", "left", "-d", "right", "--csv", "left/original.txt", "--json");
            Check(result.ExitCode != 0 && result.Json["error"] is not null, "CSV overwrite reported success");
            Check(File.ReadAllText(Local("left/original.txt")) == "keep", "comparison overwrote an input");
        });
    }
}
