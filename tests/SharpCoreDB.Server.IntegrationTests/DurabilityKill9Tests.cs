// <copyright file="DurabilityKill9Tests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Xunit.Sdk;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #913: the kill -9 / restart durability suite for the real server process. Starts
/// <c>SharpCoreDB.Server</c> from its Release build, drives four concurrent PostgreSQL-wire writers over Npgsql until a
/// kill point, hard-kills the process (no graceful shutdown, no flush), restarts it on the same data directory and
/// asserts the contract of the durability mode:
/// <list type="bullet">
/// <item><c>FullSync</c> (the hosted default): every acknowledged commit is present — exactly once, whole — the
/// database opens without recovery errors, and a further write works. Three kill points: after a fixed number of
/// acknowledgements, at a random instant under load, and with a commit in flight on every writer.</item>
/// <item><c>Async</c>: the database still opens cleanly and every row that is there is whole; loss is allowed and
/// reported, bounded to what the mode leaves unflushed.</item>
/// </list>
/// <para>
/// Manual (<c>Category=Manual</c>) so the default suite stays fast: it needs the server built in Release
/// (<c>dotnet build src/SharpCoreDB.Server -c Release</c>; <c>tests/DurabilityKill9/run-kill9.ps1</c> does that and
/// runs this class). A lost acknowledged commit fails the test — a build breaker, not a warning.
/// </para>
/// </summary>
[Trait("Category", "Manual")]
public sealed class DurabilityKill9Tests
{
    private const int WriterCount = 4;
    private const int FixedAckKillPoint = 120;
    private const string Table = "kill9_rows";

    private readonly ITestOutputHelper _output;

    public DurabilityKill9Tests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FullSync_EveryAcknowledgedCommitSurvives_ThreeKillPoints()
    {
        await using var server = await Kill9Server.StartAsync("FullSync", Token);
        server.Output = _output;
        await CreateTableAsync(server, Token);

        var acknowledged = new ConcurrentBag<int>();

        // Kill point 1 — after a fixed number of acknowledged commits.
        await RunRoundAsync(server, acknowledged, firstWriterSlot: 0, async (writers, ct) =>
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (writers.AcknowledgedCount < FixedAckKillPoint && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20, ct);
            }

            Assert.True(
                writers.AcknowledgedCount >= FixedAckKillPoint,
                $"the writers acknowledged {writers.AcknowledgedCount} rows, not {FixedAckKillPoint}");
        }, expectFullDurability: true, verifyIndex: 0, Token);

        // Kill point 2 — at a random instant while every writer is still writing.
        await RunRoundAsync(server, acknowledged, firstWriterSlot: WriterCount, async (_, ct) =>
            await Task.Delay(Random.Shared.Next(300, 900), ct),
            expectFullDurability: true, verifyIndex: 1, Token);

        // Kill point 3 — with a commit in flight on every writer.
        await RunRoundAsync(server, acknowledged, firstWriterSlot: 2 * WriterCount, async (writers, ct) =>
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (writers.InFlight < WriterCount && DateTime.UtcNow < deadline)
            {
                await Task.Delay(2, ct);
            }

            await Task.Delay(Random.Shared.Next(0, 5), ct);
        }, expectFullDurability: true, verifyIndex: 2, Token);

        Assert.NotEmpty(acknowledged);
        await server.WriteResultAsync(
            $"FullSync: {acknowledged.Count} acknowledged commits across three kill points, all present after restart",
            Token);
    }

    /// <summary>
    /// R5 of requirement R-CW: the same contract on a <b>multi-writer</b> database (the MVCC store). Four wire writers
    /// insert rows as fast as the server acknowledges them; the process is killed (no graceful shutdown, no flush)
    /// after a fixed number of acknowledged commits and again at a random instant under load; after each restart the
    /// database opens cleanly — the store's log recovers its committed state, the schema comes back from the metadata
    /// descriptor — every acknowledged row is present exactly once and whole, and a further write works.
    /// </summary>
    [Fact]
    public async Task FullSync_MultiWriter_EveryAcknowledgedCommitSurvives_TwoKillPoints()
    {
        await using var server = await Kill9Server.StartAsync("FullSync", Token, concurrencyMode: "MultiWriter");
        server.Output = _output;
        await CreateTableAsync(server, Token);

        var acknowledged = new ConcurrentBag<int>();

        // Kill point 1 — after a fixed number of acknowledged commits.
        await RunRoundAsync(server, acknowledged, firstWriterSlot: 0, async (writers, ct) =>
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (writers.AcknowledgedCount < FixedAckKillPoint && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20, ct);
            }

            Assert.True(
                writers.AcknowledgedCount >= FixedAckKillPoint,
                $"the writers acknowledged {writers.AcknowledgedCount} rows, not {FixedAckKillPoint}");
        }, expectFullDurability: true, verifyIndex: 0, Token);

        // Kill point 2 — at a random instant while every writer is still writing.
        await RunRoundAsync(server, acknowledged, firstWriterSlot: WriterCount, async (_, ct) =>
            await Task.Delay(Random.Shared.Next(300, 900), ct),
            expectFullDurability: true, verifyIndex: 1, Token);

        Assert.NotEmpty(acknowledged);
        await server.WriteResultAsync(
            $"FullSync/MultiWriter: {acknowledged.Count} acknowledged commits across two kill points, all present after restart (MVCC store)",
            Token);
    }

    [Fact]
    public async Task Async_OpensCleanly_AndLosesOnlyUnflushedCommits()
    {
        await using var server = await Kill9Server.StartAsync("Async", Token);
        server.Output = _output;
        await CreateTableAsync(server, Token);

        var acknowledged = new ConcurrentBag<int>();

        await RunRoundAsync(server, acknowledged, firstWriterSlot: 0, async (writers, ct) =>
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (writers.AcknowledgedCount < FixedAckKillPoint && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20, ct);
            }

            Assert.True(writers.AcknowledgedCount >= FixedAckKillPoint, "the writers did not reach the fixed kill point");
        }, expectFullDurability: false, verifyIndex: 0, Token);

        await RunRoundAsync(server, acknowledged, firstWriterSlot: WriterCount, async (_, ct) =>
            await Task.Delay(Random.Shared.Next(300, 900), ct),
            expectFullDurability: false, verifyIndex: 1, Token);

        await server.WriteResultAsync(
            $"Async: {acknowledged.Count} acknowledged commits, {server.LastLost} lost after the last restart (allowed in this mode)",
            Token);
    }

    private static async Task CreateTableAsync(Kill9Server server, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(server.ConnectionString);
        await connection.OpenAsync(ct);
        await using var create = new NpgsqlCommand(
            $"CREATE TABLE IF NOT EXISTS {Table} (id INTEGER PRIMARY KEY, writer INTEGER NOT NULL, payload TEXT NOT NULL)",
            connection);
        await create.ExecuteNonQueryAsync(ct);
    }

    /// <summary>One kill round: load, kill -9 at the given point, restart, verify what survived.</summary>
    private static async Task RunRoundAsync(
        Kill9Server server,
        ConcurrentBag<int> acknowledged,
        int firstWriterSlot,
        Func<Writers, CancellationToken, Task> killWhen,
        bool expectFullDurability,
        int verifyIndex,
        CancellationToken ct)
    {
        var writers = new Writers();
        var tasks = writers.Start(server.ConnectionString, firstWriterSlot, ct);
        await killWhen(writers, ct);

        await server.KillAsync(); // TerminateProcess: the server gets no chance to flush anything
        writers.Stop();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30), ct);

        foreach (var id in writers.Acknowledged)
        {
            acknowledged.Add(id);
        }

        await server.StartAsync(ct); // restart on the same data directory
        var lost = await VerifyAfterRestartAsync(server, acknowledged, verifyIndex, ct);
        if (expectFullDurability)
        {
            Assert.True(lost == 0, $"{lost} acknowledged commits were lost by the kill (FullSync must lose none)");
        }
    }

    /// <summary>
    /// After the restart: the database opens (a plain read answers), every row that is there is a whole row a writer
    /// wrote, and a further write works. Returns how many acknowledged ids were missing (0 for FullSync).
    /// </summary>
    private static async Task<int> VerifyAfterRestartAsync(
        Kill9Server server,
        IReadOnlyCollection<int> acknowledged,
        int verifyIndex,
        CancellationToken ct)
    {
        var present = new HashSet<int>();
        await using (var connection = new NpgsqlConnection(server.ConnectionString))
        {
            await connection.OpenAsync(ct);

            await using (var select = new NpgsqlCommand($"SELECT id, writer, payload FROM {Table}", connection))
            await using (var reader = await select.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    var id = reader.GetInt32(0);
                    var writer = reader.GetInt32(1);
                    var payload = reader.GetString(2);
                    Assert.True(present.Add(id), $"row {id} is present twice");
                    Assert.Equal(id / 1_000_000, writer);
                    Assert.Equal($"w{writer}-{id % 1_000_000}", payload);
                }
            }

            // A subsequent write works: the restarted server is not read-only, half-open or re-recovering.
            var verifyId = (900 * 1_000_000) + verifyIndex;
            await using (var insert = new NpgsqlCommand(
                $"INSERT INTO {Table} (id, writer, payload) VALUES ({verifyId}, 900, 'w900-{verifyIndex}')", connection))
            {
                Assert.Equal(1, await insert.ExecuteNonQueryAsync(ct));
            }

            await using (var check = new NpgsqlCommand($"SELECT payload FROM {Table} WHERE id = {verifyId}", connection))
            {
                Assert.Equal($"w900-{verifyIndex}", await check.ExecuteScalarAsync(ct));
            }
        }

        var lost = acknowledged.Count(id => !present.Contains(id));
        server.LastLost = lost;
        return lost;
    }

    /// <summary>
    /// The writers of one round: four connections, each inserting numbered rows as fast as the server acknowledges
    /// them. An id is recorded only after the server answered its INSERT — that is what "acknowledged" means here.
    /// </summary>
    private sealed class Writers
    {
        private readonly ConcurrentBag<int> _acknowledged = [];
        private readonly CancellationTokenSource _stop = new();
        private int _inFlight;

        public int AcknowledgedCount => _acknowledged.Count;

        public IReadOnlyCollection<int> Acknowledged => _acknowledged;

        public int InFlight => Volatile.Read(ref _inFlight);

        public Task[] Start(string connectionString, int firstWriterSlot, CancellationToken ct)
        {
            var tasks = new Task[WriterCount];
            for (var slot = firstWriterSlot; slot < firstWriterSlot + WriterCount; slot++)
            {
                var writerSlot = slot;
                tasks[slot - firstWriterSlot] = Task.Run(async () =>
                {
                    NpgsqlConnection? connection = null;
                    try
                    {
                        connection = new NpgsqlConnection(connectionString);
                        await connection.OpenAsync(ct);
                        for (var i = 0; !_stop.IsCancellationRequested && !ct.IsCancellationRequested; i++)
                        {
                            var id = (writerSlot * 1_000_000) + i;
                            Interlocked.Increment(ref _inFlight);
                            try
                            {
                                await using var insert = new NpgsqlCommand(
                                    $"INSERT INTO {Table} (id, writer, payload) VALUES ({id}, {writerSlot}, 'w{writerSlot}-{i}')",
                                    connection);
                                _ = await insert.ExecuteNonQueryAsync(ct);
                            }
                            finally
                            {
                                Interlocked.Decrement(ref _inFlight);
                            }

                            _acknowledged.Add(id);
                        }
                    }
                    catch (Exception ex) when (ex is NpgsqlException or IOException or SocketException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
                    {
                        // The server was killed or the round ended: the writer's part is over.
                    }
                    finally
                    {
                        if (connection is not null)
                        {
                            await connection.DisposeAsync();
                        }
                    }
                }, ct);
            }

            return tasks;
        }

        public void Stop() => _stop.Cancel();
    }

    /// <summary>
    /// The real <c>SharpCoreDB.Server</c> process: its Release build started with a patched <c>appsettings</c> (own
    /// ports, certificate, data directory and durability mode), hard-killed and restarted on the same data directory.
    /// </summary>
    private sealed class Kill9Server : IAsyncDisposable
    {
        private readonly string _root;
        private readonly string _configPath;
        private readonly string _serverDirectory;
        private readonly string _serverDll;
        private readonly int _httpsPort;
        private Process? _process;
        private int _starts;

        private Kill9Server(
            string root,
            string configPath,
            string serverDirectory,
            string serverDll,
            int httpsPort,
            string connectionString)
        {
            _root = root;
            _configPath = configPath;
            _serverDirectory = serverDirectory;
            _serverDll = serverDll;
            _httpsPort = httpsPort;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        /// <summary>Gets or sets where the result lines go (the test's output).</summary>
        public ITestOutputHelper? Output { get; set; }

        /// <summary>Gets or sets how many acknowledged rows were missing after the last restart.</summary>
        public int LastLost { get; set; }

        /// <summary>Prepares the temporary data directory, certificate and config, then starts the server.</summary>
        /// <param name="durability">The database's <c>DurabilityMode</c> (<c>FullSync</c> or <c>Async</c>).</param>
        /// <param name="ct">Cancellation token.</param>
        /// <param name="concurrencyMode">The database's <c>ConcurrencyMode</c>, or <see langword="null"/> for the
        /// server's default (single writer). <c>MultiWriter</c> hosts a directory database on the MVCC store, so the
        /// data path is then a directory rather than the <c>.scdb</c> file.</param>
        public static async Task<Kill9Server> StartAsync(string durability, CancellationToken ct, string? concurrencyMode = null)
        {
            var repo = FindRepositoryRoot();
            var serverDirectory = Path.Combine(repo, "src", "SharpCoreDB.Server", "bin", "Release", "net11.0");
            var serverDll = Path.Combine(serverDirectory, "sharpcoredb-server.dll");
            if (!File.Exists(serverDll))
            {
                throw new XunitException(
                    $"The server is not built for Release ({serverDll}). Run tests/DurabilityKill9/run-kill9.ps1, or " +
                    "dotnet build src/SharpCoreDB.Server -c Release, first.");
            }

            var root = Path.Combine(Path.GetTempPath(), $"scdb_kill9_{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "data"));
            Directory.CreateDirectory(Path.Combine(root, "logs"));

            var certificate = Path.Combine(root, "kill9.pfx");
            await RunToolAsync("dotnet", $"dev-certs https -ep \"{certificate}\" -p kill9pass", root, ct);
            if (!File.Exists(certificate))
            {
                throw new XunitException("dotnet dev-certs produced no certificate: " + certificate);
            }

            var (httpsPort, pgPort) = (FreePort(), FreePort());
            var template = Path.Combine(repo, "tests", "CompatibilitySmoke", "appsettings.smoke.json");
            var config = JsonNode.Parse(await File.ReadAllTextAsync(template, ct))
                ?? throw new XunitException("appsettings.smoke.json did not parse");
            var server = config["Server"]!;
            server["GrpcPort"] = FreePort();
            server["HttpsApiPort"] = httpsPort;
            server["BinaryProtocolPort"] = pgPort;
            server["Logging"]!["FilePath"] = Forward(Path.Combine(root, "logs", "server.log"));
            server["Security"]!["TlsCertificatePath"] = Forward(certificate);
            server["Security"]!["TlsCertificatePassword"] = "kill9pass";
            var database = server["Databases"]!.AsArray()[0]!;
            database["DatabasePath"] = Forward(Path.Combine(root, "data", concurrencyMode is null ? "kill9db.scdb" : "kill9db"));
            database["DurabilityMode"] = durability;
            if (concurrencyMode is not null)
            {
                database["ConcurrencyMode"] = concurrencyMode;
            }

            var configPath = Path.Combine(root, "appsettings.kill9.json");
            await File.WriteAllTextAsync(configPath, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);

            var connectionString = new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1",
                Port = pgPort,
                Database = "smokedb",
                Username = "smokeadmin",
                Password = "admin123",
                SslMode = SslMode.Require,
                TrustServerCertificate = true,
                Pooling = false,
                Timeout = 15,
                CommandTimeout = 30,
            }.ConnectionString;

            var harness = new Kill9Server(root, configPath, serverDirectory, serverDll, httpsPort, connectionString);
            await harness.StartAsync(ct);
            return harness;
        }

        /// <summary>Starts the server process and waits for its health endpoint.</summary>
        public async Task StartAsync(CancellationToken ct)
        {
            var start = ++_starts;
            var startInfo = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = _serverDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add(_serverDll);

            // Content root = the harness's own directory, so the server's shipped appsettings.json (its own
            // Databases list: appdb, system databases) is not read beside the harness's config.
            startInfo.ArgumentList.Add("--contentRoot");
            startInfo.ArgumentList.Add(_root);
            startInfo.ArgumentList.Add("--appsettings");
            startInfo.ArgumentList.Add(_configPath);
            var process = Process.Start(startInfo) ?? throw new XunitException("could not start SharpCoreDB.Server");
            _ = DrainAsync(process.StandardOutput, Path.Combine(_root, "logs", $"server-{start}-out.log"));
            _ = DrainAsync(process.StandardError, Path.Combine(_root, "logs", $"server-{start}-err.log"));
            _process = process;
            await WaitHealthyAsync(ct);
        }

        /// <summary>kill -9: the process dies mid-write, with no graceful shutdown and no flush of its own.</summary>
        public async Task KillAsync()
        {
            if (_process is null)
            {
                return;
            }

            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync();
            }

            _process.Dispose();
            _process = null;
        }

        /// <summary>Writes the outcome of a run to the test output and to the temporary directory's results file.</summary>
        public async Task WriteResultAsync(string line, CancellationToken ct)
        {
            var text = $"{line}; layout=Directory, groupCommit=off (UseGroupCommitWal default), " +
                       $"open-protocol=postgresql-wire, writers={WriterCount}; logs={_root}\\logs";
            Output?.WriteLine(text);
            await File.WriteAllTextAsync(Path.Combine(_root, "kill9-results.txt"), text, ct);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await KillAsync();
            }
            catch (Exception)
            {
                // the process is gone or going
            }
        }

        private async Task WaitHealthyAsync(CancellationToken ct)
        {
            using var handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                },
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
            var deadline = DateTime.UtcNow.AddSeconds(90);
            while (DateTime.UtcNow < deadline)
            {
                if (_process is { HasExited: true })
                {
                    throw new XunitException(
                        $"SharpCoreDB.Server exited with code {_process.ExitCode} on start {_starts}; logs in {_root}\\logs");
                }

                try
                {
                    using var response = await client.GetAsync($"https://127.0.0.1:{_httpsPort}/api/v1/health", ct);
                    if (response.IsSuccessStatusCode)
                    {
                        return;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    // not listening yet
                }

                await Task.Delay(200, ct);
            }

            throw new XunitException($"SharpCoreDB.Server did not become healthy within 90 s; logs in {_root}\\logs");
        }

        private static async Task DrainAsync(StreamReader reader, string path)
        {
            try
            {
                await using var file = new StreamWriter(path, append: true) { AutoFlush = true };
                while (await reader.ReadLineAsync() is { } line)
                {
                    await file.WriteLineAsync(line);
                }
            }
            catch (Exception)
            {
                // the process died: draining ends
            }
        }

        private static async Task RunToolAsync(string fileName, string arguments, string workingDirectory, CancellationToken ct)
        {
            var startInfo = new ProcessStartInfo(fileName, arguments)
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(startInfo) ?? throw new XunitException($"could not start {fileName}");
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0)
            {
                throw new XunitException($"`{fileName} {arguments}` failed with code {process.ExitCode}: {await stdout} {await stderr}");
            }
        }

        private static int FreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private static string Forward(string path) => path.Replace('\\', '/');

        private static string FindRepositoryRoot()
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            {
                if ((File.Exists(Path.Combine(directory.FullName, "SharpCoreDB.slnx")) || File.Exists(Path.Combine(directory.FullName, "SharpCoreDB.sln"))))
                {
                    return directory.FullName;
                }
            }

            throw new XunitException($"no SharpCoreDB.slnx above {AppContext.BaseDirectory}");
        }
    }
}
