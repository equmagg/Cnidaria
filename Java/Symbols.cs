using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

// The abstract symbols of Cnidaria.Cs model ECMA-335 metadata, Java adds the symbols of its own declarations to them

///<summary>Identifies the modifiers of a declaration</summary>
[Flags]
internal enum DeclarationModifiers
{
    None = 0,
    Public = 1 << 0,
    Protected = 1 << 1,
    Private = 1 << 2,
    Abstract = 1 << 3,
    Static = 1 << 4,
    Final = 1 << 5,
    Transient = 1 << 6,
    Volatile = 1 << 7,
    Synchronized = 1 << 8,
    Native = 1 << 9,
    StrictFp = 1 << 10,
    Default = 1 << 11,
    Sealed = 1 << 12,
    NonSealed = 1 << 13,
    Value = 1 << 14,

    AccessModifiers = Public | Protected | Private,
}

///<summary>Represents a package that has declarations in source</summary>
internal sealed class SourceNamespaceSymbol(string name, SourceNamespaceSymbol? containing) : NamespaceSymbol
{
    private readonly Dictionary<string, SourceNamespaceSymbol> _namespaces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NamedTypeSymbol> _types = new(StringComparer.Ordinal);

    public override string Name { get; } = name;
    public override Symbol? ContainingSymbol { get; } = containing;
    public override bool IsGlobalNamespace => ContainingSymbol is null;
    public override ImmutableArray<Location> Locations => [];

    public SourceNamespaceSymbol GetOrAddNamespace(string name)
    {
        if (!_namespaces.TryGetValue(name, out SourceNamespaceSymbol? child))
            _namespaces.Add(name, child = new SourceNamespaceSymbol(name, this));

        return child;
    }

    public bool TryAddType(NamedTypeSymbol type) => _types.TryAdd(type.Name, type);

    public override ImmutableArray<NamespaceSymbol> GetNamespaceMembers() => [.. _namespaces.Values];
    public override ImmutableArray<NamedTypeSymbol> GetTypeMembers() => [.. _types.Values];

    // Java has no overloads of types, so the arity never selects one

    public override ImmutableArray<NamedTypeSymbol> GetTypeMembers(string name, int arity)
        => _types.TryGetValue(name, out NamedTypeSymbol? type) ? [type] : [];
}

///<summary>Pairs the field of a record component with the method that reads it</summary>
internal readonly record struct RecordComponent(SourceFieldSymbol Field, SourceMethodSymbol Accessor);

///<summary>Represents a class or an interface declared in source</summary>
internal sealed class SourceTypeSymbol(
    string name,
    Symbol containing,
    TypeKind typeKind,
    DeclarationModifiers modifiers,
    SyntaxTree syntaxTree,
    SyntaxNode syntax) : NamedTypeSymbol
{
    private readonly List<Symbol> _members = [];
    private readonly Dictionary<string, NamedTypeSymbol> _nestedTypes = new(StringComparer.Ordinal);
    private ImmutableArray<Symbol> _memberSnapshot;
    private TypeSymbol? _baseType;
    private ImmutableArray<TypeSymbol> _interfaces = [];
    private ImmutableArray<TypeParameterSymbol> _typeParameters = [];
    private readonly List<(Symbol Variable, SyntaxNode Use)> _capturedVariables = [];

    public SyntaxTree SyntaxTree { get; } = syntaxTree;
    ///<summary>The type declaration, the body of an enum constant or an anonymous class, or the compilation unit that declares the class implicitly</summary>
    public SyntaxNode Syntax { get; } = syntax;
    public DeclarationModifiers Modifiers { get; private set; } = modifiers;
    public bool IsImplicitlyDeclared => Syntax is CompilationUnitSyntax;
    public bool IsEnum => Syntax is EnumDeclarationSyntax;
    public override bool IsRecord => Syntax is RecordDeclarationSyntax;
    ///<summary>The objects have no identity, only the values of their fields tell them apart</summary>
    public bool IsValueClass => (Modifiers & DeclarationModifiers.Value) != 0;
    ///<summary>The constructors set all fields before anything else can see the object, so the one of the superclass runs last</summary>
    public bool IsInitializedEarly => IsValueClass || IsRecord;
    ///<summary>A class without a name that extends the enum around it</summary>
    public bool IsEnumConstantBody => Syntax is ClassBodySyntax && EnclosingScope is null;
    public bool IsAnonymous => Syntax is ClassBodySyntax && EnclosingScope is not null;
    ///<summary>What a local or an anonymous class can use of the code around it, absent for every other type</summary>
    public LocalScope? EnclosingScope { get; init; }
    ///<summary>Whether the class can use the type parameters and, outside of static code, the instance members around it</summary>
    public bool IsInner => ContainingSymbol is SourceTypeSymbol && (Modifiers & DeclarationModifiers.Static) == 0;
    ///<summary>Every object of the class refers to one of the containing type</summary>
    public bool HasOuterInstance => IsInner && EnclosingScope?.IsStatic != true;
    ///<summary>The type parameters around an inner class, which has a copy of each one in front of its own type parameters</summary>
    public ImmutableArray<TypeParameterSymbol> OuterTypeParameters { get; private set; } = [];
    ///<summary>Leads from the type parameters around the class to its copies</summary>
    public ImmutableDictionary<TypeParameterSymbol, TypeSymbol> OuterTypeMap { get; private set; } = ImmutableDictionary<TypeParameterSymbol, TypeSymbol>.Empty;
    ///<summary>The number of type parameters that the declaration itself has</summary>
    public int OwnArity => TypeParameters.Length - OuterTypeParameters.Length;
    ///<summary>The variables of the code around the class that its objects have copies of, each with its first use</summary>
    public IReadOnlyList<(Symbol Variable, SyntaxNode Use)> CapturedVariables => _capturedVariables;
    ///<summary>The code of the type declares local or anonymous classes, which can use its private members</summary>
    public bool HasLocalTypes { get; internal set; }
    ///<summary>The position that names the type in diagnostics</summary>
    public TextSpan NameSpan => Syntax switch
    {
        TypeDeclarationSyntax declaration => declaration.Identifier.Span,
        ClassBodySyntax body => body.OpenBraceToken.Span,
        _ => new TextSpan(0, 0),
    };
    public SyntaxList<MemberDeclarationSyntax> MemberDeclarations => Syntax switch
    {
        TypeDeclarationSyntax declaration => declaration.Members,
        ClassBodySyntax body => body.Members,
        _ => ((CompilationUnitSyntax)Syntax).Members,
    };
    ///<summary>The erased form of a type from another module, absent for the types of this one</summary>
    public NamedTypeSymbol? MetadataType { get; init; }
    ///<summary>Uses a language feature that is not bound yet, so only its name is known</summary>
    public bool IsUnsupported { get; init; }
    ///<summary>A supertype failed to bind, so members can be missing without another error</summary>
    public bool HasUnknownSupertype { get; internal set; }
    ///<summary>The only direct subtypes of a sealed type</summary>
    public ImmutableArray<SourceTypeSymbol> PermittedSubtypes { get; internal set; } = [];
    public ImmutableArray<SourceFieldSymbol> EnumConstants { get; internal set; } = [];
    public ImmutableArray<RecordComponent> RecordComponents { get; internal set; } = [];
    ///<summary>The constructor of a record that takes all components</summary>
    public SourceMethodSymbol? CanonicalConstructor { get; internal set; }

    public override string Name { get; } = name;
    public override Symbol? ContainingSymbol { get; } = containing;
    public override ImmutableArray<Location> Locations => [];
    public override TypeKind TypeKind { get; } = typeKind;
    public override int Arity => TypeParameters.Length;
    public override ImmutableArray<TypeParameterSymbol> TypeParameters => _typeParameters;
    public override bool IsReferenceType => true;
    public override bool IsSealed => (Modifiers & DeclarationModifiers.Final) != 0;
    public override bool IsAbstract => (Modifiers & DeclarationModifiers.Abstract) != 0;
    public override Accessibility DeclaredAccessibility => GetAccessibility(Modifiers);
    internal override bool HasPreciseInitializer => true;
    public override TypeSymbol? BaseType => _baseType;
    public override ImmutableArray<TypeSymbol> Interfaces => _interfaces;

    ///<summary>Maps Java access, protected includes the package and no modifier means the package</summary>
    internal static Accessibility GetAccessibility(DeclarationModifiers modifiers) => (modifiers & DeclarationModifiers.AccessModifiers) switch
    {
        DeclarationModifiers.Public => Accessibility.Public,
        DeclarationModifiers.Protected => Accessibility.ProtectedOrInternal,
        DeclarationModifiers.Private => Accessibility.Private,
        _ => Accessibility.Internal,
    };

    ///<param name="outer">The type parameters around an inner class</param>
    internal void SetTypeParameters(ImmutableArray<TypeParameterSymbol> outer, ImmutableArray<TypeParameterSymbol> own)
    {
        ImmutableArray<TypeParameterSymbol> copies = [.. outer.Select((p, i) => new TypeParameterSymbol(p.Name, this, i, []))];
        OuterTypeParameters = outer;
        OuterTypeMap = TypeRelations.CreateMap(outer, copies);
        _typeParameters = copies.AddRange(own);
    }

    internal void Capture(Symbol variable, SyntaxNode use)
    {
        if (!_capturedVariables.Exists(c => c.Variable == variable))
            _capturedVariables.Add((variable, use));
    }

    ///<summary>Returns the scope of the local class that the type is or belongs to</summary>
    internal LocalScope? FindEnclosingScope() => EnclosingScope ?? (ContainingSymbol as SourceTypeSymbol)?.FindEnclosingScope();

    internal void SetBaseType(TypeSymbol? type) => _baseType = type;
    internal void SetInterfaces(ImmutableArray<TypeSymbol> interfaces) => _interfaces = interfaces;
    ///<summary>An enum is abstract when its constants implement a method that it leaves out</summary>
    internal void MakeAbstract() => Modifiers |= DeclarationModifiers.Abstract;

    internal void AddMember(Symbol member)
    {
        _members.Add(member);
        _memberSnapshot = default;
    }

    internal bool TryAddNestedType(NamedTypeSymbol type)
    {
        if (!_nestedTypes.TryAdd(type.Name, type))
            return false;

        AddMember(type);
        return true;
    }

    public override ImmutableArray<Symbol> GetMembers()
    {
        if (_memberSnapshot.IsDefault)
            _memberSnapshot = [.. _members];

        return _memberSnapshot;
    }

    internal override IEnumerable<NamedTypeSymbol> GetNestedTypes() => _nestedTypes.Values;

    public override ImmutableArray<NamedTypeSymbol> GetTypeMembers(string name, int arity)
        => _nestedTypes.TryGetValue(name, out NamedTypeSymbol? type) ? [type] : [];
}

///<summary>Represents a field, an enum constant or the field of a record component declared in source</summary>
internal sealed class SourceFieldSymbol(
    SourceTypeSymbol containing,
    DeclarationModifiers modifiers,
    TypeSymbol type,
    SyntaxNode syntax,
    SyntaxToken identifier,
    Compilation compilation) : FieldSymbol
{
    private bool _isEvaluating;
    private Optional<object>? _constantValue;

    public SourceTypeSymbol DeclaringType { get; } = containing;
    public SyntaxNode Syntax { get; } = syntax;
    public SyntaxToken Identifier { get; } = identifier;
    public ExpressionSyntax? Initializer => (Syntax as VariableDeclaratorSyntax)?.Initializer?.Value;
    public DeclarationModifiers Modifiers { get; } = modifiers;
    public bool IsEnumConstant => Syntax is EnumConstantDeclarationSyntax;

    public override string Name => Identifier.ValueText ?? "";
    public override Symbol ContainingSymbol => DeclaringType;
    public override ImmutableArray<Location> Locations => [];
    public override TypeSymbol Type { get; } = type;
    public override bool IsStatic => (Modifiers & DeclarationModifiers.Static) != 0;
    public override bool IsReadOnly => (Modifiers & DeclarationModifiers.Final) != 0;
    public override bool IsConst => IsStatic && ConstantValueOpt.HasValue;
    public override Accessibility DeclaredAccessibility => SourceTypeSymbol.GetAccessibility(Modifiers);

    ///<summary>A final field without an initializer, assigned by the constructors or the initializers</summary>
    public bool IsBlankFinal => IsReadOnly && Initializer is null && !IsEnumConstant;

    // Constants can refer to each other in any order, a cycle leaves the fields without a constant value
    public override Optional<object> ConstantValueOpt
    {
        get
        {
            if (_constantValue is Optional<object> value)
                return value;
            if (_isEvaluating)
                return Optional<object>.None;

            _isEvaluating = true;
            value = compilation.EvaluateConstant(this);
            _isEvaluating = false;
            _constantValue = value;
            return value;
        }
    }
}

///<summary>Represents a method or a constructor of a source type, also one that the declaration of the type implies</summary>
internal sealed class SourceMethodSymbol : MethodSymbol
{
    private ImmutableArray<TypeParameterSymbol> _typeParameters = [];
    private TypeSymbol _returnType;

    public SourceMethodSymbol(
        string name,
        SourceTypeSymbol containing,
        DeclarationModifiers modifiers,
        TypeSymbol returnType,
        bool isConstructor,
        MemberDeclarationSyntax? syntax)
    {
        Name = name;
        DeclaringType = containing;
        Modifiers = modifiers;
        _returnType = returnType;
        IsConstructor = isConstructor;
        Syntax = syntax;
    }

    public SourceTypeSymbol DeclaringType { get; }
    ///<summary>Absent for an implicit member</summary>
    public MemberDeclarationSyntax? Syntax { get; }
    public DeclarationModifiers Modifiers { get; }
    public ImmutableArray<TypeSymbol> ThrownTypes { get; private set; } = [];
    ///<summary>The superclass constructor to which the constructor of an anonymous class passes its parameters</summary>
    public MethodSymbol? PassedConstructor { get; internal set; }
    ///<summary>The first parameter is the outer instance of the superclass</summary>
    public bool PassesOuterInstance { get; internal set; }
    public BlockSyntax? Body => Syntax switch
    {
        MethodDeclarationSyntax method => method.Body,
        ConstructorDeclarationSyntax constructor => constructor.Body,
        CompactConstructorDeclarationSyntax constructor => constructor.Body,
        _ => null,
    };
    public TextSpan NameSpan => Syntax switch
    {
        MethodDeclarationSyntax method => method.Identifier.Span,
        ConstructorDeclarationSyntax constructor => constructor.Identifier.Span,
        CompactConstructorDeclarationSyntax constructor => constructor.Identifier.Span,
        _ => DeclaringType.NameSpan,
    };

    public override string Name { get; }
    public override Symbol ContainingSymbol => DeclaringType;
    public override ImmutableArray<Location> Locations => [];
    public override TypeSymbol ReturnType => _returnType;
    public override ImmutableArray<ParameterSymbol> Parameters => ParameterList;
    private ImmutableArray<ParameterSymbol> ParameterList { get; set; } = [];
    public override ImmutableArray<TypeParameterSymbol> TypeParameters => _typeParameters;
    public override bool IsStatic => (Modifiers & DeclarationModifiers.Static) != 0;
    public override bool IsConstructor { get; }
    ///<summary>Stores its parameters in the components of the record after its body</summary>
    public bool AssignsComponents => DeclaringType.CanonicalConstructor == this && Syntax is not ConstructorDeclarationSyntax;
    public override bool IsAsync => false;
    ///<summary>An interface can repeat a method of Object, whose implementation then comes from Object as well</summary>
    public MethodSymbol? RepeatedObjectMethod { get; private set; }
    public override bool IsAbstract => (Modifiers & DeclarationModifiers.Abstract) != 0 && RepeatedObjectMethod is null;
    public override bool IsSealed => (Modifiers & DeclarationModifiers.Final) != 0 && IsVirtual;
    public override bool IsVirtual => !IsStatic && !IsConstructor && (Modifiers & DeclarationModifiers.Private) == 0;
    ///<summary>The overridden methods of all superclasses, the closest one comes first</summary>
    public ImmutableArray<MethodSymbol> OverriddenMethods { get; private set; } = [];
    public override bool IsOverride => !OverriddenMethods.IsEmpty;
    public override MethodSymbol? OverriddenMethod => OverriddenMethods.FirstOrDefault();
    public override Accessibility DeclaredAccessibility => SourceTypeSymbol.GetAccessibility(Modifiers);

    internal void SetTypeParameters(ImmutableArray<TypeParameterSymbol> parameters) => _typeParameters = parameters;
    internal void SetReturnType(TypeSymbol type) => _returnType = type;
    internal void SetParameters(ImmutableArray<ParameterSymbol> parameters) => ParameterList = parameters;
    internal void SetThrownTypes(ImmutableArray<TypeSymbol> types) => ThrownTypes = types;
    internal void AddOverriddenMethod(MethodSymbol method) => OverriddenMethods = OverriddenMethods.Add(method);
    internal void SetRepeatedObjectMethod(MethodSymbol method) => RepeatedObjectMethod = method;
}

///<summary>Represents the method that a lambda expression or a method reference stands for</summary>
internal sealed class LambdaSymbol(Symbol containing, bool isStatic, TypeSymbol returnType) : MethodSymbol
{
    public override string Name => "lambda";
    public override Symbol ContainingSymbol { get; } = containing;
    public override ImmutableArray<Location> Locations => [];
    public override TypeSymbol ReturnType { get; } = returnType;
    public override ImmutableArray<ParameterSymbol> Parameters => ParameterList;
    private ImmutableArray<ParameterSymbol> ParameterList { get; set; } = [];
    public override ImmutableArray<TypeParameterSymbol> TypeParameters => [];
    ///<summary>The code around the lambda has no instance</summary>
    public override bool IsStatic { get; } = isStatic;
    public override bool IsConstructor => false;
    public override bool IsAsync => false;

    internal void SetParameters(ImmutableArray<ParameterSymbol> parameters) => ParameterList = parameters;
}

///<summary>Represents a local variable, whose constant value is known once its initializer is bound</summary>
internal sealed class LocalVariableSymbol(string name, Symbol containing, TypeSymbol type, bool isFinal, SyntaxNode syntax) : Symbol
{
    public override SymbolKind Kind => SymbolKind.Local;
    public override string Name { get; } = name;
    public override Symbol ContainingSymbol { get; } = containing;
    public override ImmutableArray<Location> Locations => [];
    public SyntaxNode Syntax { get; } = syntax;
    public TypeSymbol Type { get; internal set; } = type;
    public bool IsFinal { get; } = isFinal;
    ///<summary>A final local without an initializer can be assigned once</summary>
    public bool IsBlankFinal => IsFinal && StartsUnassigned;
    ///<summary>The declaration has no initializer</summary>
    public bool StartsUnassigned { get; init; }
    ///<summary>A lambda expression or an inner class uses the variable</summary>
    public bool IsCaptured { get; internal set; }
    public Optional<object> ConstantValueOpt { get; internal set; }
}
