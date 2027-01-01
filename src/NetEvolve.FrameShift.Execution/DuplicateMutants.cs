namespace NetEvolve.FrameShift.Execution;

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NetEvolve.FrameShift.Mutations;

/// <summary>
/// Finds mutants that are provably the same program, so that only one of them has to be executed.
/// </summary>
/// <remarks>
/// Only one case is proven: for <c>c ? a : b</c> with a <c>bool</c> condition, swapping the branches, negating
/// the condition and, when <c>c</c> is <c>!x</c>, removing that negation all evaluate <c>a</c> and <c>b</c>
/// under the opposite condition. The preferred error is to execute: anything that could tell the source of
/// these mutants apart keeps them separate. That includes line numbers, which <c>[CallerLineNumber]</c>
/// observes: swapping the branches of a multi-line conditional moves them, whatever calls them, so such a swap
/// is never grouped, and neither is a mutant that adds or removes lines.
/// </remarks>
internal static class DuplicateMutants
{
    /// <summary>
    /// Sorts the mutations into groups of identical programs.
    /// </summary>
    /// <param name="compilation">The unmutated compilation.</param>
    /// <param name="mutations">The candidate mutations together with the tree each belongs to.</param>
    /// <param name="cancellationToken">A token observed while binding.</param>
    /// <returns>
    /// The indices into <paramref name="mutations" />, each in exactly one group, ordered by the first of each.
    /// </returns>
    public static ImmutableArray<ImmutableArray<int>> Group(
        Compilation compilation,
        ImmutableArray<(Mutation Mutation, SyntaxTree Tree)> mutations,
        CancellationToken cancellationToken = default
    )
    {
        var groups = new List<List<int>>();
        var byConditional = new Dictionary<ConditionalExpressionSyntax, List<int>?>();

        for (var index = 0; index < mutations.Length; index++)
        {
            var (mutation, tree) = mutations[index];
            List<int>? group = null;

            if (FindNegated(mutation) is { } conditional && !MovesLines(mutation, conditional))
            {
                if (!byConditional.TryGetValue(conditional, out group))
                {
                    var model = compilation.GetSemanticModel(tree);
                    group = IsProven(conditional, model, cancellationToken) ? [] : null;
                    byConditional.Add(conditional, group);

                    if (group is not null)
                    {
                        groups.Add(group);
                    }
                }
            }

            if (group is null)
            {
                groups.Add([index]);
            }
            else
            {
                group.Add(index);
            }
        }

        return [.. groups.Select(group => group.ToImmutableArray())];
    }

    // The conditional whose outcome the mutation inverts, or null when it does something else.
    private static ConditionalExpressionSyntax? FindNegated(Mutation mutation) =>
        mutation.OperatorId switch
        {
            "conditional-expression.swap-branches" or "conditional-expression.negate-condition" => mutation.Original
                as ConditionalExpressionSyntax,
            "negation.negate-condition"
            or "negation.remove-negation"
                when mutation.Original.Parent is ConditionalExpressionSyntax parent
                    && parent.Condition == mutation.Original => parent,
            _ => null,
        };

    // Which calls in the branches read their line cannot be told reliably from the syntax: queries, spreads and
    // foreach call methods without any invocation. So every multi-line swap counts as moving lines.
    private static bool MovesLines(Mutation mutation, ConditionalExpressionSyntax conditional) =>
        SchemataEligibility.ChangesLineCount(mutation)
        || (
            string.Equals(mutation.OperatorId, "conditional-expression.swap-branches", StringComparison.Ordinal)
            && SchemataEligibility.CountLines(conditional.ToString()) > 1
        );

    private static bool IsProven(
        ConditionalExpressionSyntax conditional,
        SemanticModel model,
        CancellationToken cancellationToken
    )
    {
        var condition = conditional.Condition;
        var operand =
            condition is PrefixUnaryExpressionSyntax negation && negation.IsKind(SyntaxKind.LogicalNotExpression)
                ? negation.Operand
                : condition;

        // Anything but bool could bind ! to a user-defined operator or conversion, or be lifted or dynamic.
        return model.GetTypeInfo(operand, cancellationToken).Type?.SpecialType == SpecialType.System_Boolean
            && !conditional.ContainsDirectives
            // The mutants differ in their source, which an expression tree or a caller attribute can observe.
            && !SchemataEligibility.IsInsideExpressionTree(conditional, model)
            && !IsCapturedAsText(conditional, model, cancellationToken);
    }

    private static bool IsCapturedAsText(
        ConditionalExpressionSyntax conditional,
        SemanticModel model,
        CancellationToken cancellationToken
    )
    {
        // A collection expression calls Add without an operation that shows its parameters, and a foreach calls
        // GetEnumerator the same way. Nor is the call behind a ?. a parent operation of its receiver.
        if (
            conditional.Ancestors().Any(ancestor => ancestor is CollectionElementSyntax)
            || conditional
                .AncestorsAndSelf()
                .Any(node => node.Parent is CommonForEachStatementSyntax loop && loop.Expression == node)
            || SchemataEligibility.IsCapturedConditionalReceiver(conditional, model)
        )
        {
            return true;
        }

        var operation = model.GetOperation(conditional, cancellationToken);

        if (operation is null)
        {
            return true;
        }

        for (; operation is not null; operation = operation.Parent)
        {
            var parameters = operation switch
            {
                IInvocationOperation call => (ImmutableArray<IParameterSymbol>?)
                    (call.TargetMethod.ReducedFrom ?? call.TargetMethod).Parameters,
                IObjectCreationOperation creation => creation.Constructor?.Parameters,
                IPropertyReferenceOperation property => property.Property.Parameters,
                _ => null,
            };

            if (
                operation is IInterpolatedStringHandlerCreationOperation
                || parameters?.Any(parameter => HasAttribute(parameter, "CallerArgumentExpressionAttribute")) == true
            )
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasAttribute(IParameterSymbol parameter, string attributeName) =>
        parameter
            .GetAttributes()
            .Any(attribute => string.Equals(attribute.AttributeClass?.Name, attributeName, StringComparison.Ordinal));
}
