using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace Cnidaria;

///<summary>Describes a source diagnostic</summary>
public interface IDiagnostic
{
    DiagnosticSeverity Severity { get; }
    string Message { get; }
    TextSpan Position { get; }
    string GetMessage(string source);
}

///<summary>Represents a source range</summary>
public readonly struct TextSpan
{
    public readonly int Start;
    public readonly int Length;

    public int End => Start + Length;

    public TextSpan(int start, int length)
    {
        Start = start;
        Length = length;
    }

    public static bool operator ==(TextSpan left, TextSpan right) => left.Start == right.Start && left.Length == right.Length;
    public static bool operator !=(TextSpan left, TextSpan right) => !(left == right);
    public override string ToString() => $"[{Start}..{End})";
    public string ToString(string souce)
    {
        var res = GetLineAndColumn(souce, Start);
        return $"[{res.line}, {res.column}]";
    }
    public override bool Equals(object? obj)
    {
        return obj != null && obj is TextSpan t && t.Start == this.Start && t.Length == this.Length;
    }
    public override int GetHashCode()
    {
        return HashCode.Combine(Start, Length);
    }

    public static (int line, int column) GetLineAndColumn(string text, int index)
    {
        if (text == null)
            throw new ArgumentNullException(nameof(text));

        if ((uint)index > (uint)text.Length)
            throw new ArgumentOutOfRangeException(nameof(index));

        int line = 1;
        int column = 1;

        for (int i = 0; i < index; i++)
        {
            char c = text[i];

            if (c == '\n')
            {
                line++;
                column = 1;
            }
            else if (c == '\r')
            {
                line++;
                column = 1;

                if (i + 1 < index && text[i + 1] == '\n')
                    i++;
            }
            else
            {
                column++;
            }
        }

        return (line, column);
    }
}


public enum SyntaxColor : byte
{

}
public readonly struct ColorSpan
{
    public TextSpan Span { get; }
    public SyntaxColor Color { get; }
    public ColorSpan(TextSpan span, SyntaxColor color)
    {
        Span = span;
        Color = color;
    }
    public bool Equals(ColorSpan other)
        => other.Span.Start == this.Span.Start && other.Span.Length == this.Span.Length && other.Color == this.Color;

    public override bool Equals(object? obj) => obj is ColorSpan other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Span, Color);
    public static bool operator ==(ColorSpan left, ColorSpan right) => left.Equals(right);
    public static bool operator !=(ColorSpan left, ColorSpan right) => !left.Equals(right);
}

///<summary>Reads floating-point literals, a float is rounded once from the source digits</summary>
internal static class FloatingLiteral
{
    ///<summary>Reads a decimal literal, or a hexadecimal one with a 0x prefix, without its suffix</summary>
    public static bool TryParse(ReadOnlySpan<char> text, bool isFloat, out double value)
    {
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return TryParseHexadecimal(text[2..], isFloat, out value);

        if (!isFloat)
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

        bool isParsed = float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float single);
        value = single;
        return isParsed;
    }

    private static bool TryParseHexadecimal(ReadOnlySpan<char> text, bool isFloat, out double value)
    {
        value = 0;
        int exponentStart = text.IndexOfAny('p', 'P');
        if (exponentStart < 0 || !TryParseExponent(text[(exponentStart + 1)..], out long exponent))
            return false;

        ulong significand = 0;
        bool hasDigits = false;
        bool isFraction = false;
        foreach (char c in text[..exponentStart])
        {
            if (c == '.' && !isFraction)
            {
                isFraction = true;
                continue;
            }

            if (!char.IsAsciiHexDigit(c))
                return false;

            hasDigits = true;
            uint digit = char.IsAsciiDigit(c) ? (uint)(c - '0') : (uint)((c | 0x20) - 'a' + 10);
            if (significand >> 60 == 0)
            {
                significand = (significand << 4) | digit;
                exponent -= isFraction ? 4 : 0;
            }
            else
            {
                // Digits past the kept bits only decide which way the value rounds
                significand |= digit != 0 ? 1u : 0u;
                exponent += isFraction ? 0 : 4;
            }
        }

        if (hasDigits && significand != 0)
            value = Round(significand, exponent, isFloat);

        return hasDigits;
    }

    private static bool TryParseExponent(ReadOnlySpan<char> text, out long exponent)
    {
        // Far beyond what the digits of any source text can compensate
        const long Limit = 1L << 40;

        exponent = 0;
        bool isNegative = text.StartsWith('-');
        if (isNegative || text.StartsWith('+'))
            text = text[1..];

        foreach (char c in text)
        {
            if (!char.IsAsciiDigit(c))
                return false;

            exponent = Math.Min(exponent * 10 + (c - '0'), Limit);
        }

        if (isNegative)
            exponent = -exponent;

        return !text.IsEmpty;
    }

    private static double Round(ulong significand, long exponent, bool isFloat)
    {
        int precision = isFloat ? 24 : 53;
        int minExponent = isFloat ? -126 : -1022;
        int maxExponent = isFloat ? 127 : 1023;

        int leadingZeros = BitOperations.LeadingZeroCount(significand);
        significand <<= leadingZeros;
        exponent += 63 - leadingZeros;
        if (exponent > maxExponent)
            return double.PositiveInfinity;

        // Subnormal values keep fewer bits
        long keptBits = Math.Min(precision, precision + exponent - minExponent);
        if (keptBits < 0)
            return 0;

        ulong kept = keptBits == 0 ? 0 : significand >> (int)(64 - keptBits);
        ulong rest = significand << (int)keptBits;
        const ulong Half = 1UL << 63;
        if (rest > Half || (rest == Half && (kept & 1) != 0))
            kept++;

        double value = Math.ScaleB((double)kept, (int)(exponent - keptBits + 1));
        return isFloat ? (float)value : value;
    }
}
internal static class SetExtensions
{
    // HashSet.UnionWith of .NET 11 can throw when removals have emptied the set
    internal static void AddRange<T>(this HashSet<T> set, HashSet<T> items)
    {
        foreach (T item in items)
            set.Add(item);
    }
}
