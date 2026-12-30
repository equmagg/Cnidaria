using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

// Types and members that only exist while Java code is bound, metadata has nothing like them

///<summary>Identifies the bound of a wildcard</summary>
internal enum WildcardKind : byte
{
    Unbounded,
    Extends,
    Super,
}

///<summary>Represents a wildcard, which only stands for a type argument</summary>
internal sealed class WildcardTypeSymbol(TypeRelations relations, WildcardKind wildcardKind, TypeSymbol bound) : TypeSymbol
{
    public WildcardKind WildcardKind { get; } = wildcardKind;
    ///<summary>Object without a written bound</summary>
    public TypeSymbol Bound { get; } = bound;

    public override string Name => "?";
    public override Symbol? ContainingSymbol => null;
    public override ImmutableArray<Location> Locations => [];
    public override bool IsReferenceType => true;

    internal override TypeSymbol SubstituteTypeParameters(TypeManager types, ImmutableDictionary<TypeParameterSymbol, TypeSymbol> map)
    {
        TypeSymbol bound = TypeSubstituter.Substitute(Bound, types, map);
        if (bound == Bound)
            return this;

        // No other type argument fits a primitive one
        return TypeFacts.IsReference(bound) ? relations.GetWildcard(WildcardKind, bound) : bound;
    }
}

///<summary>Represents the unknown type that a wildcard stands for in one expression, JLS 5.1.10</summary>
internal sealed class CapturedTypeSymbol(WildcardTypeSymbol wildcard) : TypeSymbol
{
    public WildcardTypeSymbol Wildcard { get; } = wildcard;
    ///<summary>The bounds can refer to the type itself, so they are set after its creation</summary>
    public ImmutableArray<TypeSymbol> UpperBounds { get; internal set; } = [];
    public TypeSymbol? LowerBound => Wildcard.WildcardKind == WildcardKind.Super ? Wildcard.Bound : null;

    public override string Name => "?";
    public override Symbol? ContainingSymbol => null;
    public override ImmutableArray<Location> Locations => [];
    public override bool IsReferenceType => true;
}

///<summary>Represents a type whose values belong to all of the given types</summary>
internal sealed class IntersectionTypeSymbol(ImmutableArray<TypeSymbol> types) : TypeSymbol
{
    ///<summary>A class comes first</summary>
    public ImmutableArray<TypeSymbol> Types { get; } = types;

    public override string Name => string.Join(" & ", Types.Select(static t => t.Name));
    public override Symbol? ContainingSymbol => null;
    public override ImmutableArray<Location> Locations => [];
    public override bool IsReferenceType => true;
}

///<summary>Represents the type of a lambda expression or a method reference before the context decides it</summary>
internal sealed class FunctionTypeSymbol : TypeSymbol
{
    public static readonly FunctionTypeSymbol Instance = new();

    private FunctionTypeSymbol() { }

    public override string Name => "lambda";
    public override Symbol? ContainingSymbol => null;
    public override ImmutableArray<Location> Locations => [];
}

///<summary>Represents an instance field of a raw type, whose type is erased, or a field from metadata with a type of another Java module</summary>
internal sealed class RawFieldSymbol(FieldSymbol original, NamedTypeSymbol containing, TypeSymbol type) : FieldSymbol
{
    public override string Name => original.Name;
    public override Symbol ContainingSymbol { get; } = containing;
    public override ImmutableArray<Location> Locations => [];
    public override FieldSymbol OriginalDefinition => original;
    public override TypeSymbol Type { get; } = type;
    public override bool IsStatic => original.IsStatic;
    public override bool IsReadOnly => original.IsReadOnly;
    public override bool IsConst => original.IsConst;
    public override Optional<object> ConstantValueOpt => original.ConstantValueOpt;
    public override Accessibility DeclaredAccessibility => original.DeclaredAccessibility;
    public override bool IsFromMetadata => original.IsFromMetadata;
}

///<summary>
///Represents an instance method or a constructor of a raw type, whose signature is erased, a constructor of the type that a diamond infers,
///or a method from metadata with types of another Java module
///</summary>
internal sealed class DerivedMethodSymbol : MethodSymbol
{
    private readonly MethodSymbol _original;

    public DerivedMethodSymbol(
        MethodSymbol original, NamedTypeSymbol containing, ImmutableArray<TypeParameterSymbol> typeParameters, TypeSymbol returnType, IEnumerable<TypeSymbol> parameterTypes)
    {
        _original = original;
        ContainingSymbol = containing;
        TypeParameters = typeParameters;
        ReturnType = returnType;
        Parameters = [.. original.Parameters.Zip(parameterTypes, (p, t) => new ParameterSymbol(p.Name, this, t, [], isParams: p.IsParams))];
    }

    public override string Name => _original.Name;
    public override Symbol ContainingSymbol { get; }
    public override ImmutableArray<Location> Locations => [];
    public override MethodSymbol OriginalDefinition => _original.OriginalDefinition;
    public override TypeSymbol ReturnType { get; }
    public override ImmutableArray<ParameterSymbol> Parameters { get; }
    public override ImmutableArray<TypeParameterSymbol> TypeParameters { get; }
    public override bool IsStatic => _original.IsStatic;
    public override bool IsConstructor => _original.IsConstructor;
    public override bool IsAsync => false;
    public override bool IsAbstract => _original.IsAbstract;
    public override bool IsVirtual => _original.IsVirtual;
    public override bool IsOverride => _original.IsOverride;
    public override bool IsSealed => _original.IsSealed;
    public override bool IsInitOnly => _original.IsInitOnly;
    public override bool IsExtensionMethod => _original.IsExtensionMethod;
    public override Accessibility DeclaredAccessibility => _original.DeclaredAccessibility;
    public override bool IsFromMetadata => _original.IsFromMetadata;
}
