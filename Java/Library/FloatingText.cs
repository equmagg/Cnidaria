using System;

namespace Cnidaria.Java.Runtime;

///<summary>Converts floating-point numbers to text like Double.toString and Float.toString</summary>
///<remarks>The text has the fewest digits that identify the number, but at least two, and is the closest such text to the number</remarks>
internal static class FloatingText
{
    // 2^53 * 10^324 has 1130 bits, the scaling needs a few more
    private const int WordCount = 37;

    public static string ToString(double value)
    {
        long bits = BitConverter.DoubleToInt64Bits(value);
        return ToString(bits < 0, (ulong)bits & ((1UL << 52) - 1), (int)(bits >> 52) & 0x7FF, fractionBits: 52, maxExponent: 0x7FF);
    }

    public static string ToString(float value)
    {
        int bits = BitConverter.SingleToInt32Bits(value);
        return ToString(bits < 0, (uint)bits & ((1U << 23) - 1), (bits >> 23) & 0xFF, fractionBits: 23, maxExponent: 0xFF);
    }

    private static string ToString(bool isNegative, ulong fraction, int biasedExponent, int fractionBits, int maxExponent)
    {
        if (biasedExponent == maxExponent)
            return fraction != 0 ? "NaN" : isNegative ? "-Infinity" : "Infinity";
        if (biasedExponent == 0 && fraction == 0)
            return isNegative ? "-0.0" : "0.0";

        // The number is mantissa * 2^exponent
        ulong mantissa = biasedExponent == 0 ? fraction : fraction | 1UL << fractionBits;
        int exponent = (biasedExponent == 0 ? 1 : biasedExponent) - (maxExponent >> 1) - fractionBits;
        ulong digits = GetDigits(mantissa, exponent, isLowerGapNarrow: fraction == 0 && biasedExponent > 1, out int decimalExponent);
        return Format(isNegative, digits, decimalExponent);
    }

    ///<summary>Generates the digits one by one with exact integers, after Steele and White</summary>
    ///<param name="isLowerGapNarrow">The next smaller number is only half as far away as the next larger one</param>
    ///<param name="decimalExponent">The number is about digits * 10^decimalExponent</param>
    private static ulong GetDigits(ulong mantissa, int exponent, bool isLowerGapNarrow, out int decimalExponent)
    {
        // The number is remainder / scale, and the gaps are the distances to the midpoints between it and its neighbours
        uint[] remainder = new uint[WordCount];
        uint[] scale = new uint[WordCount];
        uint[] lowerGap = new uint[WordCount];
        uint[] upperGap = new uint[WordCount];
        int narrow = isLowerGapNarrow ? 1 : 0;
        int positive = exponent > 0 ? exponent : 0;
        remainder[0] = (uint)mantissa;
        remainder[1] = (uint)(mantissa >> 32);
        ShiftLeft(remainder, positive + 1 + narrow);
        scale[0] = 1;
        ShiftLeft(scale, positive - exponent + 1 + narrow);
        lowerGap[0] = 1;
        ShiftLeft(lowerGap, positive);
        upperGap[0] = 1;
        ShiftLeft(upperGap, positive + narrow);

        int binaryExponent = exponent - 1;
        for (ulong rest = mantissa; rest != 0; rest >>= 1)
            binaryExponent++;

        // 78913 / 2^18 is log10(2), exact enough for every exponent of a double
        int position = (binaryExponent * 78913 >> 18) + 1;
        for (int i = 0; i < position; i++)
            Multiply(scale, 10);
        for (int i = position; i < 0; i++)
        {
            Multiply(remainder, 10);
            Multiply(lowerGap, 10);
            Multiply(upperGap, 10);
        }

        // The midpoints themselves round to an even mantissa
        bool isEven = (mantissa & 1) == 0;
        if (IsAboveScale(remainder, upperGap, scale, isEven))
        {
            Multiply(scale, 10);
            position++;
        }

        ulong digits = 0;
        while (true)
        {
            Multiply(remainder, 10);
            Multiply(lowerGap, 10);
            Multiply(upperGap, 10);
            position--;

            uint digit = 0;
            while (Compare(remainder, scale) >= 0)
            {
                Subtract(remainder, scale);
                digit++;
            }

            digits = digits * 10 + digit;
            if (digits < 10)
                continue;

            int order = Compare(remainder, lowerGap);
            bool canRoundDown = order < 0 || order == 0 && isEven;
            bool canRoundUp = IsAboveScale(remainder, upperGap, scale, isEven);
            if (!canRoundDown && !canRoundUp)
                continue;

            if (canRoundDown && canRoundUp)
            {
                ShiftLeft(remainder, 1);
                order = Compare(remainder, scale);
                canRoundUp = order > 0 || order == 0 && (digits & 1) != 0;
            }

            decimalExponent = position;
            return canRoundUp ? digits + 1 : digits;
        }
    }

    private static string Format(bool isNegative, ulong digits, int decimalExponent)
    {
        while (digits % 10 == 0)
        {
            digits /= 10;
            decimalExponent++;
        }

        char[] reversed = new char[20];
        int count = 0;
        for (; digits != 0; digits /= 10)
            reversed[count++] = (char)('0' + (int)(digits % 10));

        // The number is 0.DIGITS * 10^pointPosition
        int pointPosition = count + decimalExponent;
        bool isScientific = pointPosition <= -3 || pointPosition > 7;
        int integerDigits = isScientific ? 1 : pointPosition;

        char[] text = new char[32];
        int length = 0;
        if (isNegative)
            text[length++] = '-';
        if (integerDigits <= 0)
            text[length++] = '0';
        for (int i = 0; i < integerDigits; i++)
            text[length++] = i < count ? reversed[count - 1 - i] : '0';

        text[length++] = '.';
        for (int i = integerDigits; i < 0; i++)
            text[length++] = '0';
        for (int i = integerDigits > 0 ? integerDigits : 0; i < count; i++)
            text[length++] = reversed[count - 1 - i];
        if (integerDigits >= count)
            text[length++] = '0';
        if (!isScientific)
            return new string(text, 0, length);

        int exponent = pointPosition - 1;
        text[length++] = 'E';
        if (exponent < 0)
        {
            text[length++] = '-';
            exponent = -exponent;
        }

        if (exponent >= 100)
            text[length++] = (char)('0' + exponent / 100);
        if (exponent >= 10)
            text[length++] = (char)('0' + exponent / 10 % 10);
        text[length++] = (char)('0' + exponent % 10);
        return new string(text, 0, length);
    }

    // Unsigned integers of a fixed size, the lowest word comes first

    private static void Multiply(uint[] number, uint factor)
    {
        ulong carry = 0;
        for (int i = 0; i < number.Length; i++)
        {
            carry += (ulong)number[i] * factor;
            number[i] = (uint)carry;
            carry >>= 32;
        }
    }

    private static void ShiftLeft(uint[] number, int count)
    {
        int words = count >> 5;
        int bits = count & 31;
        for (int i = number.Length - 1; i >= 0; i--)
        {
            ulong pair = i >= words ? (ulong)number[i - words] << 32 : 0;
            if (i > words)
                pair |= number[i - words - 1];

            number[i] = (uint)(pair << bits >> 32);
        }
    }

    private static void Subtract(uint[] number, uint[] other)
    {
        long borrow = 0;
        for (int i = 0; i < number.Length; i++)
        {
            borrow += (long)number[i] - other[i];
            number[i] = (uint)borrow;
            borrow >>= 32;
        }
    }

    private static int Compare(uint[] number, uint[] other)
    {
        for (int i = number.Length - 1; i >= 0; i--)
        {
            if (number[i] != other[i])
                return number[i] < other[i] ? -1 : 1;
        }

        return 0;
    }

    private static bool IsAboveScale(uint[] remainder, uint[] gap, uint[] scale, bool orEqual)
    {
        ulong carry = 0;
        int order = 0;
        for (int i = 0; i < remainder.Length; i++)
        {
            carry += (ulong)remainder[i] + gap[i];
            uint word = (uint)carry;
            if (word != scale[i])
                order = word < scale[i] ? -1 : 1;
            carry >>= 32;
        }

        return order > 0 || order == 0 && orEqual;
    }
}
