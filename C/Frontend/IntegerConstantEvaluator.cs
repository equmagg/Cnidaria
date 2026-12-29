using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;

namespace Cnidaria.C;

/// <summary>Evaluates integer and floating constant expressions in the type C gives each operand</summary>
internal static class IntegerConstantEvaluator
{
    public static bool TryEvaluate(BoundExpression expression, TargetInfo target, out long value)
    {
        value = 0;
        if (!TryEvaluateOperand(expression, target, out BigInteger exact) || exact < long.MinValue || exact > ulong.MaxValue)
            return false;
        value = unchecked((long)(ulong)(exact & ulong.MaxValue));
        return true;
    }

    public static bool TryEvaluateConstant(BoundExpression expression, TargetInfo target, out object? value)
    {
        value = null;
        if (!TryEvaluateOperand(expression, target, out BigInteger exact))
            return false;
        if (GimpleTypes.IsIntegerLike(expression.Type) && target.SizeOf(expression.Type) == 16)
            value = GimpleTypes.IsSigned(expression.Type, target) ? (object)(Int128)exact : (UInt128)exact;
        else if (exact >= long.MinValue && exact <= ulong.MaxValue)
            value = unchecked((long)(ulong)(exact & ulong.MaxValue));
        return value is not null;
    }

    /// <summary>Finds the compound literal whose value initializes an object of its own type</summary>
    public static bool TryGetCompoundLiteral(BoundExpression expression, [NotNullWhen(true)] out BoundInitializer? initializer)
    {
        while (true)
        {
            if (expression is BoundParenthesizedExpression parenthesized)
                expression = parenthesized.Expression;
            else if (expression is BoundConversionExpression conversion && conversion.ConversionKind is BoundConversionKind.Identity or BoundConversionKind.LValueToRValue)
                expression = conversion.Expression;
            else
                break;
        }
        initializer = (expression as BoundCompoundLiteralExpression)?.Initializer;
        return initializer is not null;
    }

    public static bool TryEvaluateFloating(BoundExpression expression, TargetInfo target, out double value)
    {
        value = 0;
        if (!GimpleTypes.IsFloating(expression.Type) || !TryEvaluateExactFloating(expression, target, out value))
            return false;
        if (target.SizeOf(expression.Type) == 4)
            value = (float)value;
        return true;
    }

    internal static UInt128 Bits128(object? value)
        => value switch
        {
            UInt128 number => number,
            Int128 number => unchecked((UInt128)number),
            ulong number => number,
            null => 0,
            _ => unchecked((UInt128)Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)),
        };

    public static bool? TryGetTruth(BoundExpression expression, TargetInfo target)
    {
        if (TryEvaluateOperand(expression, target, out BigInteger integer))
            return integer != 0;

        if (TryEvaluateFloating(expression, target, out double floating))
            return floating != 0;

        return expression.Type.Type is PointerType && StaticAddress.TryEvaluate(expression, target, out StaticAddress address) && address.Root is null
            ? address.Offset != 0
            : null;
    }

    public static bool TryConvertConstantToLong(object? constantValue, out long value)
    {
        switch (constantValue)
        {
            case byte byteValue:
                value = byteValue;
                return true;
            case sbyte signedByteValue:
                value = signedByteValue;
                return true;
            case short shortValue:
                value = shortValue;
                return true;
            case ushort unsignedShortValue:
                value = unsignedShortValue;
                return true;
            case int intValue:
                value = intValue;
                return true;
            case uint unsignedIntValue:
                value = unsignedIntValue;
                return true;
            case long longValue:
                value = longValue;
                return true;
            case ulong unsignedLongValue when unsignedLongValue <= long.MaxValue:
                value = (long)unsignedLongValue;
                return true;
            case char charValue:
                value = charValue;
                return true;
            case bool boolValue:
                value = boolValue ? 1 : 0;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    private static bool TryEvaluateExact(BoundExpression expression, TargetInfo target, out BigInteger value)
    {
        value = 0;
        switch (expression)
        {
            case BoundConversionExpression conversion:
                return TryEvaluateConversion(conversion.Expression, conversion.Type, target, out value);

            case BoundParenthesizedExpression parenthesized:
                return TryEvaluateOperand(parenthesized.Expression, target, out value);

            case BoundCastExpression cast:
                return TryEvaluateConversion(cast.Expression, cast.Type, target, out value);

            case BoundUnaryExpression unary:
                return TryEvaluateUnary(unary, target, out value);

            case BoundBinaryExpression binary:
                return TryEvaluateBinary(binary, target, out value);

            case BoundConditionalExpression conditional:
                return TryGetTruth(conditional.Condition, target) is bool condition &&
                    TryEvaluateOperand(condition ? conditional.WhenTrue : conditional.WhenFalse, target, out value);

            case BoundGenericSelectionExpression generic:
                return generic.SelectedExpression is not null && TryEvaluateOperand(generic.SelectedExpression, target, out value);

            default:
                if (expression.ConstantValue is Int128 signedWide)
                {
                    value = (BigInteger)signedWide;
                    return true;
                }
                if (expression.ConstantValue is UInt128 unsignedWide)
                {
                    value = (BigInteger)unsignedWide;
                    return true;
                }
                if (expression.ConstantValue is ulong unsignedLong)
                {
                    value = unsignedLong;
                    return true;
                }

                if (!TryConvertConstantToLong(expression.ConstantValue, out var constant))
                    return false;
                value = constant;
                return true;
        }
    }

    private static bool TryEvaluateConversion(BoundExpression operand, QualifiedType destination, TargetInfo target, out BigInteger value)
    {
        value = 0;
        if (!GimpleTypes.IsIntegerLike(destination))
            return false;
        if (GimpleTypes.IsFloating(operand.Type))
        {
            if (!TryEvaluateFloating(operand, target, out double number))
                return false;
            value = destination.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.Bool
                ? number != 0 ? 1 : 0
                : Truncate(number, target.SizeOf(destination) * 8, GimpleTypes.IsSigned(destination, target));
            return true;
        }
        if (operand.Type.Type is PointerType)
        {
            if (!StaticAddress.TryEvaluate(operand, target, out StaticAddress address) || address.Root is not null)
                return false;
            value = address.Offset;
            return true;
        }
        return TryEvaluateOperand(operand, target, out value);
    }

    // A number that does not fit gives the nearest one that does
    private static BigInteger Truncate(double number, int bits, bool isSigned)
    {
        BigInteger maximum = (BigInteger.One << (isSigned ? bits - 1 : bits)) - 1;
        BigInteger minimum = isSigned ? -maximum - 1 : BigInteger.Zero;
        if (!double.IsFinite(number))
            return double.IsNaN(number) ? BigInteger.Zero : number > 0 ? maximum : minimum;

        return BigInteger.Clamp(new BigInteger(number), minimum, maximum);
    }

    private static double ToFloating(BigInteger value, bool single)
    {
        if (value >= long.MinValue && value <= long.MaxValue)
            return single ? (float)(long)value : (double)(long)value;
        if (value.Sign < 0)
            return single ? (float)(Int128)value : (double)(Int128)value;

        return single ? (float)(UInt128)value : (double)(UInt128)value;
    }

    private static bool TryEvaluateExactFloating(BoundExpression expression, TargetInfo target, out double value)
    {
        value = 0;
        switch (expression)
        {
            case BoundConversionExpression conversion:
                return TryEvaluateNumber(conversion.Expression, conversion.Type, target, out value);

            case BoundCastExpression cast:
                return TryEvaluateNumber(cast.Expression, cast.Type, target, out value);

            case BoundParenthesizedExpression parenthesized:
                return TryEvaluateFloating(parenthesized.Expression, target, out value);

            case BoundGenericSelectionExpression generic:
                return generic.SelectedExpression is not null && TryEvaluateFloating(generic.SelectedExpression, target, out value);

            case BoundConditionalExpression conditional:
                return TryGetTruth(conditional.Condition, target) is bool condition &&
                    TryEvaluateNumber(condition ? conditional.WhenTrue : conditional.WhenFalse, conditional.Type, target, out value);

            case BoundUnaryExpression unary when unary.OperatorToken.Kind is SyntaxKind.PlusToken or SyntaxKind.MinusToken:
                if (!TryEvaluateFloating(unary.Operand, target, out value))
                    return false;
                if (unary.OperatorToken.Kind == SyntaxKind.MinusToken)
                    value = -value;
                return true;

            case BoundBinaryExpression binary:
            {
                if (!TryEvaluateNumber(binary.Left, binary.Type, target, out double left) || !TryEvaluateNumber(binary.Right, binary.Type, target, out double right))
                    return false;
                double? result = binary.OperatorToken.Kind switch
                {
                    SyntaxKind.PlusToken => left + right,
                    SyntaxKind.MinusToken => left - right,
                    SyntaxKind.StarToken => left * right,
                    SyntaxKind.SlashToken => left / right,
                    SyntaxKind.CommaToken => right,
                    _ => null,
                };
                value = result.GetValueOrDefault();
                return result is not null;
            }

            default:
                switch (expression.ConstantValue)
                {
                    case double number:
                        value = number;
                        return true;
                    case float number:
                        value = number;
                        return true;
                    case decimal number:
                        value = (double)number;
                        return true;
                    default:
                        return false;
                }
        }
    }

    private static bool TryEvaluateNumber(BoundExpression expression, QualifiedType floatingType, TargetInfo target, out double value)
    {
        if (TryEvaluateFloating(expression, target, out value))
            return true;
        if (!TryEvaluateOperand(expression, target, out BigInteger integer))
            return false;
        value = ToFloating(integer, target.SizeOf(floatingType) == 4);
        return true;
    }

    private static bool TryEvaluateOperand(BoundExpression expression, TargetInfo target, out BigInteger value)
    {
        if (!TryEvaluateExact(expression, target, out value))
            return false;
        QualifiedType type = expression.Type;
        if (!GimpleTypes.IsIntegerLike(type))
            return false;
        if (type.Type is BuiltinType builtin && builtin.BuiltinKind is BuiltinTypeKind.Bool)
        {
            value = value.IsZero ? BigInteger.Zero : BigInteger.One;
            return true;
        }
        int bits = target.SizeOf(type) * 8;
        BigInteger modulus = BigInteger.One << bits;
        value &= modulus - 1;
        if (GimpleTypes.IsSigned(type, target) && value >= (modulus >> 1))
            value -= modulus;
        return true;
    }

    private static bool TryEvaluateUnary(BoundUnaryExpression expression, TargetInfo target, out BigInteger value)
    {
        value = 0;
        if (expression.OperatorToken.Kind == SyntaxKind.BangToken)
        {
            if (TryGetTruth(expression.Operand, target) is not bool truth)
                return false;
            value = truth ? 0 : 1;
            return true;
        }
        if (!TryEvaluateOperand(expression.Operand, target, out var operand))
            return false;

        switch (expression.OperatorToken.Kind)
        {
            case SyntaxKind.PlusToken:
                value = operand;
                return true;
            case SyntaxKind.MinusToken:
                value = -operand;
                return true;
            case SyntaxKind.TildeToken:
                value = ~operand;
                return true;
            default:
                return false;
        }
    }

    private static bool TryEvaluateBinary(BoundBinaryExpression expression, TargetInfo target, out BigInteger value)
    {
        value = 0;
        var kind = expression.OperatorToken.Kind;
        if (kind is SyntaxKind.AmpersandAmpersandToken or SyntaxKind.PipePipeToken)
        {
            if (TryGetTruth(expression.Left, target) is not bool truth)
                return false;
            if (truth != (kind == SyntaxKind.PipePipeToken))
            {
                if (TryGetTruth(expression.Right, target) is not bool rightTruth)
                    return false;
                truth = rightTruth;
            }
            value = truth ? 1 : 0;
            return true;
        }

        if (GimpleTypes.IsFloating(expression.Left.Type) || GimpleTypes.IsFloating(expression.Right.Type))
            return TryCompareFloating(expression, target, out value);
        if (expression.Left.Type.Type is PointerType pointer && expression.Right.Type.Type is PointerType)
            return TryEvaluateAddressPair(expression, pointer.PointeeType, target, out value);
        if (!TryEvaluateOperand(expression.Left, target, out var left) || !TryEvaluateOperand(expression.Right, target, out var right))
            return false;

        switch (kind)
        {
            case SyntaxKind.StarToken:
                value = left * right;
                return true;
            case SyntaxKind.SlashToken:
                if (right == 0)
                    return false;
                value = left / right;
                return true;
            case SyntaxKind.PercentToken:
                if (right == 0)
                    return false;
                value = left % right;
                return true;
            case SyntaxKind.PlusToken:
                value = left + right;
                return true;
            case SyntaxKind.MinusToken:
                value = left - right;
                return true;
            case SyntaxKind.LessThanLessThanToken:
            case SyntaxKind.GreaterThanGreaterThanToken:
                if (right < 0 || right >= target.SizeOf(expression.Left.Type) * 8)
                    return false;
                value = kind == SyntaxKind.LessThanLessThanToken ? left << (int)right : left >> (int)right;
                return true;
            case SyntaxKind.LessThanToken:
                value = left < right ? 1 : 0;
                return true;
            case SyntaxKind.LessThanEqualsToken:
                value = left <= right ? 1 : 0;
                return true;
            case SyntaxKind.GreaterThanToken:
                value = left > right ? 1 : 0;
                return true;
            case SyntaxKind.GreaterThanEqualsToken:
                value = left >= right ? 1 : 0;
                return true;
            case SyntaxKind.EqualsEqualsToken:
                value = left == right ? 1 : 0;
                return true;
            case SyntaxKind.BangEqualsToken:
                value = left != right ? 1 : 0;
                return true;
            case SyntaxKind.AmpersandToken:
                value = left & right;
                return true;
            case SyntaxKind.PipeToken:
                value = left | right;
                return true;
            case SyntaxKind.HatToken:
                value = left ^ right;
                return true;
            case SyntaxKind.CommaToken:
                value = right;
                return true;
            default:
                return false;
        }
    }

    private static bool TryCompareFloating(BoundBinaryExpression expression, TargetInfo target, out BigInteger value)
    {
        value = 0;
        QualifiedType type = GimpleTypes.IsFloating(expression.Left.Type) ? expression.Left.Type : expression.Right.Type;
        if (!TryEvaluateNumber(expression.Left, type, target, out double left) || !TryEvaluateNumber(expression.Right, type, target, out double right))
            return false;
        bool? result = expression.OperatorToken.Kind switch
        {
            SyntaxKind.LessThanToken => left < right,
            SyntaxKind.LessThanEqualsToken => left <= right,
            SyntaxKind.GreaterThanToken => left > right,
            SyntaxKind.GreaterThanEqualsToken => left >= right,
            SyntaxKind.EqualsEqualsToken => left == right,
            SyntaxKind.BangEqualsToken => left != right,
            _ => null,
        };
        value = result == true ? 1 : 0;
        return result is not null;
    }

    private static bool TryEvaluateAddressPair(BoundBinaryExpression expression, QualifiedType pointee, TargetInfo target, out BigInteger value)
    {
        value = 0;
        if (!StaticAddress.TryEvaluate(expression.Left, target, out StaticAddress left) || !StaticAddress.TryEvaluate(expression.Right, target, out StaticAddress right) ||
            !left.HasSameRoot(right))
            return false;
        long distance = unchecked(left.Offset - right.Offset);
        switch (expression.OperatorToken.Kind)
        {
            case SyntaxKind.MinusToken when StaticAddress.TryGetStride(pointee, target, out int stride):
                value = distance / stride;
                return true;
            case SyntaxKind.EqualsEqualsToken:
                value = distance == 0 ? 1 : 0;
                return true;
            case SyntaxKind.BangEqualsToken:
                value = distance != 0 ? 1 : 0;
                return true;
            default:
                return false;
        }
    }
}

/// <summary>An address known before the program runs: a distance from an object, or a plain number where there is no object</summary>
internal readonly record struct StaticAddress(BoundExpression? Root, long Offset)
{
    public bool HasSameRoot(StaticAddress other)
        => Root is BoundNameExpression name && other.Root is BoundNameExpression otherName
            ? ReferenceEquals(name.Symbol, otherName.Symbol)
            : ReferenceEquals(Root, other.Root);

    /// <summary>Gets the text that starts at an address inside a string literal; only a narrow one can be cut</summary>
    public bool TryGetText(TargetInfo target, [NotNullWhen(true)] out string? text)
    {
        text = (Root as BoundLiteralExpression)?.ConstantValue as string;
        if (text is null || Offset == 0)
            return text is not null;

        byte[] bytes = NarrowStringEncoding.GetBytes(text);
        text = Root!.Type.Type is ArrayType array && target.SizeOf(array.ElementType) == 1 && Offset > 0 && Offset <= bytes.Length
            ? string.Concat(bytes.Skip((int)Offset).Select(static octet => NarrowStringEncoding.EncodeByte(octet)))
            : null;
        return text is not null;
    }

    public static bool TryGetStride(QualifiedType pointee, TargetInfo target, out int stride)
    {
        bool isKnown = !ArrayType.HasVariableSize(pointee);
        stride = isKnown ? Math.Max(1, target.SizeOf(pointee)) : 0;
        return isKnown;
    }

    public static bool TryEvaluate(BoundExpression expression, TargetInfo target, out StaticAddress address)
    {
        address = default;
        if (GimpleTypes.IsIntegerLike(expression.Type))
        {
            if (IntegerConstantEvaluator.TryEvaluate(expression, target, out long value))
            {
                address = new StaticAddress(null, value);
                return true;
            }
            if (target.SizeOf(expression.Type) != target.PointerSize)
                return false;
        }
        else if (expression.Type.Type is not PointerType)
            return false;

        switch (expression)
        {
            case BoundParenthesizedExpression parenthesized:
                return TryEvaluate(parenthesized.Expression, target, out address);

            case BoundGenericSelectionExpression generic:
                return generic.SelectedExpression is not null && TryEvaluate(generic.SelectedExpression, target, out address);

            case BoundConversionExpression conversion:
                return conversion.ConversionKind switch
                {
                    BoundConversionKind.ArrayToPointer or BoundConversionKind.FunctionToPointer => TryEvaluatePlace(conversion.Expression, target, out address),
                    BoundConversionKind.LValueToRValue => false,
                    _ => TryEvaluate(conversion.Expression, target, out address),
                };

            case BoundCastExpression cast:
                return TryEvaluate(cast.Expression, target, out address);

            case BoundUnaryExpression unary when unary.OperatorToken.Kind == SyntaxKind.AmpersandToken:
                return TryEvaluatePlace(unary.Operand, target, out address);

            case BoundConditionalExpression conditional:
                return IntegerConstantEvaluator.TryGetTruth(conditional.Condition, target) is bool condition &&
                    TryEvaluate(condition ? conditional.WhenTrue : conditional.WhenFalse, target, out address);

            case BoundBinaryExpression binary when binary.OperatorToken.Kind is SyntaxKind.PlusToken or SyntaxKind.MinusToken:
                return TryOffset(binary.Left, binary.Right, binary.OperatorToken.Kind == SyntaxKind.MinusToken,
                    binary.Type.Type is PointerType pointer ? pointer.PointeeType : null, target, out address);

            default:
                return false;
        }
    }

    private static bool TryEvaluatePlace(BoundExpression expression, TargetInfo target, out StaticAddress address)
    {
        address = default;
        switch (expression)
        {
            case BoundNameExpression name when name.Symbol is FunctionSymbol ||
                name.Symbol is VariableSymbol variable && variable.StorageClass is not (StorageClass.Auto or StorageClass.Register or StorageClass.ThreadLocal):
            case BoundLiteralExpression literal when literal.ConstantValue is string:
            case BoundCompoundLiteralExpression:
                address = new StaticAddress(expression, 0);
                return true;

            case BoundParenthesizedExpression parenthesized:
                return TryEvaluatePlace(parenthesized.Expression, target, out address);

            case BoundConversionExpression conversion when conversion.ConversionKind == BoundConversionKind.Identity:
                return TryEvaluatePlace(conversion.Expression, target, out address);

            case BoundUnaryExpression unary when unary.OperatorToken.Kind == SyntaxKind.StarToken:
                return TryEvaluate(unary.Operand, target, out address);

            case BoundElementAccessExpression element:
                return element.Index is not null && TryOffset(element.Expression, element.Index, subtracts: false, element.Type, target, out address);

            case BoundMemberAccessExpression member when member.Field is not null:
                if (member.OperatorToken.Kind == SyntaxKind.ArrowToken
                        ? !TryEvaluate(member.Expression, target, out address)
                        : !TryEvaluatePlace(member.Expression, target, out address))
                    return false;
                address = address with { Offset = unchecked(address.Offset + target.GetFieldPlacement(member.Field).ByteOffset) };
                return true;

            default:
                return false;
        }
    }

    // Either operand of a sum may be the pointer, and an integer as wide as one may carry an address too
    private static bool TryOffset(BoundExpression left, BoundExpression right, bool subtracts, QualifiedType? pointee, TargetInfo target, out StaticAddress address)
    {
        address = default;
        int stride = 1;
        if (pointee is QualifiedType type && !TryGetStride(type, target, out stride) ||
            !TryEvaluate(left, target, out StaticAddress first) || !TryEvaluate(right, target, out StaticAddress second))
            return false;
        if (pointee is not null && right.Type.Type is PointerType || pointee is null && first.Root is null)
            (first, second) = subtracts ? (first, second) : (second, first);
        if (second.Root is not null)
            return false;

        long distance = unchecked(second.Offset * stride);
        address = first with { Offset = unchecked(subtracts ? first.Offset - distance : first.Offset + distance) };
        return true;
    }
}
