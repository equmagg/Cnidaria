using System.Globalization;
using Cnidaria.Java.Runtime;

// The static classes named after Object, String, Throwable and the wrappers hold the Java members of the system types that stand for them
namespace java.lang;

public static class Object
{
    public static bool equals(this object self, object other) => self switch
    {
        float value => other is float number && RuntimeSupport.AreEqual(value, number),
        double value => other is double number && RuntimeSupport.AreEqual(value, number),
        _ => self.Equals(other),
    };

    public static string toString(this object self) => self switch
    {
        bool value => Boolean.toString(value),
        float value => Float.toString(value),
        double value => Double.toString(value),
        _ => self.ToString(),
    };

    public static int hashCode(this object self) => self switch
    {
        string value => String.hashCode(value),
        bool value => Boolean.hashCode(value),
        sbyte value => value,
        short value => value,
        char value => value,
        int value => value,
        long value => Long.hashCode(value),
        float value => Float.hashCode(value),
        double value => Double.hashCode(value),
        _ => self.GetHashCode(),
    };
}

public static class String
{
    public static int length(this string self) => self.Length;
    public static bool isEmpty(this string self) => self.Length == 0;
    public static bool isBlank(this string self) => strip(self).Length == 0;

    public static char charAt(this string self, int index)
    {
        if ((uint)index >= (uint)self.Length)
            throw new StringIndexOutOfBoundsException($"Index {index} out of bounds for length {self.Length}");

        return self[index];
    }

    public static string substring(this string self, int beginIndex) => substring(self, beginIndex, self.Length);

    public static string substring(this string self, int beginIndex, int endIndex)
    {
        if (beginIndex < 0 || beginIndex > endIndex || endIndex > self.Length)
            throw new StringIndexOutOfBoundsException($"Range [{beginIndex}, {endIndex}) out of bounds for length {self.Length}");

        return self.Substring(beginIndex, endIndex - beginIndex);
    }

    public static int indexOf(this string self, int ch) => indexOf(self, ch, 0);

    public static int indexOf(this string self, int ch, int fromIndex)
    {
        for (int i = fromIndex < 0 ? 0 : fromIndex; i < self.Length; i++)
        {
            if (codePointAt(self, i) == ch)
                return i;
        }

        return -1;
    }

    public static int indexOf(this string self, string text) => indexOf(self, text, 0);

    public static int indexOf(this string self, string text, int fromIndex)
    {
        for (int i = fromIndex < 0 ? 0 : fromIndex; i <= self.Length - text.Length; i++)
        {
            if (regionMatches(self, i, text))
                return i;
        }

        return -1;
    }

    public static int lastIndexOf(this string self, int ch)
    {
        for (int i = self.Length - 1; i >= 0; i--)
        {
            if (codePointAt(self, i) == ch)
                return i;
        }

        return -1;
    }

    public static int lastIndexOf(this string self, string text)
    {
        for (int i = self.Length - text.Length; i >= 0; i--)
        {
            if (regionMatches(self, i, text))
                return i;
        }

        return -1;
    }

    public static int codePointAt(this string self, int index)
    {
        char high = charAt(self, index);
        if (char.IsHighSurrogate(high) && index + 1 < self.Length && char.IsLowSurrogate(self[index + 1]))
            return 0x10000 + ((high - 0xD800) << 10) + (self[index + 1] - 0xDC00);

        return high;
    }

    public static bool contains(this string self, string text) => indexOf(self, text, 0) >= 0;
    public static bool startsWith(this string self, string prefix) => regionMatches(self, 0, prefix);
    public static bool endsWith(this string self, string suffix) => regionMatches(self, self.Length - suffix.Length, suffix);

    private static bool regionMatches(string self, int start, string text)
    {
        if (start < 0 || start > self.Length - text.Length)
            return false;

        for (int i = 0; i < text.Length; i++)
        {
            if (self[start + i] != text[i])
                return false;
        }

        return true;
    }

    public static bool equals(this string self, object other)
        => self.Length >= 0 && other is string text && string.Equals(self, text);

    public static bool equalsIgnoreCase(this string self, string other)
    {
        if (other is null || other.Length != self.Length)
            return false;

        for (int i = 0; i < self.Length; i++)
        {
            char left = char.ToUpperInvariant(self[i]);
            char right = char.ToUpperInvariant(other[i]);
            if (left != right && char.ToLowerInvariant(left) != char.ToLowerInvariant(right))
                return false;
        }

        return true;
    }

    public static int compareTo(this string self, string other)
    {
        int length = self.Length < other.Length ? self.Length : other.Length;
        for (int i = 0; i < length; i++)
        {
            if (self[i] != other[i])
                return self[i] - other[i];
        }

        return self.Length - other.Length;
    }

    public static int hashCode(this string self)
    {
        int hash = 0;
        for (int i = 0; i < self.Length; i++)
            hash = unchecked(31 * hash + self[i]);

        return hash;
    }

    public static string toString(this string self) => self.Length == 0 ? "" : self;
    public static string concat(this string self, string text) => text.Length == 0 ? self : self + text;
    public static string replace(this string self, char oldChar, char newChar) => self.Replace(oldChar, newChar);

    public static string replace(this string self, string target, string replacement)
    {
        if (target.Length != 0)
            return self.Replace(target, valueOf((object)replacement));

        var builder = new StringBuilder(replacement);
        for (int i = 0; i < self.Length; i++)
            builder.append(self[i]).append(replacement);

        return builder.ToString();
    }

    public static string trim(this string self)
    {
        int start = 0;
        int end = self.Length;
        while (start < end && self[start] <= ' ')
            start++;
        while (start < end && self[end - 1] <= ' ')
            end--;

        return self.Substring(start, end - start);
    }

    public static string strip(this string self)
    {
        int start = 0;
        int end = self.Length;
        while (start < end && Character.isWhitespace(self[start]))
            start++;
        while (start < end && Character.isWhitespace(self[end - 1]))
            end--;

        return self.Substring(start, end - start);
    }

    public static string toUpperCase(this string self) => self.ToUpperInvariant();
    public static string toLowerCase(this string self) => self.ToLowerInvariant();
    public static char[] toCharArray(this string self) => self.ToCharArray();

    public static string repeat(this string self, int count)
    {
        if (count < 0)
            throw new IllegalArgumentException($"count is negative: {count}");

        var builder = new StringBuilder(self.Length * count);
        for (int i = 0; i < count; i++)
            builder.append(self);

        return builder.ToString();
    }

    public static string valueOf(object value) => value is null ? "null" : Object.toString(value);
    public static string valueOf(char[] value) => new string(value, 0, value.Length);
    public static string valueOf(bool value) => Boolean.toString(value);
    public static string valueOf(char value) => value.ToString();
    public static string valueOf(int value) => Integer.toString(value);
    public static string valueOf(uint value) => value.ToString(CultureInfo.InvariantCulture);
    public static string valueOf(long value) => Long.toString(value);
    public static string valueOf(ulong value) => value.ToString(CultureInfo.InvariantCulture);
    public static string valueOf(float value) => Float.toString(value);
    public static string valueOf(double value) => Double.toString(value);
}

public static class Boolean
{
    public const bool TRUE = true;
    public const bool FALSE = false;

    public static bool booleanValue(this bool? self) => RuntimeSupport.Unbox(self);
    public static string toString(this bool? self) => toString(RuntimeSupport.Unbox(self));
    public static int hashCode(this bool? self) => hashCode(RuntimeSupport.Unbox(self));
    public static bool equals(this bool? self, object other) => other is bool value && RuntimeSupport.Unbox(self) == value;
    public static int compareTo(this bool? self, bool? other) => compare(RuntimeSupport.Unbox(self), RuntimeSupport.Unbox(other));

    public static string toString(bool value) => value ? "true" : "false";
    public static int hashCode(bool value) => value ? 1231 : 1237;
    public static int compare(bool x, bool y) => x == y ? 0 : x ? 1 : -1;
    public static bool? valueOf(bool value) => value;
    public static bool parseBoolean(string text) => text is not null && String.equalsIgnoreCase(text, "true");
}

public static class Byte
{
    public const sbyte MIN_VALUE = -128;
    public const sbyte MAX_VALUE = 127;
    public const int SIZE = 8;
    public const int BYTES = 1;

    public static sbyte byteValue(this sbyte? self) => RuntimeSupport.Unbox(self);
    public static int intValue(this sbyte? self) => RuntimeSupport.Unbox(self);
    public static string toString(this sbyte? self) => Integer.toString(RuntimeSupport.Unbox(self));
    public static int hashCode(this sbyte? self) => RuntimeSupport.Unbox(self);
    public static bool equals(this sbyte? self, object other) => other is sbyte value && RuntimeSupport.Unbox(self) == value;
    public static int compareTo(this sbyte? self, sbyte? other) => compare(RuntimeSupport.Unbox(self), RuntimeSupport.Unbox(other));

    public static string toString(sbyte value) => Integer.toString(value);
    public static int compare(sbyte x, sbyte y) => x - y;
    public static sbyte? valueOf(sbyte value) => value;
    public static int toUnsignedInt(sbyte value) => value & 0xFF;
}

public static class Short
{
    public const short MIN_VALUE = -32768;
    public const short MAX_VALUE = 32767;
    public const int SIZE = 16;
    public const int BYTES = 2;

    public static short shortValue(this short? self) => RuntimeSupport.Unbox(self);
    public static int intValue(this short? self) => RuntimeSupport.Unbox(self);
    public static string toString(this short? self) => Integer.toString(RuntimeSupport.Unbox(self));
    public static int hashCode(this short? self) => RuntimeSupport.Unbox(self);
    public static bool equals(this short? self, object other) => other is short value && RuntimeSupport.Unbox(self) == value;
    public static int compareTo(this short? self, short? other) => compare(RuntimeSupport.Unbox(self), RuntimeSupport.Unbox(other));

    public static string toString(short value) => Integer.toString(value);
    public static int compare(short x, short y) => x - y;
    public static short? valueOf(short value) => value;
    public static int toUnsignedInt(short value) => value & 0xFFFF;
}

public static class Character
{
    public const char MIN_VALUE = '\0';
    public const char MAX_VALUE = '\uFFFF';
    public const int SIZE = 16;
    public const int BYTES = 2;

    public static char charValue(this char? self) => RuntimeSupport.Unbox(self);
    public static string toString(this char? self) => RuntimeSupport.Unbox(self).ToString();
    public static int hashCode(this char? self) => RuntimeSupport.Unbox(self);
    public static bool equals(this char? self, object other) => other is char value && RuntimeSupport.Unbox(self) == value;
    public static int compareTo(this char? self, char? other) => compare(RuntimeSupport.Unbox(self), RuntimeSupport.Unbox(other));

    public static string toString(char value) => value.ToString();
    public static int compare(char x, char y) => x - y;
    public static char? valueOf(char value) => value;
    public static char toUpperCase(char value) => char.ToUpperInvariant(value);
    public static char toLowerCase(char value) => char.ToLowerInvariant(value);

    // Unlike char.IsWhiteSpace this takes the separators FS to US and leaves out the no-break spaces
    public static bool isWhitespace(char value)
    {
        if (value >= '\u001C' && value <= '\u001F')
            return true;

        return char.IsWhiteSpace(value) && value != '\u0085' && value != '\u00A0' && value != '\u2007' && value != '\u202F';
    }

    public static int digit(char value, int radix)
    {
        int digit = DigitValue(value);
        return digit < radix ? digit : -1;
    }

    private static int DigitValue(char value)
    {
        if (value >= '0' && value <= '9')
            return value - '0';
        if (value >= 'a' && value <= 'z')
            return value - 'a' + 10;
        if (value >= 'A' && value <= 'Z')
            return value - 'A' + 10;

        return -1;
    }
}

public static class Integer
{
    public const int MIN_VALUE = -2147483648;
    public const int MAX_VALUE = 2147483647;
    public const int SIZE = 32;
    public const int BYTES = 4;

    public static int intValue(this int? self) => RuntimeSupport.Unbox(self);
    public static long longValue(this int? self) => RuntimeSupport.Unbox(self);
    public static double doubleValue(this int? self) => RuntimeSupport.Unbox(self);
    public static string toString(this int? self) => toString(RuntimeSupport.Unbox(self));
    public static int hashCode(this int? self) => RuntimeSupport.Unbox(self);
    public static bool equals(this int? self, object other) => other is int value && RuntimeSupport.Unbox(self) == value;
    public static int compareTo(this int? self, int? other) => compare(RuntimeSupport.Unbox(self), RuntimeSupport.Unbox(other));

    public static string toString(int value) => value.ToString(CultureInfo.InvariantCulture);
    public static string toString(int value, int radix) => Long.toString(value, radix);
    public static string toHexString(int value) => Long.toUnsignedString((uint)value, 16);
    public static string toOctalString(int value) => Long.toUnsignedString((uint)value, 8);
    public static string toBinaryString(int value) => Long.toUnsignedString((uint)value, 2);
    public static string toUnsignedString(int value) => String.valueOf((uint)value);
    public static int hashCode(int value) => value;
    public static int compare(int x, int y) => x < y ? -1 : x == y ? 0 : 1;
    public static int compareUnsigned(int x, int y) => (uint)x < (uint)y ? -1 : x == y ? 0 : 1;
    public static int sum(int x, int y) => unchecked(x + y);
    public static int max(int x, int y) => x > y ? x : y;
    public static int min(int x, int y) => x < y ? x : y;
    public static int signum(int value) => value > 0 ? 1 : value < 0 ? -1 : 0;
    public static int? valueOf(int value) => value;
    public static int? valueOf(string text) => parseInt(text);
    public static int parseInt(string text) => parseInt(text, 10);

    public static int parseInt(string text, int radix)
    {
        long value = Long.parse(text, radix, MIN_VALUE, MAX_VALUE);
        return (int)value;
    }

    public static int bitCount(int value) => global::System.Numerics.BitOperations.PopCount((uint)value);
    public static int numberOfLeadingZeros(int value) => global::System.Numerics.BitOperations.LeadingZeroCount((uint)value);
    public static int numberOfTrailingZeros(int value) => value == 0 ? 32 : global::System.Numerics.BitOperations.TrailingZeroCount((uint)value);
    public static int rotateLeft(int value, int distance) => (int)((uint)value << (distance & 31) | (uint)value >> (-distance & 31));
    public static int rotateRight(int value, int distance) => rotateLeft(value, -distance);
}

public static class Long
{
    public const long MIN_VALUE = -9223372036854775808;
    public const long MAX_VALUE = 9223372036854775807;
    public const int SIZE = 64;
    public const int BYTES = 8;

    public static int intValue(this long? self) => unchecked((int)RuntimeSupport.Unbox(self));
    public static long longValue(this long? self) => RuntimeSupport.Unbox(self);
    public static double doubleValue(this long? self) => RuntimeSupport.Unbox(self);
    public static string toString(this long? self) => toString(RuntimeSupport.Unbox(self));
    public static int hashCode(this long? self) => hashCode(RuntimeSupport.Unbox(self));
    public static bool equals(this long? self, object other) => other is long value && RuntimeSupport.Unbox(self) == value;
    public static int compareTo(this long? self, long? other) => compare(RuntimeSupport.Unbox(self), RuntimeSupport.Unbox(other));

    public static string toString(long value) => value.ToString(CultureInfo.InvariantCulture);

    public static string toString(long value, int radix)
        => value < 0 ? "-" + toUnsignedString(unchecked((ulong)-value), radix) : toUnsignedString((ulong)value, radix);

    public static string toHexString(long value) => toUnsignedString(unchecked((ulong)value), 16);
    public static string toBinaryString(long value) => toUnsignedString(unchecked((ulong)value), 2);
    public static int hashCode(long value) => unchecked((int)(value ^ (long)((ulong)value >> 32)));
    public static int compare(long x, long y) => x < y ? -1 : x == y ? 0 : 1;
    public static long sum(long x, long y) => unchecked(x + y);
    public static long max(long x, long y) => x > y ? x : y;
    public static long min(long x, long y) => x < y ? x : y;
    public static long? valueOf(long value) => value;
    public static long? valueOf(string text) => parseLong(text);
    public static long parseLong(string text) => parse(text, 10, MIN_VALUE, MAX_VALUE);
    public static long parseLong(string text, int radix) => parse(text, radix, MIN_VALUE, MAX_VALUE);
    public static int bitCount(long value) => global::System.Numerics.BitOperations.PopCount((ulong)value);

    internal static string toUnsignedString(ulong value, int radix)
    {
        if (radix < 2 || radix > 36)
            radix = 10;
        if (value == 0)
            return "0";

        var digits = new char[64];
        int start = digits.Length;
        while (value != 0)
        {
            int digit = (int)(value % (ulong)radix);
            digits[--start] = (char)(digit < 10 ? '0' + digit : 'a' + digit - 10);
            value /= (ulong)radix;
        }

        return new string(digits, start, digits.Length - start);
    }

    // Accumulates negatively because only the negative range holds MIN_VALUE
    internal static long parse(string text, int radix, long min, long max)
    {
        if (text is null)
            throw new NumberFormatException("Cannot parse null string: null");

        bool isNegative = text.Length > 0 && text[0] == '-';
        int start = isNegative || text.Length > 0 && text[0] == '+' ? 1 : 0;
        long limit = isNegative ? min : -max;
        long result = 0;
        bool isValid = start < text.Length;
        for (int i = start; i < text.Length && isValid; i++)
        {
            int digit = Character.digit(text[i], radix);
            isValid = digit >= 0 && result >= limit / radix && result * radix >= limit + digit;
            if (isValid)
                result = result * radix - digit;
        }

        if (!isValid)
            throw new NumberFormatException($"For input string: \"{text}\"" + (radix == 10 ? "" : $" under radix {radix}"));

        return isNegative ? result : -result;
    }
}

public static class Float
{
    public const float MIN_VALUE = 1.4E-45f;
    public const float MAX_VALUE = 3.4028235E38f;
    public const float POSITIVE_INFINITY = 1.0f / 0.0f;
    public const float NEGATIVE_INFINITY = -1.0f / 0.0f;
    public const float NaN = 0.0f / 0.0f;
    public const int SIZE = 32;
    public const int BYTES = 4;

    public static float floatValue(this float? self) => RuntimeSupport.Unbox(self);
    public static double doubleValue(this float? self) => RuntimeSupport.Unbox(self);
    public static string toString(this float? self) => toString(RuntimeSupport.Unbox(self));
    public static int hashCode(this float? self) => hashCode(RuntimeSupport.Unbox(self));
    public static bool equals(this float? self, object other) => other is float value && floatToIntBits(RuntimeSupport.Unbox(self)) == floatToIntBits(value);
    public static int compareTo(this float? self, float? other) => compare(RuntimeSupport.Unbox(self), RuntimeSupport.Unbox(other));

    public static string toString(float value) => FloatingText.ToString(value);
    public static int hashCode(float value) => floatToIntBits(value);
    public static int floatToIntBits(float value) => isNaN(value) ? 0x7FC00000 : global::System.BitConverter.SingleToInt32Bits(value);
    public static float intBitsToFloat(int bits) => global::System.BitConverter.Int32BitsToSingle(bits);
    public static int compare(float x, float y) => Double.compare(x, y);
    public static bool isNaN(float value) => value != value;
    public static bool isInfinite(float value) => float.IsInfinity(value);
    public static float? valueOf(float value) => value;
}

public static class Double
{
    public const double MIN_VALUE = 4.9E-324;
    public const double MAX_VALUE = 1.7976931348623157E308;
    public const double POSITIVE_INFINITY = 1.0 / 0.0;
    public const double NEGATIVE_INFINITY = -1.0 / 0.0;
    public const double NaN = 0.0 / 0.0;
    public const int SIZE = 64;
    public const int BYTES = 8;

    public static double doubleValue(this double? self) => RuntimeSupport.Unbox(self);
    public static string toString(this double? self) => toString(RuntimeSupport.Unbox(self));
    public static int hashCode(this double? self) => hashCode(RuntimeSupport.Unbox(self));
    public static bool equals(this double? self, object other) => other is double value && doubleToLongBits(RuntimeSupport.Unbox(self)) == doubleToLongBits(value);
    public static int compareTo(this double? self, double? other) => compare(RuntimeSupport.Unbox(self), RuntimeSupport.Unbox(other));

    public static string toString(double value) => FloatingText.ToString(value);
    public static int hashCode(double value) => Long.hashCode(doubleToLongBits(value));
    public static long doubleToLongBits(double value) => isNaN(value) ? 0x7FF8000000000000L : global::System.BitConverter.DoubleToInt64Bits(value);
    public static double longBitsToDouble(long bits) => global::System.BitConverter.Int64BitsToDouble(bits);
    public static bool isNaN(double value) => value != value;
    public static bool isInfinite(double value) => double.IsInfinity(value);
    public static double? valueOf(double value) => value;

    public static int compare(double x, double y)
    {
        if (x < y)
            return -1;
        if (x > y)
            return 1;

        return Long.compare(doubleToLongBits(x), doubleToLongBits(y));
    }
}

public static class Math
{
    public const double E = 2.718281828459045;
    public const double PI = 3.141592653589793;

    public static int abs(int value) => value < 0 ? unchecked(-value) : value;
    public static long abs(long value) => value < 0 ? unchecked(-value) : value;
    public static float abs(float value) => global::System.Math.Abs(value);
    public static double abs(double value) => global::System.Math.Abs(value);
    public static int max(int x, int y) => x > y ? x : y;
    public static long max(long x, long y) => x > y ? x : y;

    public static float max(float x, float y)
    {
        if (x == 0 && y == 0)
            return 1 / x > 0 ? x : y;

        return x != x || x > y ? x : y;
    }


    public static double max(double x, double y)
    {
        if (x == 0 && y == 0)
            return 1 / x > 0 ? x : y;

        return x != x || x > y ? x : y;
    }

    public static int min(int x, int y) => x < y ? x : y;
    public static long min(long x, long y) => x < y ? x : y;

    public static float min(float x, float y)
    {
        if (x == 0 && y == 0)
            return 1 / x < 0 ? x : y;

        return x != x || x < y ? x : y;
    }


    public static double min(double x, double y)
    {
        if (x == 0 && y == 0)
            return 1 / x < 0 ? x : y;

        return x != x || x < y ? x : y;
    }

    public static double pow(double x, double y) => (x == 1 || x == -1) && (y != y || double.IsInfinity(y)) ? 0.0 / 0.0 : global::System.Math.Pow(x, y);
    public static double sqrt(double value) => global::System.Math.Sqrt(value);
    public static double cbrt(double value) => global::System.Math.Cbrt(value);
    public static double sin(double value) => global::System.Math.Sin(value);
    public static double cos(double value) => global::System.Math.Cos(value);
    public static double tan(double value) => global::System.Math.Tan(value);
    public static double asin(double value) => global::System.Math.Asin(value);
    public static double acos(double value) => global::System.Math.Acos(value);
    public static double atan(double value) => global::System.Math.Atan(value);
    public static double atan2(double y, double x) => global::System.Math.Atan2(y, x);
    public static double exp(double value) => global::System.Math.Exp(value);
    public static double log(double value) => global::System.Math.Log(value);
    public static double log10(double value) => global::System.Math.Log10(value);
    public static double floor(double value) => global::System.Math.Floor(value);
    public static double ceil(double value) => global::System.Math.Ceiling(value);
    public static double hypot(double x, double y) => global::System.Double.Hypot(x, y);
    public static double signum(double value) => value > 0 ? 1.0 : value < 0 ? -1.0 : value;
    public static double toRadians(double degrees) => degrees * (PI / 180.0);
    public static double toDegrees(double radians) => radians * (180.0 / PI);

    // Ties go up, adding a half first would round the value right below 0.5 up as well
    public static long round(double value)
    {
        double lower = global::System.Math.Floor(value);
        double rounded = value - lower >= 0.5 ? lower + 1 : lower;
        if (rounded != rounded)
            return 0;
        if (rounded >= 9223372036854775808.0)
            return Long.MAX_VALUE;
        if (rounded <= -9223372036854775808.0)
            return Long.MIN_VALUE;

        return (long)rounded;
    }

    public static int round(float value)
    {
        long rounded = round((double)value);
        return rounded > Integer.MAX_VALUE ? Integer.MAX_VALUE : rounded < Integer.MIN_VALUE ? Integer.MIN_VALUE : (int)rounded;
    }

    public static int floorDiv(int x, int y) => unchecked((int)floorDiv((long)x, (long)y));
    public static int floorMod(int x, int y) => (int)floorMod((long)x, (long)y);

    public static long floorDiv(long x, long y)
    {
        if (y == -1)
            return unchecked(-x);

        long quotient = x / y;
        return (x ^ y) < 0 && quotient * y != x ? quotient - 1 : quotient;
    }

    public static long floorMod(long x, long y)
    {
        if (y == -1)
            return 0;

        long remainder = x % y;
        return remainder != 0 && (remainder ^ y) < 0 ? remainder + y : remainder;
    }
}

public static class System
{
    public static readonly java.io.PrintStream @out = new java.io.PrintStream();

    public static long nanoTime()
        => (long)(global::System.Diagnostics.Stopwatch.GetTimestamp() * (1000000000.0 / global::System.Diagnostics.Stopwatch.Frequency));

    public static void arraycopy(object source, int sourcePosition, object destination, int destinationPosition, int length)
        => global::System.Array.Copy((global::System.Array)source, sourcePosition, (global::System.Array)destination, destinationPosition, length);

    public static string lineSeparator() => global::System.Environment.NewLine;
    public static void exit(int status) => global::System.Environment.Exit(status);
}

public static class IO
{
    public static void println() => System.@out.println();
    public static void println(object value) => System.@out.println(value);
    public static void print(object value) => System.@out.print(value);
}

public sealed class StringBuilder
{
    private char[] _buffer;
    private int _length;

    public StringBuilder() : this(16)
    {
    }

    public StringBuilder(int capacity)
    {
        if (capacity < 0)
            throw new NegativeArraySizeException(capacity.ToString());

        _buffer = new char[capacity];
    }

    public StringBuilder(string text) : this(text.Length + 16) => append(text);

    public StringBuilder append(object value) => append(String.valueOf(value));

    public StringBuilder append(string value) => insert(_length, value);

    public StringBuilder append(char[] value) => append(String.valueOf(value));
    public StringBuilder append(bool value) => append(String.valueOf(value));

    public StringBuilder append(char value)
    {
        OpenGap(_length, 1);
        _buffer[_length - 1] = value;
        return this;
    }

    public StringBuilder append(int value) => append(String.valueOf(value));
    public StringBuilder append(uint value) => append(String.valueOf(value));
    public StringBuilder append(long value) => append(String.valueOf(value));
    public StringBuilder append(ulong value) => append(String.valueOf(value));
    public StringBuilder append(float value) => append(String.valueOf(value));
    public StringBuilder append(double value) => append(String.valueOf(value));

    public StringBuilder insert(int offset, string value)
    {
        CheckIndex(offset, _length + 1);
        value ??= "null";
        OpenGap(offset, value.Length);
        for (int i = 0; i < value.Length; i++)
            _buffer[offset + i] = value[i];

        return this;
    }

    public StringBuilder insert(int offset, object value) => insert(offset, String.valueOf(value));
    public StringBuilder insert(int offset, bool value) => insert(offset, String.valueOf(value));
    public StringBuilder insert(int offset, char value) => insert(offset, String.valueOf(value));
    public StringBuilder insert(int offset, int value) => insert(offset, String.valueOf(value));
    public StringBuilder insert(int offset, long value) => insert(offset, String.valueOf(value));
    public StringBuilder insert(int offset, float value) => insert(offset, String.valueOf(value));
    public StringBuilder insert(int offset, double value) => insert(offset, String.valueOf(value));

    private void OpenGap(int offset, int size)
    {
        char[] source = _buffer;
        if (size > _buffer.Length - _length)
        {
            _buffer = new char[_length + size + source.Length];
            global::System.Array.Copy(source, 0, _buffer, 0, offset);
        }

        global::System.Array.Copy(source, offset, _buffer, offset + size, _length - offset);
        _length += size;
    }

    public StringBuilder deleteCharAt(int index)
    {
        CheckIndex(index, _length);
        global::System.Array.Copy(_buffer, index + 1, _buffer, index, _length - index - 1);
        _length--;
        return this;
    }

    public StringBuilder reverse()
    {
        for (int i = 0, j = _length - 1; i < j; i++, j--)
            (_buffer[i], _buffer[j]) = (_buffer[j], _buffer[i]);

        // Reversing the chars has swapped the halves of every surrogate pair
        for (int i = 0; i + 1 < _length; i++)
        {
            if (char.IsLowSurrogate(_buffer[i]) && char.IsHighSurrogate(_buffer[i + 1]))
            {
                (_buffer[i], _buffer[i + 1]) = (_buffer[i + 1], _buffer[i]);
                i++;
            }
        }

        return this;
    }

    public int length() => _length;

    public void setLength(int length)
    {
        if (length < 0)
            throw new StringIndexOutOfBoundsException($"String index out of range: {length}");
        if (length > _length)
        {
            int start = _length;
            OpenGap(start, length - start);
            for (int i = start; i < length; i++)
                _buffer[i] = '\0';
        }

        _length = length;
    }

    public char charAt(int index)
    {
        CheckIndex(index, _length);
        return _buffer[index];
    }

    public void setCharAt(int index, char value)
    {
        CheckIndex(index, _length);
        _buffer[index] = value;
    }

    public override string ToString() => new string(_buffer, 0, _length);

    private static void CheckIndex(int index, int length)
    {
        if ((uint)index >= (uint)length)
            throw new StringIndexOutOfBoundsException($"index {index},length {length}");
    }
}

public interface Runnable
{
    void run();
}

// Compiled Java code uses the interface of the system instead, which strings and the wrappers implement as well
public interface Comparable<T>
{
    int compareTo(T other);
}

public interface Iterable<T>
{
    java.util.Iterator<T> iterator();

    void forEach(java.util.function.Consumer<T> action)
    {
        Cnidaria.Java.Runtime.RuntimeSupport.CheckNotNull(action);
        java.util.Iterator<T> iterator = this.iterator();
        while (iterator.hasNext())
            action.accept(iterator.next());
    }
}

public abstract class Enum<E> : Comparable<E>, global::System.IComparable
{
    private readonly string _name;
    private readonly int _ordinal;

    protected Enum(string name, int ordinal)
    {
        _name = name;
        _ordinal = ordinal;
    }

    public string name() => _name;
    public int ordinal() => _ordinal;

    public int compareTo(E other)
    {
        var constant = (Enum<E>)(object)other;
        if (GetType() != constant.GetType() && GetDeclaringClassName(this) != GetDeclaringClassName(constant))
            throw new ClassCastException();

        return _ordinal - constant._ordinal;
    }

    int global::System.IComparable.CompareTo(object other) => compareTo((E)other);

    public override string ToString() => _name;

    // A constant with a body has a class of its own, which is nested in the enum and has a number as its name
    private static string GetDeclaringClassName(Enum<E> constant)
    {
        string name = constant.GetType().FullName;
        int end = name.LastIndexOf('+');
        return end >= 0 && int.TryParse(name.AsSpan(end + 1), out _) ? name.Substring(0, end) : name;
    }
}

public abstract class Record
{
    protected Record()
    {
    }
}

[global::System.AttributeUsage(global::System.AttributeTargets.Method)]
public sealed class Override : global::System.Attribute
{
}

public sealed class Deprecated : global::System.Attribute
{
}

public sealed class FunctionalInterface : global::System.Attribute
{
}

public sealed class SafeVarargs : global::System.Attribute
{
}

public sealed class SuppressWarnings : global::System.Attribute
{
    public SuppressWarnings(params string[] value)
    {
    }
}

public static class Throwable
{
    public static string getMessage(this global::System.Exception self) => self.Message;
    public static global::System.Exception getCause(this global::System.Exception self) => self.InnerException;

    internal static string Describe(global::System.Exception exception)
    {
        string message = exception.Message;
        string name = RuntimeSupport.GetClassName(exception);
        return message is null ? name : name + ": " + message;
    }
}

public class Exception : global::System.Exception
{
    private readonly string _message;

    public Exception()
    {
    }

    public Exception(string message) => _message = message;
    public Exception(string message, global::System.Exception cause) : base(message, cause) => _message = message;
    public Exception(global::System.Exception cause) : base(null, cause) => _message = cause is null ? null : Object.toString(cause);

    public override string Message => _message;
    public override string ToString() => Throwable.Describe(this);
}

public class Error : global::System.Exception
{
    private readonly string _message;

    public Error()
    {
    }

    public Error(string message) => _message = message;
    public Error(string message, global::System.Exception cause) : base(message, cause) => _message = message;
    public Error(global::System.Exception cause) : base(null, cause) => _message = cause is null ? null : Object.toString(cause);

    public override string Message => _message;
    public override string ToString() => Throwable.Describe(this);
}

public class RuntimeException : Exception
{
    public RuntimeException()
    {
    }

    public RuntimeException(string message) : base(message)
    {
    }

    public RuntimeException(string message, global::System.Exception cause) : base(message, cause)
    {
    }

    public RuntimeException(global::System.Exception cause) : base(cause)
    {
    }
}

public class ArithmeticException : RuntimeException
{
    public ArithmeticException()
    {
    }

    public ArithmeticException(string message) : base(message)
    {
    }
}

public class ArrayStoreException : RuntimeException
{
    public ArrayStoreException()
    {
    }

    public ArrayStoreException(string message) : base(message)
    {
    }
}

public class ClassCastException : RuntimeException
{
    public ClassCastException()
    {
    }

    public ClassCastException(string message) : base(message)
    {
    }
}

public class IllegalArgumentException : RuntimeException
{
    public IllegalArgumentException()
    {
    }

    public IllegalArgumentException(string message) : base(message)
    {
    }

    public IllegalArgumentException(string message, global::System.Exception cause) : base(message, cause)
    {
    }
}

public class IllegalStateException : RuntimeException
{
    public IllegalStateException()
    {
    }

    public IllegalStateException(string message) : base(message)
    {
    }

    public IllegalStateException(string message, global::System.Exception cause) : base(message, cause)
    {
    }
}

public sealed class MatchException : RuntimeException
{
    public MatchException(string message, global::System.Exception cause) : base(message, cause)
    {
    }
}

public class NumberFormatException : IllegalArgumentException
{
    public NumberFormatException()
    {
    }

    public NumberFormatException(string message) : base(message)
    {
    }
}

public class IndexOutOfBoundsException : RuntimeException
{
    public IndexOutOfBoundsException()
    {
    }

    public IndexOutOfBoundsException(string message) : base(message)
    {
    }
}

public class ArrayIndexOutOfBoundsException : IndexOutOfBoundsException
{
    public ArrayIndexOutOfBoundsException()
    {
    }

    public ArrayIndexOutOfBoundsException(string message) : base(message)
    {
    }
}

public class StringIndexOutOfBoundsException : IndexOutOfBoundsException
{
    public StringIndexOutOfBoundsException()
    {
    }

    public StringIndexOutOfBoundsException(string message) : base(message)
    {
    }
}

public class NegativeArraySizeException : RuntimeException
{
    public NegativeArraySizeException()
    {
    }

    public NegativeArraySizeException(string message) : base(message)
    {
    }
}

public class NullPointerException : RuntimeException
{
    public NullPointerException()
    {
    }

    public NullPointerException(string message) : base(message)
    {
    }
}

public class UnsupportedOperationException : RuntimeException
{
    public UnsupportedOperationException()
    {
    }

    public UnsupportedOperationException(string message) : base(message)
    {
    }

    public UnsupportedOperationException(string message, global::System.Exception cause) : base(message, cause)
    {
    }
}

public class CloneNotSupportedException : Exception
{
    public CloneNotSupportedException()
    {
    }

    public CloneNotSupportedException(string message) : base(message)
    {
    }
}

public class InterruptedException : Exception
{
    public InterruptedException()
    {
    }

    public InterruptedException(string message) : base(message)
    {
    }
}

public class ExceptionInInitializerError : Error
{
    public ExceptionInInitializerError()
    {
    }

    public ExceptionInInitializerError(string message) : base(message)
    {
    }

    public ExceptionInInitializerError(global::System.Exception thrown) : base(null, thrown)
    {
    }
}

public class VirtualMachineError : Error
{
    public VirtualMachineError()
    {
    }

    public VirtualMachineError(string message) : base(message)
    {
    }
}

public class StackOverflowError : VirtualMachineError
{
    public StackOverflowError()
    {
    }

    public StackOverflowError(string message) : base(message)
    {
    }
}

public class OutOfMemoryError : VirtualMachineError
{
    public OutOfMemoryError()
    {
    }

    public OutOfMemoryError(string message) : base(message)
    {
    }
}

public class AssertionError : Error
{
    public AssertionError()
    {
    }

    public AssertionError(object detail) : base(String.valueOf(detail), detail as global::System.Exception)
    {
    }

    public AssertionError(string message, global::System.Exception cause) : base(message, cause)
    {
    }
}
