using System.Text;
using System.Text.Json.Nodes;

namespace CliSmokeTest;

internal static partial class Program
{
    private static async Task CatalogTestsAsync()
    {
        await TestAsync("published commands, aliases and bilingual skill index", async () =>
        {
            Result english = await RunAsync("skill", "print", "--lang", "en");
            Result chinese = await RunAsync("skill", "print", "--lang", "zh");
            english.Expect();
            chinese.Expect();
            string[] englishCommands = Commands(english.Text);
            Check(englishCommands.SequenceEqual(Commands(chinese.Text)), "skill indexes differ by language");
            Check(englishCommands.Distinct().Count() == 56, "unexpected command count");
            Check(englishCommands.Select(c => c.Split(' ')[0]).Distinct().Count() == 18, "unexpected group count");
            await Parallel.ForEachAsync(englishCommands, new ParallelOptions { MaxDegreeOfParallelism = 3 }, async (command, _) =>
            {
                Result help = await RunAsync(["--lang", "en", .. command.Split(' '), "-help"]);
                help.Expect();
                Check(help.Text.Contains($"Usage:{Environment.NewLine}  fancy-tool {command}"), $"missing usage for {command}");
                string[] options = help.Text.Split('\n').Where(line => line.StartsWith("  -", StringComparison.Ordinal))
                    .SelectMany(line => line.Split('<')[0].Trim().Split(',', StringSplitOptions.TrimEntries)).ToArray();
                Check(options.Length == options.Distinct().Count(), $"duplicate aliases for {command}");
            });

            static string[] Commands(string markdown) => markdown.Split('\n')
                .Where(line => line.StartsWith("#### \u0060fancy-tool ", StringComparison.Ordinal))
                .Select(line => line["#### \u0060fancy-tool ".Length..].TrimEnd('\r', '\u0060')).ToArray();
        });
        await TestAsync("version, JSON booleans and mixed-case flags", async () =>
        {
            Result version = await RunAsync("-version");
            version.Expect();
            Check(version.Text.StartsWith("fancy-tool ", StringComparison.Ordinal), "missing version");
            Result invalid = await RunAsync("--JSON=on", "unknown");
            invalid.Expect(2);
            Check(invalid.Json["error"] is not null, "JSON mode ignored on early failure");
            Result result = await RunAsync("HaSh", "--LANG=en", "mD5", "--TeXt=abc", "--json=off", "--lower=1");
            result.Expect();
            Check(result.Text == "900150983cd24fb0d6963f7d28e17f72", "unexpected hash or output mode");
        });
    }

    private static async Task IntegrityTestsAsync()
    {
        await TestAsync("streamed Base64 JSON and late malformed input", async () =>
        {
            byte[] binary = File.ReadAllBytes(Local("input.bin"));
            string base64 = Convert.ToBase64String(binary);
            Result encode = await RunWithInputAsync(binary, "base64", "encode", "--stdin", "--json");
            encode.Expect();
            Check(encode.Json["base64"]!.ToString() == base64, "wrong streamed JSON encoding");
            Result decode = await RunAsync("base64", "decode", "-i", "input.b64", "--json");
            decode.Expect();
            Check(decode.Json["base64"]!.ToString() == base64, "wrong streamed JSON decoding");
            Result bad = await RunWithInputAsync(Encoding.UTF8.GetBytes(base64 + "A"), "base64", "decode", "--stdin", "--json");
            bad.Expect(2);
            Check(bad.Json["error"] is not null && !(bool)bad.Json["success"]!, "partial result reported success");
        });
        foreach (string cipher in new[] { "aes", "des", "sm4" })
        {
            await TestAsync($"{cipher} generated key, JSON and UTF-8 round-trip", async () =>
            {
                const string text = "状态🙂\0中文尾";
                Result encrypted = await RunWithInputAsync(Encoding.UTF8.GetBytes(text), cipher, "encrypt",
                    "--key-type", "hex", "--stdin", "--json");
                encrypted.Expect();
                JsonNode data = encrypted.Json;
                Result decrypted = await RunAsync(cipher, "decrypt", "--text=" + data["result"],
                    "--key=" + data["key"], "--iv=" + data["iv"], "--key-type", "hex", "--json");
                decrypted.Expect();
                Check(decrypted.Json["result"]!.ToString() == text, "round-trip mismatch");
                Check(decrypted.Json["key"] is null && decrypted.Json["iv"] is null, "supplied keys echoed");
            });
        }
        await TestAsync("SM4 ECB round-trip without an IV", async () =>
        {
            Result encrypted = await RunAsync("sm4", "encrypt", "--mode", "ECB", "--text", "兼容样本", "--json");
            encrypted.Expect();
            JsonNode result = encrypted.Json;
            Check(result["iv"] is null, "ECB generated an unused IV");
            Result decrypted = await RunAsync("sm4", "decrypt", "--mode", "ECB", "--key=" + result["key"],
                "--text=" + result["result"], "--json");
            decrypted.Expect();
            Check(decrypted.Json["result"]!.ToString() == "兼容样本", "ECB round-trip mismatch");
            (await RunAsync("sm4", "decrypt", "--mode", "CBC", "--key=" + result["key"],
                "--text=" + result["result"], "--json")).Expect(2);
        });
        foreach (string cipher in new[] { "rsa", "sm2" })
        {
            await TestAsync($"{cipher} text round-trip with inline keys", async () =>
            {
                Result generated = await RunAsync(cipher, "keygen", "--json");
                generated.Expect();
                JsonNode keys = generated.Json;
                Result encrypted = await RunAsync(cipher, "encrypt", "-t", "你好", "--key-value", keys["publicKey"]!.ToString(), "--json");
                encrypted.Expect();
                Result decrypted = await RunAsync(cipher, "decrypt", "--text=" + encrypted.Json["result"],
                    "--key-value", keys["privateKey"]!.ToString(), "-o", cipher + ".txt", "--json");
                decrypted.Expect();
                Check(decrypted.Json["result"]!.ToString() == "你好" && File.ReadAllText(Local(cipher + ".txt")) == "你好", "round-trip mismatch");
            });
        }
        await TestAsync("dash-prefixed text key and IV can be used as values", async () =>
        {
            const string key = "-abcDEF123456789";
            const string iv = "-987654321FEDcba";
            Result encrypted = await RunAsync("aes", "encrypt", "-k", key, "--iv", iv, "-t", "test", "--json");
            encrypted.Expect();
            Result decrypted = await RunAsync("aes", "decrypt", "-k", key, "--iv", iv, "--text=" + encrypted.Json["result"]);
            decrypted.Expect();
            Check(decrypted.Text == "test", "could not pass dash-prefixed keys");
        });
        await TestAsync("file encrypt JSON can be passed directly to --key-file", async () =>
        {
            Result output = await RunAsync("file", "encrypt", "-i", "input.bin", "-o", "auto.enc", "--key-type", "base64", "--json");
            output.Expect();
            File.WriteAllBytes(Local("auto-key.json"), output.Output);
            Result restored = await RunAsync("file", "decrypt", "-i", "auto.enc", "-o", "auto.bin", "--key-file", "auto-key.json");
            restored.Expect();
            Check(File.ReadAllBytes(Local("auto.bin")).SequenceEqual(File.ReadAllBytes(Local("input.bin"))), "incompatible key file");
            (await RunAsync("file", "decrypt", "-i", "auto.enc", "-o", "conflict.bin", "--key-file", "auto-key.json", "--key-type", "hex")).Expect(2);
            (await RunAsync("file", "decrypt", "-i", "auto.enc", "-o", "conflict.bin", "--key-file", "auto-key.json", "--key-length", "256")).Expect(2);
            Check(!File.Exists(Local("conflict.bin")), "conflicting key options wrote a file");
        });
        await TestAsync("concurrent unforced writers commit once", async () =>
        {
            string[] samples = ["first", "second", "third", "fourth"];
            Result[] all = await Task.WhenAll(samples.Select(sample => RunAsync("base64", "encode", "-t", sample, "-o", "contest.txt")));
            Check(all.Count(x => x.ExitCode == 0) == 1, "expected exactly one winner");
            int winner = Array.FindIndex(all, x => x.ExitCode == 0);
            Check(File.ReadAllText(Local("contest.txt")) == Convert.ToBase64String(Encoding.UTF8.GetBytes(samples[winner])), "winner replaced");
        });
        await TestAsync("concurrent forced key pair writers leave one usable pair", async () =>
        {
            Result[] all = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
                RunAsync("sm2", "keygen", "--out-dir", "parallel", "--force", "--json")));
            Check(all.Any(x => x.ExitCode == 0), "no writer succeeded");
            Result encrypted = await RunAsync("sm2", "encrypt", "-t", "sample", "-k", "parallel/sm2-public.txt", "--json");
            encrypted.Expect();
            Result decrypted = await RunAsync("sm2", "decrypt", "--text=" + encrypted.Json["result"], "-k", "parallel/sm2-private.txt");
            decrypted.Expect();
            Check(decrypted.Text == "sample", "mismatched keys");
            Check(!File.Exists(Local("parallel/sm2-private.txt.lock")), "orphaned lock");
        });
        if (OperatingSystem.IsWindows())
        {
            await TestAsync("locked key pair destination rolls back the other file", async () =>
            {
                string publicPath = Local("parallel/sm2-public.txt");
                string privatePath = Local("parallel/sm2-private.txt");
                string before = File.ReadAllText(publicPath);
                using var locked = File.Open(privatePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                Result result = await RunAsync("sm2", "keygen", "--out-dir", "parallel", "--force", "--json");
                result.Expect(1);
                Check(File.ReadAllText(publicPath) == before, "public half changed when private commit failed");
            });
        }
        await TestAsync("recursive batch excludes output subtree and key file", async () =>
        {
            Directory.CreateDirectory(Local("tree/sub"));
            File.WriteAllText(Local("tree/a.txt"), "one");
            File.WriteAllText(Local("tree/sub/a.txt"), "two");
            (await RunAsync("file", "keygen", "-o", "tree/secret.json")).Expect();
            for (int i = 0; i < 2; i++)
            {
                Result result = await RunAsync("file", "encrypt", "-i", "tree", "--out-dir", "tree/out",
                    "--key-file", "tree/secret.json", "--force", "--json");
                result.Expect();
                Check(result.Json["results"]!.AsArray().Count == 2, "wrong recursive input set");
            }
            foreach (string relative in new[] { "a.txt.enc", "a.txt_1.enc", "sub/a.txt.enc", "sub/a.txt_1.enc" })
                Check(File.Exists(Local("tree/out/" + relative)), "missing output " + relative);
        });
        await TestAsync("folder comparison default hash, CSV, locked input and source protection", async () =>
        {
            Directory.CreateDirectory(Local("src"));
            Directory.CreateDirectory(Local("dst"));
            File.WriteAllText(Local("src/a,b.txt"), "one");
            File.WriteAllText(Local("dst/a,b.txt"), "two");
            Result result = await RunAsync("file", "compare", "-s", "src", "-d", "dst", "--csv", "report.csv", "--json");
            result.Expect();
            Check(result.Json.AsArray().Single()!["state"]!.ToString() != "Match", "default comparison ignored file contents");
            Check(File.ReadAllText(Local("report.csv")).Contains("\"a,b.txt\""), "CSV missing escaped file name");
            Result overwrite = await RunAsync("file", "compare", "-s", "src", "-d", "dst", "--csv", "src/a,b.txt", "--force", "--json");
            Check(overwrite.ExitCode != 0 && File.ReadAllText(Local("src/a,b.txt")) == "one", "input overwritten by CSV");
            if (OperatingSystem.IsWindows())
            {
                using var locked = File.Open(Local("src/a,b.txt"), FileMode.Open, FileAccess.Read, FileShare.None);
                Result error = await RunAsync("file", "compare", "-s", "src", "-d", "dst", "--hash", "--json");
                error.Expect(1);
                Check(error.Json.AsArray().Single()!["state"]!.ToString() == "Error", "skipped inaccessible file");
            }
        });
    }
}
