namespace NetEvolve.FrameShift.Execution;

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NetEvolve.FrameShift.Mutations;

/// <summary>
/// Compiles all mutants into one assembly (mutant schemata): every mutated node is rewritten into a switch
/// between its mutants and the original, and the environment variable
/// <see cref="EnvironmentVariableName" /> selects at most one of them when the assembly is loaded. Without
/// that variable the id written into the image by <see cref="Activate" /> applies.
/// </summary>
internal static class MutantSchemataBuilder
{
    /// <summary>
    /// The environment variable carrying the id of the active mutant. It is read once per process.
    /// </summary>
    public const string EnvironmentVariableName = "FRAMESHIFT_ACTIVE_MUTANT";

    /// <summary>
    /// The environment variable that replaces the record directory compiled into the assembly.
    /// </summary>
    public const string RecordDirectoryVariableName = "FRAMESHIFT_RECORD_DIRECTORY";

    /// <summary>
    /// The environment variable naming the type of the only test of a recording run, see
    /// <see cref="TestMethodVariableName" />.
    /// </summary>
    public const string TestTypeVariableName = "FRAMESHIFT_TEST_TYPE";

    /// <summary>
    /// The environment variable naming the method of the only test of a recording run. While it is set, a mutant
    /// reached in a type initializer, without that method on the stack, through a task, another async method or an
    /// inline callback, or more often than its hits are checked is also recorded as reached outside the test.
    /// </summary>
    public const string TestMethodVariableName = "FRAMESHIFT_TEST_METHOD";

    // Stands in the image for the id of the mutant that is active without the variable, see Activate.
    private const string ActiveMarker = "FrameShiftActiveMutant:";
    private const string NoActiveMutant = "0000000000";

    private const string IdsAnnotation = "FrameShiftSchemataIds";
    private const string SwitchClass = "global::NetEvolve.FrameShift.Schemata.Switch";
    private const string SwitchCall = $"{SwitchClass}.IsActive";

    // __RECORD_DIRECTORY__ is the record directory as a literal, or null. It is compiled in rather than passed by
    // a variable, so that a child process with a cleared environment records as well.
    private const string SwitchSource = $$"""
        namespace NetEvolve.FrameShift.Schemata
        {
            internal static class Switch
            {
                private static readonly int Active = Read();
                private static readonly string Record = FindRecord(
                    global::System.Environment.GetEnvironmentVariable("{{RecordDirectoryVariableName}}")
                    ?? __RECORD_DIRECTORY__);
                private static readonly string TestType =
                    global::System.Environment.GetEnvironmentVariable("{{TestTypeVariableName}}");
                private static readonly string TestMethod =
                    global::System.Environment.GetEnvironmentVariable("{{TestMethodVariableName}}");
                // The hits of a mutant inside the test, and MaxChecked once it is recorded as reached outside.
                private static readonly global::System.Collections.Generic.Dictionary<int, int> Checked =
                    new global::System.Collections.Generic.Dictionary<int, int>();
                // ponytail: a stack walk on every hit of a hot loop is too slow, so a mutant hit more often runs
                // the full suite; tune if measured.
                private const int MaxChecked = 1000;
                private static readonly global::System.Collections.Generic.HashSet<int> Recorded =
                    new global::System.Collections.Generic.HashSet<int>();
                private static readonly string RecordFile = Record == null
                    ? null
                    : global::System.IO.Path.Combine(
                        Record,
                        global::System.Environment.ProcessId + "-" + global::System.Guid.NewGuid().ToString("N"));

                internal static bool Recording
                {
                    get { return Record != null; }
                }

                // A negative record says that the value of the mutant differed. Written first, so that a process
                // killed in between leaves no mutant behind as reached but unchanged.
                internal static bool IsActive(int id, bool differs)
                {
                    if (differs)
                    {
                        Write(-id);
                    }

                    return IsActive(id);
                }

                internal static bool IsActive(int id)
                {
                    if (Record != null)
                    {
                        Write(id);
                    }

                    return Active == id;
                }

                private static string FindRecord(string directory)
                {
                    return global::System.IO.Directory.Exists(directory) ? directory : null;
                }

                // Written at once, not at process exit: a killed process must not lose what it reached.
                private static void Write(int id)
                {
                    lock (Recorded)
                    {
                        if (!Recorded.Contains(id))
                        {
                            Append(".ids", id);
                            Recorded.Add(id);
                        }

                        // Every hit, as a later one may be outside the test although the first was not.
                        int hits;
                        Checked.TryGetValue(id, out hits);

                        if (TestMethod == null || hits > MaxChecked)
                        {
                            return;
                        }

                        if (hits == MaxChecked || !InTest())
                        {
                            Append(".outside", id);
                            hits = MaxChecked;
                        }

                        Checked[id] = hits + 1;
                    }
                }

                private static void Append(string extension, int id)
                {
                    try
                    {
                        global::System.IO.File.AppendAllText(
                            RecordFile + extension,
                            id.ToString(global::System.Globalization.CultureInfo.InvariantCulture) + "\n");
                    }
                    catch (global::System.Exception)
                    {
                        global::System.IO.File.Delete(global::System.IO.Path.Combine(Record, "__SENTINEL__"));
                    }
                }

                // False whenever it cannot be told, so that the mutant runs the whole suite.
                private static bool InTest()
                {
                    var found = false;

                    foreach (var frame in new global::System.Diagnostics.StackTrace(false).GetFrames())
                    {
                        var method = frame.GetMethod();

                        if (method == null || method.DeclaringType == null)
                        {
                            continue;
                        }

                        if (method.Name == ".cctor")
                        {
                            return false;
                        }

                        var type = method.DeclaringType;

                        // An async test continues in the MoveNext of a type nested in the test class.
                        if (method.Name == "MoveNext"
                            && type.Name.StartsWith("<" + TestMethod + ">", global::System.StringComparison.Ordinal))
                        {
                            found = found || IsTestType(type.DeclaringType);
                        }
                        else if (method.Name == TestMethod)
                        {
                            found = found || IsTestType(type);
                        }

                        // Between the mutant and the test. Whether such work runs here or without the test on the
                        // stack depends on timing: an await may not yield, a waiting thread may run a task itself,
                        // a token may already be cancelled when a callback is registered.
                        if (!found && RunsAsWork(type))
                        {
                            return false;
                        }
                    }

                    return found;
                }

                private static bool RunsAsWork(global::System.Type type)
                {
                    return typeof(global::System.Threading.Tasks.Task).IsAssignableFrom(type)
                        || typeof(global::System.Runtime.CompilerServices.IAsyncStateMachine).IsAssignableFrom(type)
                        || typeof(global::System.Threading.SynchronizationContext).IsAssignableFrom(type)
                        || IsCancellation(type);
                }

                // Also its nested types: the callback of Register(Action) is run by a lambda of the token.
                private static bool IsCancellation(global::System.Type type)
                {
                    return type != null
                        && (type == typeof(global::System.Threading.CancellationToken)
                            || type == typeof(global::System.Threading.CancellationTokenSource)
                            || IsCancellation(type.DeclaringType));
                }

                private static bool IsTestType(global::System.Type type)
                {
                    return type != null && type.FullName != null && type.FullName.Replace('+', '.') == TestType;
                }

                // The literal carries the mutant into a process that did not inherit the variable.
                private static int Read()
                {
                    int id;
                    var value = global::System.Environment.GetEnvironmentVariable("{{EnvironmentVariableName}}");
                    return int.TryParse(value, out id)
                        ? id
                        : int.Parse(
                            "{{ActiveMarker}}{{NoActiveMutant}}".Substring(__MARKER_LENGTH__),
                            global::System.Globalization.CultureInfo.InvariantCulture);
                }
            }
        }
        """;

    /// <summary>
    /// Builds the schemata assembly of <paramref name="mutations" />.
    /// </summary>
    /// <param name="compilation">The unmutated compilation.</param>
    /// <param name="mutations">The candidate mutations together with the tree each belongs to.</param>
    /// <param name="recordDirectory">
    /// The directory of an <see cref="ExecutionRecording" />. While it exists, the assembly records every
    /// mutant it reaches into it.
    /// </param>
    /// <param name="cancellationToken">A token observed while binding and emitting.</param>
    /// <returns>The assembly, and every mutation either as included or as excluded.</returns>
    public static MutantSchemataResult Build(
        CSharpCompilation compilation,
        IEnumerable<(Mutation Mutation, SyntaxTree Tree)> mutations,
        string? recordDirectory = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(compilation);
        ArgumentNullException.ThrowIfNull(mutations);

        var candidates = new List<SchemataCandidate>();
        var excluded = ImmutableArray.CreateBuilder<SchemataMutant>();
        var id = 0;

        foreach (var (mutation, tree) in mutations)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var mutant = new SchemataMutant(++id, mutation, tree);
            var candidate = SchemataEligibility.TryCreate(compilation, mutant, cancellationToken);

            if (candidate is null)
            {
                excluded.Add(mutant with { Id = 0 });
            }
            else
            {
                candidates.Add(candidate);
            }
        }

        var switchSource = SwitchSource
            .Replace(
                "__MARKER_LENGTH__",
                ActiveMarker.Length.ToString(CultureInfo.InvariantCulture),
                StringComparison.Ordinal
            )
            .Replace("__SENTINEL__", ExecutionRecording.SentinelFileName, StringComparison.Ordinal)
            .Replace(
                "__RECORD_DIRECTORY__",
                recordDirectory is null ? "null" : SymbolDisplay.FormatLiteral(recordDirectory, quote: true),
                StringComparison.Ordinal
            );
        var assemblyBytes = EmitWithRetry(compilation, switchSource, candidates, excluded, cancellationToken);

        return new MutantSchemataResult(
            assemblyBytes,
            [.. candidates.Select(candidate => candidate.Mutant)],
            excluded.ToImmutable()
        );
    }

    /// <summary>
    /// Returns a copy of a schemata assembly in which <paramref name="id" /> is active in every process that
    /// loads it, whatever its environment, like in a build of that mutant alone.
    /// </summary>
    /// <param name="assemblyBytes">An image built by <see cref="Build" />.</param>
    /// <param name="id">The id of the mutant.</param>
    public static byte[] Activate(byte[] assemblyBytes, int id)
    {
        ArgumentNullException.ThrowIfNull(assemblyBytes);

        // String literals are stored as UTF-16, and digits of the same width change nothing else.
        var marker = Encoding.Unicode.GetBytes(ActiveMarker + NoActiveMutant);
        var start = assemblyBytes.AsSpan().IndexOf(marker);

        if (start < 0)
        {
            throw new InvalidOperationException("The assembly has no place for the active mutant.");
        }

        var result = (byte[])assemblyBytes.Clone();
        _ = Encoding.Unicode.GetBytes(
            id.ToString("D10", CultureInfo.InvariantCulture),
            result.AsSpan(start + (ActiveMarker.Length * sizeof(char)))
        );

        return result;
    }

    /// <summary>
    /// Emits the candidates, moving those at error positions to <paramref name="excluded" /> until the emit
    /// succeeds. Every round removes at least one candidate or ends the loop, so it terminates.
    /// </summary>
    private static byte[]? EmitWithRetry(
        CSharpCompilation compilation,
        string switchSource,
        List<SchemataCandidate> candidates,
        ImmutableArray<SchemataMutant>.Builder excluded,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            var schemata = Rewrite(compilation, switchSource, candidates, cancellationToken);
            var emitResult = MutantAssemblyBuilder.TryEmit(schemata, cancellationToken);

            if (emitResult.Success)
            {
                return emitResult.AssemblyBytes;
            }

            var failed = FindFailed(emitResult.Diagnostics, candidates);

            foreach (var candidate in candidates.Where(candidate => failed.Contains(candidate.Mutant.Id)))
            {
                excluded.Add(candidate.Mutant with { Id = 0 });
            }

            if (candidates.RemoveAll(candidate => failed.Contains(candidate.Mutant.Id)) == 0)
            {
                return null;
            }
        }
    }

    private static HashSet<int> FindFailed(ImmutableArray<Diagnostic> diagnostics, List<SchemataCandidate> candidates)
    {
        var failed = new HashSet<int>();

        foreach (var diagnostic in diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
        {
            var tree = diagnostic.Location.SourceTree;
            var annotated = tree
                ?.GetRoot()
                .FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true)
                .AncestorsAndSelf()
                .FirstOrDefault(node => node.HasAnnotations(IdsAnnotation));

            if (annotated is not null)
            {
                failed.UnionWith(
                    annotated
                        .GetAnnotations(IdsAnnotation)
                        .SelectMany(annotation => annotation.Data!.Split(','))
                        .Select(data => int.Parse(data, CultureInfo.InvariantCulture))
                );

                continue;
            }

            // Not attributable: give up the whole file, or everything when the error is in no mutated file.
            var inFile = candidates
                .Where(candidate =>
                    string.Equals(candidate.Mutant.Tree.FilePath, tree?.FilePath, StringComparison.Ordinal)
                )
                .Select(candidate => candidate.Mutant.Id)
                .ToList();

            failed.UnionWith(inFile.Count > 0 ? inFile : candidates.Select(candidate => candidate.Mutant.Id));
        }

        return failed;
    }

    private static CSharpCompilation Rewrite(
        CSharpCompilation compilation,
        string switchSource,
        List<SchemataCandidate> candidates,
        CancellationToken cancellationToken
    )
    {
        var result = compilation;

        foreach (var group in candidates.GroupBy(candidate => candidate.Mutant.Tree))
        {
            var targets = group.ToLookup(candidate => candidate.Target);
            var root = group.Key.GetRoot(cancellationToken);
            var rewritten = root.ReplaceNodes(targets.Select(target => target.Key), (original, current) =>
                Switch(current, [.. targets[original]])
            );

            result = result.ReplaceSyntaxTree(group.Key, group.Key.WithRootAndOptions(rewritten, group.Key.Options));
        }

        var options = (CSharpParseOptions?)compilation.SyntaxTrees.FirstOrDefault()?.Options;

        return result.AddSyntaxTrees(
            CSharpSyntaxTree.ParseText(
                switchSource,
                options,
                "FrameShiftSwitch.g.cs",
                cancellationToken: cancellationToken
            )
        );
    }

    /// <summary>
    /// Puts the switch around <paramref name="original" />, which already carries the switches of its
    /// descendants. Each mutant copy is annotated with its id and the whole switch with all of them, so that an
    /// error can be traced back.
    /// </summary>
    private static SyntaxNode Switch(SyntaxNode original, SchemataCandidate[] candidates)
    {
        var inner = original.WithoutTrivia();
        SyntaxNode switched = inner is ExpressionSyntax expression
            ? SwitchExpression(expression, candidates)
            : SwitchStatement((StatementSyntax)inner, candidates);

        return switched
            .WithAdditionalAnnotations(Ids(candidates.Select(candidate => candidate.Mutant.Id)))
            .WithTriviaFrom(original);
    }

    private static ParenthesizedExpressionSyntax SwitchExpression(
        ExpressionSyntax original,
        SchemataCandidate[] candidates
    )
    {
        var type = SyntaxFactory.ParseTypeName(candidates[0].TypeName!);
        ExpressionSyntax result = Cast(type, original);

        foreach (var candidate in candidates.Reverse())
        {
            var mutant = Cast(type, (ExpressionSyntax)candidate.Replacement.WithoutTrivia());

            result = SyntaxFactory.ConditionalExpression(
                candidate.Mutant.ObservesValue ? Observe(candidate, type) : IsActive(candidate.Mutant.Id),
                mutant.WithAdditionalAnnotations(Ids([candidate.Mutant.Id])),
                result
            );
        }

        return SyntaxFactory.ParenthesizedExpression(result);
    }

    /// <summary>
    /// The switch of a mutant whose value the recording run also compares with the original's. Both are taken
    /// from the unmutated tree, so that no nested switch is evaluated a second time.
    /// </summary>
    private static InvocationExpressionSyntax Observe(SchemataCandidate candidate, TypeSyntax type)
    {
        var original = (ExpressionSyntax)candidate.Target;
        // The copy must not add any line, as in SchemataEligibility.
        original = original.ReplaceTrivia(original.DescendantTrivia(), (_, _) => SyntaxFactory.Space);

        var differs = SyntaxFactory.BinaryExpression(
            SyntaxKind.LogicalAndExpression,
            SyntaxFactory.ParseExpression($"{SwitchClass}.Recording"),
            SyntaxFactory.ParenthesizedExpression(
                SyntaxFactory.BinaryExpression(
                    SyntaxKind.NotEqualsExpression,
                    Bits(candidate.TypeName!, Cast(type, original.WithoutTrivia())),
                    Bits(candidate.TypeName!, Cast(type, (ExpressionSyntax)candidate.Replacement.WithoutTrivia()))
                )
            )
        );

        return SyntaxFactory.InvocationExpression(
            SyntaxFactory.ParseExpression(SwitchCall),
            SyntaxFactory.ArgumentList(
                SyntaxFactory.SeparatedList([
                    SyntaxFactory.Argument(Literal(candidate.Mutant.Id)),
                    SyntaxFactory.Argument(differs.WithAdditionalAnnotations(Ids([candidate.Mutant.Id]))),
                ])
            )
        );
    }

    // Floating point values are compared by their bits: -0.0 equals 0.0, and NaN does not equal itself.
    private static ExpressionSyntax Bits(string typeName, ExpressionSyntax value)
    {
        var method = typeName switch
        {
            "float" => "global::System.BitConverter.SingleToInt32Bits",
            "double" => "global::System.BitConverter.DoubleToInt64Bits",
            _ => null,
        };

        return method is null
            ? value
            : SyntaxFactory.InvocationExpression(
                SyntaxFactory.ParseExpression(method),
                SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(value)))
            );
    }

    private static LiteralExpressionSyntax Literal(int value) =>
        SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(value));

    private static CastExpressionSyntax Cast(TypeSyntax type, ExpressionSyntax expression) =>
        SyntaxFactory.CastExpression(type, SyntaxFactory.ParenthesizedExpression(expression));

    private static BlockSyntax SwitchStatement(StatementSyntax original, SchemataCandidate[] candidates)
    {
        // Always blocks, so that no surrounding else can attach to the new if.
        StatementSyntax result = SyntaxFactory.Block(original);

        foreach (var candidate in candidates.Reverse())
        {
            var mutant = SyntaxFactory
                .Block((StatementSyntax)candidate.Replacement.WithoutTrivia())
                .WithAdditionalAnnotations(Ids([candidate.Mutant.Id]));

            result = SyntaxFactory.IfStatement(IsActive(candidate.Mutant.Id), mutant, SyntaxFactory.ElseClause(result));
        }

        return SyntaxFactory.Block(result);
    }

    private static ExpressionSyntax IsActive(int id) =>
        SyntaxFactory.ParseExpression(string.Create(CultureInfo.InvariantCulture, $"{SwitchCall}({id})"));

    private static SyntaxAnnotation Ids(IEnumerable<int> ids) =>
        new SyntaxAnnotation(IdsAnnotation, string.Join(',', ids));
}
