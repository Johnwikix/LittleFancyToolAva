using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json.Nodes;

namespace CliSmokeTest;

internal static partial class Program
{
    private static async Task SessionTestsAsync()
    {
        await TestAsync("TCP client finishes infinite mode on peer close", async () =>
        {
            using var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            string port = ((IPEndPoint)server.LocalEndpoint).Port.ToString();
            Task<Result> command = RunAsync("tcp", "client", "--host", "127.0.0.1", "--port", port,
                "--send", "ping", "--duration", "0", "--json");
            try
            {
                using TcpClient peer = await server.AcceptTcpClientAsync(timeout.Token);
                NetworkStream stream = peer.GetStream();
                byte[] request = new byte[4];
                await stream.ReadExactlyAsync(request, timeout.Token);
                Check(request.AsSpan().SequenceEqual("ping"u8), "wrong payload");
                await stream.WriteAsync("pong"u8.ToArray(), timeout.Token);
                peer.Client.Shutdown(SocketShutdown.Send);
            }
            finally
            {
                await command;
            }
            Result result = await command;
            result.Expect();
            VerifyExchange(result, "ping", "pong");
        });
        await TestAsync("TCP server waits for first client and exchanges real frames", async () =>
        {
            int port = FreePort(tcp: true);
            Task<Result> command = RunAsync("tcp", "server", "--bind", "127.0.0.1", "--port", port.ToString(),
                "--send", "hello", "--duration", "2", "--json");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(7));
            try
            {
                using var client = await ConnectWhenReadyAsync(port, command, timeout.Token);
                NetworkStream stream = client.GetStream();
                byte[] greeting = new byte[5];
                await stream.ReadExactlyAsync(greeting, timeout.Token);
                Check(greeting.AsSpan().SequenceEqual("hello"u8), "wrong greeting");
                await stream.WriteAsync("ready"u8.ToArray(), timeout.Token);
                client.Client.Shutdown(SocketShutdown.Send);
            }
            finally
            {
                await command;
            }
            Result result = await command;
            result.Expect();
            VerifyExchange(result, "hello", "ready");
        });
        await TestAsync("TCP server timeout before requested send is a failure", async () =>
        {
            Result result = await RunAsync("tcp", "server", "--bind", "127.0.0.1", "--port", FreePort(true).ToString(),
                "--send", "hello", "--duration", "0.2", "--json");
            result.Expect(1);
            Check(result.Json["error"] is not null, "missing timeout error");
        });
        foreach (string protocol in new[] { "tcp", "udp" })
        {
            await TestAsync("linktest " + protocol + " sender and receiver loopback", async () =>
            {
                string port = FreePort(protocol == "tcp").ToString();
                Task<Result> server = RunAsync("linktest", protocol + "-server", "--bind", "127.0.0.1", "--port", port, "--json");
                await Task.Delay(600);
                Task<Result> client = RunAsync("linktest", protocol + "-client", "--host", "127.0.0.1", "--port", port,
                    "--duration", "1", "--chunk-size", "1024", "--rate", "8192", "--json");
                Result[] results = await Task.WhenAll(server, client);
                for (int i = 0; i < results.Length; i++)
                {
                    results[i].Expect();
                    JsonNode json = results[i].Json;
                    Check((bool)json["completed"]! && (bool)json["isSender"]! == (i == 1), "incomplete session");
                    Check((long)json["totalBytes"]! > 0, "no traffic");
                }
            });
        }

        static async Task<TcpClient> ConnectWhenReadyAsync(int port, Task<Result> server, CancellationToken ct)
        {
            // Windows 连接尚未启动的监听器时，单次重试可能超过服务端整个测试期限。
            while (!server.IsCompleted)
            {
                ct.ThrowIfCancellationRequested();
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(TimeSpan.FromMilliseconds(200));
                var client = new TcpClient(AddressFamily.InterNetwork);
                try
                {
                    await client.ConnectAsync(IPAddress.Loopback, port, attempt.Token);
                    return client;
                }
                catch (Exception ex) when (ex is SocketException or OperationCanceledException)
                {
                    client.Dispose();
                    await Task.Delay(30, ct);
                }
            }
            throw new InvalidOperationException("server exited before a peer connected");
        }

        static int FreePort(bool tcp)
        {
            using var socket = new Socket(AddressFamily.InterNetwork, tcp ? SocketType.Stream : SocketType.Dgram,
                tcp ? ProtocolType.Tcp : ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            return ((IPEndPoint)socket.LocalEndPoint!).Port;
        }

        static void VerifyExchange(Result result, string sent, string received)
        {
            JsonNode[] events = result.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonNode.Parse(line)!).ToArray();
            string Payload(string type) => string.Concat(events.Where(e => e["type"]?.ToString() == type)
                .Select(e => e["text"]?.ToString()));
            Check(Payload("rx") == received && Payload("tx") == sent, "missing JSON events");
        }
    }

    // 通过已构建的托管程序入口传入取消令牌，避免向用户控制台广播 Ctrl+C。
    private static Task CancellationTestsAsync() => TestAsync("in-flight CLI cancellation and original file preservation", async () =>
    {
        string cliAssembly = Path.ChangeExtension(_cli, ".dll");
        var loader = new AssemblyLoadContext("CliCancellation", isCollectible: true);
        loader.Resolving += (_, name) =>
        {
            string dependency = Path.Combine(Path.GetDirectoryName(_cli)!, name.Name + ".dll");
            return File.Exists(dependency) ? loader.LoadFromAssemblyPath(dependency) : null;
        };
        string? oldData = Environment.GetEnvironmentVariable("FANCYTOOL_DATA_DIRECTORY");
        string? oldHome = Environment.GetEnvironmentVariable("FANCYTOOL_SKILL_HOME");
        TextWriter oldError = Console.Error;
        using var diagnostics = new StringWriter();
        try
        {
            Environment.SetEnvironmentVariable("FANCYTOOL_DATA_DIRECTORY", Local("data"));
            Environment.SetEnvironmentVariable("FANCYTOOL_SKILL_HOME", Local("home"));
            Console.SetError(diagnostics);
            Type program = loader.LoadFromAssemblyPath(cliAssembly).GetType("FancyToolAva.Cli.Program", throwOnError: true)!;
            var run = program.GetMethod("RunAsync", BindingFlags.Public | BindingFlags.Static)!
                .CreateDelegate<Func<string[], CancellationToken, Task<int>>>();
            string directory = Directory.CreateDirectory(Local("cancellation")).FullName;
            string input = Path.Combine(directory, "input.bin");
            string output = Path.Combine(directory, "keep.rsa");
            using (var stream = File.Create(input)) stream.SetLength(4 * 1024 * 1024);
            File.WriteAllText(output, "keep");
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task<int> operation = Task.Run(() => run(["rsa", "file-encrypt", "-i", input, "-o", output,
                "-k", Local("keys/rsa-public.pem"), "--force", "--quiet"], cancellation.Token));
            bool writing = false;
            while (!operation.IsCompleted && !cancellation.IsCancellationRequested)
            {
                if (Directory.EnumerateFiles(directory, ".ft-*.tmp*").Any())
                {
                    writing = true;
                    cancellation.Cancel();
                    break;
                }
                await Task.Delay(1);
            }
            int exitCode = await operation;
            Check(writing && exitCode == 130, $"expected cancellation during output, got {exitCode}");
            Check(File.ReadAllText(output) == "keep", "cancelled command replaced target");
            Check(!Directory.EnumerateFiles(directory, ".ft-*.tmp*").Any(), "temporary file left after cancellation");
        }
        finally
        {
            Console.SetError(oldError);
            Environment.SetEnvironmentVariable("FANCYTOOL_DATA_DIRECTORY", oldData);
            Environment.SetEnvironmentVariable("FANCYTOOL_SKILL_HOME", oldHome);
            loader.Unload();
        }
    });
}
