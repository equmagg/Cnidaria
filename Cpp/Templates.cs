using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace Cnidaria.Cpp;

///<summary>Identifies what a template parameter stands for</summary>
public enum TemplateParameterKind : byte
{
    Type,
    Value,
    Template,
}

///<summary>Represents one parameter of a template</summary>
public sealed class TemplateParameterSymbol(string name, TemplateParameterKind parameterKind, int ordinal, bool isPack) : Symbol(name)
{
    public override SymbolKind Kind => SymbolKind.TemplateParameter;
    public TemplateParameterKind ParameterKind { get; } = parameterKind;
    public int Ordinal { get; } = ordinal;
    public bool IsPack { get; } = isPack;

    /// <summary>Gets the declaration of a value, which has the type of the parameter</summary>
    internal ParameterSyntax? ValueSyntax { get; init; }

    /// <summary>Gets the 'auto' that introduces the parameter without naming it</summary>
    internal SpecifierSyntax? Placeholder { get; init; }

    /// <summary>Gets the default argument, which can come from an earlier declaration</summary>
    internal ExpressionSyntax? Default { get; set; }

    /// <summary>Gets the concept that has to hold for the argument</summary>
    internal NameSyntax? Constraint { get; init; }
}

///<summary>Identifies what a template argument is</summary>
public enum TemplateArgumentKind : byte
{
    Type,
    Value,

    // A function or variable whose address is the argument
    Address,
    Template,
    Pack,

    // The type of the parameter is still to choose from several functions
    Overloads,

    // The rest only occurs in patterns that arguments are deduced from
    Parameter,
    Expansion,
    Unknown,
}

///<summary>Represents one argument of a template, where a pack holds all arguments of its parameter</summary>
public sealed class TemplateArgument : IEquatable<TemplateArgument>
{
    private TemplateArgument(TemplateArgumentKind kind, QualifiedType type, ConstantValue? value = null, Symbol? symbol = null, ImmutableArray<TemplateArgument> elements = default)
    {
        Kind = kind;
        Type = type;
        Value = value;
        Symbol = symbol;
        Elements = elements.IsDefault ? [] : elements;
    }

    public TemplateArgumentKind Kind { get; }

    /// <summary>Gets the type that is the argument or that a value has</summary>
    public QualifiedType Type { get; }
    public ConstantValue? Value { get; }
    public Symbol? Symbol { get; }
    public ImmutableArray<TemplateArgument> Elements { get; }

    /// <summary>Gets the functions to choose from</summary>
    internal BoundOverloadGroup? Group { get; private init; }

    internal static TemplateArgument Unknown { get; } = new(TemplateArgumentKind.Unknown, TypeCatalog.Error);

    internal static TemplateArgument FromType(QualifiedType type) => new(TemplateArgumentKind.Type, type);

    internal static TemplateArgument FromValue(QualifiedType type, ConstantValue value) => new(TemplateArgumentKind.Value, type.Unqualified, value);

    internal static TemplateArgument FromAddress(TypedSymbol symbol, QualifiedType type) => new(TemplateArgumentKind.Address, type, symbol: symbol);

    internal static TemplateArgument FromGroup(BoundOverloadGroup group) => new(TemplateArgumentKind.Overloads, default) { Group = group };

    internal static TemplateArgument FromTemplate(Symbol template) => new(TemplateArgumentKind.Template, default, symbol: template);

    internal static TemplateArgument FromPack(ImmutableArray<TemplateArgument> elements) => new(TemplateArgumentKind.Pack, default, elements: elements);

    internal static TemplateArgument FromParameter(TemplateParameterTypeSymbol parameter) => new(TemplateArgumentKind.Parameter, new QualifiedType(parameter));

    internal static TemplateArgument Expand(TemplateArgument pattern) => new(TemplateArgumentKind.Expansion, default, elements: [pattern]);

    /// <summary>Tests for a member whose address is a pointer to a member</summary>
    internal static bool IsNonstaticMember(Symbol symbol) => symbol is FieldSymbol || (symbol is FunctionSymbol function && function.HasThis);

    /// <summary>Tells that the argument depends on the parameters of a template around it</summary>
    internal bool IsDependent => Kind switch
    {
        TemplateArgumentKind.Type => Type.Type.IsDependent,
        TemplateArgumentKind.Pack => Elements.Any(static element => element.IsDependent),
        TemplateArgumentKind.Value or TemplateArgumentKind.Address or TemplateArgumentKind.Template or TemplateArgumentKind.Overloads => false,
        _ => true,
    };

    public bool Equals([NotNullWhen(true)] TemplateArgument? other)
        => ReferenceEquals(this, other)
            || (other is not null
                && Kind == other.Kind
                && Kind != TemplateArgumentKind.Unknown
                && Type == other.Type
                && Value == other.Value
                && ReferenceEquals(Symbol, other.Symbol)
                && ReferenceEquals(Group, other.Group)
                && Elements.AsSpan().SequenceEqual(other.Elements.AsSpan()));

    public override bool Equals(object? obj) => Equals(obj as TemplateArgument);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Kind);
        hash.Add(Type);
        hash.Add(Value);
        hash.Add(Symbol);
        foreach (TemplateArgument element in Elements)
            hash.Add(element);
        return hash.ToHashCode();
    }

    public override string ToString() => Kind switch
    {
        TemplateArgumentKind.Type or TemplateArgumentKind.Parameter => Type.ToString(),
        TemplateArgumentKind.Value when Type.Type.IsBool => Value!.Value.IsZero ? "false" : "true",
        TemplateArgumentKind.Value when Type.Type.IsNullPointer => "nullptr",
        TemplateArgumentKind.Value => Value.ToString()!,
        TemplateArgumentKind.Address => $"&{Symbol!.QualifiedName}",
        TemplateArgumentKind.Template => Symbol!.QualifiedName,
        TemplateArgumentKind.Pack => string.Join(", ", Elements),
        TemplateArgumentKind.Overloads => Group!.Name,
        TemplateArgumentKind.Expansion => $"{Elements[0]}...",
        _ => "?",
    };

    internal static string Format(ImmutableArray<TemplateArgument> arguments)
        => $"<{string.Join(", ", arguments.Where(static argument => argument.Kind != TemplateArgumentKind.Pack || !argument.Elements.IsEmpty))}>";
}

///<summary>Compares lists of template arguments by their elements</summary>
internal sealed class TemplateArgumentsComparer : IEqualityComparer<ImmutableArray<TemplateArgument>>
{
    public static TemplateArgumentsComparer Instance { get; } = new();

    public bool Equals(ImmutableArray<TemplateArgument> left, ImmutableArray<TemplateArgument> right) => left.AsSpan().SequenceEqual(right.AsSpan());

    public int GetHashCode(ImmutableArray<TemplateArgument> arguments)
    {
        var hash = new HashCode();
        foreach (TemplateArgument argument in arguments)
            hash.Add(argument);
        return hash.ToHashCode();
    }
}

///<summary>Holds a declaration that is bound anew for every set of arguments</summary>
/// <param name="Parameters">The parameters, with those that 'auto' stands for at the end</param>
/// <param name="Syntax">The template with its parameters and constraint, null for a function that is a template through 'auto' only</param>
/// <param name="Declaration">The declaration behind the parameters</param>
/// <param name="Scope">The scope around the template</param>
internal sealed record TemplateDefinition(
    ImmutableArray<TemplateParameterSymbol> Parameters,
    TemplateDeclarationSyntax? Syntax,
    DeclarationSyntax Declaration,
    Scope Scope);

///<summary>Base class for templates of everything but functions, and for concepts</summary>
public abstract class TemplateSymbol : Symbol
{
    private protected TemplateSymbol(string name, TemplateDefinition definition)
        : base(name)
    {
        Definition = definition;
    }

    public ImmutableArray<TemplateParameterSymbol> Parameters => Definition.Parameters;
    internal TemplateDefinition Definition { get; set; }
}

///<summary>Describes a partial specialization with the arguments it is for</summary>
internal sealed record PartialSpecialization(TemplateDefinition Definition, ImmutableArray<TemplateArgument> Arguments)
{
    /// <summary>Gets the definitions of members outside of the class</summary>
    public List<TemplateDefinition> Members { get; } = [];
}

///<summary>Represents a class template with its specializations</summary>
public sealed class ClassTemplateSymbol : TemplateSymbol
{
    internal ClassTemplateSymbol(string name, ClassKind classKind, TemplateDefinition definition)
        : base(name, definition)
    {
        ClassKind = classKind;
        Placeholder = new DeducedClassTypeSymbol(this);
    }

    public override SymbolKind Kind => SymbolKind.ClassTemplate;
    public ClassKind ClassKind { get; }

    /// <summary>Gets the class bound for each set of arguments so far</summary>
    public IEnumerable<ClassSymbol> Specializations => Classes.Values;

    /// <summary>Gets the type a name without arguments stands for until an initializer gives them</summary>
    internal DeducedClassTypeSymbol Placeholder { get; }
    internal Dictionary<ImmutableArray<TemplateArgument>, ClassSymbol> Classes { get; } = new(TemplateArgumentsComparer.Instance);
    internal List<PartialSpecialization> PartialSpecializations { get; } = [];

    /// <summary>Gets the definitions of members outside of the class</summary>
    internal List<TemplateDefinition> Members { get; } = [];
    internal List<FunctionSymbol> DeductionGuides { get; } = [];
    internal ImmutableArray<FunctionSymbol> ImplicitGuides { get; set; }
}

///<summary>Represents a template of another name for a type</summary>
public sealed class AliasTemplateSymbol : TemplateSymbol
{
    internal AliasTemplateSymbol(string name, TemplateDefinition definition)
        : base(name, definition)
    {
    }

    public override SymbolKind Kind => SymbolKind.AliasTemplate;
    internal Dictionary<ImmutableArray<TemplateArgument>, QualifiedType> Types { get; } = new(TemplateArgumentsComparer.Instance);
}

///<summary>Represents a variable template</summary>
public sealed class VariableTemplateSymbol : TemplateSymbol
{
    internal VariableTemplateSymbol(string name, TemplateDefinition definition)
        : base(name, definition)
    {
    }

    public override SymbolKind Kind => SymbolKind.VariableTemplate;
    internal Dictionary<ImmutableArray<TemplateArgument>, Symbol> Variables { get; } = new(TemplateArgumentsComparer.Instance);
    internal List<PartialSpecialization> PartialSpecializations { get; } = [];
}

///<summary>Represents a named constraint</summary>
public sealed class ConceptSymbol : TemplateSymbol
{
    internal ConceptSymbol(string name, TemplateDefinition definition)
        : base(name, definition)
    {
    }

    public override SymbolKind Kind => SymbolKind.Concept;
    internal Dictionary<ImmutableArray<TemplateArgument>, bool> Results { get; } = new(TemplateArgumentsComparer.Instance);
}

///<summary>Holds what makes a function a template. The types of the function itself are the patterns arguments are deduced from</summary>
internal sealed class FunctionTemplate(TemplateDefinition definition)
{
    /// <summary>Gets the first declaration, which gives the signature and default arguments</summary>
    public TemplateDefinition Definition { get; } = definition;

    /// <summary>Gets the declaration with the body</summary>
    public TemplateDefinition? Body { get; set; } = definition.Declaration is FunctionDefinitionSyntax ? definition : null;

    /// <summary>Tells that the function only gives the arguments of a class template</summary>
    public bool IsGuide { get; init; }

    /// <summary>Gets the functions declared so far, with null for arguments that do not fit</summary>
    public Dictionary<ImmutableArray<TemplateArgument>, FunctionSymbol?> Functions { get; } = new(TemplateArgumentsComparer.Instance);
}

///<summary>Stands for a value parameter of a template in what is bound for its arguments</summary>
public sealed class TemplateValueSymbol(string name, QualifiedType type, ConstantValue? value, TypedSymbol? target = null) : TypedSymbol(name, type)
{
    public override SymbolKind Kind => SymbolKind.TemplateValue;

    /// <summary>Gets the value, null in a pattern or for an address</summary>
    public ConstantValue? Value { get; } = value;

    /// <summary>Gets the function or variable whose address is the value</summary>
    public TypedSymbol? Target { get; } = target;
}

///<summary>Holds what the elements of a pack mean, for as long as one name stands for all of them</summary>
public sealed class ParameterPackSymbol(string name, ImmutableArray<Symbol> elements) : Symbol(name)
{
    public override SymbolKind Kind => SymbolKind.ParameterPack;
    public ImmutableArray<Symbol> Elements { get; } = elements;
}

// Types that occur in patterns only

///<summary>Stands for a template parameter in the types arguments are deduced from</summary>
///<remarks>Parameters of different templates with the same position share the type, which makes their patterns comparable</remarks>
public sealed class TemplateParameterTypeSymbol : TypeSymbol
{
    internal TemplateParameterTypeSymbol(string name, int ordinal, bool isPack)
        : base(name)
    {
        Ordinal = ordinal;
        IsPack = isPack;
    }

    public override TypeKind TypeKind => TypeKind.Dependent;
    public int Ordinal { get; }
    public bool IsPack { get; }
    public override bool IsDependent => true;
    public override bool IsComplete => false;
}

///<summary>Represents a class template with arguments that are not known yet</summary>
public sealed class DependentClassTypeSymbol : TypeSymbol
{
    internal DependentClassTypeSymbol(Symbol template, ImmutableArray<TemplateArgument> arguments)
        : base(template.Name)
    {
        Template = template;
        Arguments = arguments;
    }

    public override TypeKind TypeKind => TypeKind.Dependent;

    /// <summary>Gets the class template or the template parameter that stands for one</summary>
    public Symbol Template { get; }
    public ImmutableArray<TemplateArgument> Arguments { get; }
    public override bool IsDependent => true;
    public override bool IsComplete => false;
    public override string ToString() => Template.QualifiedName + TemplateArgument.Format(Arguments);
}

///<summary>Represents an array whose bound is a template parameter, or null when it is not deduced</summary>
public sealed class DependentArrayTypeSymbol : TypeSymbol
{
    internal DependentArrayTypeSymbol(QualifiedType elementType, TemplateParameterTypeSymbol? length)
        : base(string.Empty)
    {
        ElementType = elementType;
        Length = length;
    }

    public override TypeKind TypeKind => TypeKind.Dependent;
    public QualifiedType ElementType { get; }
    public TemplateParameterTypeSymbol? Length { get; }
    public override bool IsDependent => true;
    public override bool IsComplete => false;
    public override string ToString() => $"{ElementType}[{Length?.Name}]";
}

///<summary>Represents a type that is repeated for every element of a pack</summary>
public sealed class PackExpansionTypeSymbol : TypeSymbol
{
    internal PackExpansionTypeSymbol(QualifiedType pattern)
        : base(string.Empty)
    {
        Pattern = pattern;
    }

    public override TypeKind TypeKind => TypeKind.Dependent;
    public QualifiedType Pattern { get; }
    public override bool IsDependent => true;
    public override bool IsComplete => false;
    public override string ToString() => $"{Pattern}...";
}

///<summary>Represents a type nothing can be deduced from, such as a member of one that is not known</summary>
public sealed class DependentTypeSymbol : TypeSymbol
{
    internal DependentTypeSymbol(string name, TypeSymbol? qualifier)
        : base(name)
    {
        Qualifier = qualifier;
    }

    public override TypeKind TypeKind => TypeKind.Dependent;
    public TypeSymbol? Qualifier { get; }
    public override bool IsDependent => true;
    public override bool IsComplete => false;
    public override string ToString() => Qualifier is null ? Name : $"{Qualifier}::{Name}";
}

///<summary>Stands for a class template without arguments until an initializer gives them</summary>
public sealed class DeducedClassTypeSymbol : TypeSymbol
{
    internal DeducedClassTypeSymbol(ClassTemplateSymbol template)
        : base(template.Name)
    {
        Template = template;
    }

    public override TypeKind TypeKind => TypeKind.Placeholder;
    public ClassTemplateSymbol Template { get; }
    public override bool IsComplete => false;
    public override string ToString() => Template.QualifiedName;
}
