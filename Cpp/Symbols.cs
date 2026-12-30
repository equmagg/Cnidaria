using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cpp;

///<summary>Identifies the semantic category of a symbol</summary>
public enum SymbolKind : byte
{
    Error,
    Namespace,
    NamespaceAlias,
    Type,
    TypeAlias,
    Variable,
    StructuredBinding,
    Parameter,
    Field,
    Function,
    EnumConstant,
    Label,
    TemplateParameter,
    ClassTemplate,
    AliasTemplate,
    VariableTemplate,
    Concept,
    TemplateValue,
    ParameterPack,
}

///<summary>Identifies who can name a class member</summary>
public enum Accessibility : byte
{
    Public,
    Protected,
    Private,
}

///<summary>Identifies the calling convention and naming scheme a declaration was given</summary>
public enum LanguageLinkage : byte
{
    Cpp,
    C,
}

public enum StorageClass : byte
{
    None,
    Static,
    Extern,
}

///<summary>Base class for named entities</summary>
public abstract class Symbol(string name)
{
    public abstract SymbolKind Kind { get; }
    public string Name { get; internal set; } = name;

    /// <summary>Gets the namespace, class, enumeration or function around the declaration</summary>
    public Symbol? ContainingSymbol { get; internal set; }
    public SyntaxNode? DeclaringSyntax { get; internal set; }
    public Accessibility Accessibility { get; internal set; }

    public ClassSymbol? ContainingClass => ContainingSymbol as ClassSymbol;

    public string QualifiedName
        => (ContainingSymbol is ClassSymbol || (ContainingSymbol is EnumSymbol enumeration && enumeration.IsScoped) || (ContainingSymbol is NamespaceSymbol @namespace && !@namespace.IsGlobal))
            ? $"{ContainingSymbol.QualifiedName}::{DisplayName}"
            : DisplayName;

    /// <summary>Gets the name with the template arguments that belong to it</summary>
    private protected virtual string DisplayName => Name;

    public override string ToString() => QualifiedName;
}

///<summary>Stands for a name whose declaration could not be bound, so that its uses are not reported again</summary>
public sealed class ErrorSymbol(string name) : Symbol(name)
{
    public override SymbolKind Kind => SymbolKind.Error;
}

///<summary>Represents a namespace with the members of all its definitions</summary>
public sealed class NamespaceSymbol : Symbol
{
    internal NamespaceSymbol(string name, NamespaceSymbol? parent, bool isInline)
        : base(name)
    {
        ContainingSymbol = parent;
        IsInline = isInline;
        Scope = new Scope(ScopeKind.Namespace, parent?.Scope, this);
    }

    public override SymbolKind Kind => SymbolKind.Namespace;
    public bool IsInline { get; }
    public bool IsGlobal => ContainingSymbol is null;
    public bool IsUnnamed => Name.Length == 0 && !IsGlobal;
    internal bool IsStd => Name == "std" && ContainingSymbol is NamespaceSymbol parent && parent.IsGlobal;
    public Scope Scope { get; }

    /// <summary>Tells whether the namespace is this one or lies inside it</summary>
    internal bool Encloses(NamespaceSymbol other)
    {
        for (NamespaceSymbol? current = other; current is not null; current = (NamespaceSymbol?)current.ContainingSymbol)
        {
            if (ReferenceEquals(current, this))
                return true;
        }

        return false;
    }
}

///<summary>Represents another name for a namespace</summary>
public sealed class NamespaceAliasSymbol(string name, NamespaceSymbol target) : Symbol(name)
{
    public override SymbolKind Kind => SymbolKind.NamespaceAlias;
    public NamespaceSymbol Target { get; } = target;
}

///<summary>Represents another name for a type</summary>
public sealed class TypeAliasSymbol(string name, QualifiedType type) : Symbol(name)
{
    public override SymbolKind Kind => SymbolKind.TypeAlias;
    public QualifiedType Type { get; } = type;
}

///<summary>Base class for symbols that carry a type of their own</summary>
public abstract class TypedSymbol(string name, QualifiedType type) : Symbol(name)
{
    public QualifiedType Type { get; internal set; } = type;
}

///<summary>Represents a name for a part of a variable that has no name itself</summary>
public sealed class StructuredBindingSymbol(string name, QualifiedType type, VariableSymbol variable) : TypedSymbol(name, type)
{
    public override SymbolKind Kind => SymbolKind.StructuredBinding;

    /// <summary>Gets the variable, or a reference to just the part when the class takes itself apart</summary>
    public VariableSymbol Variable { get; } = variable;
    public FieldSymbol? Field { get; init; }

    /// <summary>Gets the position in an array, or null when the variable is something else</summary>
    public int? Index { get; init; }
}

///<summary>Represents a variable, a static data member included</summary>
public sealed class VariableSymbol(string name, QualifiedType type) : TypedSymbol(name, type)
{
    public override SymbolKind Kind => SymbolKind.Variable;
    public StorageClass StorageClass { get; internal set; }
    public LanguageLinkage Linkage { get; internal set; }
    public bool IsThreadLocal { get; internal set; }
    public bool IsInline { get; internal set; }
    public bool IsConstexpr { get; internal set; }
    public bool IsDefined { get; internal set; }
    public bool HasInternalLinkage { get; internal set; }

    /// <summary>Gets the requested alignment, or zero for that of the type</summary>
    public int Alignment { get; internal set; }

    /// <summary>Tells that a lambda expression introduces the variable, which exists only as a field of its class</summary>
    internal bool IsInitCapture { get; init; }

    /// <summary>Gets the function a block-scope variable belongs to</summary>
    public FunctionSymbol? ContainingFunction => ContainingSymbol as FunctionSymbol;

    /// <summary>Tests for a variable that lives on the stack of its function</summary>
    public bool IsAutomatic => ContainingFunction is not null && StorageClass == StorageClass.None && !IsThreadLocal;

    /// <summary>Gets the value a constant expression can use the variable for</summary>
    public ConstantValue? ConstantValue { get; internal set; }

    /// <summary>Gets or sets the object the binder keeps for a constexpr variable that is more than a number</summary>
    internal object? ConstantObject { get; set; }
    public ImmutableArray<TemplateArgument> TemplateArguments { get; internal set; } = [];

    private protected override string DisplayName => TemplateArguments.IsEmpty ? Name : Name + TemplateArgument.Format(TemplateArguments);
}

///<summary>Represents a function parameter</summary>
public sealed class ParameterSymbol(string name, QualifiedType type, int ordinal) : TypedSymbol(name, type)
{
    public override SymbolKind Kind => SymbolKind.Parameter;
    public int Ordinal { get; } = ordinal;
    public bool HasDefault { get; internal set; }

    /// <summary>Tells that 'this' in front of the parameter makes it take the object the function is called on</summary>
    public bool IsExplicitObject { get; internal init; }

    /// <summary>Gets the bound default argument, null while the class around it is still being defined</summary>
    public BoundExpression? Default { get; internal set; }

    /// <summary>Gets what binds the default argument of a function made from a template once a call needs it</summary>
    internal Func<BoundExpression>? PendingDefault { get; set; }
}

///<summary>Represents a non-static data member</summary>
public sealed class FieldSymbol(string name, QualifiedType type, int ordinal) : TypedSymbol(name, type)
{
    public override SymbolKind Kind => SymbolKind.Field;
    public int Ordinal { get; } = ordinal;
    public bool IsMutable { get; internal set; }
    public int? BitWidth { get; internal set; }
    public int Alignment { get; internal set; }
    public bool HasInitializer { get; internal set; }
    public bool HasNoUniqueAddress { get; internal set; }

    /// <summary>Tests for a member that shares its place with others because it has nothing to store</summary>
    internal bool IsWithoutStorage => HasNoUniqueAddress && Type.Type is ClassSymbol @class && @class.IsEmpty;

    /// <summary>Gets the bound default member initializer, null while the class is still being defined</summary>
    public BoundExpression? Initializer { get; internal set; }

    public bool IsBitField => BitWidth is not null;
    public bool IsUnnamedBitField => IsBitField && Name.Length == 0;

    /// <summary>Tests for the member that holds an anonymous union or struct, whose own members belong to the class around it</summary>
    public bool IsAnonymous => Name.Length == 0 && !IsBitField;
}

///<summary>Represents one constant of an enumeration</summary>
public sealed class EnumConstantSymbol(string name, QualifiedType type, Int128 value) : TypedSymbol(name, type)
{
    public override SymbolKind Kind => SymbolKind.EnumConstant;
    public Int128 Value { get; } = value;
}

///<summary>Represents a statement label</summary>
public sealed class LabelSymbol(string name) : Symbol(name)
{
    public override SymbolKind Kind => SymbolKind.Label;
    public bool IsDefined { get; internal set; }
}

///<summary>Identifies functions the language treats specially</summary>
public enum FunctionKind : byte
{
    Ordinary,
    Constructor,
    Destructor,
    Conversion,
    Operator,
}

///<summary>Identifies the special member function a function is</summary>
public enum SpecialMember : byte
{
    None,
    DefaultConstructor,
    CopyConstructor,
    MoveConstructor,
    CopyAssignment,
    MoveAssignment,
    Destructor,
}

///<summary>Represents a function with everything its declarations agree on</summary>
public sealed class FunctionSymbol : TypedSymbol
{
    internal FunctionSymbol(string name, FunctionTypeSymbol type, ImmutableArray<ParameterSymbol> parameters, FunctionKind kind)
        : base(name, new QualifiedType(type))
    {
        Parameters = parameters;
        FunctionKind = kind;
    }

    public override SymbolKind Kind => SymbolKind.Function;
    public FunctionKind FunctionKind { get; }
    public FunctionTypeSymbol FunctionType => (FunctionTypeSymbol)Type.Type;
    public ImmutableArray<ParameterSymbol> Parameters { get; internal set; }
    public LanguageLinkage Linkage { get; internal set; }
    public SpecialMember SpecialMember { get; internal set; }

    /// <summary>Gets the overloaded operator, or None for other functions</summary>
    public SyntaxKind OperatorKind { get; internal set; }

    public bool IsStatic { get; internal set; }
    public bool IsVirtual { get; internal set; }
    public bool IsPureVirtual { get; internal set; }
    public bool IsFinal { get; internal set; }
    public bool IsExplicit { get; internal set; }
    public bool IsInline { get; internal set; }
    public bool IsConstexpr { get; internal set; }
    public bool IsConsteval { get; internal set; }
    public bool IsNoReturn { get; internal set; }
    public bool IsDeleted { get; internal set; }

    /// <summary>Gets why a defaulted comparison is deleted</summary>
    internal string? DeletionReason { get; set; }
    public bool IsDefaulted { get; internal set; }

    /// <summary>Tells that the class got the function without declaring it</summary>
    public bool IsImplicit { get; internal set; }

    /// <summary>Tests for a special member that copies bytes or does nothing at all</summary>
    public bool IsTrivial { get; internal set; }
    public bool IsDefined { get; internal set; }
    public bool HasInternalLinkage { get; internal set; }

    /// <summary>Tells that only a friend declaration introduced the function, so that lookup by argument types alone finds it</summary>
    internal bool IsHiddenFriend { get; set; }

    /// <summary>Tells that calls become instructions, so that vectors stay in registers</summary>
    internal bool IsVectorIntrinsic { get; set; }

    /// <summary>Tells that the function needs a definition the binder has to write</summary>
    internal bool IsQueued { get; set; }

    /// <summary>Gets what makes the function a template, null for one that can be called as it is</summary>
    internal FunctionTemplate? Template { get; set; }
    public bool IsTemplate => Template is not null;

    /// <summary>Gets the template the function was made from</summary>
    public FunctionSymbol? PrimaryTemplate { get; internal set; }
    public ImmutableArray<TemplateArgument> TemplateArguments { get; internal set; } = [];

    /// <summary>Gets the condition behind 'requires' of a function that is not a template</summary>
    internal ExpressionSyntax? Constraint { get; set; }

    /// <summary>Gets the constructor of a base class that this one passes its arguments to</summary>
    internal FunctionSymbol? InheritedFrom { get; set; }

    /// <summary>Tells that the function asks whether a constant expression calls it</summary>
    internal bool IsConstantEvaluatedTest { get; init; }

    /// <summary>Tells that the program calls the function or needs its address</summary>
    internal bool IsUsed { get; set; }

    /// <summary>Gets what binds the body of a function made from a template once the program uses it</summary>
    internal Action? PendingBody { get; set; }

    /// <summary>Gets the functions of base classes this one overrides</summary>
    public ImmutableArray<FunctionSymbol> OverriddenFunctions { get; internal set; } = [];

    /// <summary>Tests for the function itself or one it overrides, directly or not</summary>
    internal bool Overrides(FunctionSymbol other) => ReferenceEquals(this, other) || OverriddenFunctions.Any(overridden => overridden.Overrides(other));

    public bool IsMember => ContainingClass is not null;
    public bool IsConstructor => FunctionKind == FunctionKind.Constructor;
    public bool IsDestructor => FunctionKind == FunctionKind.Destructor;

    /// <summary>Tests for a function with an implicit object, the one 'this' points to</summary>
    public bool HasThis => IsMember && !IsStatic && !HasExplicitObject;

    /// <summary>Tests for a member function whose first parameter takes the object it is called on</summary>
    public bool HasExplicitObject => IsMember && !IsStatic && Parameters is [ParameterSymbol first, ..] && first.IsExplicitObject;
    public bool IsUserProvided => !IsImplicit && !IsDefaulted && !IsDeleted;

    /// <summary>Tells whether a function that frees memory wants to know its size</summary>
    public bool TakesSize => Parameters is [_, ParameterSymbol size] && size.Type.Type.IsInteger;

    public int RequiredParameterCount
    {
        get
        {
            int count = Parameters.Length;
            while (count > 0 && Parameters[count - 1].HasDefault)
                count--;
            return count;
        }
    }

    private protected override string DisplayName => TemplateArguments.IsEmpty ? Name : Name + TemplateArgument.Format(TemplateArguments);

    public string ToDisplayString() => QualifiedName + TypeFormatter.FormatParameters(FunctionType);
}

public enum ClassKind : byte
{
    Struct,
    Class,
    Union,
}

///<summary>Represents one base class of a class</summary>
public sealed record BaseClass(ClassSymbol Type, Accessibility Accessibility, bool IsVirtual = false);

///<summary>Represents a class, struct or union</summary>
public sealed class ClassSymbol : TypeSymbol
{
    private bool _isComplete;

    internal ClassSymbol(string name, ClassKind classKind, Symbol containingSymbol, Scope parentScope)
        : base(name)
    {
        ClassKind = classKind;
        ContainingSymbol = containingSymbol;
        Scope = new Scope(ScopeKind.Class, parentScope, this);
    }

    public override TypeKind TypeKind => TypeKind.Class;
    public ClassKind ClassKind { get; }
    public bool IsUnion => ClassKind == ClassKind.Union;
    public override bool IsComplete => _isComplete;
    internal bool IsBeingDefined { get; set; }
    public Scope Scope { get; }

    /// <summary>Gets the template the class was made from</summary>
    public ClassTemplateSymbol? Template { get; internal set; }
    public ImmutableArray<TemplateArgument> TemplateArguments { get; internal set; } = [];

    /// <summary>Tells that the class is bound from its template once something needs it to be complete</summary>
    internal bool IsPending { get; set; }

    /// <summary>Gets the template or partial specialization the class was bound from, with the arguments for it</summary>
    internal TemplateDefinition? Definition { get; set; }
    internal ImmutableArray<TemplateArgument> DefinitionArguments { get; set; } = [];

    /// <summary>Gets the function with the body of the lambda expression the class is for, null for any other class</summary>
    public FunctionSymbol? CallOperator { get; internal set; }
    public bool IsClosure => CallOperator is not null;

    /// <summary>Gets the number of lambda expressions in front of this one in the same function, class or namespace</summary>
    internal int ClosureOrdinal { get; init; }

    private protected override string DisplayName => IsClosure ? "(lambda)" : Template is null ? Name : Name + TemplateArgument.Format(TemplateArguments);

    public ImmutableArray<BaseClass> Bases { get; internal set; } = [];

    /// <summary>Gets the direct and indirect virtual bases in the order they are constructed</summary>
    public ImmutableArray<ClassSymbol> VirtualBases { get; internal set; } = [];
    public ImmutableArray<FieldSymbol> Fields { get; internal set; } = [];
    public ImmutableArray<FunctionSymbol> Constructors { get; internal set; } = [];
    public ImmutableArray<FunctionSymbol> Conversions { get; internal set; } = [];
    public FunctionSymbol? Destructor { get; internal set; }

    /// <summary>Gets the virtual functions the class declares, in the order they take slots in its table</summary>
    public ImmutableArray<FunctionSymbol> VirtualFunctions { get; internal set; } = [];

    public bool IsFinal { get; internal set; }
    public bool IsPolymorphic { get; internal set; }

    /// <summary>Tells that the objects have a pointer to a table, which also gives the places of virtual bases</summary>
    public bool HasTable => IsPolymorphic || !VirtualBases.IsEmpty;
    public bool IsAbstract { get; internal set; }
    public bool IsAggregate { get; internal set; }
    public bool IsAnonymous { get; internal set; }
    public int RequestedAlignment { get; internal set; }
    public ClassLayout? Layout { get; private set; }

    private Subobject? _object;

    /// <summary>Gets an object of the complete class with its base class subobjects</summary>
    internal Subobject Object
    {
        get
        {
            if (_object is null)
            {
                _object = Subobject.Create(this);
                _object.Place(Layout!, 0);
                _object.SharePointers(Layout!, isPlaced: true);
            }

            return _object;
        }

        set
        {
            _object = value;
        }
    }

    /// <summary>Gets the field of the class around an anonymous one that holds it</summary>
    public FieldSymbol? AnonymousField { get; internal set; }
    internal HashSet<Symbol> Friends { get; } = [];

    /// <summary>Gets the access using-declarations give to members of base classes</summary>
    internal Dictionary<Symbol, Accessibility> UsingAccessibility { get; } = [];

    /// <summary>Gets the pure virtual functions no class up to this one overrides</summary>
    internal ImmutableArray<FunctionSymbol> PureVirtualFunctions { get; set; } = [];

    internal void Complete(ClassLayout layout)
    {
        Layout = layout;
        IsBeingDefined = false;
        _isComplete = true;
    }

    public bool IsEmpty => Layout is ClassLayout layout && layout.IsEmpty;

    public bool HasTrivialDestructor => Destructor is null || Destructor.IsTrivial;

    /// <summary>Tests for a class that copying its bytes copies and that needs no destruction</summary>
    public bool IsTriviallyCopyable
        => HasTrivialDestructor
            && AreTrivial(Constructors.Where(static function => function.SpecialMember is SpecialMember.CopyConstructor or SpecialMember.MoveConstructor))
            && AreTrivial(Scope.LookupLocal("operator=").OfType<FunctionSymbol>().Where(static function => function.SpecialMember != SpecialMember.None));

    // A function that satisfies a constraint hides one like it that has none
    private static bool AreTrivial(IEnumerable<FunctionSymbol> functions)
        => functions.All(function => function.IsTrivial || function.IsDeleted
            || (function.Constraint is null && functions.Any(other => other.Constraint is not null && other.FunctionType.HasSameParameters(function.FunctionType))));

    /// <summary>Counts the steps up to a base class, or gives -1 when it is not one</summary>
    internal int GetDistanceTo(ClassSymbol other)
    {
        if (ReferenceEquals(this, other))
            return 0;

        int best = -1;
        foreach (BaseClass @base in Bases)
        {
            int distance = @base.Type.GetDistanceTo(other);
            if (distance >= 0 && (best < 0 || distance + 1 < best))
                best = distance + 1;
        }

        return best;
    }

    /// <summary>Finds the base on the way to a base class, which is that class itself if it is a direct one</summary>
    internal BaseClass? FindNextBase(ClassSymbol other)
        => Bases.Where(@base => @base.Type.GetDistanceTo(other) >= 0).MinBy(@base => @base.Type.GetDistanceTo(other));

    internal bool IsDerivedFrom(ClassSymbol other) => !ReferenceEquals(this, other) && GetDistanceTo(other) > 0;

    /// <summary>Counts the subobjects of a base class type</summary>
    internal int CountSubobjects(ClassSymbol other)
    {
        // A base that is not virtual belongs to one derived class, so only the virtual ones have to be counted apart
        return Count(this) + VirtualBases.Sum(Count);

        int Count(ClassSymbol @class)
            => ReferenceEquals(@class, other) ? 1 : @class.Bases.Sum(@base => @base.IsVirtual ? 0 : Count(@base.Type));
    }
}

///<summary>Represents an enumeration</summary>
public sealed class EnumSymbol : TypeSymbol
{
    private bool _isComplete;

    internal EnumSymbol(string name, bool isScoped, Symbol containingSymbol, Scope parentScope)
        : base(name)
    {
        IsScoped = isScoped;
        ContainingSymbol = containingSymbol;
        Scope = new Scope(ScopeKind.Enum, parentScope, this);
    }

    public override TypeKind TypeKind => TypeKind.Enum;
    public bool IsScoped { get; }
    public bool HasFixedUnderlyingType { get; internal set; }
    public TypeSymbol UnderlyingType { get; internal set; } = TypeCatalog.Int.Type;

    /// <summary>Gets what integral promotion makes of an enumeration without a fixed underlying type</summary>
    internal TypeSymbol PromotedType { get; set; } = TypeCatalog.Int.Type;
    public Scope Scope { get; }
    public ImmutableArray<EnumConstantSymbol> Constants { get; internal set; } = [];
    public override bool IsComplete => _isComplete || HasFixedUnderlyingType;
    internal bool IsDefined => _isComplete;

    internal void Complete(ImmutableArray<EnumConstantSymbol> constants)
    {
        Constants = constants;
        _isComplete = true;
    }
}

public enum ScopeKind : byte
{
    Namespace,
    Class,
    Enum,
    Parameters,
    Block,

    // Holds the arguments a template is bound with
    Template,
}

///<summary>Holds the names declared so far in one region of a program</summary>
public sealed class Scope(ScopeKind kind, Scope? parent, Symbol? owner = null)
{
    // Most names have one meaning, and only the others pay for a list
    private readonly Dictionary<string, object> _members = new(StringComparer.Ordinal);
    private List<NamespaceSymbol>? _usingDirectives;

    public ScopeKind Kind { get; } = kind;
    public Scope? Parent { get; internal set; } = parent;
    public Symbol? Owner { get; } = owner;

    /// <summary>Gets whether the names belong to the head of a statement or handler, whose block cannot declare them again</summary>
    internal bool IsHead { get; init; }

    /// <summary>Gets what the unnamed parameters stand for that 'auto' introduces</summary>
    internal Dictionary<SyntaxNode, Symbol>? Placeholders { get; set; }

    internal IReadOnlyList<NamespaceSymbol> UsingDirectives => _usingDirectives ?? (IReadOnlyList<NamespaceSymbol>)[];

    public IEnumerable<Symbol> Symbols
        => _members.Values.SelectMany(static member => member as IEnumerable<Symbol> ?? [(Symbol)member]);

    /// <summary>Gets every meaning the scope itself gives a name</summary>
    public ImmutableArray<Symbol> LookupLocal(string name)
    {
        if (!_members.TryGetValue(name, out object? member))
            return [];

        return member is List<Symbol> list ? [.. list] : [(Symbol)member];
    }

    internal void Declare(Symbol symbol) => Declare(symbol.Name, symbol);

    internal void Declare(string name, Symbol symbol)
    {
        if (!_members.TryGetValue(name, out object? member))
            _members.Add(name, symbol);
        else if (member is List<Symbol> list)
            list.Add(symbol);
        else
            _members[name] = new List<Symbol> { (Symbol)member, symbol };
    }

    internal void Clear() => _members.Clear();

    internal void AddUsingDirective(NamespaceSymbol @namespace)
    {
        _usingDirectives ??= [];
        if (!_usingDirectives.Contains(@namespace))
            _usingDirectives.Add(@namespace);
    }

    /// <summary>Gets the scope a declaration written here belongs to</summary>
    internal Scope Declaring
    {
        get
        {
            Scope scope = this;
            while (scope.Kind == ScopeKind.Template)
                scope = scope.Parent!;
            return scope;
        }
    }

    /// <summary>Gets the innermost namespace around this scope</summary>
    internal NamespaceSymbol Namespace
    {
        get
        {
            Scope scope = this;
            while (scope.Kind != ScopeKind.Namespace)
                scope = scope.Parent!;
            return (NamespaceSymbol)scope.Owner!;
        }
    }
}
