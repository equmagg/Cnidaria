using java.lang;
using ArithmeticException = java.lang.ArithmeticException;
using Double = java.lang.Double;
using String = java.lang.String;

namespace Cnidaria.Java.Runtime;

// Compiled Java code calls these methods where the behavior of Java differs from the IL instructions
public static class RuntimeSupport
{
    // The IL instruction throws for the lowest value and -1
    public static int Divide(int x, int y) => y == -1 ? unchecked(-x) : x / y;
    public static long Divide(long x, long y) => y == -1 ? unchecked(-x) : x / y;
    public static int Remainder(int x, int y) => y == -1 ? 0 : x % y;
    public static long Remainder(long x, long y) => y == -1 ? 0 : x % y;

    // NaN becomes zero, and a value out of range becomes the nearest one
    public static int ToInt32(double value)
    {
        if (value > -2147483649.0 && value < 2147483648.0)
            return (int)value;

        return value != value ? 0 : value < 0 ? Integer.MIN_VALUE : Integer.MAX_VALUE;
    }

    public static long ToInt64(double value)
    {
        if (value >= -9223372036854775808.0 && value < 9223372036854775808.0)
            return (long)value;

        return value != value ? 0 : value < 0 ? Long.MIN_VALUE : Long.MAX_VALUE;
    }

    public static uint ToUInt32(double value)
    {
        if (value > -1.0 && value < 4294967296.0)
            return (uint)(long)value;

        return value > 0 ? 0xFFFFFFFF : 0;
    }

    public static ulong ToUInt64(double value)
    {
        if (value > -1.0 && value < 9223372036854775808.0)
            return (ulong)(long)value;
        if (value >= 9223372036854775808.0 && value < 18446744073709551616.0)
            return (ulong)(long)(value - 9223372036854775808.0) + 0x8000000000000000;

        return value > 0 ? 0xFFFFFFFFFFFFFFFF : 0;
    }

    public static T Unbox<T>(T? value) where T : struct
        => value.HasValue ? value.GetValueOrDefault() : throw new NullPointerException();

    // Wrappers and value objects have no identity, so '==' compares the values they hold
    public static bool AreSame(object x, object y)
    {
        if (ReferenceEquals(x, y))
            return true;

        return x switch
        {
            IValueObject value => value.IsSame(y),
            float value => y is float other && AreSame(value, other),
            double value => y is double other && AreSame(value, other),
            global::System.ValueType => x.Equals(y),
            _ => false,
        };
    }

    // Unlike for 'equals', every NaN is only the same as itself
    public static bool AreSame(float x, float y) => global::System.BitConverter.SingleToInt32Bits(x) == global::System.BitConverter.SingleToInt32Bits(y);
    public static bool AreSame(double x, double y) => global::System.BitConverter.DoubleToInt64Bits(x) == global::System.BitConverter.DoubleToInt64Bits(y);

    ///<summary>Returns the same number for everything that '==' cannot tell apart</summary>
    public static int GetIdentityHash(object value) => value switch
    {
        null => 0,
        IValueObject valueObject => valueObject.GetIdentityHash(),
        global::System.ValueType => java.lang.Object.hashCode(value),
        _ => global::System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value),
    };

    public static int Compare<T>(T x, T y)
    {
        if (typeof(T) == typeof(int))
            return Integer.compare((int)(object)x, (int)(object)y);
        if (typeof(T) == typeof(long))
            return Long.compare((long)(object)x, (long)(object)y);
        if (typeof(T) == typeof(double))
            return Double.compare((double)(object)x, (double)(object)y);

        return Compare((object)x, (object)y);
    }

    // The order of the system differs for strings and for the values of floating point types
    public static int Compare(object x, object y) => x switch
    {
        string value => String.compareTo(value, (string)y),
        bool value => java.lang.Boolean.compare(value, (bool)y),
        char value => value - (char)y,
        sbyte value => value - (sbyte)y,
        byte value => value - (byte)y,
        short value => value - (short)y,
        ushort value => value - (ushort)y,
        int value => Integer.compare(value, (int)y),
        uint value => value.CompareTo((uint)y),
        long value => Long.compare(value, (long)y),
        ulong value => value.CompareTo((ulong)y),
        float value => Float.compare(value, (float)y),
        double value => Double.compare(value, (double)y),
        null => throw new NullPointerException(),
        _ => ((global::System.IComparable)x).CompareTo(y),
    };

    // The members of a record are compared and hashed like this
    public static bool AreEqual(object x, object y) => x is null ? y is null : java.lang.Object.equals(x, y);
    public static bool AreEqual(float x, float y) => Float.floatToIntBits(x) == Float.floatToIntBits(y);
    public static bool AreEqual(double x, double y) => Double.doubleToLongBits(x) == Double.doubleToLongBits(y);
    public static int Hash(object value) => value is null ? 0 : java.lang.Object.hashCode(value);
    public static int Hash(bool value) => java.lang.Boolean.hashCode(value);
    public static int Hash(int value) => value;
    public static int Hash(uint value) => (int)value;
    public static int Hash(long value) => Long.hashCode(value);
    public static int Hash(ulong value) => Long.hashCode((long)value);
    public static int Hash(float value) => Float.hashCode(value);
    public static int Hash(double value) => Double.hashCode(value);

    public static Enum<object> FindConstant(Enum<object>[] constants, string name, string typeName)
    {
        if (name is null)
            throw new NullPointerException("Name is null");

        foreach (Enum<object> constant in constants)
        {
            if (constant.name() == name)
                return constant;
        }

        throw new IllegalArgumentException($"No enum constant {typeName}.{name}");
    }

    public static void CheckNotNull(object value)
    {
        if (value is null)
            throw new NullPointerException();
    }

    public static MatchException CreateMatchException() => new(null, null);

    public static MatchException CreateMatchException(global::System.Exception cause)
    {
        cause = Translate(cause);
        return new MatchException(java.lang.Object.toString(cause), cause);
    }

    // The bound of a type parameter is the element type of its arrays, unless a primitive type takes its place
    public static T[] CreateArray<T, TBound>(int size) => typeof(T).IsValueType ? new T[size] : (T[])(object)new TBound[size];

    ///<summary>Returns what an object without a toString method of its own is described by</summary>
    public static string GetDefaultText(object value) => $"{GetClassName(value)}@{Integer.toHexString(value.GetHashCode())}";

    ///<summary>Returns the name of the class without the type arguments, which Java code cannot see</summary>
    public static string GetClassName(object value)
    {
        string name = value.GetType().FullName.Replace('+', '$');
        int arguments = name.IndexOf('`');
        return arguments < 0 ? name : name.Substring(0, arguments);
    }

    public static int CheckArraySize(int size) => size >= 0 ? size : throw new NegativeArraySizeException(Integer.toString(size));

    public static string ToText(string value) => value ?? "null";
    public static string ToText(object value) => String.valueOf(value) ?? "null";
    public static string ToText(bool value) => String.valueOf(value);
    public static string ToText(char value) => String.valueOf(value);
    public static string ToText(int value) => String.valueOf(value);
    public static string ToText(uint value) => String.valueOf(value);
    public static string ToText(long value) => String.valueOf(value);
    public static string ToText(ulong value) => String.valueOf(value);
    public static string ToText(float value) => String.valueOf(value);
    public static string ToText(double value) => String.valueOf(value);
    public static string Concat(string[] parts) => string.Concat((object[])parts);

    // Every handler that can see one of these exceptions gets the Java exception instead
    public static global::System.Exception Translate(global::System.Exception exception) => exception switch
    {
        global::System.NullReferenceException => new NullPointerException(),
        global::System.IndexOutOfRangeException => new ArrayIndexOutOfBoundsException(exception.Message),
        global::System.DivideByZeroException => new ArithmeticException("/ by zero"),
        global::System.InvalidCastException => new ClassCastException(exception.Message),
        global::System.ArrayTypeMismatchException => new ArrayStoreException(exception.Message),
        global::System.OverflowException => new NegativeArraySizeException(exception.Message),
        global::System.OutOfMemoryException => new OutOfMemoryError("Java heap space"),
        global::System.TypeInitializationException => TranslateInitializerException(Translate(exception.InnerException)),
        _ => exception,
    };

    private static Error TranslateInitializerException(global::System.Exception cause) => cause as Error ?? new ExceptionInInitializerError(cause);

    // The startup code of native targets passes null
    public static string[] GetArguments(string[] arguments) => arguments ?? [];

    public static int ReportUncaught(global::System.Exception exception)
    {
        global::System.Console.WriteLine("Exception in thread \"main\" " + java.lang.Object.toString(Translate(exception)));
        return 1;
    }
}

///<summary>Base class for the objects of lambda expressions</summary>
public abstract class Function
{
    public override string ToString() => RuntimeSupport.GetDefaultText(this);
}

///<summary>Represents an object of a value class</summary>
public interface IValueObject
{
    ///<summary>Whether '==' holds for the object and another one</summary>
    bool IsSame(object other);
    int GetIdentityHash();
}

///<summary>Keeps the declaration of a Java type in source form, metadata only has the erased one</summary>
[global::System.AttributeUsage(global::System.AttributeTargets.Class | global::System.AttributeTargets.Interface)]
public sealed class DeclarationAttribute(string text) : global::System.Attribute
{
    public string Text { get; } = text;
}
