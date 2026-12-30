using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;

namespace Cnidaria.Rust;

public enum SymbolKind : byte { Module, NamedType, TypeParameter, TypeAlias, Function, Field, Variant, Parameter, Local, Constant, Static, Lifetime, Label, Import, Macro, Trait, AssociatedType, Impl, Closure }
public enum SymbolNamespace : byte { Type, Value, Lifetime, Label, Macro }
public enum TypeKind : byte { Error, Never, Unit, Boolean, Character, Integer, Float, String, Tuple, Array, Slice, Reference, Pointer, Function, Struct, Enum, TypeParameter, Inference, Range, Projection, Closure, Opaque, Dynamic, Constant }
public enum AggregateShape : byte { Unit, Tuple, Named }
public enum RangeKind : byte { Exclusive, Inclusive, From, To, ToInclusive, Full }
public enum ClosureKind : byte { Fn, FnMut, FnOnce }
public enum CaptureMode : byte { Value, Reference, MutableReference, UniqueReborrow }

///<summary>Represents a declaration with stable identity within a compilation</summary>
public abstract class Symbol
{
    public SymbolKind Kind { get; }
    public string Name { get; }
    public Symbol? ContainingSymbol { get; }
    public SyntaxNode? Declaration { get; }
    public SyntaxTree? SyntaxTree { get; }
    public ModuleSymbol? DeclaringModule => ModuleSymbol.Named(this is ModuleSymbol module ? module.Parent : ContainingSymbol as ModuleSymbol ?? ContainingSymbol?.DeclaringModule);
    public bool IsPublic { get; internal set; }
    public ModuleSymbol? AccessibleWithin { get; internal set; }
    public string QualifiedName => ContainingSymbol is null ? Name : ContainingSymbol.QualifiedName + "::" + Name;
    protected Symbol(SymbolKind kind, string name, Symbol? containing = null, SyntaxNode? syntax = null, SyntaxTree? tree = null)
    { Kind = kind; Name = name; ContainingSymbol = containing; Declaration = syntax; SyntaxTree = tree; }
    public override string ToString() => QualifiedName;
}

public sealed class ModuleSymbol : Symbol
{
    private readonly List<Symbol> _members = new();
    public ModuleSymbol? Parent => ContainingSymbol as ModuleSymbol;
    public ImmutableArray<Symbol> Members => _members.ToImmutableArray();
    internal BindingScope Scope { get; }
    // Block items live here; paths and privacy see the enclosing named module
    public bool IsAnonymous { get; init; }
    internal static ModuleSymbol? Named(ModuleSymbol? module)
    {
        while (module is ModuleSymbol anonymous && anonymous.IsAnonymous) module = module.Parent;
        return module;
    }
    internal ModuleSymbol(string name, ModuleSymbol? parent, SyntaxNode syntax, SyntaxTree tree, BindingScope? prelude)
        : base(SymbolKind.Module, name, parent, syntax, tree) => Scope = new BindingScope(prelude, this, tree, syntax.Span);
    internal void Add(Symbol symbol) => _members.Add(symbol);
    public bool Contains(ModuleSymbol module)
    {
        for (ModuleSymbol? current = module; current is not null; current = current.Parent)
            if (ReferenceEquals(current, this)) return true;
        return false;
    }
}

///<summary>Describes a Rust type independently of its source spelling</summary>
public abstract class TypeSymbol
{
    public abstract TypeKind Kind { get; }
    public abstract string Name { get; }
    public bool IsError => Kind == TypeKind.Error;
    public bool IsInteger => Kind == TypeKind.Integer;
    public bool IsNumeric => Kind is TypeKind.Integer or TypeKind.Float;
    public virtual TypeSymbol Resolve() => this;
    public override string ToString() => Name;
}

public sealed class PrimitiveTypeSymbol : TypeSymbol
{
    public override TypeKind Kind { get; }
    public override string Name { get; }
    public int BitWidth { get; }
    public bool IsSigned { get; }
    internal PrimitiveTypeSymbol(string name, TypeKind kind, int width = 0, bool signed = false)
    { Name = name; Kind = kind; BitWidth = width; IsSigned = signed; }
}

public sealed class TypeParameterSymbol : Symbol
{
    public new GenericParameterSyntax? Declaration { get; }
    public int Ordinal { get; }
    public TypeSymbol Type { get; }
    public TypeSymbol? DefaultType { get; internal set; }
    public bool IsMaybeSized { get; internal set; }
    public TypeSymbol? ConstType { get; internal set; }
    public bool IsConst => ConstType is not null;
    internal TypeParameterSymbol(string name, Symbol owner, GenericParameterSyntax? syntax, SyntaxTree tree, int ordinal)
        : base(SymbolKind.TypeParameter, name, owner, syntax, tree) { Declaration = syntax; Ordinal = ordinal; Type = new ParameterTypeSymbol(this); }
}

///<summary>The value of a const generic argument, carried with the types so substitution, inference and impl selection treat it like a type argument</summary>
public sealed class ConstantArgumentSymbol : TypeSymbol
{
    public TypeSymbol Type { get; }
    public object Value { get; }
    public override TypeKind Kind => TypeKind.Constant;
    public override string Name => Value switch
    {
        bool boolean => boolean ? "true" : "false",
        System.Numerics.BigInteger integer => integer.ToString(CultureInfo.InvariantCulture),
        _ => $"'{Value}'"
    };
    internal ConstantArgumentSymbol(TypeSymbol type, object value) { Type = type; Value = value; }
}

public sealed class ParameterTypeSymbol : TypeSymbol
{
    public TypeParameterSymbol Parameter { get; }
    public override TypeKind Kind => TypeKind.TypeParameter;
    public override string Name => Parameter.Name;
    internal ParameterTypeSymbol(TypeParameterSymbol parameter) => Parameter = parameter;
}

public sealed class LifetimeSymbol : Symbol
{
    public bool IsElided { get; }
    internal LifetimeSymbol(string name, Symbol? owner = null, SyntaxNode? syntax = null, SyntaxTree? tree = null, bool elided = false)
        : base(SymbolKind.Lifetime, name, owner, syntax, tree) => IsElided = elided;
}

public sealed class AggregateSymbol : Symbol
{
    public new ItemSyntax Declaration { get; }
    public TypeKind TypeKind { get; }
    public AggregateShape Shape { get; }
    public bool IsUnion { get; init; }
    public ImmutableArray<TypeParameterSymbol> TypeParameters { get; internal set; } = [];
    public ImmutableArray<LifetimeSymbol> LifetimeParameters { get; internal set; } = [];
    public ImmutableArray<FieldSymbol> Fields { get; internal set; } = [];
    public ImmutableArray<VariantSymbol> Variants { get; internal set; } = [];
    public ImmutableArray<ImplSymbol> InherentImpls { get; internal set; } = [];
    public NamedTypeSymbol Type { get; internal set; }
    internal ImplSymbol? DropImpl { get; set; }
    internal ImmutableArray<Predicate> Predicates { get; set; } = [];
    internal BindingScope Scope { get; }
    internal int SignatureState;
    internal AggregateSymbol(string name, TypeKind kind, AggregateShape shape, ModuleSymbol module, ItemSyntax syntax, SyntaxTree tree)
        : base(SymbolKind.NamedType, name, module, syntax, tree)
    { Declaration = syntax; TypeKind = kind; Shape = shape; Type = new NamedTypeSymbol(this, []); Scope = new BindingScope(module.Scope, this, tree, syntax.Span); }
}

///<summary>A trait with its implicit Self parameter, generics, supertrait and where-clause predicates, and associated items</summary>
public sealed class TraitSymbol : Symbol
{
    public TypeParameterSymbol SelfParameter { get; }
    public ImmutableArray<TypeParameterSymbol> TypeParameters { get; internal set; } = [];
    public ImmutableArray<LifetimeSymbol> LifetimeParameters { get; internal set; } = [];
    public ImmutableArray<FunctionSymbol> Methods { get; internal set; } = [];
    public ImmutableArray<AssociatedTypeSymbol> AssociatedTypes { get; internal set; } = [];
    public ImmutableArray<GlobalSymbol> Constants { get; internal set; } = [];
    public bool IsUnsafe { get; internal set; }
    public bool IsAuto { get; internal set; }
    internal ImmutableArray<Predicate> Predicates { get; set; } = [];
    internal BindingScope Scope { get; }
    internal int SignatureState;
    internal TraitSymbol(string name, ModuleSymbol module, TraitItemSyntax syntax, SyntaxTree tree)
        : base(SymbolKind.Trait, name, module, syntax, tree)
    {
        SelfParameter = new TypeParameterSymbol("Self", this, null, tree, -1) { IsMaybeSized = true };
        Scope = new BindingScope(module.Scope, this, tree, syntax.Span);
    }
    internal TraitReference Identity => new(this, SelfParameter.Type, TypeParameters.Select(p => p.Type).ToImmutableArray());
    internal ImmutableArray<TypeParameterSymbol> Generics => TypeParameters.Insert(0, SelfParameter);
}

public sealed class AssociatedTypeSymbol : Symbol
{
    public TraitSymbol Trait => (TraitSymbol)ContainingSymbol!;
    internal ImmutableArray<Predicate> Bounds { get; set; } = [];
    public bool IsMaybeSized { get; internal set; }
    internal AssociatedTypeSymbol(string name, TraitSymbol trait, TypeAliasItemSyntax syntax, SyntaxTree tree)
        : base(SymbolKind.AssociatedType, name, trait, syntax, tree) { }
}

///<summary>An inherent or trait impl block; trait impls are found by the trait solver, inherent ones through their self type</summary>
public sealed class ImplSymbol : Symbol
{
    public ImmutableArray<TypeParameterSymbol> TypeParameters { get; internal set; } = [];
    public ImmutableArray<LifetimeSymbol> LifetimeParameters { get; internal set; } = [];
    public TypeSymbol SelfType { get; internal set; }
    public ImmutableArray<FunctionSymbol> Methods { get; internal set; } = [];
    public ImmutableArray<GlobalSymbol> Constants { get; internal set; } = [];
    public bool IsNegative { get; internal set; }
    internal TraitReference? Trait { get; set; }
    internal ImmutableArray<Predicate> Predicates { get; set; } = [];
    internal Dictionary<AssociatedTypeSymbol, TypeSymbol> AssociatedTypes { get; } = new();
    internal BindingScope Scope { get; }
    internal ImplSymbol(int ordinal, ModuleSymbol module, ImplItemSyntax syntax, SyntaxTree tree, TypeSymbol error)
        : base(SymbolKind.Impl, "{impl#" + ordinal.ToString(CultureInfo.InvariantCulture) + "}", module, syntax, tree)
    { SelfType = error; Scope = new BindingScope(module.Scope, this, tree, syntax.Span); }
}

public sealed class NamedTypeSymbol : TypeSymbol
{
    public AggregateSymbol Definition { get; }
    public ImmutableArray<TypeSymbol> TypeArguments { get; }
    public ImmutableArray<LifetimeSymbol> LifetimeArguments { get; }
    public override TypeKind Kind => Definition.TypeKind;
    public override string Name => Definition.QualifiedName + (TypeArguments.IsEmpty ? "" : "<" + string.Join(", ", TypeArguments) + ">");
    internal NamedTypeSymbol(AggregateSymbol definition, ImmutableArray<TypeSymbol> arguments, ImmutableArray<LifetimeSymbol> lifetimes = default)
    { Definition = definition; TypeArguments = arguments; LifetimeArguments = lifetimes.IsDefault ? [] : lifetimes; }
}

public sealed class TupleTypeSymbol : TypeSymbol
{
    public ImmutableArray<TypeSymbol> Elements { get; }
    public override TypeKind Kind => Elements.IsEmpty ? TypeKind.Unit : TypeKind.Tuple;
    public override string Name => "(" + string.Join(", ", Elements) + (Elements.Length == 1 ? "," : "") + ")";
    internal TupleTypeSymbol(ImmutableArray<TypeSymbol> elements) => Elements = elements;
}

public sealed class SequenceTypeSymbol : TypeSymbol
{
    public TypeSymbol ElementType { get; }
    public TypeSymbol? Count { get; }
    public ulong? Length => Count?.Resolve() is ConstantArgumentSymbol length ? (ulong)(System.Numerics.BigInteger)length.Value : null;
    public RangeKind RangeForm { get; }
    public override TypeKind Kind { get; }
    public override string Name => Kind switch { TypeKind.Array => $"[{ElementType}; {Count}]", TypeKind.Slice => $"[{ElementType}]", _ => $"range{RangeForm}<{ElementType}>" };
    internal SequenceTypeSymbol(TypeKind kind, TypeSymbol element, TypeSymbol? count = null, RangeKind rangeForm = RangeKind.Exclusive) { Kind = kind; ElementType = element; Count = count; RangeForm = rangeForm; }
    internal SequenceTypeSymbol WithElement(TypeSymbol element, Func<TypeSymbol, TypeSymbol>? count = null) => new(Kind, element, Count is TypeSymbol length && count is not null ? count(length) : Count, RangeForm);
}

public sealed class IndirectTypeSymbol : TypeSymbol
{
    public TypeSymbol ElementType { get; }
    public bool IsMutable { get; }
    public LifetimeSymbol? Lifetime { get; }
    public override TypeKind Kind { get; }
    public override string Name => Kind == TypeKind.Reference
        ? "&" + (Lifetime?.IsElided == false ? Lifetime.Name + " " : "") + (IsMutable ? "mut " : "") + ElementType
        : (IsMutable ? "*mut " : "*const ") + ElementType;
    internal IndirectTypeSymbol(TypeKind kind, TypeSymbol element, bool mutable, LifetimeSymbol? lifetime = null)
    { Kind = kind; ElementType = element; IsMutable = mutable; Lifetime = lifetime; }
}

public sealed class FunctionTypeSymbol : TypeSymbol
{
    public ImmutableArray<TypeSymbol> ParameterTypes { get; }
    public TypeSymbol ReturnType { get; }
    public bool IsUnsafe { get; }
    public string Abi { get; }
    public override TypeKind Kind => TypeKind.Function;
    public override string Name => (IsUnsafe ? "unsafe " : "") + (Abi == "Rust" ? "" : $"extern \"{Abi}\" ") + "fn(" + string.Join(", ", ParameterTypes) + ") -> " + ReturnType;
    internal FunctionTypeSymbol(ImmutableArray<TypeSymbol> parameters, TypeSymbol result, bool isUnsafe = false, string abi = "Rust")
    { ParameterTypes = parameters; ReturnType = result; IsUnsafe = isUnsafe; Abi = abi; }
}

public sealed class ClosureSymbol : Symbol
{
    public new ClosureExpressionSyntax Declaration { get; }
    public FunctionSymbol Function { get; }
    public ImmutableArray<TypeSymbol> ParameterTypes { get; internal set; } = [];
    public TypeSymbol ReturnType { get; internal set; }
    public ImmutableArray<VariableSymbol> Captures { get; internal set; } = [];
    public ImmutableArray<CaptureMode> CaptureModes { get; internal set; } = [];
    public ClosureKind ClosureKind { get; internal set; }
    public ClosureTypeSymbol Type { get; }
    internal ClosureSymbol(int ordinal, FunctionSymbol function, ClosureExpressionSyntax syntax, SyntaxTree tree, TypeSymbol returnType)
        : base(SymbolKind.Closure, "{closure#" + ordinal.ToString(CultureInfo.InvariantCulture) + "}", function, syntax, tree)
    {
        Declaration = syntax; Function = function; ReturnType = returnType;
        Type = new ClosureTypeSymbol(this, function.AllTypeParameters.Select(p => p.Type).ToImmutableArray());
    }
    internal TypeSymbol CaptureType(int index) => CaptureModes[index] switch
    {
        CaptureMode.Reference => new IndirectTypeSymbol(TypeKind.Reference, Captures[index].Type, false),
        CaptureMode.MutableReference => new IndirectTypeSymbol(TypeKind.Reference, Captures[index].Type, true),
        _ => Captures[index].Type
    };
}

public sealed class ClosureTypeSymbol : TypeSymbol
{
    public ClosureSymbol Closure { get; }
    public ImmutableArray<TypeSymbol> TypeArguments { get; }
    public override TypeKind Kind => TypeKind.Closure;
    public override string Name => Closure.QualifiedName + (TypeArguments.IsEmpty ? "" : "<" + string.Join(", ", TypeArguments) + ">");
    internal ClosureTypeSymbol(ClosureSymbol closure, ImmutableArray<TypeSymbol> arguments) { Closure = closure; TypeArguments = arguments; }
}

///<summary>A return-position impl Trait: callers know it only through its bounds, code generation through the hidden type its function's body infers</summary>
public sealed class OpaqueSymbol
{
    public FunctionSymbol Function { get; }
    public int Ordinal { get; }
    public OpaqueTypeSymbol Identity { get; }
    // Bounds on Identity, so substituting the function's generics gives the bounds of any use
    internal ImmutableArray<Predicate> Bounds { get; set; } = [];
    public TypeSymbol? Hidden { get; internal set; }
    internal OpaqueSymbol(FunctionSymbol function, int ordinal)
    { Function = function; Ordinal = ordinal; Identity = new OpaqueTypeSymbol(this, function.AllTypeParameters.Select(p => p.Type).ToImmutableArray()); }
}

public sealed class OpaqueTypeSymbol : TypeSymbol
{
    public OpaqueSymbol Opaque { get; }
    public ImmutableArray<TypeSymbol> TypeArguments { get; }
    public override TypeKind Kind => TypeKind.Opaque;
    public override string Name => Opaque.Function.QualifiedName + "::{opaque#" + Opaque.Ordinal.ToString(CultureInfo.InvariantCulture) + "}"
        + (TypeArguments.IsEmpty ? "" : "<" + string.Join(", ", TypeArguments) + ">");
    internal OpaqueTypeSymbol(OpaqueSymbol opaque, ImmutableArray<TypeSymbol> arguments) { Opaque = opaque; TypeArguments = arguments; }
}

///<summary>A trait object: its principal trait with arguments, the values bound to its associated types, its auto traits by name and its lifetime bound</summary>
public sealed class DynamicTypeSymbol : TypeSymbol
{
    public TraitSymbol Principal { get; }
    public ImmutableArray<TypeSymbol> Arguments { get; }
    public ImmutableArray<AssociatedTypeSymbol> BoundItems { get; }
    public ImmutableArray<TypeSymbol> BoundValues { get; }
    public ImmutableArray<TraitSymbol> AutoTraits { get; }
    public LifetimeSymbol? Lifetime { get; }
    public override TypeKind Kind => TypeKind.Dynamic;
    public override string Name
    {
        get
        {
            IEnumerable<string> arguments = Arguments.Select(a => a.Name).Concat(BoundItems.Zip(BoundValues).Select(b => b.First.Name + " = " + b.Second));
            string generic = Arguments.IsEmpty && BoundItems.IsEmpty ? "" : "<" + string.Join(", ", arguments) + ">";
            string bound = Lifetime is LifetimeSymbol lifetime && !lifetime.IsElided ? " + " + lifetime.Name : "";
            return "dyn " + Principal.QualifiedName + generic + string.Concat(AutoTraits.Select(t => " + " + t.QualifiedName)) + bound;
        }
    }
    internal DynamicTypeSymbol(TraitSymbol principal, ImmutableArray<TypeSymbol> arguments, ImmutableArray<AssociatedTypeSymbol> items, ImmutableArray<TypeSymbol> values, ImmutableArray<TraitSymbol> autoTraits, LifetimeSymbol? lifetime)
    { Principal = principal; Arguments = arguments; BoundItems = items; BoundValues = values; AutoTraits = autoTraits; Lifetime = lifetime; }
    internal IEnumerable<TypeSymbol> Components => Arguments.Concat(BoundValues);
    internal DynamicTypeSymbol Map(Func<TypeSymbol, TypeSymbol> map)
        => new(Principal, Arguments.Select(map).ToImmutableArray(), BoundItems, BoundValues.Select(map).ToImmutableArray(), AutoTraits, Lifetime);
    internal DynamicTypeSymbol WithLifetime(LifetimeSymbol? lifetime) => new(Principal, Arguments, BoundItems, BoundValues, AutoTraits, lifetime);
}

///<summary>An associated type of a trait applied to a self type, such as &lt;T as Iterator&gt;::Item, that normalization could not replace</summary>
public sealed class ProjectionTypeSymbol : TypeSymbol
{
    public AssociatedTypeSymbol Item { get; }
    public TypeSymbol SelfType { get; }
    public ImmutableArray<TypeSymbol> TraitArguments { get; }
    public override TypeKind Kind => TypeKind.Projection;
    public override string Name => "<" + SelfType + " as " + Item.Trait.QualifiedName + (TraitArguments.IsEmpty ? "" : "<" + string.Join(", ", TraitArguments) + ">") + ">::" + Item.Name;
    internal ProjectionTypeSymbol(AssociatedTypeSymbol item, TypeSymbol self, ImmutableArray<TypeSymbol> arguments) { Item = item; SelfType = self; TraitArguments = arguments; }
    internal TraitReference Trait => new(Item.Trait, SelfType, TraitArguments);
}

public sealed class TypeAliasSymbol : Symbol
{
    public TypeSymbol Target { get; internal set; }
    public ImmutableArray<TypeParameterSymbol> TypeParameters { get; internal set; } = [];
    internal BindingScope Scope { get; }
    internal int SignatureState;
    internal TypeAliasSymbol(string name, ModuleSymbol module, TypeAliasItemSyntax syntax, SyntaxTree tree, TypeSymbol error)
        : base(SymbolKind.TypeAlias, name, module, syntax, tree) { Target = error; Scope = new BindingScope(module.Scope, this, tree, syntax.Span); }
}

public sealed class FunctionSymbol : Symbol
{
    public new FunctionItemSyntax Declaration { get; }
    public ImmutableArray<TypeParameterSymbol> TypeParameters { get; internal set; } = [];
    public ImmutableArray<ParameterSymbol> Parameters { get; internal set; } = [];
    public TypeSymbol ReturnType { get; internal set; }
    public bool IsUnsafe { get; internal set; }
    public bool IsExtern { get; internal set; }
    public bool IsForeign { get; internal set; }
    public bool IsIntrinsic { get; internal set; }
    public bool IsConst { get; internal set; }
    public string? ExternalName { get; internal set; }
    public string Abi { get; internal set; } = "Rust";
    public bool HasSelfParameter => !Parameters.IsEmpty && Parameters[0].IsSelf;
    public TypeSymbol? SelfType { get; internal set; }
    // Generics of the enclosing impl, or Self and the parameters of the enclosing trait, precede the function's own
    internal ImmutableArray<TypeParameterSymbol> ParentTypeParameters { get; set; } = [];
    public ImmutableArray<TypeParameterSymbol> AllTypeParameters => ParentTypeParameters.IsEmpty ? TypeParameters : ParentTypeParameters.AddRange(TypeParameters);
    internal ImmutableArray<Predicate> Predicates { get; set; } = [];
    public ImmutableArray<OpaqueSymbol> Opaques { get; internal set; } = [];
    public TraitSymbol? Trait => ContainingSymbol as TraitSymbol;
    public ImplSymbol? Impl => ContainingSymbol as ImplSymbol;
    ///<summary>Gets whether direct calls pass their location, which an impl inherits from the method of its trait</summary>
    public bool TracksCaller => _tracksCaller || Impl?.Trait is TraitReference reference && reference.Trait.Methods.Any(m => m.Name == Name && m._tracksCaller);
    internal BindingScope Scope { get; }
    internal int SignatureState;
    private readonly bool _tracksCaller;
    internal FunctionSymbol(string name, Symbol owner, FunctionItemSyntax syntax, SyntaxTree tree, BindingScope parent, TypeSymbol error)
        : base(SymbolKind.Function, name, owner, syntax, tree)
    {
        Declaration = syntax; ReturnType = error; Scope = new BindingScope(parent, this, tree, syntax.Span);
        _tracksCaller = syntax.Attributes.Any(a => Binder.AttributeName(a) == "track_caller");
    }
}

public abstract class VariableSymbol : Symbol
{
    private TypeSymbol _type;
    public TypeSymbol Type { get => _type.Resolve(); internal set => _type = value; }
    public bool IsMutable { get; internal set; }
    protected VariableSymbol(SymbolKind kind, string name, Symbol owner, SyntaxNode syntax, SyntaxTree tree, TypeSymbol type, bool mutable = false)
        : base(kind, name, owner, syntax, tree) { _type = type; IsMutable = mutable; }
}

public sealed class ParameterSymbol : VariableSymbol
{
    public new ParameterSyntax Declaration { get; }
    public int Ordinal { get; }
    public bool IsSelf { get; }
    internal ParameterSymbol(string name, FunctionSymbol owner, ParameterSyntax syntax, SyntaxTree tree, TypeSymbol type, int ordinal, bool mutable)
        : base(SymbolKind.Parameter, name, owner, syntax, tree, type, mutable) { Declaration = syntax; Ordinal = ordinal; IsSelf = syntax.IsSelf; }
}

public sealed class LocalSymbol : VariableSymbol
{
    internal TypeSymbol? DropFlagFor { get; init; }
    internal LocalSymbol(string name, Symbol owner, SyntaxNode syntax, SyntaxTree tree, TypeSymbol type, bool mutable)
        : base(SymbolKind.Local, name, owner, syntax, tree, type, mutable) { }
}

public sealed class GlobalSymbol : VariableSymbol
{
    public new ItemSyntax Declaration { get; }
    public ConstantValue ConstantValue { get; internal set; }
    public bool CallsConstFunctions { get; internal set; }
    internal int BindingState;
    internal BindingScope Scope { get; }
    internal GlobalSymbol(string name, bool isStatic, ModuleSymbol module, ItemSyntax syntax, SyntaxTree tree, TypeSymbol error, bool mutable)
        : this(name, isStatic, module, syntax, tree, error, mutable, module.Scope) { }
    internal GlobalSymbol(string name, bool isStatic, Symbol owner, ItemSyntax syntax, SyntaxTree tree, TypeSymbol error, bool mutable, BindingScope scope)
        : base(isStatic ? SymbolKind.Static : SymbolKind.Constant, name, owner, syntax, tree, error, mutable) { Declaration = syntax; Scope = scope; }
    public bool IsAssociated => ContainingSymbol is TraitSymbol or ImplSymbol;
}

public sealed class FieldSymbol : VariableSymbol
{
    public int Ordinal { get; }
    internal FieldSymbol(string name, Symbol owner, FieldSyntax syntax, SyntaxTree tree, TypeSymbol type, int ordinal)
        : base(SymbolKind.Field, name, owner, syntax, tree, type) => Ordinal = ordinal;
}

public sealed class VariantSymbol : Symbol
{
    public AggregateSymbol Enum { get; }
    public AggregateShape Shape { get; }
    public ImmutableArray<FieldSymbol> Fields { get; internal set; } = [];
    public System.Numerics.BigInteger Discriminant { get; internal set; }
    internal VariantSymbol(string name, AggregateSymbol owner, EnumVariantSyntax syntax, SyntaxTree tree, AggregateShape shape)
        : base(SymbolKind.Variant, name, owner, syntax, tree) { Enum = owner; Shape = shape; IsPublic = true; }
}

public sealed class LabelSymbol : Symbol
{
    public bool IsLoop { get; }
    internal LabelSymbol(string name, Symbol owner, SyntaxNode syntax, SyntaxTree tree, bool isLoop)
        : base(SymbolKind.Label, name, owner, syntax, tree) => IsLoop = isLoop;
}

public sealed class ImportSymbol : Symbol
{
    public Symbol Target { get; }
    public SymbolNamespace Namespace { get; }
    public bool IsGlob { get; }
    internal ImportSymbol(string name, Symbol target, ModuleSymbol module, SyntaxNode syntax, SyntaxTree tree, SymbolNamespace space, bool glob)
        : base(SymbolKind.Import, name, module, syntax, tree) { Target = target; Namespace = space; IsGlob = glob; }
}

internal sealed record TraitReference(TraitSymbol Trait, TypeSymbol Self, ImmutableArray<TypeSymbol> Arguments)
{
    public override string ToString() => Self + ": " + Trait.QualifiedName + (Arguments.IsEmpty ? "" : "<" + string.Join(", ", Arguments) + ">");
}

internal abstract record Predicate;
internal sealed record TraitPredicate(TraitReference Trait) : Predicate
{
    public override string ToString() => Trait.ToString();
}
internal sealed record ProjectionPredicate(ProjectionTypeSymbol Projection, TypeSymbol Type) : Predicate
{
    public override string ToString() => Projection + " == " + Type;
}
internal sealed record OutlivesPredicate(LifetimeSymbol Longer, LifetimeSymbol Shorter) : Predicate
{
    public override string ToString() => Longer.Name + ": " + Shorter.Name;
}

///<summary>The elaborated where-clauses an item may assume</summary>
internal sealed class ParamEnv(ImmutableArray<Predicate> predicates)
{
    internal static readonly ParamEnv Empty = new([]);
    internal ImmutableArray<Predicate> Predicates { get; } = predicates;
}

internal sealed record Obligation(Predicate Predicate, ParamEnv Env, SyntaxNode Syntax, SyntaxTree Tree, int Depth);
internal enum Evaluation : byte { Holds, Ambiguous, Fails }

public sealed class MacroSymbol : Symbol
{
    internal MacroDefinition Definition { get; }
    internal MacroSymbol(MacroDefinition definition, ModuleSymbol module, MacroDefinitionItemSyntax syntax, SyntaxTree tree)
        : base(SymbolKind.Macro, definition.Name, module, syntax, tree) => Definition = definition;
}

internal enum InferenceKind : byte { Any, Integer, Float }
internal sealed class InferenceTypeSymbol : TypeSymbol
{
    internal TypeSymbol? Binding;
    internal TypeSymbol? DefaultType;
    internal bool HasNeverConstraint;
    internal InferenceKind Constraint;
    internal readonly SyntaxNode Origin;
    internal InferenceTypeSymbol(InferenceKind constraint, SyntaxNode origin) { Constraint = constraint; Origin = origin; }
    public override TypeKind Kind => Binding?.Resolve().Kind ?? TypeKind.Inference;
    public override string Name => Binding?.Resolve().Name ?? (Constraint == InferenceKind.Any ? "_" : "{" + Constraint.ToString().ToLowerInvariant() + "}");
    // No path compression: trait selection probes roll bindings back
    public override TypeSymbol Resolve() => Binding is null ? this : Binding.Resolve();
}

internal readonly record struct ScopeEntry(string Name, SymbolNamespace Namespace, Symbol Symbol, int VisibleFrom);
internal sealed class BindingScope
{
    internal BindingScope? Parent;
    internal readonly Symbol Owner;
    internal readonly SyntaxTree Tree;
    internal readonly TextSpan Span;
    internal readonly List<ScopeEntry> Entries = new();
    private readonly Dictionary<string, List<ScopeEntry>> _named = new(StringComparer.Ordinal);
    internal BindingScope(BindingScope? parent, Symbol owner, SyntaxTree tree, TextSpan span) { Parent = parent; Owner = owner; Tree = tree; Span = span; }
    internal void Add(string name, SymbolNamespace space, Symbol symbol, int visibleFrom = 0) => Add(new ScopeEntry(name, space, symbol, visibleFrom));
    internal void AddRange(IEnumerable<ScopeEntry> entries) { foreach (ScopeEntry entry in entries) Add(entry); }
    private void Add(ScopeEntry entry)
    {
        Entries.Add(entry);
        if (!_named.TryGetValue(entry.Name, out List<ScopeEntry>? named)) _named.Add(entry.Name, named = new());
        named.Add(entry);
    }
    // Entries with this name in insertion order
    internal IReadOnlyList<ScopeEntry> Named(string name) => _named.TryGetValue(name, out List<ScopeEntry>? named) ? named : [];
    internal ImmutableArray<Symbol> Find(string name, SymbolNamespace space, int position = int.MaxValue, bool skipLocals = false)
    {
        var matches = Named(name).Where(e => e.Namespace == space && e.VisibleFrom <= position && !(skipLocals && e.Symbol is LocalSymbol or ParameterSymbol))
            .Select(e => e.Symbol).ToArray();
        var explicitMatches = matches.Where(s => s is not ImportSymbol import || !import.IsGlob).ToArray();
        if (explicitMatches.Length != 0) return [explicitMatches[^1]];
        if (matches.Length != 0) return matches.DistinctBy(s => s is ImportSymbol import ? import.Target : s).ToImmutableArray();
        return Parent?.Find(name, space, position, skipLocals) ?? [];
    }
}

internal sealed class TypeSystem
{
    private static readonly TypeSystem Width32 = new(32), Width64 = new(64);
    internal static TypeSystem For(int pointerWidth) => pointerWidth == 32 ? Width32 : Width64;
    internal readonly Dictionary<string, PrimitiveTypeSymbol> Primitives = new(StringComparer.Ordinal);
    internal readonly PrimitiveTypeSymbol Error = new("<error>", TypeKind.Error);
    internal readonly PrimitiveTypeSymbol Never = new("!", TypeKind.Never);
    internal readonly TupleTypeSymbol Unit = new([]);
    internal readonly LifetimeSymbol StaticLifetime = new("'static");
    internal PrimitiveTypeSymbol Bool => Primitives["bool"];
    internal PrimitiveTypeSymbol I32 => Primitives["i32"];
    internal PrimitiveTypeSymbol Usize => Primitives["usize"];
    internal PrimitiveTypeSymbol F64 => Primitives["f64"];
    internal ConstantArgumentSymbol Length(ulong length) => new(Usize, new System.Numerics.BigInteger(length));
    internal SequenceTypeSymbol Array(TypeSymbol element, ulong length) => new(TypeKind.Array, element, Length(length));
    private TypeSystem(int pointerWidth)
    {
        foreach (int bits in new[] { 8, 16, 32, 64, 128 })
        {
            Primitives.Add("i" + bits, new("i" + bits, TypeKind.Integer, bits, true));
            Primitives.Add("u" + bits, new("u" + bits, TypeKind.Integer, bits));
        }
        Primitives.Add("isize", new("isize", TypeKind.Integer, pointerWidth, true));
        Primitives.Add("usize", new("usize", TypeKind.Integer, pointerWidth));
        Primitives.Add("f32", new("f32", TypeKind.Float, 32)); Primitives.Add("f64", new("f64", TypeKind.Float, 64));
        Primitives.Add("bool", new("bool", TypeKind.Boolean)); Primitives.Add("char", new("char", TypeKind.Character)); Primitives.Add("str", new("str", TypeKind.String));
    }

    internal TypeSymbol Substitute(TypeSymbol type, IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> substitution)
    {
        type = type.Resolve();
        return type switch
        {
            ParameterTypeSymbol p when substitution.TryGetValue(p.Parameter, out TypeSymbol? value) => value,
            NamedTypeSymbol n => new NamedTypeSymbol(n.Definition, n.TypeArguments.Select(t => Substitute(t, substitution)).ToImmutableArray(), n.LifetimeArguments),
            TupleTypeSymbol t => new TupleTypeSymbol(t.Elements.Select(e => Substitute(e, substitution)).ToImmutableArray()),
            SequenceTypeSymbol s => s.WithElement(Substitute(s.ElementType, substitution), c => Substitute(c, substitution)),
            IndirectTypeSymbol r => new IndirectTypeSymbol(r.Kind, Substitute(r.ElementType, substitution), r.IsMutable, r.Lifetime),
            FunctionTypeSymbol f => new FunctionTypeSymbol(f.ParameterTypes.Select(t => Substitute(t, substitution)).ToImmutableArray(), Substitute(f.ReturnType, substitution), f.IsUnsafe, f.Abi),
            ProjectionTypeSymbol p => new ProjectionTypeSymbol(p.Item, Substitute(p.SelfType, substitution), p.TraitArguments.Select(t => Substitute(t, substitution)).ToImmutableArray()),
            ClosureTypeSymbol c => new ClosureTypeSymbol(c.Closure, c.TypeArguments.Select(t => Substitute(t, substitution)).ToImmutableArray()),
            OpaqueTypeSymbol o => new OpaqueTypeSymbol(o.Opaque, o.TypeArguments.Select(t => Substitute(t, substitution)).ToImmutableArray()),
            DynamicTypeSymbol d => d.Map(t => Substitute(t, substitution)),
            _ => type
        };
    }
    internal static Dictionary<TypeParameterSymbol, TypeSymbol> Substitution(OpaqueTypeSymbol opaque)
        => opaque.Opaque.Function.AllTypeParameters.Zip(opaque.TypeArguments).ToDictionary(p => p.First, p => p.Second);
    internal TypeSymbol Hidden(OpaqueTypeSymbol opaque) => Substitute(opaque.Opaque.Hidden ?? Error, Substitution(opaque));
    internal TypeSymbol Rewrite(TypeSymbol type, Func<TypeSymbol, TypeSymbol> rewrite) => rewrite(type.Resolve() switch
    {
        OpaqueTypeSymbol o => new OpaqueTypeSymbol(o.Opaque, o.TypeArguments.Select(t => Rewrite(t, rewrite)).ToImmutableArray()),
        NamedTypeSymbol n => new NamedTypeSymbol(n.Definition, n.TypeArguments.Select(t => Rewrite(t, rewrite)).ToImmutableArray(), n.LifetimeArguments),
        TupleTypeSymbol t => new TupleTypeSymbol(t.Elements.Select(e => Rewrite(e, rewrite)).ToImmutableArray()),
        SequenceTypeSymbol s => s.WithElement(Rewrite(s.ElementType, rewrite), c => Rewrite(c, rewrite)),
        IndirectTypeSymbol r => new IndirectTypeSymbol(r.Kind, Rewrite(r.ElementType, rewrite), r.IsMutable, r.Lifetime),
        FunctionTypeSymbol f => new FunctionTypeSymbol(f.ParameterTypes.Select(t => Rewrite(t, rewrite)).ToImmutableArray(), Rewrite(f.ReturnType, rewrite), f.IsUnsafe, f.Abi),
        ProjectionTypeSymbol p => new ProjectionTypeSymbol(p.Item, Rewrite(p.SelfType, rewrite), p.TraitArguments.Select(t => Rewrite(t, rewrite)).ToImmutableArray()),
        ClosureTypeSymbol c => new ClosureTypeSymbol(c.Closure, c.TypeArguments.Select(t => Rewrite(t, rewrite)).ToImmutableArray()),
        DynamicTypeSymbol d => d.Map(t => Rewrite(t, rewrite)),
        var other => other
    });
    // The head of a projection predicate is kept; only its components and value are rewritten
    internal Predicate Rewrite(Predicate predicate, Func<TypeSymbol, TypeSymbol> rewrite) => predicate switch
    {
        TraitPredicate p => new TraitPredicate(new TraitReference(p.Trait.Trait, Rewrite(p.Trait.Self, rewrite), p.Trait.Arguments.Select(t => Rewrite(t, rewrite)).ToImmutableArray())),
        ProjectionPredicate p => new ProjectionPredicate(new ProjectionTypeSymbol(p.Projection.Item, Rewrite(p.Projection.SelfType, rewrite), p.Projection.TraitArguments.Select(t => Rewrite(t, rewrite)).ToImmutableArray()), Rewrite(p.Type, rewrite)),
        _ => predicate
    };
    internal TypeSymbol ReplaceOpaques(TypeSymbol type, Func<OpaqueTypeSymbol, TypeSymbol> replace) => Rewrite(type, t => t is OpaqueTypeSymbol o ? replace(o) : t);
    internal Predicate ReplaceOpaques(Predicate predicate, Func<OpaqueTypeSymbol, TypeSymbol> replace) => Rewrite(predicate, t => t is OpaqueTypeSymbol o ? replace(o) : t);
    internal TypeSymbol EraseLifetimes(TypeSymbol type) => Rewrite(type, t => t switch
    {
        IndirectTypeSymbol r => new IndirectTypeSymbol(r.Kind, r.ElementType, r.IsMutable),
        DynamicTypeSymbol d => d.WithLifetime(null),
        _ => t
    });
    internal static Dictionary<TypeParameterSymbol, TypeSymbol> Substitution(ClosureTypeSymbol closure)
        => closure.Closure.Function.AllTypeParameters.Zip(closure.TypeArguments).ToDictionary(p => p.First, p => p.Second);
    internal TypeSymbol CaptureType(ClosureTypeSymbol closure, int index) => Substitute(closure.Closure.CaptureType(index), Substitution(closure));
    internal ImmutableArray<TypeSymbol> CaptureTypes(ClosureTypeSymbol closure)
        => Enumerable.Range(0, closure.Closure.Captures.Length).Select(i => CaptureType(closure, i)).ToImmutableArray();
    internal TraitReference Substitute(TraitReference reference, IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> substitution)
        => new(reference.Trait, Substitute(reference.Self, substitution), reference.Arguments.Select(t => Substitute(t, substitution)).ToImmutableArray());
    internal Predicate Substitute(Predicate predicate, IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> substitution) => predicate switch
    {
        TraitPredicate p => new TraitPredicate(Substitute(p.Trait, substitution)),
        ProjectionPredicate p => new ProjectionPredicate((ProjectionTypeSymbol)Substitute(p.Projection, substitution), Substitute(p.Type, substitution)),
        _ => predicate
    };
    internal TypeSymbol FieldType(FieldSymbol field, NamedTypeSymbol receiver)
        => Substitute(field.Type, receiver.Definition.TypeParameters.Zip(receiver.TypeArguments).ToDictionary(p => p.First, p => p.Second));

    internal static bool Same(TypeSymbol left, TypeSymbol right)
    {
        left = left.Resolve(); right = right.Resolve();
        if (ReferenceEquals(left, right)) return true;
        if (left.Kind != right.Kind) return false;
        return (left, right) switch
        {
            (NamedTypeSymbol a, NamedTypeSymbol b) => ReferenceEquals(a.Definition, b.Definition) && SameList(a.TypeArguments, b.TypeArguments),
            (TupleTypeSymbol a, TupleTypeSymbol b) => SameList(a.Elements, b.Elements),
            (SequenceTypeSymbol a, SequenceTypeSymbol b) => SameCount(a.Count, b.Count) && a.RangeForm == b.RangeForm && Same(a.ElementType, b.ElementType),
            (ConstantArgumentSymbol a, ConstantArgumentSymbol b) => Equals(a.Value, b.Value) && Same(a.Type, b.Type),
            (IndirectTypeSymbol a, IndirectTypeSymbol b) => a.IsMutable == b.IsMutable && Same(a.ElementType, b.ElementType),
            (FunctionTypeSymbol a, FunctionTypeSymbol b) => a.IsUnsafe == b.IsUnsafe && a.Abi == b.Abi && SameList(a.ParameterTypes, b.ParameterTypes) && Same(a.ReturnType, b.ReturnType),
            (ProjectionTypeSymbol a, ProjectionTypeSymbol b) => ReferenceEquals(a.Item, b.Item) && Same(a.SelfType, b.SelfType) && SameList(a.TraitArguments, b.TraitArguments),
            (ClosureTypeSymbol a, ClosureTypeSymbol b) => ReferenceEquals(a.Closure, b.Closure) && SameList(a.TypeArguments, b.TypeArguments),
            (OpaqueTypeSymbol a, OpaqueTypeSymbol b) => ReferenceEquals(a.Opaque, b.Opaque) && SameList(a.TypeArguments, b.TypeArguments),
            (DynamicTypeSymbol a, DynamicTypeSymbol b) => ReferenceEquals(a.Principal, b.Principal) && a.AutoTraits.SequenceEqual(b.AutoTraits) && a.BoundItems.SequenceEqual(b.BoundItems) && SameList(a.Components.ToImmutableArray(), b.Components.ToImmutableArray()),
            _ => false
        };
    }
    internal static bool SameList(ImmutableArray<TypeSymbol> left, ImmutableArray<TypeSymbol> right)
        => left.Length == right.Length && left.Zip(right).All(p => Same(p.First, p.Second));
    private static bool SameCount(TypeSymbol? left, TypeSymbol? right) => left is null || right is null ? left is null && right is null : Same(left, right);
}
