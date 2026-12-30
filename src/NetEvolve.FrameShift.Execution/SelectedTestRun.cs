namespace NetEvolve.FrameShift.Execution;

using System.Collections.Immutable;
using System.Globalization;
using NetEvolve.FrameShift.Mutations;

/// <summary>
/// Executes one switched mutant against the tests that reach it, one request per test, fastest first, and stops
/// at the first failure. When the tests are not all that can kill the mutant, only such a failure is a result.
/// </summary>
internal static class SelectedTestRun
{
    /// <summary>
    /// Returns the result of the mutant, or <see langword="null" /> when the selected tests give none, so that
    /// the mutant has to run the whole suite.
    /// </summary>
    public static async Task<MutantExecutionResult?> ExecuteAsync(
        Mutation mutation,
        int id,
        SelectedTests selected,
        string testAssemblyPath,
        ImmutableArray<string> testArguments,
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MutantSchemataBuilder.EnvironmentVariableName] = id.ToString(CultureInfo.InvariantCulture),
        };

        try
        {
            using var session = await TestServerSession
                .StartAsync(testAssemblyPath, testArguments, environment, timeoutSource.Token)
                .ConfigureAwait(false);

            return await RunAsync(mutation, session, selected, timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The whole suite might fail before it hangs.
            return selected.Complete ? new MutantExecutionResult(mutation, MutantVerdict.Timeout, failure: null) : null;
        }
        catch (IOException)
        {
            // A lost host is never judged, not even by its exit code.
            return null;
        }
    }

    private static async Task<MutantExecutionResult?> RunAsync(
        Mutation mutation,
        TestServerSession session,
        SelectedTests selected,
        CancellationToken cancellationToken
    )
    {
        var tests = await session.DiscoverTestsAsync(cancellationToken).ConfigureAwait(false);

        foreach (var test in selected.Tests)
        {
            var results = await session.RunTestsAsync(test.FindIn(tests), cancellationToken).ConfigureAwait(false);

            if (results is not { } conclusive)
            {
                return null;
            }

            if (conclusive.Any(result => result.Failed))
            {
                return new MutantExecutionResult(mutation, MutantVerdict.Killed, failure: null);
            }
        }

        return selected.Complete && await session.ExitAsync(cancellationToken).ConfigureAwait(false)
            ? new MutantExecutionResult(mutation, MutantVerdict.Survived, failure: null)
            : null;
    }
}
