using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AirBridge.App;
using AirBridge.Core;

namespace AirBridge.Tests;

// Each process-boundary test runs in its own test class so xUnit executes the
// independent Python subprocesses concurrently instead of serially behind the
// one test that mutates Console.InputEncoding.
public static class PythonRaopClientProcessTests
{
    internal sealed class HostFixture : IDisposable
    {
        public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "AirBridge-process-tests", Guid.NewGuid().ToString("N"));
        public string HostPath { get; }
        public string PythonPath { get; }

        public HostFixture(string source)
        {
            Directory.CreateDirectory(DirectoryPath);
            HostPath = Path.Combine(DirectoryPath, "fixture_host.py");
            File.WriteAllText(HostPath, source);
            var candidate = PythonRaopClient.FindRuntime(AppContext.BaseDirectory).Runtime;
            if (File.Exists(candidate)) PythonPath = candidate;
            else
            {
                PythonPath = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator)
                    .Select(directory => Path.Combine(directory, "python.exe")).FirstOrDefault(File.Exists)
                    ?? throw new InvalidOperationException("Python 3.12 is required for the real process-boundary tests. Run scripts/bootstrap.ps1.");
            }
        }

        public PythonRaopClient CreateClient() => new(PythonPath, HostPath);
        public void Dispose()
        {
            if (File.Exists(HostPath)) File.Delete(HostPath);
            var startsPath = Path.Combine(DirectoryPath, "starts.txt");
            if (File.Exists(startsPath)) File.Delete(startsPath);
            if (Directory.Exists(DirectoryPath)) Directory.Delete(DirectoryPath);
        }
    }

    private const string PersistentHost = """
        import json, os, sys
        with open(os.path.join(os.path.dirname(__file__), "starts.txt"), "a") as starts:
            starts.write(str(os.getpid()) + "\n")
        for line in sys.stdin:
            request = json.loads(line)
            result = {"ok": True, "pid": os.getpid(), "profile": os.getenv("AIRBRIDGE_DATA_DIR"), "run_id": os.getenv("AIRBRIDGE_RUN_ID"),
                      "sensitive_inherited": any(os.getenv(name) for name in ["OPENAI_API_KEY", "AIRBRIDGE_MODEL_EVAL_KEY", "AIRBRIDGE_RUN_HARDWARE_TESTS", "AIRBRIDGE_MODEL_EVALS", "AIRBRIDGE_RUN_MODEL_EVALS"])}
            print(json.dumps({"request_id": request["request_id"], "ok": True, "result": result}), flush=True)
        """;

    public sealed class ConcurrentStartTests
    {
        [Fact]
        public async Task ConcurrentStartsShareOneOwnedHostProcessAndPreserveProfileIdentity()
        {
            using var fixture = new HostFixture(PersistentHost);
            await using var client = fixture.CreateClient();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.StartAsync(deadline.Token)));
            var first = await client.PingAsync(deadline.Token);
            var second = await client.PingAsync(deadline.Token);
            Assert.Equal(first.GetProperty("pid").GetInt32(), second.GetProperty("pid").GetInt32());
            Assert.Single(File.ReadAllLines(Path.Combine(fixture.DirectoryPath, "starts.txt")));
            Assert.Equal(RuntimeProfile.DataDirectory, first.GetProperty("profile").GetString());
            Assert.Equal(RuntimeProfile.RunId, first.GetProperty("run_id").GetString());
            Assert.False(first.GetProperty("sensitive_inherited").GetBoolean());
        }

        [Fact]
        public void HostEnvironmentExcludesAiCredentialsAndUnrelatedPaidHardwareOptIns()
        {
            var startInfo = new ProcessStartInfo();
            var excluded = new[] { "OPENAI_API_KEY", "AIRBRIDGE_MODEL_EVAL_KEY", "AIRBRIDGE_RUN_HARDWARE_TESTS", "AIRBRIDGE_MODEL_EVALS", "AIRBRIDGE_RUN_MODEL_EVALS" };
            foreach (var name in excluded) startInfo.Environment[name] = "fixture-only-sentinel";
            PythonRaopClient.ConfigureHostEnvironment(startInfo);
            foreach (var name in excluded) Assert.False(startInfo.Environment.ContainsKey(name));
            Assert.Equal(RuntimeProfile.DataDirectory, startInfo.Environment[RuntimeProfile.DataDirectoryVariable]);
            Assert.Equal(RuntimeProfile.RunId, startInfo.Environment["AIRBRIDGE_RUN_ID"]);
        }
    }

    public sealed class ExitDrainTests
    {
        [Fact]
        public async Task AFinalResponseIsDrainedBeforeProcessExitFailsRemainingRequests()
        {
            const string source = """
                import json, sys
                for index, line in enumerate(sys.stdin):
                    request = json.loads(line)
                    print(json.dumps({"request_id": request["request_id"], "ok": True, "result": {"ok": True}}), flush=True)
                    if index == 1:
                        break
                """;
            await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
            {
                using var fixture = new HostFixture(source);
                await using var client = fixture.CreateClient();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await client.StartAsync(deadline.Token);
                Assert.True((await client.PingAsync(deadline.Token)).GetProperty("ok").GetBoolean());
            }));
        }
    }

    public sealed class MalformedResponseTests
    {
        [Fact]
        public async Task StructurallyMalformedResponsesDoNotDisableTheReaderOrLoseTheValidResponse()
        {
            const string source = """
                import json, sys
                for line in sys.stdin:
                    request = json.loads(line)
                    print(json.dumps({"request_id": request["request_id"], "ok": True}), flush=True)
                    print(json.dumps({"request_id": request["request_id"], "ok": "wrong-type", "result": {}}), flush=True)
                    print("[]", flush=True)
                    print(json.dumps({"request_id": request["request_id"], "ok": True, "result": {"ok": True}}), flush=True)
                """;
            using var fixture = new HostFixture(source);
            await using var client = fixture.CreateClient();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.StartAsync(deadline.Token);
            Assert.True((await client.PingAsync(deadline.Token)).GetProperty("ok").GetBoolean());
        }
    }

    public sealed class DiscoveryProgressProcessTests
    {
        [Fact]
        public async Task DiscoveryProgressReportsEarlyReceiversBeforeTheFinalList()
        {
            const string source = """
                import json, sys
                def receiver(identifier, name):
                    return {"id": identifier, "name": name, "address": "192.0.2.1", "requires_password": False, "device_type": "speaker",
                            "requires_pairing": False, "supports_pairing": False, "supports_power_control": False,
                            "requires_control_pairing": False, "connection_issue": None}
                for line in sys.stdin:
                    request = json.loads(line)
                    rid = request["request_id"]
                    if request["command"] == "discover" and request.get("progress"):
                        print(json.dumps({"event": "discovery", "request_id": rid, "receivers": [receiver("kitchen", "Kitchen")]}), flush=True)
                        print(json.dumps({"event": "discovery", "request_id": rid, "receivers": "malformed"}), flush=True)
                        result = [receiver("kitchen", "Kitchen"), receiver("office", "Office")]
                    elif request["command"] == "discover":
                        result = [receiver("office", "Office")]
                    else:
                        result = {"ok": True}
                    print(json.dumps({"request_id": rid, "ok": True, "result": result}), flush=True)
                """;
            using var fixture = new HostFixture(source);
            await using var client = fixture.CreateClient();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.StartAsync(deadline.Token);
            var partials = new List<string[]>();
            var final = await client.DiscoverAsync(partial => partials.Add(partial.Select(item => item.Id).ToArray()), deadline.Token);
            Assert.Equal(["kitchen"], Assert.Single(partials));
            Assert.Equal(["kitchen", "office"], final.Select(item => item.Id));
            // Without a callback the host is not asked for progress.
            Assert.Equal(["office"], (await client.DiscoverAsync(deadline.Token)).Select(item => item.Id));
        }
    }

    public sealed class EofResolutionTests
    {
        [Fact]
        public async Task EofResolvesAnOutstandingRequestBeforeTheFifteenSecondCommandDeadline()
        {
            const string source = """
                import json, sys
                for index, line in enumerate(sys.stdin):
                    request = json.loads(line)
                    if index == 1:
                        break
                    print(json.dumps({"request_id": request["request_id"], "ok": True, "result": {"ok": True}}), flush=True)
                """;
            using var fixture = new HostFixture(source);
            await using var client = fixture.CreateClient();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.StartAsync(deadline.Token);
            var watch = Stopwatch.StartNew();
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.PingAsync(deadline.Token));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"EOF completion took {watch.Elapsed}.");
        }
    }

    [Collection("Console encoding")]
    public sealed class ConsoleEncodingTests
    {
        [Fact]
        public async Task JsonLinesUseBomFreeUtf8RegardlessOfConsoleInputEncoding()
        {
            const string source = """
                import json, sys
                received = []
                for raw in sys.stdin.buffer:
                    request = json.loads(raw.decode("utf-8"))
                    received.append({"hex": raw.hex(), "request": request})
                    response = {"request_id": request["request_id"], "ok": True,
                                "result": {"received": received, "label": "音乐 🎵",
                                           "stdio_encoding": [sys.stdin.encoding, sys.stdout.encoding, sys.stderr.encoding]}}
                    sys.stdout.buffer.write(json.dumps(response, ensure_ascii=False).encode("utf-8") + b"\n")
                    sys.stdout.buffer.flush()
                """;
            var originalEncoding = Console.InputEncoding;
            try
            {
                Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
                Assert.Equal(new byte[] { 0xef, 0xbb, 0xbf }, Console.InputEncoding.GetPreamble());
                using var fixture = new HostFixture(source);
                await using var client = fixture.CreateClient();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await client.StartAsync(deadline.Token);
                const string receiver = "餐厅—🦜";
                await client.SetVolumeAsync(receiver, 23, deadline.Token);
                var result = await client.SetVolumeAsync(receiver, 41, deadline.Token);
                Assert.Equal("音乐 🎵", result.GetProperty("label").GetString());
                Assert.All(result.GetProperty("stdio_encoding").EnumerateArray(), encoding => Assert.Equal("utf-8", encoding.GetString()));
                var lines = result.GetProperty("received").EnumerateArray().ToArray();
                Assert.Equal(3, lines.Length);
                var startupId = lines[0].GetProperty("request").GetProperty("request_id").GetString();
                Assert.Equal(Encoding.UTF8.GetBytes($"{{\"request_id\":\"{startupId}\",\"command\":\"ping\"}}{Environment.NewLine}"),
                    Convert.FromHexString(lines[0].GetProperty("hex").GetString()!));
                for (var index = 1; index < lines.Length; index++)
                {
                    var request = lines[index].GetProperty("request");
                    Assert.Equal(receiver, request.GetProperty("receiver_id").GetString());
                    var expected = JsonSerializer.Serialize(new
                    {
                        receiver_id = receiver, percent = index == 1 ? 23 : 41,
                        request_id = request.GetProperty("request_id").GetString(), command = "set_volume"
                    }) + Environment.NewLine;
                    Assert.Equal(Encoding.UTF8.GetBytes(expected), Convert.FromHexString(lines[index].GetProperty("hex").GetString()!));
                }
            }
            finally { Console.InputEncoding = originalEncoding; }
        }
    }

    public sealed class StartupFailureTests
    {
        [Fact]
        public async Task StartupFailureCleansUpTheOwnedHostWithoutLeavingAPendingCommand()
        {
            using var fixture = new HostFixture("import sys\nsys.exit(0)\n");
            await using var client = fixture.CreateClient();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await Assert.ThrowsAnyAsync<Exception>(() => client.StartAsync(deadline.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.PingAsync(deadline.Token));
        }
    }
}

[CollectionDefinition("Console encoding", DisableParallelization = true)]
public sealed class ConsoleEncodingCollection { }
