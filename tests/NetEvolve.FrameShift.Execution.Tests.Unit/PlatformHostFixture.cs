namespace NetEvolve.FrameShift.Execution.Tests.Unit;

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NetEvolve.FrameShift.Execution;
using NetEvolve.FrameShift.Mutations;

/// <summary>
/// A test project on the real Microsoft.Testing.Platform, compiled on the fly: every public instance method of
/// <c>Fixture.Suite</c> is a test, run on a new instance, so that its constructor is a fixture. Every started
/// test is appended to a log, and every started host is counted. A
/// <c>public static object[] RowsOf(string)</c> of the suite turns a method it returns values for into one data
/// row per value. An obsolete test is skipped.
/// </summary>
internal sealed class PlatformHostFixture : IDisposable
{
    private const string ProductionFileName = "Fixture.dll";
    private const string HostFileName = "Host.dll";
    private const string PlatformFileName = "Microsoft.Testing.Platform.dll";
    private const string LogFileName = "tests.log.";
    private const string HostLogFileName = "hosts.log.";
    private const string SourceFileName = "Subject.cs";

    // Ids carry the path of the assembly, as those of xUnit do, so that they differ between two copies.
    private const string Framework = """
        using System;
        using System.IO;
        using System.Linq;
        using System.Reflection;
        using System.Threading.Tasks;
        using Microsoft.Testing.Platform.Builder;
        using Microsoft.Testing.Platform.Capabilities;
        using Microsoft.Testing.Platform.Capabilities.TestFramework;
        using Microsoft.Testing.Platform.Extensions.Messages;
        using Microsoft.Testing.Platform.Extensions.TestFramework;
        using Microsoft.Testing.Platform.Requests;

        File.AppendAllText(__HOSTS__ + Environment.ProcessId, "x");

        var builder = await TestApplication.CreateBuilderAsync(args);
        builder.RegisterTestFramework(_ => new Capabilities(), (_, _) => new Framework());
        using var app = await builder.BuildAsync();
        return await app.RunAsync();

        sealed class Capabilities : ITestFrameworkCapabilities
        {
            System.Collections.Generic.IReadOnlyCollection<ITestFrameworkCapability>
                ICapabilities<ITestFrameworkCapability>.Capabilities => Array.Empty<ITestFrameworkCapability>();
        }

        sealed class Framework : ITestFramework, IDataProducer
        {
            public string Uid => "fixture";
            public string Version => "1.0.0";
            public string DisplayName => "fixture";
            public string Description => "fixture";
            public Type[] DataTypesProduced => new[] { typeof(TestNodeUpdateMessage) };
            public Task<bool> IsEnabledAsync() => Task.FromResult(true);
            public Task<CreateTestSessionResult> CreateTestSessionAsync(CreateTestSessionContext context) =>
                Task.FromResult(new CreateTestSessionResult { IsSuccess = true });
            public Task<CloseTestSessionResult> CloseTestSessionAsync(CloseTestSessionContext context) =>
                Task.FromResult(new CloseTestSessionResult { IsSuccess = true });

            public async Task ExecuteRequestAsync(ExecuteRequestContext context)
            {
                var request = (TestExecutionRequest)context.Request;
                var wanted = (request.Filter as TestNodeUidListFilter)?.TestNodeUids.Select(uid => uid.Value).ToArray();
                var tests = typeof(Fixture.Suite).GetMethods(
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);

                var rowsOf = typeof(Fixture.Suite).GetMethod("RowsOf", BindingFlags.Public | BindingFlags.Static);

                foreach (var (test, row, index) in tests.SelectMany(test =>
                    rowsOf?.Invoke(null, new object[] { test.Name }) is object[] rows
                        ? rows.Select((row, index) => (test, (object)row, index))
                        : new[] { (test, (object)null, -1) }))
                {
                    var name = row == null ? test.Name : test.Name + "(" + row + ")";
                    var uid = AppContext.BaseDirectory + test.Name + (row == null ? "" : "#" + index);

                    if (wanted != null && !wanted.Contains(uid))
                    {
                        continue;
                    }

                    var start = DateTimeOffset.UtcNow;
                    var state = request is RunTestExecutionRequest
                        ? await Run(test, row)
                        : DiscoveredTestNodeStateProperty.CachedInstance;
                    var end = DateTimeOffset.UtcNow;
                    var node = new TestNode
                    {
                        Uid = uid,
                        DisplayName = name,
                        Properties = new PropertyBag(
                            state,
                            new TimingProperty(new TimingInfo(start, end, end - start)),
                            new TestMethodIdentifierProperty(
                                "Host", "Fixture", "Suite", test.Name, 0,
                                test.GetParameters().Select(p => p.ParameterType.FullName).ToArray(),
                                "System.Void")),
                    };
                    await context.MessageBus.PublishAsync(
                        this, new TestNodeUpdateMessage(request.Session.SessionUid, node));
                }

                context.Complete();
            }

            private static async Task<IProperty> Run(MethodInfo test, object row)
            {
                if (test.IsDefined(typeof(ObsoleteAttribute)))
                {
                    return SkippedTestNodeStateProperty.CachedInstance;
                }

                File.AppendAllText(__LOG__ + Environment.ProcessId, test.Name + (row == null ? "" : ":" + row) + "\n");

                try
                {
                    var arguments = row == null
                        ? test.GetParameters().Select(p => p.DefaultValue).ToArray()
                        : new[] { row };
                    var result = test.Invoke(Activator.CreateInstance(typeof(Fixture.Suite)), arguments);
                    if (result is Task task) await task;
                    return PassedTestNodeStateProperty.CachedInstance;
                }
                catch (Exception exception)
                {
                    return new FailedTestNodeStateProperty(exception);
                }
            }
        }
        """;

    private readonly DirectoryInfo _directory;

    private PlatformHostFixture(
        DirectoryInfo directory,
        CSharpCompilation compilation,
        ImmutableArray<(Mutation Mutation, SyntaxTree Tree)> mutations
    )
    {
        _directory = directory;
        Compilation = compilation;
        Mutations = mutations;
    }

    public CSharpCompilation Compilation { get; }

    public ImmutableArray<(Mutation Mutation, SyntaxTree Tree)> Mutations { get; }

    /// <summary>
    /// Builds <paramref name="production" /> and a test host running <paramref name="suite" /> against it.
    /// </summary>
    public static async Task<PlatformHostFixture> CreateAsync(string production, string suite)
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-platform-");
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        var tree = CSharpSyntaxTree.ParseText(production, parseOptions, "Subject.cs");
        var compilation = CSharpCompilation.Create(
            "Fixture",
            [tree],
            RuntimeReferences.Default,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var assembly = MutantAssemblyBuilder.TryEmit(compilation).AssemblyBytes!;
        await WriteOutputAsync(directory.FullName, assembly, suite).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, SourceFileName), production)
            .ConfigureAwait(false);

        var root = await tree.GetRootAsync().ConfigureAwait(false);
        var mutations = MutantGenerator
            .CreateMutations(root, compilation.GetSemanticModel(tree), CancellationToken.None)
            .Select(mutation => (Mutation: mutation, Tree: (SyntaxTree)tree))
            .ToImmutableArray();

        return new PlatformHostFixture(directory, compilation, mutations);
    }

    public ExecutionCliOptions ParseOptions(params string[] extraArgs) =>
        ExecutionCliOptions.TryParse(
            [
                "--test-output",
                _directory.FullName,
                "--production-dll",
                ProductionFileName,
                "--test-dll",
                HostFileName,
                "--source",
                Path.Combine(_directory.FullName, SourceFileName),
                .. extraArgs.Contains("--timeout-seconds", StringComparer.Ordinal)
                    ? extraArgs
                    : ["--timeout-seconds", "120", .. extraArgs],
            ],
            out var options,
            out var error
        )
            // The fixtures are too small for recording to pay, which most tests are about.
            ? Recording(options)
            : throw new InvalidOperationException($"Fixture options failed to parse: {error}");

    private static ExecutionCliOptions Recording(ExecutionCliOptions options)
    {
        options.SkipUnprofitableRecording = false;

        return options;
    }

    /// <summary>
    /// Returns the tests started since the last call, host by host in the order they wrote, each in the order it
    /// started them.
    /// </summary>
    public string[] TakeStartedTests()
    {
        var logs = _directory.GetFiles(LogFileName + "*").OrderBy(log => log.LastWriteTimeUtc).ToList();
        string[] tests = [.. logs.SelectMany(log => File.ReadAllLines(log.FullName))];
        logs.ForEach(log => log.Delete());

        return tests;
    }

    /// <summary>
    /// Returns how many test host processes were started so far.
    /// </summary>
    public long CountHosts() => _directory.GetFiles(HostLogFileName + "*").Sum(log => log.Length);

    /// <inheritdoc />
    public void Dispose() => _directory.Delete(recursive: true);

    private static async Task WriteOutputAsync(string directory, byte[] production, string suite)
    {
        var log = SymbolDisplay.FormatLiteral(Path.Combine(directory, LogFileName), quote: true);
        var hosts = SymbolDisplay.FormatLiteral(Path.Combine(directory, HostLogFileName), quote: true);
        var platform = Path.Combine(AppContext.BaseDirectory, PlatformFileName);
        var host = CSharpCompilation.Create(
            "Host",
            [
                CSharpSyntaxTree.ParseText(
                    Framework
                        .Replace("__LOG__", log, StringComparison.Ordinal)
                        .Replace("__HOSTS__", hosts, StringComparison.Ordinal)
                ),
                CSharpSyntaxTree.ParseText(suite),
            ],
            RuntimeReferences.Default.AddRange(
                MetadataReference.CreateFromImage(production),
                MetadataReference.CreateFromFile(platform)
            ),
            new CSharpCompilationOptions(OutputKind.ConsoleApplication)
        );
        var emitted = MutantAssemblyBuilder.TryEmit(host);

        await File.WriteAllBytesAsync(Path.Combine(directory, ProductionFileName), production).ConfigureAwait(false);
        await File.WriteAllBytesAsync(
                Path.Combine(directory, HostFileName),
                emitted.AssemblyBytes
                    ?? throw new InvalidOperationException(string.Join('\n', emitted.Diagnostics.Select(d => d)))
            )
            .ConfigureAwait(false);
        File.Copy(platform, Path.Combine(directory, PlatformFileName));
        File.Copy(
            Path.ChangeExtension(typeof(PlatformHostFixture).Assembly.Location, ".runtimeconfig.json"),
            Path.Combine(directory, "Host.runtimeconfig.json")
        );
    }
}
