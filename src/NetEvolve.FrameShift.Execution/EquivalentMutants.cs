namespace NetEvolve.FrameShift.Execution;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NetEvolve.FrameShift.Equivalence;
using NetEvolve.FrameShift.Mutations;

/// <summary>
/// Selects the mutants that need no test host run because no test could observe them.
/// </summary>
/// <remarks>
/// <see cref="EquivalenceClassifier" /> answers a wider question: which mutants are not worth a diagnostic.
/// Many of its trivial verdicts can still be killed, for example those in <c>ToString</c> or
/// <c>Equals</c>, in <c>const</c> declarations, <c>case</c> labels, attribute arguments or bodies that only
/// throw, and discarded values that can throw. Only the reasons listed here prove unchanged behaviour. Every
/// other reason, including one added later, executes the mutant. A reworded reason executes it as well.
/// </remarks>
internal static class EquivalentMutants
{
    private const string Identical = "the mutant is syntactically identical to the original code";
    private const string SameConstant = "the mutated expression folds to the same constant";
    private const string Unreachable = "the mutated statement is already unreachable";

    /// <summary>
    /// Returns why <paramref name="mutation" /> cannot change behaviour.
    /// </summary>
    /// <param name="mutation">The mutation to classify.</param>
    /// <param name="semanticModel">The semantic model of the tree the mutation belongs to.</param>
    /// <param name="unreachableCodeDiagnosticsCache">The cache shared by the mutations of one compilation.</param>
    /// <param name="cancellationToken">A token observed while classifying.</param>
    /// <returns>The classifier's reason, or <see langword="null" /> when the mutant has to be executed.</returns>
    public static string? GetReason(
        Mutation mutation,
        SemanticModel semanticModel,
        UnreachableCodeDiagnosticsCache unreachableCodeDiagnosticsCache,
        CancellationToken cancellationToken
    )
    {
        var reason = EquivalenceClassifier
            .Classify(mutation, semanticModel, cancellationToken, unreachableCodeDiagnosticsCache)
            .Reason;

        return reason switch
        {
            Identical or Unreachable => reason,
            // [CallerArgumentExpression] hands the source text of an argument or receiver to the callee, so one
            // with the same value can still be observed.
            SameConstant when !mutation.Original.AncestorsAndSelf().Any(node => IsArgument(node) || IsReceiver(node)) =>
                reason,
            _ => null,
        };
    }

    // Elements and interpolations are arguments of Add and Append calls that have no argument syntax.
    private static bool IsArgument(SyntaxNode node) =>
        node is ArgumentSyntax or CollectionElementSyntax or InterpolationSyntax
        || node.Parent.IsKind(SyntaxKind.CollectionInitializerExpression);

    // Any receiver counts, not only that of an extension method: executing one mutant too many is harmless.
    private static bool IsReceiver(SyntaxNode node) =>
        node.Parent switch
        {
            MemberAccessExpressionSyntax access => access.Expression == node,
            ConditionalAccessExpressionSyntax access => access.Expression == node,
            _ => false,
        };
}
