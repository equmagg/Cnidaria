using System;
using System.Globalization;
using Cnidaria.Cs;
using Cnidaria.Java.Runtime;

namespace Cnidaria.Java;

///<summary>Evaluates constant expressions with the semantics of the Java runtime</summary>
///<remarks>Values are boxed as the system type that stands for their Java type, so a Java byte is an sbyte</remarks>
internal static class ConstantFolder
{
    public static Optional<object> Convert(Optional<object> constant, TypeSymbol type)
    {
        if (!constant.HasValue)
            return constant;
        if (constant.Value is string or bool)
            return (constant.Value is string ? TypeFacts.IsString(type) : TypeFacts.IsBoolean(type)) ? constant : default;

        return Convert(constant.Value, type.SpecialType) is object value ? new Optional<object>(value) : default;
    }

    private static object? Convert(object value, SpecialType type)
    {
        if (value is float or double)
        {
            double number = value is float single ? single : (double)value;
            return type switch
            {
                SpecialType.System_Single => value is float ? value : (float)number,
                SpecialType.System_Double => number,
                // Java goes through int for the types smaller than int
                SpecialType.System_Int8 => unchecked((sbyte)ToInt(number)),
                SpecialType.System_UInt8 => unchecked((byte)ToInt(number)),
                SpecialType.System_Int16 => unchecked((short)ToInt(number)),
                SpecialType.System_UInt16 => unchecked((ushort)ToInt(number)),
                SpecialType.System_Char => unchecked((char)ToInt(number)),
                SpecialType.System_Int32 => ToInt(number),
                SpecialType.System_UInt32 => ToUnsignedInt(number),
                SpecialType.System_Int64 => ToLong(number),
                SpecialType.System_UInt64 => ToUnsignedLong(number),
                _ => null,
            };
        }

        long bits = ToBits(value);
        return type switch
        {
            SpecialType.System_Int8 => unchecked((sbyte)bits),
            SpecialType.System_UInt8 => unchecked((byte)bits),
            SpecialType.System_Int16 => unchecked((short)bits),
            SpecialType.System_UInt16 => unchecked((ushort)bits),
            SpecialType.System_Char => unchecked((char)bits),
            SpecialType.System_Int32 => unchecked((int)bits),
            SpecialType.System_UInt32 => unchecked((uint)bits),
            SpecialType.System_Int64 => bits,
            SpecialType.System_UInt64 => unchecked((ulong)bits),
            SpecialType.System_Single => value is ulong unsigned ? (float)unsigned : (float)bits,
            SpecialType.System_Double => value is ulong unsigned ? (double)unsigned : (double)bits,
            _ => null,
        };
    }

    private static int ToInt(double value)
        => double.IsNaN(value) ? 0 : value >= int.MaxValue ? int.MaxValue : value <= int.MinValue ? int.MinValue : (int)value;

    private static long ToLong(double value)
        => double.IsNaN(value) ? 0 : value >= long.MaxValue ? long.MaxValue : value <= long.MinValue ? long.MinValue : (long)value;

    private static uint ToUnsignedInt(double value)
        => double.IsNaN(value) || value <= 0 ? 0 : value >= uint.MaxValue ? uint.MaxValue : (uint)value;

    private static ulong ToUnsignedLong(double value)
        => double.IsNaN(value) || value <= 0 ? 0 : value >= ulong.MaxValue ? ulong.MaxValue : (ulong)value;

    private static long ToBits(object value) => value switch
    {
        sbyte number => number,
        byte number => number,
        short number => number,
        ushort number => number,
        char number => number,
        int number => number,
        uint number => number,
        long number => number,
        ulong number => unchecked((long)number),
        _ => throw new ArgumentException($"Not an integral constant: {value.GetType()}", nameof(value)),
    };

    ///<summary>Whether an integral constant keeps its value in an integral type</summary>
    public static bool IsInRange(object value, TypeSymbol type)
    {
        Int128 number = value is ulong unsigned ? unsigned : ToBits(value);
        int bits = TypeFacts.IntegerBits(type);
        return TypeFacts.IsUnsigned(type)
            ? number >= 0 && number < Int128.One << bits
            : number >= -(Int128.One << (bits - 1)) && number < Int128.One << (bits - 1);
    }

    public static Optional<object> Unary(BoundUnaryOperatorKind operatorKind, Optional<object> operand)
    {
        if (!operand.HasValue)
            return default;

        object? result = (operatorKind, operand.Value) switch
        {
            (BoundUnaryOperatorKind.UnaryPlus, _) => operand.Value,
            (BoundUnaryOperatorKind.LogicalNot, bool value) => !value,
            (BoundUnaryOperatorKind.UnaryMinus, int value) => unchecked(-value),
            (BoundUnaryOperatorKind.UnaryMinus, long value) => unchecked(-value),
            (BoundUnaryOperatorKind.UnaryMinus, float value) => -value,
            (BoundUnaryOperatorKind.UnaryMinus, double value) => -value,
            (BoundUnaryOperatorKind.BitwiseNot, int value) => ~value,
            (BoundUnaryOperatorKind.BitwiseNot, uint value) => ~value,
            (BoundUnaryOperatorKind.BitwiseNot, long value) => ~value,
            (BoundUnaryOperatorKind.BitwiseNot, ulong value) => ~value,
            _ => null,
        };
        return result is null ? default : new Optional<object>(result);
    }

    ///<summary>Folds an operator whose operands are promoted, except for shifts and string concatenation</summary>
    ///<remarks>An integer division by zero is not a constant expression, it throws at run time</remarks>
    public static Optional<object> Binary(BoundBinaryOperatorKind operatorKind, Optional<object> leftConstant, Optional<object> rightConstant)
    {
        if (!leftConstant.HasValue || !rightConstant.HasValue)
            return default;

        object left = leftConstant.Value;
        object right = rightConstant.Value;
        object? result = operatorKind switch
        {
            BoundBinaryOperatorKind.StringConcatenation => ToText(left) + ToText(right),
            BoundBinaryOperatorKind.LeftShift or BoundBinaryOperatorKind.RightShift or BoundBinaryOperatorKind.UnsignedRightShift
                => Shift(operatorKind, left, unchecked((int)ToBits(right))),
            _ => (left, right) switch
            {
                (int x, int y) => Int(operatorKind, x, y),
                (uint x, uint y) => UnsignedInt(operatorKind, x, y),
                (long x, long y) => Long(operatorKind, x, y),
                (ulong x, ulong y) => UnsignedLong(operatorKind, x, y),
                (float x, float y) => Float(operatorKind, x, y),
                (double x, double y) => Double(operatorKind, x, y),
                (bool x, bool y) => Boolean(operatorKind, x, y),
                // Two constant strings are the same interned object exactly when they are equal
                (string x, string y) => operatorKind switch
                {
                    BoundBinaryOperatorKind.Equals => x == y,
                    BoundBinaryOperatorKind.NotEquals => x != y,
                    _ => null,
                },
                _ => null,
            },
        };
        return result is null ? default : new Optional<object>(result);
    }

    // The system operators mask the distance like Java, by 31 or by 63
    private static object? Shift(BoundBinaryOperatorKind operatorKind, object left, int distance) => (operatorKind, left) switch
    {
        (BoundBinaryOperatorKind.LeftShift, int value) => value << distance,
        (BoundBinaryOperatorKind.LeftShift, uint value) => value << distance,
        (BoundBinaryOperatorKind.LeftShift, long value) => value << distance,
        (BoundBinaryOperatorKind.LeftShift, ulong value) => value << distance,
        (BoundBinaryOperatorKind.RightShift, int value) => value >> distance,
        (BoundBinaryOperatorKind.RightShift, long value) => value >> distance,
        (BoundBinaryOperatorKind.UnsignedRightShift, int value) => value >>> distance,
        (BoundBinaryOperatorKind.UnsignedRightShift, long value) => value >>> distance,
        (_, uint value) => value >> distance,
        (_, ulong value) => value >> distance,
        _ => null,
    };

    private static object? Int(BoundBinaryOperatorKind operatorKind, int x, int y) => operatorKind switch
    {
        BoundBinaryOperatorKind.Add => unchecked(x + y),
        BoundBinaryOperatorKind.Subtract => unchecked(x - y),
        BoundBinaryOperatorKind.Multiply => unchecked(x * y),
        BoundBinaryOperatorKind.Divide => y == 0 ? null : y == -1 ? unchecked(-x) : x / y,
        BoundBinaryOperatorKind.Modulo => y == 0 ? null : y == -1 ? 0 : x % y,
        BoundBinaryOperatorKind.BitwiseAnd => x & y,
        BoundBinaryOperatorKind.BitwiseOr => x | y,
        BoundBinaryOperatorKind.ExclusiveOr => x ^ y,
        _ => Compare(operatorKind, x.CompareTo(y)),
    };

    private static object? UnsignedInt(BoundBinaryOperatorKind operatorKind, uint x, uint y) => operatorKind switch
    {
        BoundBinaryOperatorKind.Add => unchecked(x + y),
        BoundBinaryOperatorKind.Subtract => unchecked(x - y),
        BoundBinaryOperatorKind.Multiply => unchecked(x * y),
        BoundBinaryOperatorKind.Divide => y == 0 ? null : x / y,
        BoundBinaryOperatorKind.Modulo => y == 0 ? null : x % y,
        BoundBinaryOperatorKind.BitwiseAnd => x & y,
        BoundBinaryOperatorKind.BitwiseOr => x | y,
        BoundBinaryOperatorKind.ExclusiveOr => x ^ y,
        _ => Compare(operatorKind, x.CompareTo(y)),
    };

    private static object? Long(BoundBinaryOperatorKind operatorKind, long x, long y) => operatorKind switch
    {
        BoundBinaryOperatorKind.Add => unchecked(x + y),
        BoundBinaryOperatorKind.Subtract => unchecked(x - y),
        BoundBinaryOperatorKind.Multiply => unchecked(x * y),
        BoundBinaryOperatorKind.Divide => y == 0 ? null : y == -1 ? unchecked(-x) : x / y,
        BoundBinaryOperatorKind.Modulo => y == 0 ? null : y == -1 ? 0L : x % y,
        BoundBinaryOperatorKind.BitwiseAnd => x & y,
        BoundBinaryOperatorKind.BitwiseOr => x | y,
        BoundBinaryOperatorKind.ExclusiveOr => x ^ y,
        _ => Compare(operatorKind, x.CompareTo(y)),
    };

    private static object? UnsignedLong(BoundBinaryOperatorKind operatorKind, ulong x, ulong y) => operatorKind switch
    {
        BoundBinaryOperatorKind.Add => unchecked(x + y),
        BoundBinaryOperatorKind.Subtract => unchecked(x - y),
        BoundBinaryOperatorKind.Multiply => unchecked(x * y),
        BoundBinaryOperatorKind.Divide => y == 0 ? null : x / y,
        BoundBinaryOperatorKind.Modulo => y == 0 ? null : x % y,
        BoundBinaryOperatorKind.BitwiseAnd => x & y,
        BoundBinaryOperatorKind.BitwiseOr => x | y,
        BoundBinaryOperatorKind.ExclusiveOr => x ^ y,
        _ => Compare(operatorKind, x.CompareTo(y)),
    };

    private static object? Compare(BoundBinaryOperatorKind operatorKind, int order) => operatorKind switch
    {
        BoundBinaryOperatorKind.Equals => order == 0,
        BoundBinaryOperatorKind.NotEquals => order != 0,
        BoundBinaryOperatorKind.LessThan => order < 0,
        BoundBinaryOperatorKind.LessThanOrEqual => order <= 0,
        BoundBinaryOperatorKind.GreaterThan => order > 0,
        BoundBinaryOperatorKind.GreaterThanOrEqual => order >= 0,
        _ => null,
    };

    private static object? Float(BoundBinaryOperatorKind operatorKind, float x, float y) => operatorKind switch
    {
        BoundBinaryOperatorKind.Add => (float)(x + y),
        BoundBinaryOperatorKind.Subtract => (float)(x - y),
        BoundBinaryOperatorKind.Multiply => (float)(x * y),
        BoundBinaryOperatorKind.Divide => (float)(x / y),
        BoundBinaryOperatorKind.Modulo => (float)(x % y),
        _ => CompareFloating(operatorKind, x, y),
    };

    private static object? Double(BoundBinaryOperatorKind operatorKind, double x, double y) => operatorKind switch
    {
        BoundBinaryOperatorKind.Add => x + y,
        BoundBinaryOperatorKind.Subtract => x - y,
        BoundBinaryOperatorKind.Multiply => x * y,
        BoundBinaryOperatorKind.Divide => x / y,
        BoundBinaryOperatorKind.Modulo => x % y,
        _ => CompareFloating(operatorKind, x, y),
    };

    private static object? CompareFloating(BoundBinaryOperatorKind operatorKind, double x, double y) => operatorKind switch
    {
        BoundBinaryOperatorKind.Equals => x == y,
        BoundBinaryOperatorKind.NotEquals => x != y,
        BoundBinaryOperatorKind.LessThan => x < y,
        BoundBinaryOperatorKind.LessThanOrEqual => x <= y,
        BoundBinaryOperatorKind.GreaterThan => x > y,
        BoundBinaryOperatorKind.GreaterThanOrEqual => x >= y,
        _ => null,
    };

    private static object? Boolean(BoundBinaryOperatorKind operatorKind, bool x, bool y) => operatorKind switch
    {
        BoundBinaryOperatorKind.LogicalAnd or BoundBinaryOperatorKind.BitwiseAnd => x && y,
        BoundBinaryOperatorKind.LogicalOr or BoundBinaryOperatorKind.BitwiseOr => x || y,
        BoundBinaryOperatorKind.ExclusiveOr or BoundBinaryOperatorKind.NotEquals => x != y,
        BoundBinaryOperatorKind.Equals => x == y,
        _ => null,
    };

    ///<summary>Converts a constant to the text that Java concatenates</summary>
    public static string ToText(object value) => value switch
    {
        string text => text,
        bool flag => flag ? "true" : "false",
        char character => character.ToString(),
        float number => FloatingText.ToString(number),
        double number => FloatingText.ToString(number),
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => throw new ArgumentException($"Not a constant: {value.GetType()}", nameof(value)),
    };
}
