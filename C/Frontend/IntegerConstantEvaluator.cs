using System;
using System.Numerics;

namespace Cnidaria.C;

/// <summary>Evaluates integer constant expressions in the type C gives each operand</summary>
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

        while (expression is BoundConversionExpression or BoundParenthesizedExpression or BoundCastExpression)
        {
            expression = expression switch
            {
                BoundConversionExpression conversion => conversion.Expression,
                BoundParenthesizedExpression parenthesized => parenthesized.Expression,
                _ => ((BoundCastExpression)expression).Expression,
            };
        }

        return expression.ConstantValue switch
        {
            bool boolean => boolean,
            float single => single != 0,
            double dbl => dbl != 0,
            decimal dec => dec != 0,
            _ => null,
        };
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
                return TryGetTruth(conditional.Condition, target) is { } condition &&
                    TryEvaluateOperand(condition ? conditional.WhenTrue : conditional.WhenFalse, target, out value);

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
        if (GimpleTypes.IsIntegerLike(destination) && target.SizeOf(destination) == 16 && GimpleTypes.IsFloating(operand.Type))
        {
            double? floating = operand.ConstantValue switch
            {
                float single => single,
                double dbl => dbl,
                _ => null,
            };
            if (floating is double number && double.IsFinite(number))
            {
                value = new BigInteger(number);
                return value >= (GimpleTypes.IsSigned(destination, target) ? -(BigInteger.One << 127) : BigInteger.Zero) &&
                    value < (BigInteger.One << (GimpleTypes.IsSigned(destination, target) ? 127 : 128));
            }
        }
        return TryEvaluateOperand(operand, target, out value);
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
            case SyntaxKind.BangToken:
                value = operand == 0 ? 1 : 0;
                return true;
            default:
                return false;
        }
    }

    private static bool TryEvaluateBinary(BoundBinaryExpression expression, TargetInfo target, out BigInteger value)
    {
        value = 0;
        var kind = expression.OperatorToken.Kind;
        if (!TryEvaluateOperand(expression.Left, target, out var left))
            return false;

        if (kind is SyntaxKind.AmpersandAmpersandToken or SyntaxKind.PipePipeToken &&
            (left != 0) == (kind == SyntaxKind.PipePipeToken))
        {
            value = left != 0 ? 1 : 0;
            return true;
        }

        if (!TryEvaluateOperand(expression.Right, target, out var right))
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
            case SyntaxKind.AmpersandAmpersandToken:
            case SyntaxKind.PipePipeToken:
                value = right != 0 ? 1 : 0;
                return true;
            case SyntaxKind.CommaToken:
                value = right;
                return true;
            default:
                return false;
        }
    }
}
