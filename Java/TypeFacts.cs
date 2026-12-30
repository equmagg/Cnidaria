using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Answers questions about types that need no compilation</summary>
internal static class TypeFacts
{
    ///<summary>The Java primitive types, including the unsigned ones, without void</summary>
    public static bool IsPrimitive(TypeSymbol type) => type.SpecialType == SpecialType.System_Boolean || IsNumeric(type);

    public static bool IsNumeric(TypeSymbol type)
        => IsIntegral(type) || type.SpecialType is SpecialType.System_Single or SpecialType.System_Double;

    public static bool IsIntegral(TypeSymbol type) => IntegerBits(type) != 0;
    public static bool IsBoolean(TypeSymbol type) => type.SpecialType == SpecialType.System_Boolean;
    public static bool IsVoid(TypeSymbol type) => type.SpecialType == SpecialType.System_Void;
    public static bool IsString(TypeSymbol type) => type.SpecialType == SpecialType.System_String;
    public static bool IsObject(TypeSymbol type) => type.SpecialType == SpecialType.System_Object;
    public static bool IsNull(TypeSymbol type) => type == NullTypeSymbol.Instance;
    public static bool IsInterface(TypeSymbol type) => type is NamedTypeSymbol named && named.TypeKind == TypeKind.Interface;
    ///<summary>Whether the type is a C# enum, one from Java source is a class</summary>
    public static bool IsSystemEnum(TypeSymbol type) => type is NamedTypeSymbol named && named.TypeKind == TypeKind.Enum;
    public static bool IsError(TypeSymbol type) => type.Kind == SymbolKind.Error && !IsNull(type);

    ///<summary>Returns zero for a type that is not integral</summary>
    public static int IntegerBits(TypeSymbol type) => type.SpecialType switch
    {
        SpecialType.System_Int8 or SpecialType.System_UInt8 => 8,
        SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Char => 16,
        SpecialType.System_Int32 or SpecialType.System_UInt32 => 32,
        SpecialType.System_Int64 or SpecialType.System_UInt64 => 64,
        _ => 0,
    };

    public static bool IsUnsigned(TypeSymbol type) => type.SpecialType is
        SpecialType.System_UInt8 or SpecialType.System_UInt16 or SpecialType.System_Char or SpecialType.System_UInt32 or SpecialType.System_UInt64;

    ///<summary>Returns the type that a nullable value type holds, a Java wrapper is one over a primitive type</summary>
    public static TypeSymbol? UnderlyingValueType(TypeSymbol type)
        => type is SubstitutedNamedTypeSymbol substituted && IsNullable(substituted.OriginalDefinition) ? substituted.TypeArguments[0] : null;

    private static bool IsNullable(NamedTypeSymbol definition)
        => definition.Name == "Nullable" && definition.Arity == 1 && definition.ContainingSymbol is NamespaceSymbol @namespace && GetFullName(@namespace) == "System";

    ///<summary>A wrapper is a reference type in Java although metadata has a value type for it, and a type variable is used like one</summary>
    public static bool IsReference(TypeSymbol type)
        => type.IsReferenceType || type is TypeParameterSymbol || IsNull(type) || UnderlyingValueType(type) is not null;

    ///<summary>Whether the type itself can be written as a Java type or at least hold a value in Java code</summary>
    public static bool IsExpressible(TypeSymbol type) => type switch
    {
        // An array of nullable values is not an array of references, which the array of a wrapper is
        ArrayTypeSymbol array => array.IsSZArray && !IsVoid(array.ElementType) && UnderlyingValueType(array.ElementType) is null && IsExpressible(array.ElementType),
        NamedTypeSymbol named => !IsError(type) && !named.IsRefLikeType && !IsNestedInGenericType(named) &&
            (named is not SubstitutedNamedTypeSymbol || named.TypeArguments.All(static a => IsExpressible(a) && !IsVoid(a))),
        TypeParameterSymbol => true,
        _ => false,
    };

    private static bool IsNestedInGenericType(NamedTypeSymbol type)
    {
        for (Symbol? current = type.ContainingSymbol; current is NamedTypeSymbol containing; current = containing.ContainingSymbol)
        {
            if (containing.Arity != 0 && !KnownTypes.IsErasedGeneric(containing))
                return true;
        }

        return false;
    }

    public static string GetFullName(NamespaceSymbol @namespace)
        => @namespace.ContainingSymbol is NamespaceSymbol parent && !parent.IsGlobalNamespace ? GetFullName(parent) + "." + @namespace.Name : @namespace.Name;

    public static NamedTypeSymbol GetOutermostType(NamedTypeSymbol type)
    {
        type = type.OriginalDefinition;
        while (type.ContainingSymbol is NamedTypeSymbol containing)
            type = containing;

        return type;
    }

    ///<summary>Writes a type the way Java source does</summary>
    public static string Display(TypeSymbol type) => type.SpecialType switch
    {
        SpecialType.System_Void => "void",
        SpecialType.System_Boolean => "boolean",
        SpecialType.System_Char => "char",
        SpecialType.System_Int8 => "byte",
        SpecialType.System_UInt8 => "unsigned byte",
        SpecialType.System_Int16 => "short",
        SpecialType.System_UInt16 => "unsigned short",
        SpecialType.System_Int32 => "int",
        SpecialType.System_UInt32 => "unsigned int",
        SpecialType.System_Int64 => "long",
        SpecialType.System_UInt64 => "unsigned long",
        SpecialType.System_Single => "float",
        SpecialType.System_Double => "double",
        SpecialType.System_Exception => "Throwable",
        _ when type is ArrayTypeSymbol array && array.IsSZArray => Display(array.ElementType) + "[]",
        _ when type is SourceTypeSymbol source && source.Syntax is ClassBodySyntax => $"anonymous {Display(source.Interfaces.FirstOrDefault() ?? source.BaseType!)}",
        _ when UnderlyingValueType(type) is TypeSymbol underlying => WrapperName(underlying) ?? $"System.Nullable<{Display(underlying)}>",
        _ when type is SubstitutedNamedTypeSymbol generic => DisplayGeneric(generic),
        _ when type is IntersectionTypeSymbol intersection => string.Join(" & ", intersection.Types.Select(Display)),
        _ when type is CapturedTypeSymbol captured => $"capture of {Display(captured.Wildcard)}",
        _ when type is WildcardTypeSymbol wildcard => wildcard.WildcardKind switch
        {
            WildcardKind.Extends => $"? extends {Display(wildcard.Bound)}",
            WildcardKind.Super => $"? super {Display(wildcard.Bound)}",
            _ => "?",
        },
        _ => type.Name,
    };

    // The other type arguments of an inner class belong to the code around it
    private static string DisplayGeneric(SubstitutedNamedTypeSymbol type)
    {
        ImmutableArray<TypeSymbol> arguments = type.TypeArguments;
        if (type.OriginalDefinition is SourceTypeSymbol definition)
            arguments = arguments.RemoveRange(0, definition.OuterTypeParameters.Length);

        return arguments.IsEmpty ? Display(type.OriginalDefinition) : $"{type.OriginalDefinition.Name}<{Display(arguments)}>";
    }

    private static string? WrapperName(TypeSymbol primitive) => primitive.SpecialType switch
    {
        SpecialType.System_Boolean => "Boolean",
        SpecialType.System_Char => "Character",
        SpecialType.System_Int8 => "Byte",
        SpecialType.System_Int16 => "Short",
        SpecialType.System_Int32 => "Integer",
        SpecialType.System_Int64 => "Long",
        SpecialType.System_Single => "Float",
        SpecialType.System_Double => "Double",
        _ => null,
    };

    public static string Display(IEnumerable<TypeSymbol> types) => string.Join(",", types.Select(Display));
}

///<summary>Finds the types with a meaning to the language</summary>
///<remarks>
///The library declares the Java members of a system type in a static class with the Java name of the type, the companion.
///Its extension methods are the instance members, and the remaining members are the static ones
///</remarks>
internal sealed class KnownTypes
{
    private readonly TypeManager _types;
    private readonly NamedTypeSymbol? _nullable;
    private readonly Dictionary<NamedTypeSymbol, TypeSymbol> _typeByCompanion = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TypeSymbol, NamedTypeSymbol> _companionByType = new(ReferenceEqualityComparer.Instance);

    // Overriding a Java member on the left has to override the system member on the right
    private static readonly (SpecialType Type, string Name, int ParameterCount, string SystemName)[] s_virtualMembers =
    [
        (SpecialType.System_Object, "toString", 0, "ToString"),
        (SpecialType.System_Object, "equals", 1, "Equals"),
        (SpecialType.System_Object, "hashCode", 0, "GetHashCode"),
        (SpecialType.System_Exception, "getMessage", 0, "get_Message"),
    ];

    ///<param name="importedTypes">The types from other Java modules by their erased forms</param>
    public KnownTypes(TypeManager types, Func<string, NamespaceSymbol?> findNamespace, IReadOnlyDictionary<NamedTypeSymbol, SourceTypeSymbol> importedTypes)
    {
        _types = types;
        Relations = new TypeRelations(this, types, importedTypes);
        Conversions = new Conversions(this);
        MemberLookup = new MemberLookup(this);
        _nullable = findNamespace("System")?.GetTypeMembers("Nullable", 1).FirstOrDefault();
        Object = types.GetSpecialType(SpecialType.System_Object);
        ObjectToString = Object.GetMembers().OfType<MethodSymbol>().First(static m => m.Name == nameof(ToString) && m.Parameters.IsEmpty);
        String = types.GetSpecialType(SpecialType.System_String);
        Throwable = types.GetSpecialType(SpecialType.System_Exception);
        Void = types.GetSpecialType(SpecialType.System_Void);
        Boolean = types.GetSpecialType(SpecialType.System_Boolean);
        Char = types.GetSpecialType(SpecialType.System_Char);
        Byte = types.GetSpecialType(SpecialType.System_Int8);
        Short = types.GetSpecialType(SpecialType.System_Int16);
        Int = types.GetSpecialType(SpecialType.System_Int32);
        UnsignedInt = types.GetSpecialType(SpecialType.System_UInt32);
        Long = types.GetSpecialType(SpecialType.System_Int64);
        UnsignedLong = types.GetSpecialType(SpecialType.System_UInt64);
        Float = types.GetSpecialType(SpecialType.System_Single);
        Double = types.GetSpecialType(SpecialType.System_Double);

        NamespaceSymbol javaLang = findNamespace("java.lang") ?? throw new InvalidOperationException("The Java library is missing.");
        Enum = javaLang.GetTypeMembers("Enum", 1)[0];
        Comparable = javaLang.GetTypeMembers("Comparable", 1)[0];
        Iterable = javaLang.GetTypeMembers("Iterable", 1)[0];
        // C# would check this bound for the type arguments in metadata, which are all Object
        Enum.TypeParameters[0].AddConstraintType(types.ConstructNamedType(Enum, [Enum.TypeParameters[0]]));
        Record = javaLang.GetTypeMembers("Record", 0)[0];
        Wrappers = [.. new[] { Boolean, Char, Byte, Short, Int, UnsignedInt, Long, UnsignedLong, Float, Double }.Select(Box).OfType<TypeSymbol>()];
        AddCompanion("Object", Object);
        AddCompanion("String", String);
        AddCompanion("Throwable", Throwable);
        AddCompanion("Boolean", Box(Boolean));
        AddCompanion("Character", Box(Char));
        AddCompanion("Byte", Box(Byte));
        AddCompanion("Short", Box(Short));
        AddCompanion("Integer", Box(Int));
        AddCompanion("Long", Box(Long));
        AddCompanion("Float", Box(Float));
        AddCompanion("Double", Box(Double));

        void AddCompanion(string name, TypeSymbol? type)
        {
            if (type is null || javaLang.GetTypeMembers(name, 0) is not [NamedTypeSymbol companion, ..])
                return;

            _typeByCompanion.Add(companion, type);
            _companionByType.Add(type, companion);
        }
    }

    public TypeRelations Relations { get; }
    public Conversions Conversions { get; }
    public MemberLookup MemberLookup { get; }
    public ImmutableArray<TypeSymbol> Wrappers { get; }
    public NamedTypeSymbol Object { get; }
    public MethodSymbol ObjectToString { get; }
    public NamedTypeSymbol String { get; }
    public NamedTypeSymbol Throwable { get; }
    public NamedTypeSymbol Void { get; }
    public NamedTypeSymbol Boolean { get; }
    public NamedTypeSymbol Char { get; }
    public NamedTypeSymbol Byte { get; }
    public NamedTypeSymbol Short { get; }
    public NamedTypeSymbol Int { get; }
    public NamedTypeSymbol UnsignedInt { get; }
    public NamedTypeSymbol Long { get; }
    public NamedTypeSymbol UnsignedLong { get; }
    public NamedTypeSymbol Float { get; }
    public NamedTypeSymbol Double { get; }
    public NamedTypeSymbol Enum { get; }
    public NamedTypeSymbol Comparable { get; }
    public NamedTypeSymbol Iterable { get; }
    public NamedTypeSymbol Record { get; }

    public TypeSymbol GetPrimitiveType(SyntaxKind keyword, bool isUnsigned) => (keyword, isUnsigned) switch
    {
        (SyntaxKind.VoidKeyword, _) => Void,
        (SyntaxKind.BooleanKeyword, _) => Boolean,
        (SyntaxKind.CharKeyword, _) => Char,
        (SyntaxKind.ByteKeyword, false) => Byte,
        (SyntaxKind.ByteKeyword, true) => _types.GetSpecialType(SpecialType.System_UInt8),
        (SyntaxKind.ShortKeyword, false) => Short,
        (SyntaxKind.ShortKeyword, true) => _types.GetSpecialType(SpecialType.System_UInt16),
        (SyntaxKind.IntKeyword, false) => Int,
        (SyntaxKind.IntKeyword, true) => UnsignedInt,
        (SyntaxKind.LongKeyword, false) => Long,
        (SyntaxKind.LongKeyword, true) => UnsignedLong,
        (SyntaxKind.FloatKeyword, _) => Float,
        (SyntaxKind.DoubleKeyword, _) => Double,
        _ => BoundBadExpression.ErrorType,
    };

    ///<summary>Returns the wrapper of a primitive type, the unsigned ones have wrappers without a Java name</summary>
    public TypeSymbol? Box(TypeSymbol primitive) => _nullable is null ? null : _types.ConstructNamedType(_nullable, [primitive]);

    ///<summary>Returns a value type as its wrapper, and every other type as it is</summary>
    public TypeSymbol ToReference(TypeSymbol type) => TypeFacts.IsReference(type) || TypeFacts.IsVoid(type) || TypeFacts.IsError(type) ? type : Box(type) ?? Object;

    ///<summary>Whether the reference type arguments of a generic type are erased, those of C# types exist at run time</summary>
    public static bool IsErasedGeneric(NamedTypeSymbol definition)
        => definition is SourceTypeSymbol || TypeFacts.GetOutermostType(definition).ContainingSymbol is NamespaceSymbol @namespace &&
            $"{TypeFacts.GetFullName(@namespace)}.".StartsWith("java.", StringComparison.Ordinal);

    ///<summary>Returns the primitive type itself or the one a wrapper holds, also when only the bound of the type is a wrapper</summary>
    public static TypeSymbol? Unbox(TypeSymbol type)
    {
        if (TypeFacts.IsPrimitive(type))
            return type;

        ImmutableArray<TypeSymbol> bounds = type switch
        {
            TypeParameterSymbol parameter => parameter.ConstraintTypes,
            CapturedTypeSymbol captured => captured.UpperBounds,
            IntersectionTypeSymbol intersection => intersection.Types,
            _ => [],
        };
        if (bounds.Select(Unbox).FirstOrDefault(static b => b is not null) is TypeSymbol bound)
            return bound;

        return TypeFacts.UnderlyingValueType(type) is TypeSymbol underlying && TypeFacts.IsPrimitive(underlying) ? underlying : null;
    }

    ///<summary>Replaces a companion by the type whose members it declares</summary>
    public TypeSymbol Unmap(NamedTypeSymbol type) => _typeByCompanion.GetValueOrDefault(type, type);

    public NamedTypeSymbol? GetCompanion(TypeSymbol type) => _companionByType.GetValueOrDefault(type);

    ///<summary>Whether the method is an instance member in Java and a static method in metadata</summary>
    public bool IsCompanionInstanceMethod(MethodSymbol method)
        => method.IsExtensionMethod && method.ContainingSymbol is NamedTypeSymbol type && _typeByCompanion.ContainsKey(type);

    public bool IsInstanceMethod(MethodSymbol method) => !method.IsStatic || IsCompanionInstanceMethod(method);

    ///<summary>Returns the parameters of a method without the receiver</summary>
    public ImmutableArray<ParameterSymbol> GetParameters(MethodSymbol method)
        => IsCompanionInstanceMethod(method) ? method.Parameters.RemoveAt(0) : method.Parameters;

    ///<summary>Returns the type that declares a member as Java sees it</summary>
    public TypeSymbol GetDeclaringType(Symbol member) => Unmap(((NamedTypeSymbol)member.ContainingSymbol!).OriginalDefinition);

    ///<summary>Returns the virtual system method behind a method of a companion</summary>
    public MethodSymbol? GetVirtualSystemMethod(MethodSymbol method)
    {
        if (!IsCompanionInstanceMethod(method))
            return null;

        TypeSymbol type = GetDeclaringType(method);
        int parameterCount = method.Parameters.Length - 1;
        foreach ((SpecialType owner, string name, int count, string systemName) in s_virtualMembers)
        {
            if (type.SpecialType != owner || method.Name != name || parameterCount != count)
                continue;

            foreach (Symbol member in ((NamedTypeSymbol)type).GetMembers())
            {
                if (member is MethodSymbol candidate && !candidate.IsStatic && candidate.Name == systemName && candidate.Parameters.Length == count)
                    return candidate;
            }
        }

        return null;
    }
}
