using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

// The symbols that a module contains, their types only use what exists at run time

///<summary>Represents a class or an interface in the emitted module</summary>
internal sealed class EmittedTypeSymbol(string name, Symbol containing, TypeKind typeKind, Accessibility accessibility) : NamedTypeSymbol
{
    private readonly List<Symbol> _members = [];
    private ImmutableArray<Symbol> _memberSnapshot;

    public override string Name { get; } = name;
    public override Symbol ContainingSymbol { get; } = containing;
    public override ImmutableArray<Location> Locations => [];
    public override TypeKind TypeKind { get; } = typeKind;
    public override int Arity => TypeParameters.Length;
    public override ImmutableArray<TypeParameterSymbol> TypeParameters => EmittedTypeParameters;
    public ImmutableArray<TypeParameterSymbol> EmittedTypeParameters { get; set; } = [];
    public override bool IsReferenceType => true;
    public override bool IsRecord => false;
    public override bool IsSealed => IsFinal;
    public bool IsFinal { get; init; }
    public override bool IsAbstract => HasNoInstances;
    public bool HasNoInstances { get; init; }
    ///<summary>The objects of the class, or of some subclasses of an abstract one, have no identity</summary>
    public bool IsValueClass { get; init; }
    public override Accessibility DeclaredAccessibility { get; } = accessibility;
    internal override bool HasPreciseInitializer => !HasRelaxedInitializer;
    ///<summary>The runtime can choose when it initializes the type</summary>
    public bool HasRelaxedInitializer { get; init; }
    public override TypeSymbol? BaseType => EmittedBaseType;
    public TypeSymbol? EmittedBaseType { get; set; }
    public override ImmutableArray<TypeSymbol> Interfaces => EmittedInterfaces;
    public ImmutableArray<TypeSymbol> EmittedInterfaces { get; set; } = [];
    private ImmutableArray<AttributeData> _attributes = [];

    public void SetAttribute(AttributeData attribute) => _attributes = [attribute];
    public override ImmutableArray<AttributeData> GetAttributes() => _attributes;

    public void AddMember(Symbol member)
    {
        _members.Add(member);
        _memberSnapshot = default;
    }

    public override ImmutableArray<Symbol> GetMembers()
    {
        if (_memberSnapshot.IsDefault)
            _memberSnapshot = [.. _members];

        return _memberSnapshot;
    }

    public override ImmutableArray<NamedTypeSymbol> GetTypeMembers(string name, int arity)
        => [.. _members.OfType<NamedTypeSymbol>().Where(t => t.Name == name && (arity < 0 || t.Arity == arity))];
}

///<summary>Represents a field in the emitted module</summary>
internal sealed class EmittedFieldSymbol(string name, EmittedTypeSymbol containing, TypeSymbol type, Accessibility accessibility) : FieldSymbol
{
    public override string Name { get; } = name;
    public override Symbol ContainingSymbol { get; } = containing;
    public override ImmutableArray<Location> Locations => [];
    public override TypeSymbol Type { get; } = type;
    public override bool IsStatic => HasNoInstance;
    public bool HasNoInstance { get; init; }
    public override bool IsReadOnly => IsFinal;
    public bool IsFinal { get; init; }
    public override bool IsConst => IsStatic && ConstantValueOpt.HasValue;
    public override Optional<object> ConstantValueOpt => ConstantValue;
    public Optional<object> ConstantValue { get; init; }
    public override Accessibility DeclaredAccessibility { get; } = accessibility;
}

///<summary>Represents a method or a constructor in the emitted module</summary>
internal sealed class EmittedMethodSymbol(string name, EmittedTypeSymbol containing, Accessibility accessibility) : MethodSymbol
{
    private ImmutableArray<TypeParameterSymbol> _typeParameters = [];
    private ImmutableArray<ParameterSymbol> _parameters = [];
    private TypeSymbol? _returnType;

    // An override of a system method takes over its name
    public override string Name => OverriddenMethod?.MetadataName ?? name;
    internal override string MetadataName => Name;
    public EmittedTypeSymbol DeclaringType { get; } = containing;
    public override Symbol ContainingSymbol => DeclaringType;
    public override ImmutableArray<Location> Locations => [];
    public override TypeSymbol ReturnType => _returnType!;
    public override ImmutableArray<ParameterSymbol> Parameters => _parameters;
    public override ImmutableArray<TypeParameterSymbol> TypeParameters => _typeParameters;
    public MethodKinds MethodKinds { get; set; }
    public override bool IsStatic => (MethodKinds & MethodKinds.Static) != 0;
    public override bool IsConstructor => name is ".ctor" or ".cctor";
    public override bool IsAsync => false;
    public override bool IsAbstract => (MethodKinds & MethodKinds.Abstract) != 0;
    public override bool IsVirtual => (MethodKinds & MethodKinds.Virtual) != 0;
    public override bool IsSealed => (MethodKinds & MethodKinds.Final) != 0;
    public override bool IsOverride => OverriddenMethod is not null;
    public override MethodSymbol? OverriddenMethod => Overridden;
    public MethodSymbol? Overridden { get; set; }
    public override MethodSymbol? ExplicitInterfaceImplementation => ImplementedMethod;
    public MethodSymbol? ImplementedMethod { get; set; }
    public override Accessibility DeclaredAccessibility { get; } = accessibility;

    public void SetTypeParameters(IEnumerable<string> names) => _typeParameters = [.. names.Select((n, i) => new TypeParameterSymbol(n, this, i, []))];

    ///<summary>Makes the types of another method valid in this one</summary>
    public void ShareTypeParameters(EmittedMethodSymbol method) => _typeParameters = method.TypeParameters;

    public ParameterSymbol AddParameter(string name, TypeSymbol type)
    {
        _parameters = _parameters.Add(new ParameterSymbol(name, this, type, []));
        return _parameters[^1];
    }

    public void SetSignature(TypeSymbol returnType, IEnumerable<(string Name, TypeSymbol Type)> parameters)
    {
        _returnType = returnType;
        _parameters = [.. parameters.Select(p => new ParameterSymbol(p.Name, this, p.Type, []))];
    }
}

///<summary>Identifies how a method is called</summary>
[System.Flags]
internal enum MethodKinds : byte
{
    None = 0,
    Static = 1 << 0,
    Virtual = 1 << 1,
    Abstract = 1 << 2,
    Final = 1 << 3,
}
