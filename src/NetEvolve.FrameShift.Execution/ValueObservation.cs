namespace NetEvolve.FrameShift.Execution;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

/// <summary>
/// Decides whether the recording run may evaluate an expression in addition to the program: only when that has
/// no side effect and cannot throw, and its value is fully described by its bits.
/// </summary>
/// <remarks>
/// Anything not listed here is not observed, so its mutant is executed. Reading a local or parameter twice assumes
/// that no other thread changes it in between.
/// </remarks>
internal static class ValueObservation
{
    public static bool IsObservable(SemanticModel model, ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
        {
            expression = parenthesized.Expression;
        }

        return IsPure(model.GetOperation(expression));
    }

    private static bool IsPure(IOperation? operation) =>
        IsPrimitive(operation?.Type?.SpecialType)
        && operation switch
        {
            ILiteralOperation => true,
            ILocalReferenceOperation local => local.Local.RefKind == RefKind.None && !local.IsDeclaration,
            IParameterReferenceOperation parameter => parameter.Parameter.RefKind == RefKind.None,
            IUnaryOperation { OperatorMethod: null, IsChecked: false } unary => IsPure(unary.Operand),
            IBinaryOperation { OperatorMethod: null, IsChecked: false } binary => !CanThrow(binary)
                && IsPure(binary.LeftOperand)
                && IsPure(binary.RightOperand),
            IConversionOperation { OperatorMethod: null, IsChecked: false } conversion => (
                conversion.Conversion.IsNumeric || conversion.Conversion.IsIdentity
            ) && IsPure(conversion.Operand),
            IConditionalOperation conditional => IsPure(conditional.Condition)
                && IsPure(conditional.WhenTrue)
                && IsPure(conditional.WhenFalse),
            _ => false,
        };

    // Integral division throws for a zero divisor and for MinValue / -1, even in an unchecked context.
    private static bool CanThrow(IBinaryOperation binary) =>
        binary.OperatorKind is BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder
        && binary.Type?.SpecialType is not (SpecialType.System_Single or SpecialType.System_Double);

    // Not string, whose reference identity is observable, and not decimal, whose operations can throw.
    private static bool IsPrimitive(SpecialType? type) =>
        type
            is SpecialType.System_Boolean
                or SpecialType.System_Char
                or SpecialType.System_SByte
                or SpecialType.System_Byte
                or SpecialType.System_Int16
                or SpecialType.System_UInt16
                or SpecialType.System_Int32
                or SpecialType.System_UInt32
                or SpecialType.System_Int64
                or SpecialType.System_UInt64
                or SpecialType.System_Single
                or SpecialType.System_Double;
}
