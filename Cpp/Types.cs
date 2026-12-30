using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;

namespace Cnidaria.Cpp;

///<summary>Identifies qualifiers applied to a type occurrence</summary>
[Flags]
public enum TypeQualifiers : byte
{
    None = 0,
    Const = 1,
    Volatile = 2,
}

///<summary>Identifies the reference qualifier of a member function</summary>
public enum ReferenceQualifier : byte
{
    None,
    LValue,
    RValue,
}

///<summary>Identifies the semantic category of a type</summary>
public enum TypeKind : byte
{
    Error,
    Placeholder,
    Builtin,
    Pointer,
    LValueReference,
    RValueReference,
    Array,
    Function,
    Class,
    Enum,
    MemberPointer,
    Vector,

    // Occurs in the patterns of templates only
    Dependent,
}

///<summary>Identifies a fundamental type</summary>
public enum BuiltinTypeKind : byte
{
    Void,
    NullPointer,
    Bool,
    Char,
    SignedChar,
    UnsignedChar,
    Char8,
    Char16,
    Char32,
    WideChar,
    Short,
    UnsignedShort,
    Int,
    UnsignedInt,
    Long,
    UnsignedLong,
    LongLong,
    UnsignedLongLong,
    Int128,
    UnsignedInt128,
    Float,
    Double,
    LongDouble,
}

///<summary>Pairs a type with the qualifiers of this occurrence</summary>
///<remarks>Types are unique within a compilation, so equality is identity. The qualifiers of an array sit on its elements</remarks>
public readonly record struct QualifiedType(TypeSymbol Type, TypeQualifiers Qualifiers = TypeQualifiers.None)
{
    /// <summary>Gets the qualifiers of the objects the type describes, which for an array are those of its elements</summary>
    public TypeQualifiers ObjectQualifiers => Type is ArrayTypeSymbol array ? array.ElementType.ObjectQualifiers : Qualifiers;

    public bool IsConst => (ObjectQualifiers & TypeQualifiers.Const) != 0;
    public bool IsVolatile => (ObjectQualifiers & TypeQualifiers.Volatile) != 0;
    public QualifiedType Unqualified => new(Type);

    public override string ToString()
    {
        string type = Type.ToString();
        if (Qualifiers == TypeQualifiers.None)
            return type;

        string qualifiers = Qualifiers switch
        {
            TypeQualifiers.Const => "const",
            TypeQualifiers.Volatile => "volatile",
            _ => "const volatile",
        };
        return Type is PointerTypeSymbol or MemberPointerTypeSymbol ? $"{type} {qualifiers}" : $"{qualifiers} {type}";
    }
}

///<summary>Base class for types</summary>
public abstract class TypeSymbol(string name) : Symbol(name)
{
    public abstract TypeKind TypeKind { get; }
    public override SymbolKind Kind => SymbolKind.Type;

    public bool IsError => TypeKind == TypeKind.Error;
    public bool IsVoid => IsBuiltin(BuiltinTypeKind.Void);
    public bool IsNullPointer => IsBuiltin(BuiltinTypeKind.NullPointer);
    public bool IsBool => IsBuiltin(BuiltinTypeKind.Bool);
    public bool IsInteger => this is BuiltinTypeSymbol builtin && builtin.BuiltinKind is >= BuiltinTypeKind.Bool and <= BuiltinTypeKind.UnsignedInt128;
    public bool IsFloating => this is BuiltinTypeSymbol builtin && builtin.BuiltinKind >= BuiltinTypeKind.Float;
    public bool IsArithmetic => this is BuiltinTypeSymbol builtin && builtin.BuiltinKind >= BuiltinTypeKind.Bool;
    public bool IsUnscopedEnum => this is EnumSymbol enumeration && !enumeration.IsScoped;
    public bool IsArithmeticOrUnscopedEnum => IsArithmetic || IsUnscopedEnum;
    public bool IsIntegerOrUnscopedEnum => IsInteger || IsUnscopedEnum;
    public bool IsReference => TypeKind is TypeKind.LValueReference or TypeKind.RValueReference;
    public bool IsScalar => TypeKind is TypeKind.Pointer or TypeKind.MemberPointer or TypeKind.Enum or TypeKind.Vector || (this is BuiltinTypeSymbol && !IsVoid);
    public bool IsFunction => TypeKind == TypeKind.Function;
    public bool IsUnboundedArray => this is ArrayTypeSymbol array && array.Length is null;

    /// <summary>Tells that the type depends on the parameters of a template</summary>
    public virtual bool IsDependent => false;

    /// <summary>Tests for a type whose size is known, which a class or enumeration being defined does not have yet</summary>
    public virtual bool IsComplete => true;

    internal bool IsBuiltin(BuiltinTypeKind kind) => this is BuiltinTypeSymbol builtin && builtin.BuiltinKind == kind;
}

///<summary>Stands for a type that could not be determined</summary>
public sealed class ErrorTypeSymbol : TypeSymbol
{
    public static ErrorTypeSymbol Instance { get; } = new();

    private ErrorTypeSymbol()
        : base("<error type>")
    {
    }

    public override TypeKind TypeKind => TypeKind.Error;
}

///<summary>Stands for 'auto' or 'decltype(auto)' until an initializer or return statement gives the type</summary>
public sealed class PlaceholderTypeSymbol : TypeSymbol
{
    public static PlaceholderTypeSymbol Auto { get; } = new("auto");
    public static PlaceholderTypeSymbol DecltypeAuto { get; } = new("decltype(auto)");

    private PlaceholderTypeSymbol(string name)
        : base(name)
    {
    }

    public override TypeKind TypeKind => TypeKind.Placeholder;
}

///<summary>Represents a fundamental type</summary>
public sealed class BuiltinTypeSymbol : TypeSymbol
{
    internal BuiltinTypeSymbol(BuiltinTypeKind kind)
        : base(GetName(kind))
    {
        BuiltinKind = kind;
    }

    public override TypeKind TypeKind => TypeKind.Builtin;
    public BuiltinTypeKind BuiltinKind { get; }
    public override bool IsComplete => BuiltinKind != BuiltinTypeKind.Void;

    private static string GetName(BuiltinTypeKind kind) => kind switch
    {
        BuiltinTypeKind.Void => "void",
        BuiltinTypeKind.NullPointer => "std::nullptr_t",
        BuiltinTypeKind.Bool => "bool",
        BuiltinTypeKind.Char => "char",
        BuiltinTypeKind.SignedChar => "signed char",
        BuiltinTypeKind.UnsignedChar => "unsigned char",
        BuiltinTypeKind.Char8 => "char8_t",
        BuiltinTypeKind.Char16 => "char16_t",
        BuiltinTypeKind.Char32 => "char32_t",
        BuiltinTypeKind.WideChar => "wchar_t",
        BuiltinTypeKind.Short => "short",
        BuiltinTypeKind.UnsignedShort => "unsigned short",
        BuiltinTypeKind.Int => "int",
        BuiltinTypeKind.UnsignedInt => "unsigned int",
        BuiltinTypeKind.Long => "long",
        BuiltinTypeKind.UnsignedLong => "unsigned long",
        BuiltinTypeKind.LongLong => "long long",
        BuiltinTypeKind.UnsignedLongLong => "unsigned long long",
        BuiltinTypeKind.Int128 => "__int128",
        BuiltinTypeKind.UnsignedInt128 => "unsigned __int128",
        BuiltinTypeKind.Float => "float",
        BuiltinTypeKind.Double => "double",
        BuiltinTypeKind.LongDouble => "long double",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}

///<summary>Represents a vector type of RISC-V, whose values only pass between variables and intrinsics</summary>
public sealed class VectorTypeSymbol : TypeSymbol
{
    internal VectorTypeSymbol(C.RVVectorType backendType)
        : base(backendType.BuiltinName)
    {
        BackendType = backendType;
    }

    public override TypeKind TypeKind => TypeKind.Vector;
    public C.RVVectorType BackendType { get; }
}

///<summary>Represents a pointer to an object or function</summary>
public sealed class PointerTypeSymbol : TypeSymbol
{
    internal PointerTypeSymbol(QualifiedType pointee)
        : base(string.Empty)
    {
        PointeeType = pointee;
    }

    public override TypeKind TypeKind => TypeKind.Pointer;
    public QualifiedType PointeeType { get; }
    public override bool IsDependent => PointeeType.Type.IsDependent;

    public override string ToString() => TypeFormatter.Format(this);
}

///<summary>Represents a pointer to a data member or member function of a class</summary>
public sealed class MemberPointerTypeSymbol : TypeSymbol
{
    internal MemberPointerTypeSymbol(TypeSymbol classType, QualifiedType memberType)
        : base(string.Empty)
    {
        ClassType = classType;
        MemberType = memberType;
    }

    public override TypeKind TypeKind => TypeKind.MemberPointer;

    /// <summary>Gets the class whose objects the pointer is used with, which can be dependent in a pattern</summary>
    public TypeSymbol ClassType { get; }

    /// <summary>Gets the type of the member, a function type for a member function</summary>
    public QualifiedType MemberType { get; }
    public bool IsFunctionPointer => MemberType.Type.IsFunction;
    public override bool IsDependent => ClassType.IsDependent || MemberType.Type.IsDependent;

    public override string ToString() => TypeFormatter.Format(this);
}

///<summary>Represents an lvalue or rvalue reference</summary>
public sealed class ReferenceTypeSymbol : TypeSymbol
{
    internal ReferenceTypeSymbol(QualifiedType referredType, bool isRValue)
        : base(string.Empty)
    {
        ReferredType = referredType;
        IsRValue = isRValue;
    }

    public override TypeKind TypeKind => IsRValue ? TypeKind.RValueReference : TypeKind.LValueReference;
    public QualifiedType ReferredType { get; }
    public bool IsRValue { get; }
    public override bool IsDependent => ReferredType.Type.IsDependent;

    public override string ToString() => TypeFormatter.Format(this);
}

///<summary>Represents an array, whose length is null while its bound is unknown</summary>
public sealed class ArrayTypeSymbol : TypeSymbol
{
    internal ArrayTypeSymbol(QualifiedType elementType, long? length)
        : base(string.Empty)
    {
        ElementType = elementType;
        Length = length;
    }

    public override TypeKind TypeKind => TypeKind.Array;
    public QualifiedType ElementType { get; }
    public long? Length { get; }
    public override bool IsDependent => ElementType.Type.IsDependent;
    public override bool IsComplete => Length is not null && ElementType.Type.IsComplete;

    public override string ToString() => TypeFormatter.Format(this);
}

///<summary>Represents a function signature, with the qualifiers a member function puts on its object</summary>
public sealed class FunctionTypeSymbol : TypeSymbol
{
    internal FunctionTypeSymbol(
        QualifiedType returnType,
        ImmutableArray<QualifiedType> parameterTypes,
        bool isVariadic,
        TypeQualifiers qualifiers,
        ReferenceQualifier referenceQualifier,
        bool isNoexcept)
        : base(string.Empty)
    {
        ReturnType = returnType;
        ParameterTypes = parameterTypes;
        IsVariadic = isVariadic;
        Qualifiers = qualifiers;
        ReferenceQualifier = referenceQualifier;
        IsNoexcept = isNoexcept;
    }

    public override TypeKind TypeKind => TypeKind.Function;
    public QualifiedType ReturnType { get; }
    public ImmutableArray<QualifiedType> ParameterTypes { get; }
    public bool IsVariadic { get; }
    public TypeQualifiers Qualifiers { get; }
    public ReferenceQualifier ReferenceQualifier { get; }
    public bool IsNoexcept { get; }
    public override bool IsDependent => ReturnType.Type.IsDependent || ParameterTypes.Any(static parameter => parameter.Type.IsDependent);

    /// <summary>Compares everything overloads are told apart by, which leaves out the return type and 'noexcept'</summary>
    internal bool HasSameParameters(FunctionTypeSymbol other)
        => IsVariadic == other.IsVariadic
            && Qualifiers == other.Qualifiers
            && ReferenceQualifier == other.ReferenceQualifier
            && ParameterTypes.AsSpan().SequenceEqual(other.ParameterTypes.AsSpan());

    public override string ToString() => TypeFormatter.Format(this);
}

///<summary>Writes types in declarator syntax</summary>
internal static class TypeFormatter
{
    public static string Format(TypeSymbol type) => Format(new QualifiedType(type), string.Empty);

    public static string FormatParameters(FunctionTypeSymbol function)
    {
        IEnumerable<string> parameters = function.ParameterTypes.Select(static type => type.ToString());
        return $"({string.Join(", ", function.IsVariadic ? parameters.Append("...") : parameters)})";
    }

    private static string Format(QualifiedType type, string declarator)
    {
        switch (type.Type)
        {
            case PointerTypeSymbol pointer:
                string qualifiers = type.Qualifiers == TypeQualifiers.None ? string.Empty : $" {type.Qualifiers.ToString().ToLowerInvariant().Replace(",", string.Empty)}";
                return Format(pointer.PointeeType, Group(pointer.PointeeType, $"*{qualifiers}{declarator}"));

            case MemberPointerTypeSymbol member:
                string memberQualifiers = type.Qualifiers == TypeQualifiers.None ? string.Empty : $" {type.Qualifiers.ToString().ToLowerInvariant().Replace(",", string.Empty)}";
                return Format(member.MemberType, Group(member.MemberType, $"{member.ClassType}::*{memberQualifiers}{declarator}"));

            case ReferenceTypeSymbol reference:
                return Format(reference.ReferredType, Group(reference.ReferredType, (reference.IsRValue ? "&&" : "&") + declarator));

            case ArrayTypeSymbol array:
                return Format(array.ElementType, $"{declarator}[{array.Length?.ToString(CultureInfo.InvariantCulture)}]");

            case FunctionTypeSymbol function:
                string suffix = (function.Qualifiers == TypeQualifiers.None ? string.Empty : $" {function.Qualifiers.ToString().ToLowerInvariant().Replace(",", string.Empty)}")
                    + function.ReferenceQualifier switch
                    {
                        ReferenceQualifier.LValue => " &",
                        ReferenceQualifier.RValue => " &&",
                        _ => string.Empty,
                    }
                    + (function.IsNoexcept ? " noexcept" : string.Empty);
                return Format(function.ReturnType, $"{declarator}{FormatParameters(function)}{suffix}");

            default:
                return declarator.Length == 0 || declarator[0] is '*' or '&' ? $"{type}{declarator}" : $"{type} {declarator}";
        }
    }

    private static string Group(QualifiedType inner, string declarator)
        => inner.Type is ArrayTypeSymbol or FunctionTypeSymbol ? $"({declarator})" : declarator;
}

///<summary>Creates every type of a translation unit once, so that equal types are the same object</summary>
public sealed class TypeCatalog
{
    private sealed class FunctionTypeComparer : IEqualityComparer<FunctionTypeSymbol>
    {
        public bool Equals(FunctionTypeSymbol? left, FunctionTypeSymbol? right)
            => left is not null && right is not null
                && left.ReturnType == right.ReturnType
                && left.IsNoexcept == right.IsNoexcept
                && left.HasSameParameters(right);

        public int GetHashCode([DisallowNull] FunctionTypeSymbol type)
        {
            var hash = new HashCode();
            hash.Add(type.ReturnType);
            foreach (QualifiedType parameter in type.ParameterTypes)
                hash.Add(parameter);
            hash.Add((type.IsVariadic, type.Qualifiers, type.ReferenceQualifier, type.IsNoexcept));
            return hash.ToHashCode();
        }
    }

    // Fundamental types mean the same everywhere
    private static readonly ImmutableArray<BuiltinTypeSymbol> s_builtinTypes
        = [.. Enum.GetValues<BuiltinTypeKind>().Select(static kind => new BuiltinTypeSymbol(kind))];

    private readonly Dictionary<QualifiedType, PointerTypeSymbol> _pointers = [];
    private readonly Dictionary<(TypeSymbol, QualifiedType), MemberPointerTypeSymbol> _memberPointers = [];
    private readonly Dictionary<(QualifiedType, bool), ReferenceTypeSymbol> _references = [];
    private readonly Dictionary<(QualifiedType, long?), ArrayTypeSymbol> _arrays = [];
    private readonly Dictionary<FunctionTypeSymbol, FunctionTypeSymbol> _functions = new(new FunctionTypeComparer());

    public static QualifiedType Error => new(ErrorTypeSymbol.Instance);
    public static QualifiedType Void => Builtin(BuiltinTypeKind.Void);
    public static QualifiedType Bool => Builtin(BuiltinTypeKind.Bool);
    public static QualifiedType Int => Builtin(BuiltinTypeKind.Int);

    public static QualifiedType Builtin(BuiltinTypeKind kind, TypeQualifiers qualifiers = TypeQualifiers.None)
        => new(s_builtinTypes[(int)kind], qualifiers);

    public QualifiedType PointerTo(QualifiedType pointee)
    {
        if (pointee.Type.IsError)
            return Error;

        if (!_pointers.TryGetValue(pointee, out PointerTypeSymbol? type))
            _pointers.Add(pointee, type = new PointerTypeSymbol(pointee));
        return new QualifiedType(type);
    }

    public QualifiedType MemberPointerTo(TypeSymbol classType, QualifiedType member)
    {
        if (classType.IsError || member.Type.IsError)
            return Error;

        if (!_memberPointers.TryGetValue((classType, member), out MemberPointerTypeSymbol? type))
            _memberPointers.Add((classType, member), type = new MemberPointerTypeSymbol(classType, member));
        return new QualifiedType(type);
    }

    /// <summary>Creates a reference, where one to an existing reference is an rvalue reference only if both are</summary>
    public QualifiedType ReferenceTo(QualifiedType referred, bool isRValue)
    {
        if (referred.Type.IsError)
            return Error;

        if (referred.Type is ReferenceTypeSymbol inner)
        {
            referred = inner.ReferredType;
            isRValue &= inner.IsRValue;
        }

        if (!_references.TryGetValue((referred, isRValue), out ReferenceTypeSymbol? type))
            _references.Add((referred, isRValue), type = new ReferenceTypeSymbol(referred, isRValue));
        return new QualifiedType(type);
    }

    public QualifiedType ArrayOf(QualifiedType element, long? length)
    {
        if (element.Type.IsError)
            return Error;

        if (!_arrays.TryGetValue((element, length), out ArrayTypeSymbol? type))
            _arrays.Add((element, length), type = new ArrayTypeSymbol(element, length));
        return new QualifiedType(type);
    }

    public FunctionTypeSymbol Function(
        QualifiedType returnType,
        ImmutableArray<QualifiedType> parameterTypes,
        bool isVariadic = false,
        TypeQualifiers qualifiers = TypeQualifiers.None,
        ReferenceQualifier referenceQualifier = ReferenceQualifier.None,
        bool isNoexcept = false)
    {
        var type = new FunctionTypeSymbol(returnType, parameterTypes, isVariadic, qualifiers, referenceQualifier, isNoexcept);
        if (_functions.TryGetValue(type, out FunctionTypeSymbol? existing))
            return existing;

        _functions.Add(type, type);
        return type;
    }

    public FunctionTypeSymbol WithReturnType(FunctionTypeSymbol type, QualifiedType returnType)
        => Function(returnType, type.ParameterTypes, type.IsVariadic, type.Qualifiers, type.ReferenceQualifier, type.IsNoexcept);

    public FunctionTypeSymbol WithNoexcept(FunctionTypeSymbol type, bool isNoexcept)
        => Function(type.ReturnType, type.ParameterTypes, type.IsVariadic, type.Qualifiers, type.ReferenceQualifier, isNoexcept);

    /// <summary>Adds qualifiers, which do nothing to references and functions and go to the elements of an array</summary>
    public QualifiedType Qualify(QualifiedType type, TypeQualifiers qualifiers)
    {
        if (qualifiers == TypeQualifiers.None)
            return type;

        return type.Type switch
        {
            ReferenceTypeSymbol or FunctionTypeSymbol or ErrorTypeSymbol => type,
            ArrayTypeSymbol array => ArrayOf(Qualify(array.ElementType, qualifiers), array.Length),
            _ => type with { Qualifiers = type.Qualifiers | qualifiers },
        };
    }

    /// <summary>Removes the outermost qualifiers, for an array those of its elements</summary>
    public QualifiedType Unqualify(QualifiedType type)
        => type.Type is ArrayTypeSymbol array ? ArrayOf(Unqualify(array.ElementType), array.Length) : type.Unqualified;

    /// <summary>Applies the adjustments a parameter type goes through, except for dropping its qualifiers</summary>
    public QualifiedType Decay(QualifiedType type) => type.Type switch
    {
        ArrayTypeSymbol array => PointerTo(array.ElementType),
        FunctionTypeSymbol => PointerTo(type),
        _ => type,
    };
}

///<summary>Answers the questions about types that depend on the target</summary>
internal sealed class TypeFacts(C.TargetInfo target)
{
    public C.TargetInfo Target { get; } = target;

    public BuiltinTypeKind SizeTypeKind { get; } = target.PointerSize == target.IntLayout.Size
        ? BuiltinTypeKind.UnsignedInt
        : target.PointerSize == target.LongLayout.Size ? BuiltinTypeKind.UnsignedLong : BuiltinTypeKind.UnsignedLongLong;

    public QualifiedType SizeType => TypeCatalog.Builtin(SizeTypeKind);
    public QualifiedType DifferenceType => TypeCatalog.Builtin(SizeTypeKind - 1);

    private bool HasShortWideChar => Target.OperatingSystem == OperatingSystemKind.Windows;

    private C.PrimitiveLayout GetLayout(BuiltinTypeKind kind) => kind switch
    {
        BuiltinTypeKind.Bool => Target.BoolLayout,
        BuiltinTypeKind.Char or BuiltinTypeKind.SignedChar or BuiltinTypeKind.UnsignedChar or BuiltinTypeKind.Char8 => Target.CharLayout,
        BuiltinTypeKind.Short or BuiltinTypeKind.UnsignedShort or BuiltinTypeKind.Char16 => Target.ShortLayout,
        BuiltinTypeKind.WideChar => HasShortWideChar ? Target.ShortLayout : Target.IntLayout,
        BuiltinTypeKind.Int or BuiltinTypeKind.UnsignedInt or BuiltinTypeKind.Char32 => Target.IntLayout,
        BuiltinTypeKind.Long or BuiltinTypeKind.UnsignedLong => Target.LongLayout,
        BuiltinTypeKind.LongLong or BuiltinTypeKind.UnsignedLongLong => Target.LongLongLayout,
        BuiltinTypeKind.Int128 or BuiltinTypeKind.UnsignedInt128 => new C.PrimitiveLayout(16, 16),
        BuiltinTypeKind.Float => Target.FloatLayout,
        BuiltinTypeKind.Double => Target.DoubleLayout,
        BuiltinTypeKind.LongDouble => Target.LongDoubleLayout,
        BuiltinTypeKind.NullPointer => new C.PrimitiveLayout(Target.PointerSize, Target.PointerAlignment),
        _ => new C.PrimitiveLayout(1, 1),
    };

    /// <summary>Gets the C type a fundamental type is compiled as</summary>
    public C.BuiltinTypeKind GetBackendKind(BuiltinTypeKind kind) => kind switch
    {
        BuiltinTypeKind.Void => C.BuiltinTypeKind.Void,
        BuiltinTypeKind.Bool => C.BuiltinTypeKind.Bool,
        BuiltinTypeKind.Char => C.BuiltinTypeKind.Char,
        BuiltinTypeKind.SignedChar => C.BuiltinTypeKind.SignedChar,
        BuiltinTypeKind.UnsignedChar or BuiltinTypeKind.Char8 => C.BuiltinTypeKind.UnsignedChar,
        BuiltinTypeKind.Short => C.BuiltinTypeKind.Short,
        BuiltinTypeKind.UnsignedShort or BuiltinTypeKind.Char16 => C.BuiltinTypeKind.UnsignedShort,
        BuiltinTypeKind.WideChar when HasShortWideChar => C.BuiltinTypeKind.UnsignedShort,
        BuiltinTypeKind.WideChar => Target.IsArm ? C.BuiltinTypeKind.UnsignedInt : C.BuiltinTypeKind.Int,
        BuiltinTypeKind.Int => C.BuiltinTypeKind.Int,
        BuiltinTypeKind.UnsignedInt or BuiltinTypeKind.Char32 => C.BuiltinTypeKind.UnsignedInt,
        BuiltinTypeKind.Long => C.BuiltinTypeKind.Long,
        BuiltinTypeKind.UnsignedLong => C.BuiltinTypeKind.UnsignedLong,
        BuiltinTypeKind.LongLong => C.BuiltinTypeKind.LongLong,
        BuiltinTypeKind.UnsignedLongLong => C.BuiltinTypeKind.UnsignedLongLong,
        BuiltinTypeKind.Int128 => C.BuiltinTypeKind.Int128,
        BuiltinTypeKind.UnsignedInt128 => C.BuiltinTypeKind.UnsignedInt128,
        BuiltinTypeKind.Float => C.BuiltinTypeKind.Float,
        BuiltinTypeKind.Double => C.BuiltinTypeKind.Double,
        BuiltinTypeKind.LongDouble => C.BuiltinTypeKind.LongDouble,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>Gets the size of a complete object type, or of the pointer a reference is stored as</summary>
    public long SizeOf(TypeSymbol type) => type switch
    {
        BuiltinTypeSymbol builtin => GetLayout(builtin.BuiltinKind).Size,
        PointerTypeSymbol or ReferenceTypeSymbol => Target.PointerSize,
        MemberPointerTypeSymbol member => member.IsFunctionPointer ? 2 * Target.PointerSize : Target.PointerSize,
        ArrayTypeSymbol array => checked(SizeOf(array.ElementType.Type) * (array.Length ?? 0)),
        EnumSymbol enumeration => SizeOf(enumeration.UnderlyingType),
        ClassSymbol @class => @class.Layout?.Size ?? 0,
        VectorTypeSymbol vector => Target.SizeOf(vector.BackendType),
        _ => 0,
    };

    /// <summary>Tests for types that need more alignment than any allocation has</summary>
    public bool IsOverAligned(TypeSymbol type) => AlignOf(type) > 2 * Target.PointerSize;

    public int AlignOf(TypeSymbol type) => type switch
    {
        BuiltinTypeSymbol builtin => GetLayout(builtin.BuiltinKind).Alignment,
        PointerTypeSymbol or MemberPointerTypeSymbol or ReferenceTypeSymbol => Target.PointerAlignment,
        ArrayTypeSymbol array => AlignOf(array.ElementType.Type),
        EnumSymbol enumeration => AlignOf(enumeration.UnderlyingType),
        ClassSymbol @class => @class.Layout?.Alignment ?? 1,
        VectorTypeSymbol vector => Target.AlignOf(vector.BackendType),
        _ => 1,
    };

    public int GetBitWidth(TypeSymbol type) => type.IsBool ? 1 : checked((int)SizeOf(type) * 8);

    public bool IsSigned(TypeSymbol type) => type switch
    {
        EnumSymbol enumeration => IsSigned(enumeration.UnderlyingType),
        BuiltinTypeSymbol builtin => builtin.BuiltinKind switch
        {
            BuiltinTypeKind.Char => Target.IsCharSigned,
            BuiltinTypeKind.WideChar => !HasShortWideChar && !Target.IsArm,
            BuiltinTypeKind.SignedChar or BuiltinTypeKind.Short or BuiltinTypeKind.Int or BuiltinTypeKind.Long
                or BuiltinTypeKind.LongLong or BuiltinTypeKind.Int128 => true,
            _ => builtin.IsFloating,
        },
        _ => false,
    };

    /// <summary>Wraps a value to what an object of the type can hold</summary>
    public Int128 Truncate(Int128 value, TypeSymbol type)
    {
        if (type.IsBool)
            return value != 0 ? 1 : 0;

        int unused = 128 - GetBitWidth(type);
        return IsSigned(type) ? value << unused >> unused : (Int128)((UInt128)value << unused >> unused);
    }

    public bool CanRepresent(TypeSymbol type, Int128 value)
        => Truncate(value, type) == value;

    /// <summary>Tests whether an integer type holds every value of another</summary>
    public bool CanRepresentAll(TypeSymbol type, TypeSymbol source)
    {
        int width = GetBitWidth(type);
        int sourceWidth = GetBitWidth(source);
        return IsSigned(source)
            ? IsSigned(type) && width >= sourceWidth
            : IsSigned(type) ? width > sourceWidth : width >= sourceWidth;
    }

    /// <summary>Gets the type integral promotion turns an integer or unscoped enumeration into</summary>
    public TypeSymbol Promote(TypeSymbol type)
    {
        if (type is EnumSymbol enumeration)
            return enumeration.HasFixedUnderlyingType ? Promote(enumeration.UnderlyingType) : enumeration.PromotedType;

        if (type is not BuiltinTypeSymbol builtin || builtin.BuiltinKind is not (>= BuiltinTypeKind.Bool and <= BuiltinTypeKind.UnsignedShort))
            return type;

        // The character types of a fixed width can be as wide as int or wider
        for (BuiltinTypeKind kind = BuiltinTypeKind.Int; ; kind++)
        {
            TypeSymbol candidate = TypeCatalog.Builtin(kind).Type;
            if (CanRepresentAll(candidate, type))
                return candidate;
        }
    }

    /// <summary>Gets the type both operands of an arithmetic operator are converted to</summary>
    public TypeSymbol GetCommonArithmeticType(TypeSymbol left, TypeSymbol right)
    {
        if (left.IsFloating || right.IsFloating)
            return !right.IsFloating || (left.IsFloating && GetKind(left) >= GetKind(right)) ? left : right;

        left = Promote(left);
        right = Promote(right);
        if (ReferenceEquals(left, right))
            return left;

        // Signed and unsigned kinds of one rank stand next to each other
        bool isLeftSigned = IsSigned(left);
        if (isLeftSigned == IsSigned(right))
            return GetKind(left) >= GetKind(right) ? left : right;

        (TypeSymbol signed, TypeSymbol unsigned) = isLeftSigned ? (left, right) : (right, left);
        if (GetKind(unsigned) > GetKind(signed))
            return unsigned;

        return CanRepresentAll(signed, unsigned) ? signed : TypeCatalog.Builtin(GetKind(signed) + 1).Type;

        static BuiltinTypeKind GetKind(TypeSymbol type) => ((BuiltinTypeSymbol)type).BuiltinKind;
    }
}

///<summary>Holds the value of a constant expression</summary>
///<remarks>An unsigned 128-bit value keeps its bits in the signed representation</remarks>
public readonly record struct ConstantValue
{
    private ConstantValue(Int128 integer, double floating, bool isFloating)
    {
        Integer = integer;
        Floating = floating;
        IsFloating = isFloating;
    }

    public Int128 Integer { get; }
    public double Floating { get; }
    public bool IsFloating { get; }

    public bool IsZero => IsFloating ? Floating == 0 : Integer == 0;

    public static ConstantValue FromInteger(Int128 value) => new(value, 0, false);
    public static ConstantValue FromFloating(double value) => new(0, value, true);
    public static ConstantValue FromBool(bool value) => new(value ? 1 : 0, 0, false);

    public override string ToString()
        => IsFloating ? Floating.ToString(CultureInfo.InvariantCulture) : Integer.ToString(CultureInfo.InvariantCulture);
}
