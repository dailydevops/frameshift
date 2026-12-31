namespace NetEvolve.FrameShift.Execution;

using System.Buffers;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using NetEvolve.FrameShift.Mutations;
using NetEvolve.FrameShift.Mutations.Operators;

/// <summary>
/// Decides whether a mutant can be switched at run time and still behave exactly like its own build.
/// </summary>
/// <remarks>
/// The preferred error is exclusion: an excluded mutant only costs a build of its own, a wrongly included one
/// can report a wrong verdict.
/// </remarks>
internal static class SchemataEligibility
{
    private const string MutantAnnotation = "FrameShiftSchemataTarget";

    private static readonly SearchValues<char> _unsafeInFormat = SearchValues.Create("\\\"{}\r\n");

    /// <summary>
    /// Returns the candidate of <paramref name="mutant" />, or <see langword="null" /> when it has to be excluded.
    /// </summary>
    public static SchemataCandidate? TryCreate(
        Compilation compilation,
        SchemataMutant mutant,
        CancellationToken cancellationToken
    )
    {
        var original = mutant.Mutation.Original;
        var target = FindTarget(original);

        if (
            target is null
            || ConstantContext.IsRequired(original)
            // Its own build moves every line below it, which the schemata assembly cannot.
            || mutant.Mutation.ChangesLineCount()
            || !compilation.ContainsSyntaxTree(mutant.Tree)
            || !mutant.Tree.GetRoot(cancellationToken).Contains(original)
        )
        {
            return null;
        }

        var model = compilation.GetSemanticModel(mutant.Tree);

        if (IsUnsafeToDuplicate(target, model))
        {
            return null;
        }

        var replacement = ReferenceEquals(target, original)
            ? mutant.Mutation.Replacement.WithTriviaFrom(original)
            : target.ReplaceNode(original, mutant.Mutation.Replacement.WithTriviaFrom(original));

        if (NeedsVariable(target, replacement, model))
        {
            return null;
        }

        replacement = SingleLine(replacement);

        if (HasMultiLineToken(replacement))
        {
            return null;
        }

        return Bind(compilation, model, mutant, target, replacement, cancellationToken);
    }

    /// <summary>
    /// The node the switch goes around: the mutated node itself, the call owning a mutated argument or element
    /// list, or the whole statement when the expression is one.
    /// </summary>
    private static SyntaxNode? FindTarget(SyntaxNode original)
    {
        var node = original;

        while (node is ArgumentListSyntax or InitializerExpressionSyntax)
        {
            node = node.Parent;
        }

        if (node is ExpressionSyntax && node.Parent is ExpressionStatementSyntax statement)
        {
            return statement;
        }

        return node is ExpressionSyntax or StatementSyntax ? node : null;
    }

    private static bool IsUnsafeToDuplicate(SyntaxNode target, SemanticModel model) =>
        target.ContainsDirectives
        // A second copy of a variable only compiles when its scope ends inside the node.
        || target
            .DescendantNodesAndSelf()
            .Any(node => node is SingleVariableDesignationSyntax && !IsScopedWithin(node, target))
        || IsInsideExpressionTree(target, model)
        || ObservesSourceText(target, model)
        || (target is ExpressionSyntax expression && IsUnsafeToWrap(expression, model));

    private static bool IsScopedWithin(SyntaxNode node, SyntaxNode target) =>
        node.Ancestors()
            .TakeWhile(ancestor => ancestor != target.Parent)
            .Any(ancestor =>
                ancestor is BlockSyntax or AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax
            );

    private static bool IsUnsafeToWrap(ExpressionSyntax target, SemanticModel model)
    {
        var parent = target.Parent;

        // Positions that need the variable itself; a conditional expression only yields its value.
        if (
            parent is RefExpressionSyntax
            || (parent is AssignmentExpressionSyntax assignment && assignment.Left == target)
            || (parent is ArgumentSyntax argument && !argument.RefKindKeyword.IsKind(SyntaxKind.None))
            || model.GetSymbolInfo(target).Symbol is IMethodSymbol { ReturnsByRef: true }
            || model.GetSymbolInfo(target).Symbol is IMethodSymbol { ReturnsByRefReadonly: true }
        )
        {
            return true;
        }

        if (
            target.DescendantNodesAndSelf().Any(node => IsBoundElsewhere(node, target))
            || HasConstantAncestor(target, model)
        )
        {
            return true;
        }

        // A constant condition decides reachability; the switched expression is no constant anymore.
        return model.GetConstantValue(target) is { HasValue: true, Value: bool }
            && SkipParentheses(target).Parent
                is IfStatementSyntax
                    or WhileStatementSyntax
                    or DoStatementSyntax
                    or ForStatementSyntax;
    }

    /// <summary>
    /// Where an expression is a variable, its own build uses that variable, while the switch only yields a copy.
    /// That is observable for every struct that can change itself, and for arguments passed by reference without
    /// a keyword.
    /// </summary>
    private static bool NeedsVariable(SyntaxNode target, SyntaxNode replacement, SemanticModel model)
    {
        if (target is not ExpressionSyntax expression)
        {
            return false;
        }

        if (
            SkipParentheses(expression).Parent is ArgumentSyntax argument
            && model.GetOperation(argument) is IArgumentOperation { Parameter.RefKind: not RefKind.None }
        )
        {
            return true;
        }

        // A conditional without ref only yields a value in its own build too, as long as the mutant is one as well.
        // Only where that value is copied: the compiler folds `true ? a : b` to a, which a member could change.
        var isCopied =
            SkipParentheses(expression).Parent
            is EqualsValueClauseSyntax
                or ArrowExpressionClauseSyntax
                or ReturnStatementSyntax
                or AssignmentExpressionSyntax
                or ArgumentSyntax;

        return !(isCopied && IsValueConditional(expression) && IsValueConditional(replacement))
            && MayBeMutable(model.GetTypeInfo(expression).Type);
    }

    private static bool IsValueConditional(SyntaxNode node)
    {
        while (node is ParenthesizedExpressionSyntax parenthesized)
        {
            node = parenthesized.Expression;
        }

        return node is ConditionalExpressionSyntax { WhenTrue: not RefExpressionSyntax };
    }

    private static bool MayBeMutable(ITypeSymbol? type)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            type = nullable.TypeArguments[0];
        }

        return type
            is {
                IsReferenceType: false,
                IsReadOnly: false,
                TypeKind: not TypeKind.Enum,
                SpecialType: SpecialType.None,
            };
    }

    private static SyntaxNode SkipParentheses(SyntaxNode node)
    {
        while (node.Parent is ParenthesizedExpressionSyntax parent)
        {
            node = parent;
        }

        return node;
    }

    /// <summary>
    /// An <c>out</c> argument, or a <c>.Member</c> whose receiver stands in front of a <c>?.</c> outside
    /// <paramref name="target" />.
    /// </summary>
    private static bool IsBoundElsewhere(SyntaxNode node, SyntaxNode target) =>
        node switch
        {
            ArgumentSyntax argument => argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword),
            MemberBindingExpressionSyntax or ElementBindingExpressionSyntax => !node.Ancestors()
                .TakeWhile(ancestor => ancestor != target.Parent)
                .Any(ancestor =>
                    ancestor is ConditionalAccessExpressionSyntax access && access.WhenNotNull.Span.Contains(node.Span)
                ),
            _ => false,
        };

    private static bool HasConstantAncestor(SyntaxNode node, SemanticModel model) =>
        node.Ancestors()
            .TakeWhile(ancestor => ancestor is ExpressionSyntax)
            .Any(ancestor => model.GetConstantValue(ancestor).HasValue);

    internal static bool IsInsideExpressionTree(SyntaxNode node, SemanticModel model) =>
        node.Ancestors()
            .Any(ancestor =>
                ancestor is QueryExpressionSyntax
                || (
                    ancestor is AnonymousFunctionExpressionSyntax
                    && IsExpressionType(model.GetTypeInfo(ancestor).ConvertedType)
                )
            );

    private static bool IsExpressionType(ITypeSymbol? type)
    {
        for (; type is not null; type = type.BaseType)
        {
            if (string.Equals(type.ToDisplayString(), "System.Linq.Expressions.Expression", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// <c>[CallerArgumentExpression]</c> makes the source text of an argument or receiver observable, which a
    /// switch inside it changes. The copy of a mutant also replaces its trivia with single spaces, which changes
    /// that text and, across lines, the line <c>[CallerLineNumber]</c> reports. Indexers, the <c>Add</c> methods
    /// of collection initializers and collection expressions and the <c>Append</c> methods of interpolated string
    /// handlers take such parameters too, as do <c>GetEnumerator</c> and query methods found by their name alone.
    /// </summary>
    private static bool ObservesSourceText(SyntaxNode target, SemanticModel model)
    {
        var enclosing = target
            .Ancestors()
            .Select(ancestor => ancestor is ArgumentSyntax ? ancestor.Parent?.Parent : ancestor)
            .Where(call =>
                call
                    is InvocationExpressionSyntax
                        or BaseObjectCreationExpressionSyntax
                        or ConstructorInitializerSyntax
                        or PrimaryConstructorBaseTypeSyntax
                        or ElementAccessExpressionSyntax
                        or ElementBindingExpressionSyntax
                        or ImplicitElementAccessSyntax
            );

        // An element or interpolation is itself the argument of a call that has no syntax of its own.
        if (
            enclosing.Any(call => HasCallerParameter(call!, model, "CallerArgumentExpressionAttribute"))
            || IsCapturedConditionalReceiver(target, model)
            || target
                .AncestorsAndSelf()
                .Any(node => HiddenCallHasCallerParameter(node, model, "CallerArgumentExpressionAttribute"))
        )
        {
            return true;
        }

        // A multi-line literal is rewritten like trivia, see SingleLine.
        return (
                HasMultiLineToken(target.WithoutTrivia())
                || target
                    .WithoutTrivia()
                    .DescendantTrivia()
                    .Any(trivia => !string.Equals(trivia.ToString(), " ", StringComparison.Ordinal))
            )
            && target
                .DescendantNodesAndSelf()
                .Any(node =>
                    (
                        node
                            is InvocationExpressionSyntax
                                or BaseObjectCreationExpressionSyntax
                                or ElementAccessExpressionSyntax
                                or ElementBindingExpressionSyntax
                                or ImplicitElementAccessSyntax
                                // Reflection shows the line an attribute constructor received.
                                or AttributeSyntax
                        && (
                            HasCallerParameter(node, model, "CallerArgumentExpressionAttribute")
                            || HasCallerParameter(node, model, "CallerLineNumberAttribute")
                        )
                    )
                    || HiddenCallHasCallerParameter(node, model, "CallerArgumentExpressionAttribute")
                    || HiddenCallHasCallerParameter(node, model, "CallerLineNumberAttribute")
                    // The Dispose method of a ref struct may take the line, so every using counts.
                    || node is UsingStatementSyntax
                    || (node is LocalDeclarationStatementSyntax local && !local.UsingKeyword.IsKind(SyntaxKind.None))
                );
    }

    /// <summary>
    /// Puts <paramref name="node" /> on one line without changing a value: trivia become single spaces, and
    /// multi-line string literals become escaped ones. Line numbers are observable through
    /// <c>[CallerLineNumber]</c>, so a copy must not add any line. What cannot be rewritten keeps its lines, see
    /// <see cref="HasMultiLineToken" />.
    /// </summary>
    internal static T SingleLine<T>(T node)
        where T : SyntaxNode
    {
        var literals = node.ReplaceNodes(
            node.DescendantNodesAndSelf()
                .Where(child =>
                    child is LiteralExpressionSyntax or InterpolatedStringExpressionSyntax && HasMultiLineToken(child)
                ),
            (_, current) =>
                current switch
                {
                    LiteralExpressionSyntax literal => SingleLine(literal),
                    InterpolatedStringExpressionSyntax text => SingleLine(text),
                    _ => current,
                }
        );

        return literals.ReplaceTrivia(literals.DescendantTrivia(), (_, _) => SyntaxFactory.Space);
    }

    internal static bool HasMultiLineToken(SyntaxNode node) =>
        node.DescendantTokens().Any(token => token.Text.Contains('\n', StringComparison.Ordinal));

    // Not a u8 literal, which has no other form with the same type.
    private static LiteralExpressionSyntax SingleLine(LiteralExpressionSyntax literal) =>
        literal.IsKind(SyntaxKind.StringLiteralExpression)
            ? SyntaxFactory
                .LiteralExpression(SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(literal.Token.ValueText))
                .WithTriviaFrom(literal)
            : literal;

    // Only raw strings: each of their text parts becomes one escaped part, so the same parts are appended.
    private static ExpressionSyntax SingleLine(InterpolatedStringExpressionSyntax text)
    {
        if (!text.StringStartToken.IsKind(SyntaxKind.InterpolatedMultiLineRawStringStartToken))
        {
            return text;
        }

        var result = new StringBuilder("$\"");

        foreach (var content in text.Contents)
        {
            if (content is InterpolatedStringTextSyntax part)
            {
                _ = result.Append(
                    SymbolDisplay
                        .FormatLiteral(part.TextToken.ValueText, quote: true)[1..^1]
                        .Replace("{", "{{", StringComparison.Ordinal)
                        .Replace("}", "}}", StringComparison.Ordinal)
                );
                continue;
            }

            var hole = (InterpolationSyntax)content;
            var format = hole.FormatClause?.FormatStringToken.ValueText;

            // A format with characters that need escaping is not worth the risk.
            if (format is not null && format.AsSpan().ContainsAny(_unsafeInFormat))
            {
                return text;
            }

            _ = result
                .Append('{')
                .Append(hole.Expression)
                .Append(hole.AlignmentClause)
                .Append(format is null ? null : ":" + format)
                .Append('}');
        }

        return SyntaxFactory
            .ParseExpression(result.Append('"').ToString(), options: text.SyntaxTree.Options)
            .WithTriviaFrom(text);
    }

    /// <summary>
    /// Whether <paramref name="node" /> stands in front of a <c>?.</c> followed by a call which captures source
    /// text. Unlike behind a <c>.</c>, that call does not enclose its receiver.
    /// </summary>
    internal static bool IsCapturedConditionalReceiver(SyntaxNode node, SemanticModel model) =>
        node.AncestorsAndSelf()
            .Any(receiver =>
                receiver.Parent is ConditionalAccessExpressionSyntax access
                && access.Expression == receiver
                && access
                    .WhenNotNull.DescendantNodesAndSelf()
                    .Any(call =>
                        call is InvocationExpressionSyntax
                        && HasCallerParameter(call, model, "CallerArgumentExpressionAttribute")
                    )
            );

    private static bool HasCallerParameter(SyntaxNode call, SemanticModel model, string attributeName) =>
        HasCallerParameter(model.GetSymbolInfo(call).Symbol, attributeName);

    private static bool HiddenCallHasCallerParameter(SyntaxNode node, SemanticModel model, string attributeName) =>
        node switch
        {
            // No API names the Add method a collection expression calls, so any of its type counts.
            CollectionElementSyntax { Parent: CollectionExpressionSyntax collection } => model
                .GetOperation(collection)
                ?.Type
                is { } type
                && model
                    .LookupSymbols(collection.SpanStart, type, "Add", includeReducedExtensionMethods: true)
                    .Any(add => HasCallerParameter(add, attributeName)),
            InterpolationSyntax { Parent: { } text } => HandlerAppends(model.GetOperation(text))
                .Any(append => HasCallerParameter(append.TargetMethod, attributeName)),
            ExpressionSyntax element when element.Parent.IsKind(SyntaxKind.CollectionInitializerExpression) =>
                HasCallerParameter(model.GetCollectionInitializerSymbolInfo(element).Symbol, attributeName),
            // foreach and spread find GetEnumerator by name and hand it the text of what they iterate.
            ExpressionSyntax source
                when source.Parent is CommonForEachStatementSyntax loop && loop.Expression == source =>
                HasCallerParameter(model.GetForEachStatementInfo(loop).GetEnumeratorMethod, attributeName),
            ExpressionSyntax source when source.Parent is SpreadElementSyntax => model.GetTypeInfo(source).Type
                is { } spread
                && model
                    .LookupSymbols(source.SpanStart, spread, "GetEnumerator", includeReducedExtensionMethods: true)
                    .Any(method => HasCallerParameter(method, attributeName)),
            // ponytail: every query counts, its methods hang off single clauses; check those if builds add up.
            QueryExpressionSyntax => true,
            _ => false,
        };

    // The append calls of the handler an interpolated string is converted to; none for a plain string.
    private static IEnumerable<IInvocationOperation> HandlerAppends(IOperation? operation)
    {
        while (operation is not null and not IInterpolatedStringHandlerCreationOperation)
        {
            operation = operation.Parent;
        }

        return operation is IInterpolatedStringHandlerCreationOperation creation
            ? creation
                .Content.DescendantsAndSelf()
                .OfType<IInterpolatedStringAppendOperation>()
                .Select(append => append.AppendCall)
                .OfType<IInvocationOperation>()
            : [];
    }

    private static bool HasCallerParameter(ISymbol? called, string attributeName) =>
        called switch
        {
            // An extension method called on its receiver hides the parameter that captures the receiver.
            IMethodSymbol method => (method.ReducedFrom ?? method).Parameters,
            IPropertySymbol indexer => indexer.Parameters,
            _ => [],
        }
            is var parameters
        && parameters.Any(parameter =>
            parameter
                .GetAttributes()
                .Any(attribute =>
                    string.Equals(attribute.AttributeClass?.Name, attributeName, StringComparison.Ordinal)
                )
        );

    /// <summary>
    /// Binds the mutant on its own, exactly as its own build would: it has to compile, and an expression has to
    /// keep its types, so that the cast in the switch changes nothing and every surrounding member still binds
    /// the same way.
    /// </summary>
    private static SchemataCandidate? Bind(
        Compilation compilation,
        SemanticModel model,
        SchemataMutant mutant,
        SyntaxNode target,
        SyntaxNode replacement,
        CancellationToken cancellationToken
    )
    {
        var root = mutant.Tree.GetRoot(cancellationToken);
        var marker = new SyntaxAnnotation(MutantAnnotation);
        var tree = mutant.Tree.WithRootAndOptions(
            root.ReplaceNode(target, replacement.WithAdditionalAnnotations(marker)),
            mutant.Tree.Options
        );
        var mutatedModel = compilation.ReplaceSyntaxTree(mutant.Tree, tree).GetSemanticModel(tree);

        // ponytail: binds the whole tree once per mutant; cache per member if large files make this slow.
        if (mutatedModel.GetDiagnostics(cancellationToken: cancellationToken).Any(IsError))
        {
            return null;
        }

        if (target is not ExpressionSyntax expression)
        {
            return new SchemataCandidate(mutant, target, replacement, TypeName: null);
        }

        var mutated = tree.GetRoot(cancellationToken).GetAnnotatedNodes(marker).OfType<ExpressionSyntax>().First();
        var typeName = GetCommonTypeName(model, expression, mutatedModel, mutated);

        if (typeName is null)
        {
            return null;
        }

        // The recording run evaluates a second copy of the original, which must not add a line either.
        var observes =
            ValueObservation.IsObservable(model, expression)
            && ValueObservation.IsObservable(mutatedModel, mutated)
            && !HasMultiLineToken(SingleLine(expression));

        return new SchemataCandidate(mutant with { ObservesValue = observes }, target, replacement, typeName);
    }

    private static bool IsError(Diagnostic diagnostic) => diagnostic.Severity == DiagnosticSeverity.Error;

    private static string? GetCommonTypeName(
        SemanticModel model,
        ExpressionSyntax original,
        SemanticModel mutatedModel,
        ExpressionSyntax mutated
    )
    {
        var before = model.GetTypeInfo(original);
        var after = mutatedModel.GetTypeInfo(mutated);

        // A collection expression has no type of its own; cast to the type it is converted to, it builds the same.
        var isCollection =
            before.Type is null
            && original is CollectionExpressionSyntax
            && mutated is CollectionExpressionSyntax
            && IsNameable(before.ConvertedType)
            && BindsTheSameCast(model, original, before.ConvertedType!);
        var beforeType = isCollection ? before.ConvertedType : before.Type;
        var afterType = isCollection ? after.ConvertedType : after.Type;

        if (!IsNameable(beforeType) || !IsNameable(before.ConvertedType) || HasConstantAncestor(mutated, mutatedModel))
        {
            return null;
        }

        var type = Name(beforeType);
        var converted = Name(before.ConvertedType);

        if (!string.Equals(type, Name(afterType), StringComparison.Ordinal))
        {
            return null;
        }

        if (!string.Equals(converted, Name(after.ConvertedType), StringComparison.Ordinal))
        {
            return null;
        }

        // A constant converts to types its non-constant switch cannot, e.g. 0 to an enum or 3 to byte.
        var isConstant = model.GetConstantValue(original).HasValue || mutatedModel.GetConstantValue(mutated).HasValue;

        return isConstant && !string.Equals(type, converted, StringComparison.Ordinal) ? null : type;
    }

    /// <summary>
    /// Whether every call around <paramref name="original" /> still is the same when it is cast to
    /// <paramref name="type" />. A typed argument can choose another overload without any error.
    /// </summary>
    private static bool BindsTheSameCast(SemanticModel model, ExpressionSyntax original, ITypeSymbol type)
    {
        var marker = new SyntaxAnnotation(MutantAnnotation);
        var cast = SyntaxFactory
            .CastExpression(
                SyntaxFactory.ParseTypeName(Name(type)!),
                SyntaxFactory.ParenthesizedExpression(original.WithoutTrivia())
            )
            .WithTriviaFrom(original)
            .WithAdditionalAnnotations(marker);
        var root = original.SyntaxTree.GetRoot();
        var tree = original.SyntaxTree.WithRootAndOptions(
            root.ReplaceNode(original, cast),
            original.SyntaxTree.Options
        );
        var castModel = model.Compilation.ReplaceSyntaxTree(original.SyntaxTree, tree).GetSemanticModel(tree);
        var copy = tree.GetRoot().GetAnnotatedNodes(marker).First();

        return !castModel.GetDiagnostics().Any(IsError)
            && Calls(model, original).SequenceEqual(Calls(castModel, copy), StringComparer.Ordinal);
    }

    private static IEnumerable<string?> Calls(SemanticModel model, SyntaxNode node) =>
        node.Ancestors()
            .Where(ancestor =>
                ancestor
                    is InvocationExpressionSyntax
                        or BaseObjectCreationExpressionSyntax
                        or ConstructorInitializerSyntax
                        or PrimaryConstructorBaseTypeSyntax
                        or ElementAccessExpressionSyntax
            )
            .Select(call =>
                model
                    .GetSymbolInfo(call)
                    .Symbol?.ToDisplayString(
                        SymbolDisplayFormat
                            .FullyQualifiedFormat.WithMemberOptions(
                                SymbolDisplayMemberOptions.IncludeParameters
                                    | SymbolDisplayMemberOptions.IncludeContainingType
                            )
                            .WithParameterOptions(
                                SymbolDisplayParameterOptions.IncludeType
                                    | SymbolDisplayParameterOptions.IncludeParamsRefOut
                            )
                    )
            );

    private static bool IsNameable(ITypeSymbol? type) =>
        type
            is {
                SpecialType: not SpecialType.System_Void,
                TypeKind: not (TypeKind.Error or TypeKind.Dynamic or TypeKind.Pointer or TypeKind.FunctionPointer),
                IsRefLikeType: false,
                IsAnonymousType: false,
            };

    private static string? Name(ITypeSymbol? type) => type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
}
