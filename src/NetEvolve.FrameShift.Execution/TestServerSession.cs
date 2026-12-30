namespace NetEvolve.FrameShift.Execution;

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

/// <summary>
/// One test host running in the server mode of Microsoft.Testing.Platform: it connects back over the loopback
/// interface and runs the requested tests, speaking JSON-RPC with <c>Content-Length</c> framing.
/// </summary>
/// <remarks>
/// Every method throws <see cref="IOException" /> when the host is lost or does not follow the protocol, so that
/// a caller can repeat the run another way. Disposing kills the host.
/// </remarks>
internal sealed class TestServerSession : IDisposable
{
    private readonly Process _process;
    private readonly TcpClient _client;
    private readonly BufferedStream _input;
    private int _requestId;

    private TestServerSession(Process process, TcpClient client)
    {
        _process = process;
        _client = client;
        _input = new BufferedStream(client.GetStream());
    }

    /// <summary>
    /// Starts the test host and waits until it has connected and is initialized.
    /// </summary>
    /// <param name="assemblyPath">The path of the test assembly.</param>
    /// <param name="arguments">Arguments appended unchanged.</param>
    /// <param name="environment">Environment variables set for the host.</param>
    /// <param name="cancellationToken">A token observed while waiting for the host.</param>
    public static async Task<TestServerSession> StartAsync(
        string assemblyPath,
        ImmutableArray<string> arguments,
        IReadOnlyDictionary<string, string> environment,
        CancellationToken cancellationToken
    )
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
        var startInfo = ProcessTestHostRunner.CreateStartInfo(
            assemblyPath,
            [.. arguments.IsDefault ? [] : arguments, "--server", "--client-port", port],
            activeMutant: null
        );

        foreach (var (name, value) in environment)
        {
            startInfo.Environment[name] = value;
        }

        var process = Process.Start(startInfo)!;
        // The host's output is of no use here, but an unread pipe would block it.
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        TcpClient client;

        try
        {
            client = await AcceptAsync(listener, process, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Kill(process);
            throw;
        }

        var session = new TestServerSession(process, client);

        try
        {
            await session.InitializeAsync(cancellationToken).ConfigureAwait(false);
            var initialized = session;
            session = null;

            return initialized;
        }
        finally
        {
            session?.Dispose();
        }
    }

    private async Task InitializeAsync(CancellationToken cancellationToken) =>
        _ = await RequestAsync(
                "initialize",
                new
                {
                    processId = Environment.ProcessId,
                    clientInfo = new { name = "frameshift", version = "1.0" },
                    capabilities = new { testing = new { debuggerProvider = false } },
                },
                cancellationToken
            )
            .ConfigureAwait(false);

    /// <summary>
    /// Returns every test of the host.
    /// </summary>
    public async Task<ILookup<TestIdentity, TestServerNode>> DiscoverTestsAsync(CancellationToken cancellationToken)
    {
        var nodes = await RequestAsync("testing/discoverTests", new { runId = Guid.NewGuid() }, cancellationToken)
            .ConfigureAwait(false);

        return nodes.DistinctBy(node => node.Uid, StringComparer.Ordinal).ToLookup(node => node.Identity);
    }

    /// <summary>
    /// Runs tests of one identity, as discovered by this host. Returns their results, or
    /// <see langword="null" /> when they say nothing: a test has no result, or passed and failed, such as a
    /// retried one.
    /// </summary>
    public async Task<ImmutableArray<TestServerNode>?> RunTestsAsync(
        IEnumerable<TestServerNode> tests,
        CancellationToken cancellationToken
    )
    {
        var requested = tests.ToList();

        // An empty list might run every test.
        if (requested.Count == 0)
        {
            return null;
        }

        var nodes = await RequestAsync(
                "testing/runTests",
                new { runId = Guid.NewGuid(), tests = requested.Select(test => test.Node) },
                cancellationToken
            )
            .ConfigureAwait(false);
        var results = nodes.Where(node => node.IsResult).ToImmutableArray();
        var outcomes = results.ToLookup(result => result.Uid, result => result.Failed, StringComparer.Ordinal);
        var conclusive =
            requested.TrueForAll(test => outcomes.Contains(test.Uid))
            && outcomes.All(outcome => outcome.Distinct().Count() == 1);

        return conclusive ? results : null;
    }

    /// <summary>
    /// Asks the host to exit and returns whether it then did so with exit code <c>0</c>.
    /// </summary>
    public async Task<bool> ExitAsync(CancellationToken cancellationToken)
    {
        await SendAsync(
                new
                {
                    jsonrpc = "2.0",
                    method = "exit",
                    @params = new { },
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        await _process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

        return _process.ExitCode == 0;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _input.Dispose();
        _client.Dispose();
        Kill(_process);
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            // The workspace must not stay locked.
            process.WaitForExit();
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }

        process.Dispose();
    }

    private static async Task<TcpClient> AcceptAsync(
        TcpListener listener,
        Process process,
        CancellationToken cancellationToken
    )
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var accept = listener.AcceptTcpClientAsync(stop.Token).AsTask();
        var exit = process.WaitForExitAsync(stop.Token);
        var first = await Task.WhenAny(accept, exit).ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (first != accept)
        {
            throw new IOException("the test host exited without connecting.");
        }

        var client = await accept.ConfigureAwait(false);
        client.NoDelay = true;

        return client;
    }

    private async Task<ImmutableArray<TestServerNode>> RequestAsync(
        string method,
        object parameters,
        CancellationToken cancellationToken
    )
    {
        var id = ++_requestId;
        var results = ImmutableArray.CreateBuilder<TestServerNode>();
        await SendAsync(
                new
                {
                    jsonrpc = "2.0",
                    id,
                    method,
                    @params = parameters,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        while (true)
        {
            var message = await ReceiveAsync(cancellationToken).ConfigureAwait(false);
            var hasId = message.TryGetProperty("id", out var messageId);

            if (message.TryGetProperty("method", out var called))
            {
                if (string.Equals(called.GetString(), "testing/testUpdates/tests", StringComparison.Ordinal))
                {
                    Collect(message, results);
                }
                else if (hasId)
                {
                    await SendAsync(
                            new
                            {
                                jsonrpc = "2.0",
                                id = messageId,
                                result = (object?)null,
                            },
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }
            }
            else if (hasId && messageId.ValueKind == JsonValueKind.Number && messageId.GetInt32() == id)
            {
                return message.TryGetProperty("error", out var error)
                    ? throw new IOException($"the test host rejected '{method}': {error}")
                    : results.ToImmutable();
            }
        }
    }

    private static void Collect(JsonElement message, ImmutableArray<TestServerNode>.Builder results)
    {
        if (
            !message.GetProperty("params").TryGetProperty("changes", out var changes)
            || changes.ValueKind != JsonValueKind.Array
        )
        {
            return;
        }

        foreach (var change in changes.EnumerateArray())
        {
            if (TestServerNode.TryCreate(change.GetProperty("node"), out var result))
            {
                results.Add(result);
            }
        }
    }

    private async Task SendAsync(object message, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message);
        var header = Encoding.ASCII.GetBytes(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Content-Length: {body.Length}\r\nContent-Type: application/testingplatform\r\n\r\n"
            )
        );
        byte[] frame = [.. header, .. body];
        await _client.GetStream().WriteAsync(frame, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonElement> ReceiveAsync(CancellationToken cancellationToken)
    {
        var length = 0;

        while (await ReadLineAsync(cancellationToken).ConfigureAwait(false) is { Length: > 0 } line)
        {
            const string prefix = "Content-Length:";

            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                length = int.Parse(line.AsSpan(prefix.Length), CultureInfo.InvariantCulture);
            }
        }

        var body = new byte[length];
        await _input.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);

        try
        {
            using var document = JsonDocument.Parse(body);

            return document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw new IOException("the test host sent a message that is not JSON.", exception);
        }
    }

    private async Task<string> ReadLineAsync(CancellationToken cancellationToken)
    {
        var line = new StringBuilder();
        var next = new byte[1];

        while (true)
        {
            await _input.ReadExactlyAsync(next, cancellationToken).ConfigureAwait(false);

            if (next[0] == '\n')
            {
                return line.ToString().TrimEnd('\r');
            }

            _ = line.Append((char)next[0]);
        }
    }
}
