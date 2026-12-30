using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Holds what the package and the import declarations of one file bring into scope</summary>
internal sealed class FileScope(Compilation compilation, SyntaxTree syntaxTree, SourceNamespaceSymbol package)
{
    public Compilation Compilation { get; } = compilation;
    public SyntaxTree SyntaxTree { get; } = syntaxTree;
    public SourceNamespaceSymbol Package { get; } = package;
    ///<summary>The file holds the declaration of a type from another module, which has only full names and no code</summary>
    public bool IsImported { get; init; }

    ///<summary>The members of the package, including the ones from references</summary>
    public NamespaceSymbol? AllOfPackage { get; set; }
    public Dictionary<string, NamedTypeSymbol> ImportedTypes { get; } = new(StringComparer.Ordinal);
    ///<summary>The packages and types whose member types are imported on demand, java.lang included</summary>
    public List<Symbol> OnDemandImports { get; } = [];
    public List<(string Name, NamedTypeSymbol Type)> StaticImports { get; } = [];
    public List<NamedTypeSymbol> OnDemandStaticImports { get; } = [];
}

///<summary>Resolves names of types and decides about access in the scope of one type</summary>
internal class Binder
{
    private readonly ImmutableArray<TypeParameterSymbol> _typeParameters;
    private readonly bool _isStaticScope;

    protected Binder(Binder scope, ImmutableArray<TypeParameterSymbol> typeParameters, bool isStatic, List<SemanticDiagnostic> diagnostics, BindingRecorder? recorder)
        : this(scope.File, scope.ContainingType, typeParameters, isStatic, diagnostics, recorder)
    {
    }

    ///<summary>Creates the scope of the header of a type, whose own members it cannot use</summary>
    public static Binder CreateHeaderScope(FileScope file, SourceTypeSymbol type, List<SemanticDiagnostic> diagnostics, BindingRecorder? recorder)
        => new(file, type.ContainingSymbol as SourceTypeSymbol, type.TypeParameters, isStatic: true, diagnostics, recorder) { HeaderType = type };

    ///<param name="containingType">Absent for the header of a top level type</param>
    ///<param name="typeParameters">The type parameters of a method, or of the type whose header is bound</param>
    ///<param name="isStatic">The type parameters of the containing type cannot be used</param>
    public Binder(
        FileScope file, SourceTypeSymbol? containingType, ImmutableArray<TypeParameterSymbol> typeParameters, bool isStatic, List<SemanticDiagnostic> diagnostics, BindingRecorder? recorder)
    {
        File = file;
        ContainingType = containingType;
        _typeParameters = typeParameters;
        _isStaticScope = isStatic;
        Diagnostics = diagnostics;
        Recorder = recorder;
    }

    ///<summary>Creates the scope of the declaration of one member</summary>
    public Binder CreateMemberScope(ImmutableArray<TypeParameterSymbol> typeParameters, bool isStatic)
        => new(this, typeParameters, isStatic, Diagnostics, Recorder);

    public FileScope File { get; }
    public SourceTypeSymbol? ContainingType { get; }
    ///<summary>The type whose header is bound</summary>
    private SourceTypeSymbol? HeaderType { get; init; }
    ///<summary>The type parameters that code in this scope can use, including those of the containing type</summary>
    protected ImmutableArray<TypeParameterSymbol> AllTypeParameters
        => _isStaticScope || ContainingType is null ? _typeParameters : ContainingType.TypeParameters.AddRange(_typeParameters);
    protected List<SemanticDiagnostic> Diagnostics { get; set; }
    protected BindingRecorder? Recorder { get; set; }
    protected Compilation Compilation => File.Compilation;
    protected KnownTypes KnownTypes => File.Compilation.KnownTypes;
    protected MemberLookup MemberLookup => File.Compilation.MemberLookup;
    protected Conversions Conversions => File.Compilation.Conversions;
    protected TypeRelations Relations => File.Compilation.Relations;

    // Diagnostics

    public void Report(string id, string message, TextSpan position) => Diagnostics.Add(new SemanticDiagnostic(id, message, File.SyntaxTree, position));

    public void ReportUnsupported(string feature, TextSpan position) => Report("CNJ_UNSUPPORTED", $"{feature} are not supported yet.", position);

    // Types

    ///<summary>Binds a type, an error is reported once and leads to an error type</summary>
    ///<param name="allowsDiamond">An empty type argument list is allowed and leads to the raw type</param>
    public TypeSymbol BindType(TypeSyntax syntax, bool allowsDiamond = false)
    {
        TypeSymbol type = BindTypeCore(syntax, allowsDiamond);
        if (Recorder is not null)
            Recorder.Types[syntax] = type;

        return type;
    }

    private TypeSymbol BindTypeCore(TypeSyntax syntax, bool allowsDiamond)
    {
        switch (syntax)
        {
            case PredefinedTypeSyntax predefined:
                return KnownTypes.GetPrimitiveType(predefined.Keyword.Kind, isUnsigned: predefined.UnsignedKeyword.Kind != SyntaxKind.None);
            case AnnotatedTypeSyntax annotated:
                BindAnnotations(annotated.Annotations);
                return BindType(annotated.Type, allowsDiamond);
            case ArrayTypeSyntax array:
                return CreateArrayType(BindType(array.ElementType), array.RankSpecifiers.Count);
            case NameSyntax name:
                return BindTypeName(name, allowsDiamond);
            case IntersectionTypeSyntax intersection:
                return BindIntersectionType(intersection);
            default:
                Report("CNJ_TYPE001", "A type is expected here.", syntax.Span);
                return BoundBadExpression.ErrorType;
        }
    }

    public TypeSymbol CreateArrayType(TypeSymbol elementType, int rank)
    {
        if (TypeFacts.IsError(elementType))
            return elementType;

        for (int i = 0; i < rank; i++)
            elementType = Compilation.TypeManager.GetArrayType(elementType, rank: 1);

        return elementType;
    }

    private TypeSymbol BindIntersectionType(IntersectionTypeSyntax syntax)
    {
        List<TypeSymbol> types = [];
        foreach (TypeSyntax part in syntax.Types)
        {
            TypeSymbol type = BindType(part);
            if (TypeFacts.IsError(type))
                return type;
            if (types.Count == 0 ? !TypeFacts.IsReference(type) || type is ArrayTypeSymbol or TypeParameterSymbol : !TypeFacts.IsInterface(type))
            {
                Report("CNJ_GENERIC001", $"'{TypeFacts.Display(type)}' cannot be combined with other types here, only the first one can be a class.", part.Span);
                return BoundBadExpression.ErrorType;
            }

            types.Add(type);
        }

        return Relations.CreateIntersection([.. types]);
    }

    private TypeSymbol BindTypeName(NameSyntax syntax, bool allowsDiamond)
    {
        switch (BindNamespaceOrType(syntax, allowsDiamond))
        {
            case TypeSymbol type:
                return type;
            case NamespaceSymbol package:
                Report("CNJ_NAME001", $"Cannot find class '{TypeFacts.GetFullName(package)}'.", syntax.Span);
                return BoundBadExpression.ErrorType;
            default:
                return BoundBadExpression.ErrorType;
        }
    }

    ///<summary>Binds a name that can only refer to a package or a type</summary>
    ///<returns>Null after an error was reported</returns>
    protected Symbol? BindNamespaceOrType(NameSyntax syntax, bool allowsDiamond = false)
    {
        SimpleNameSyntax simple = syntax is QualifiedNameSyntax qualifiedName ? qualifiedName.Right : (SimpleNameSyntax)syntax;
        TypeArgumentListSyntax? typeArguments = (simple as GenericNameSyntax)?.TypeArgumentList;
        int arity = GetArity(typeArguments);
        string name = simple.Identifier.ValueText ?? "";
        Symbol? symbol;
        Symbol? left = null;
        if (syntax is QualifiedNameSyntax qualified)
        {
            left = File.IsImported && qualified.Left is IdentifierNameSyntax first && Compilation.FindNamespace(Compilation.GlobalNamespace, first.Identifier.ValueText ?? "") is NamespaceSymbol package
                ? package
                : BindNamespaceOrType(qualified.Left);
            // The parser has already reported a missing name
            if (left is null || name.Length == 0)
                return null;

            BindAnnotations(qualified.Annotations);
            symbol = BindMemberOfNamespaceOrType(left, name, simple.Span, arity);
            if (symbol is TypeSymbol && !(symbol is SourceTypeSymbol member && member.IsInner) && HasTypeArguments(qualified.Left))
            {
                Report("CNJ_GENERIC002", $"The nested class '{name}' is static, so '{left.Name}' cannot have type arguments here.", qualified.Left.Span);
                return null;
            }
        }
        else
        {
            if (name.Length == 0)
                return null;

            symbol = LookupType(name, simple.Span, arity) ?? (typeArguments is null ? (Symbol?)Compilation.FindNamespace(Compilation.GlobalNamespace, name) : null);
            if (symbol is null)
                Report("CNJ_NAME001", $"Cannot find class '{name}'.", syntax.Span);
        }

        return BindTypeArguments(simple, symbol, left as TypeSymbol, allowsDiamond);
    }

    ///<summary>Binds the name of a member type of the type that an expression in front of it has</summary>
    protected TypeSymbol BindMemberType(TypeSyntax syntax, TypeSymbol outer, bool allowsDiamond)
    {
        if (syntax is not SimpleNameSyntax simple)
        {
            Report("CNJ_TYPE001", "The simple name of an inner class is expected here.", syntax.Span);
            return BoundBadExpression.ErrorType;
        }

        Symbol? symbol = BindMemberOfNamespaceOrType(outer, simple.Identifier.ValueText ?? "", simple.Span, GetArity((simple as GenericNameSyntax)?.TypeArgumentList));
        TypeSymbol type = BindTypeArguments(simple, symbol, outer, allowsDiamond) as TypeSymbol ?? BoundBadExpression.ErrorType;
        if (Recorder is not null)
            Recorder.Types[syntax] = type;

        return type;
    }

    private static int GetArity(TypeArgumentListSyntax? syntax) => syntax is null ? 0 : syntax.Arguments.Count == 0 ? AnyArity : syntax.Arguments.Count;

    ///<param name="outer">The type in front of the name, absent for a simple name</param>
    private Symbol? BindTypeArguments(SimpleNameSyntax syntax, Symbol? symbol, TypeSymbol? outer, bool allowsDiamond)
    {
        TypeArgumentListSyntax? typeArguments = (syntax as GenericNameSyntax)?.TypeArgumentList;
        if (typeArguments is null)
        {
            if (symbol is SourceTypeSymbol inner && inner.OwnArity == 0)
                return AddOuterTypeArguments(inner, outer);

            return symbol is TypeSymbol error && TypeFacts.IsError(error) ? null : symbol;
        }

        ImmutableArray<TypeSymbol> arguments = BindTypeArguments(typeArguments);
        if (symbol is not TypeSymbol type || TypeFacts.IsError(type) || arguments.Any(TypeFacts.IsError))
            return null;
        if (type is not NamedTypeSymbol definition || GetOwnArity(definition) == 0 || !TypeRelations.IsRaw(type))
        {
            Report("CNJ_GENERIC003", $"'{TypeFacts.Display(type)}' has no type parameters.", typeArguments.Span);
            return null;
        }

        if (!arguments.IsEmpty)
            return ConstructType(definition, outer, arguments, typeArguments);
        if (allowsDiamond)
            return definition;

        Report("CNJ_GENERIC004", "Type arguments can only be left out in the creation of an object.", typeArguments.Span);
        return null;
    }

    private static bool HasTypeArguments(NameSyntax syntax)
        => syntax is GenericNameSyntax || syntax is QualifiedNameSyntax qualified && (HasTypeArguments(qualified.Right) || HasTypeArguments(qualified.Left));

    ///<summary>Rewrites a type that belongs to an enclosing class in terms of the type parameters that the current one has copied</summary>
    protected TypeSymbol EnterInnerTypes(TypeSymbol type, SourceTypeSymbol enclosing)
    {
        return Enter(HeaderType ?? ContainingType!);

        TypeSymbol Enter(SourceTypeSymbol current)
            => current == enclosing ? type : Relations.Substitute(Enter((SourceTypeSymbol)current.ContainingSymbol!), current.OuterTypeMap);
    }

    ///<summary>Adds the type arguments that an inner class takes from the code around it</summary>
    ///<param name="outer">The type in front of the name, absent for a simple name</param>
    ///<returns>The raw type when they are unknown</returns>
    protected NamedTypeSymbol AddOuterTypeArguments(SourceTypeSymbol type, TypeSymbol? outer)
    {
        if (type.OuterTypeParameters.IsEmpty)
            return type;

        ImmutableArray<TypeSymbol> arguments = GetOuterTypeArguments(type, outer);
        return arguments.IsDefault ? type : Relations.Construct(type, arguments);
    }

    ///<returns>Default when the outer type is raw or the code is static</returns>
    protected ImmutableArray<TypeSymbol> GetOuterTypeArguments(SourceTypeSymbol type, TypeSymbol? outer)
    {
        if (type.OuterTypeParameters.IsEmpty)
            return [];

        var container = (SourceTypeSymbol)type.ContainingSymbol!;
        if (outer is not null)
            return (Relations.AsSuper(outer, container) as SubstitutedNamedTypeSymbol)?.TypeArguments ?? default;

        bool isStatic = HeaderType is null ? _isStaticScope && type.EnclosingScope is null : IsLeft(HeaderType);
        for (SourceTypeSymbol? current = ContainingType; current is not null && !isStatic; current = current.ContainingSymbol as SourceTypeSymbol)
        {
            if (type.EnclosingScope is not null && current == container)
                return [.. type.OuterTypeParameters.Select(p => EnterInnerTypes(p, current))];
            if (type.EnclosingScope is null && Relations.AsSuper(Relations.GetThisType(current), container) is NamedTypeSymbol super)
                return super is SubstitutedNamedTypeSymbol substituted ? [.. substituted.TypeArguments.Select(a => EnterInnerTypes(a, current))] : default;

            isStatic = IsLeft(current);
        }

        return default;

        // Whether the type parameters around the class are out of reach
        bool IsLeft(SourceTypeSymbol current) => type.EnclosingScope is null ? !current.HasOuterInstance : !current.IsInner;
    }

    // Selects a generic type with any number of type parameters
    private const int AnyArity = -1;

    protected Symbol? BindMemberOfNamespaceOrType(Symbol left, string name, TextSpan position, int arity = 0)
    {
        if (left is NamespaceSymbol package)
        {
            if (FindTypeInNamespace(package, name) is NamedTypeSymbol type)
                return CheckType(type, position, arity);
            if (Compilation.FindNamespace(package, name) is NamespaceSymbol child)
                return child;
        }
        else if (FindMemberType((TypeSymbol)left, name) is NamedTypeSymbol member)
            return CheckType(member, position, arity);

        string owner = left is NamespaceSymbol @namespace ? $"package '{TypeFacts.GetFullName(@namespace)}'" : $"class '{TypeFacts.Display((TypeSymbol)left)}'";
        Report("CNJ_NAME001", $"Cannot find class '{name}' in {owner}.", position);
        return null;
    }

    ///<summary>Finds a type by its simple name and reports why it cannot be used</summary>
    ///<returns>Null when the name is not in scope, an error type after an error was reported</returns>
    protected TypeSymbol? LookupType(string name, TextSpan position, int arity = 0)
    {
        if (FindLocalType(name) is SourceTypeSymbol declared)
            return CheckType(declared, position, arity) ?? BoundBadExpression.ErrorType;
        // The copies of outer type parameters come first
        if (_typeParameters.LastOrDefault(p => p.Name == name) is TypeParameterSymbol parameter)
            return parameter;
        if (HeaderType?.EnclosingScope?.FindType(name) is SourceTypeSymbol besideHeader)
            return CheckType(besideHeader, position, arity) ?? BoundBadExpression.ErrorType;

        bool isStatic = _isStaticScope;
        for (SourceTypeSymbol? type = ContainingType; type is not null; type = type.ContainingSymbol as SourceTypeSymbol)
        {
            if (FindMemberType(type, name) is NamedTypeSymbol member)
                return CheckType(member, position, arity) ?? BoundBadExpression.ErrorType;
            if (type.TypeParameters.LastOrDefault(p => p.Name == name) is TypeParameterSymbol typeParameter)
            {
                if (!isStatic)
                    return typeParameter;

                Report("CNJ_GENERIC005", $"The type parameter '{name}' of '{type.Name}' cannot be used in a static context.", position);
                return BoundBadExpression.ErrorType;
            }

            if (type.Name == name)
                return CheckType(type, position, arity) ?? BoundBadExpression.ErrorType;
            if (type.EnclosingScope?.FindType(name) is SourceTypeSymbol local)
                return CheckType(local, position, arity) ?? BoundBadExpression.ErrorType;

            isStatic |= !type.HasOuterInstance;
        }

        if (File.ImportedTypes.TryGetValue(name, out NamedTypeSymbol? imported))
            return CheckType(imported, position, arity) ?? BoundBadExpression.ErrorType;
        if (File.AllOfPackage is NamespaceSymbol package && FindTypeInNamespace(package, name) is NamedTypeSymbol inPackage)
            return CheckType(inPackage, position, arity) ?? BoundBadExpression.ErrorType;

        NamedTypeSymbol? found = null;
        foreach (Symbol import in File.OnDemandImports)
        {
            NamedTypeSymbol? candidate = import is NamespaceSymbol @namespace ? FindTypeInNamespace(@namespace, name) : FindMemberType((NamedTypeSymbol)import, name);
            if (candidate is null)
                continue;

            candidate = SelectArity(candidate, arity);
            if (candidate == found || !IsAccessible(candidate, receiverType: null) || found is not null && HasArity(found, arity) && !HasArity(candidate, arity))
                continue;
            if (found is not null && HasArity(found, arity) == HasArity(candidate, arity))
            {
                Report("CNJ_NAME002", $"The reference to '{name}' is ambiguous, '{GetQualifiedName(found)}' and '{GetQualifiedName(candidate)}' match.", position);
                return BoundBadExpression.ErrorType;
            }

            found = candidate;
        }

        return found is null ? null : CheckType(found, position, arity) ?? BoundBadExpression.ErrorType;
    }

    ///<summary>Finds a local class that the statements around the current one declare</summary>
    protected virtual SourceTypeSymbol? FindLocalType(string name) => null;

    // The type parameters that an inner class copies do not count
    private static int GetOwnArity(NamedTypeSymbol type) => type is SourceTypeSymbol source ? source.OwnArity : type.Arity;

    // C# can declare types that only differ in the number of type parameters

    private static bool HasArity(NamedTypeSymbol type, int arity) => arity == AnyArity ? GetOwnArity(type) != 0 : GetOwnArity(type) == arity;

    private static NamedTypeSymbol SelectArity(NamedTypeSymbol type, int arity)
    {
        if (HasArity(type, arity))
            return type;

        ImmutableArray<NamedTypeSymbol> siblings = type.ContainingSymbol switch
        {
            NamespaceSymbol @namespace => @namespace.GetTypeMembers(type.Name, arity),
            NamedTypeSymbol containing => containing.GetTypeMembers(type.Name, arity),
            _ => [],
        };
        return siblings.FirstOrDefault(t => HasArity(t, arity)) ?? type;
    }

    ///<summary>Finds a type by name, a generic type only when there is no other one</summary>
    protected static NamedTypeSymbol? FindTypeInNamespace(NamespaceSymbol @namespace, string name)
        => @namespace.GetTypeMembers(name, 0).FirstOrDefault() ?? @namespace.GetTypeMembers(name, -1).FirstOrDefault();

    protected NamedTypeSymbol? FindMemberType(TypeSymbol type, string name)
    {
        for (TypeSymbol? current = TypeRelations.GetDefinition(type) ?? type; current is not null; current = current.BaseType is NamedTypeSymbol baseType ? Relations.ImportDefinition(baseType.OriginalDefinition) : null)
        {
            if (current is NamedTypeSymbol named &&
                (named.GetTypeMembers(name, 0).FirstOrDefault() ?? named.GetTypeMembers(name, -1).FirstOrDefault()) is NamedTypeSymbol member)
            {
                return member;
            }

            foreach (TypeSymbol @interface in current.Interfaces)
            {
                if (FindMemberType(Relations.ImportDefinition(((NamedTypeSymbol)@interface).OriginalDefinition), name) is NamedTypeSymbol inherited)
                    return inherited;
            }
        }

        return null;
    }

    // Returns null after an error was reported
    private TypeSymbol? CheckType(NamedTypeSymbol type, TextSpan position, int arity)
    {
        type = SelectArity(type, arity);
        if (!IsAccessible(type, receiverType: null))
        {
            Report("CNJ_ACCESS001", $"'{GetQualifiedName(type)}' cannot be accessed from here.", position);
            return null;
        }

        // The declaration itself has already been reported
        if (type is SourceTypeSymbol source && source.IsUnsupported)
            return null;

        TypeSymbol unmapped = KnownTypes.Unmap(type);
        if (!TypeFacts.IsExpressible(unmapped))
        {
            if (type.IsRefLikeType)
                Report("CNJ_INTEROP001", $"'{GetQualifiedName(type)}' is a ref struct, which Java cannot use.", position);
            else
                ReportUnsupported("Types inside of generic types from C#", position);

            return null;
        }

        if (arity == 0 && type.Arity != 0 && !KnownTypes.IsErasedGeneric(type))
        {
            Report("CNJ_INTEROP004", $"'{GetQualifiedName(type)}' needs type arguments, because those of a C# type exist at run time.", position);
            return null;
        }

        return unmapped;
    }

    protected static string GetQualifiedName(NamedTypeSymbol type)
        => type.ContainingSymbol switch
        {
            NamedTypeSymbol containing => GetQualifiedName(containing) + "." + type.Name,
            NamespaceSymbol package when !package.IsGlobalNamespace => TypeFacts.GetFullName(package) + "." + type.Name,
            _ => type.Name,
        };

    // Type arguments and type parameters

    protected ImmutableArray<TypeSymbol> BindTypeArguments(TypeArgumentListSyntax syntax) => [.. syntax.Arguments.Select(BindTypeArgument)];

    private TypeSymbol BindTypeArgument(TypeSyntax syntax)
    {
        if (syntax is not WildcardTypeSyntax wildcard)
        {
            TypeSymbol type = BindType(syntax);
            if (!TypeFacts.IsVoid(type))
                return type;

            Report("CNJ_GENERIC006", "'void' cannot be a type argument.", syntax.Span);
            return BoundBadExpression.ErrorType;
        }

        BindAnnotations(wildcard.Annotations);
        if (wildcard.Bound is null)
            return Relations.UnboundedWildcard;

        TypeSymbol bound = BindType(wildcard.Bound);
        if (TypeFacts.IsError(bound))
            return bound;
        if (!TypeFacts.IsReference(bound))
        {
            Report("CNJ_GENERIC006", $"The primitive type '{TypeFacts.Display(bound)}' cannot be the bound of a wildcard.", wildcard.Bound.Span);
            return BoundBadExpression.ErrorType;
        }

        return Relations.GetWildcard(wildcard.BoundKeyword.Kind == SyntaxKind.SuperKeyword ? WildcardKind.Super : WildcardKind.Extends, bound);
    }

    // Returns null after an error was reported
    private NamedTypeSymbol? ConstructType(NamedTypeSymbol definition, TypeSymbol? outer, ImmutableArray<TypeSymbol> arguments, TypeArgumentListSyntax syntax)
    {
        int arity = GetOwnArity(definition);
        if (arity != arguments.Length)
        {
            Report("CNJ_GENERIC007", $"'{definition.Name}' needs {arity} type arguments, not {arguments.Length}.", syntax.Span);
            return null;
        }

        int outerCount = definition.Arity - arity;
        if (outerCount != 0)
        {
            ImmutableArray<TypeSymbol> outerArguments = GetOuterTypeArguments((SourceTypeSymbol)definition, outer);
            arguments = (outerArguments.IsDefault ? [.. Enumerable.Repeat<TypeSymbol>(Relations.UnboundedWildcard, outerCount)] : outerArguments).AddRange(arguments);
        }

        if (!CheckReifiedArguments(definition, definition.TypeParameters, arguments, syntax.Span))
            return null;

        Compilation.CheckLater(() => CheckBounds(definition.TypeParameters, arguments, [.. Enumerable.Repeat(syntax.Span, outerCount), .. syntax.Arguments.Select(static a => a.Span)]));
        return Relations.Construct(definition, arguments);
    }

    ///<summary>Reports type arguments of a C# type or method that have no type at run time</summary>
    protected bool CheckReifiedArguments(NamedTypeSymbol definition, ImmutableArray<TypeParameterSymbol> parameters, ImmutableArray<TypeSymbol> arguments, TextSpan position)
    {
        if (KnownTypes.IsErasedGeneric(definition))
            return true;

        for (int i = 0; i < arguments.Length; i++)
        {
            GenericConstraintsFlags constraint = parameters[i].GenericConstraint;
            TypeSymbol argument = arguments[i];
            if (!TypeRelations.HasRuntimeType(argument))
            {
                Report("CNJ_INTEROP004", $"'{TypeFacts.Display(argument)}' cannot be a type argument in C# code, because it has no type at run time.", position);
                return false;
            }

            bool isValueType = !TypeFacts.IsReference(argument);
            if ((constraint & GenericConstraintsFlags.ClassConstraint) != 0 && (isValueType || TypeFacts.UnderlyingValueType(argument) is not null) ||
                (constraint & (GenericConstraintsFlags.StructConstraint | GenericConstraintsFlags.UnmanagedConstraint)) != 0 && !isValueType)
            {
                Report("CNJ_GENERIC008", $"'{TypeFacts.Display(argument)}' does not satisfy the constraints of '{parameters[i].Name}'.", position);
                return false;
            }
        }

        return true;
    }

    ///<param name="positions">One for every type argument, or one for all of them</param>
    protected bool CheckBounds(ImmutableArray<TypeParameterSymbol> parameters, ImmutableArray<TypeSymbol> arguments, ImmutableArray<TextSpan> positions)
    {
        for (int i = 0; i < arguments.Length; i++)
        {
            if (Relations.IsWithinBounds(parameters[i], arguments[i], parameters, arguments))
                continue;

            string bounds = string.Join(" & ", Relations.GetUpperBounds(parameters[i]).Select(TypeFacts.Display));
            Report("CNJ_GENERIC008", $"'{TypeFacts.Display(arguments[i])}' is not within the bounds of '{parameters[i].Name} extends {bounds}'.", positions[positions.Length == 1 ? 0 : i]);
            return false;
        }

        return true;
    }

    ///<summary>Declares type parameters without their bounds, which can refer to any of them</summary>
    ///<param name="outerCount">The number of type parameters that come before the declared ones</param>
    public ImmutableArray<TypeParameterSymbol> DeclareTypeParameters(TypeParameterListSyntax? syntax, Symbol owner, int outerCount = 0)
    {
        if (syntax is null)
            return [];

        List<TypeParameterSymbol> parameters = [];
        foreach (TypeParameterSyntax parameter in syntax.Parameters)
        {
            string name = parameter.Identifier.ValueText ?? "";
            if (name.Length != 0 && parameters.Exists(p => p.Name == name))
                Report("CNJ_GENERIC009", $"The type parameter '{name}' is already declared.", parameter.Identifier.Span);

            var symbol = new TypeParameterSymbol(name, owner, outerCount + parameters.Count, []);
            Compilation.Declarations.DeclaredSymbols[parameter] = symbol;
            parameters.Add(symbol);
        }

        return [.. parameters];
    }

    ///<summary>Binds the bounds of the type parameters that the scope of this binder has</summary>
    public void BindTypeParameterBounds(TypeParameterListSyntax? syntax)
    {
        if (syntax is null)
            return;

        int outerCount = _typeParameters.Length - syntax.Parameters.Count;
        for (int i = outerCount; i < _typeParameters.Length; i++)
        {
            TypeParameterSyntax parameterSyntax = syntax.Parameters[i - outerCount];
            BindAnnotations(parameterSyntax.Annotations);
            List<TypeSymbol> bounds = [];
            foreach (TypeSyntax boundSyntax in parameterSyntax.Bounds)
            {
                TypeSymbol bound = BindType(boundSyntax);
                if (TypeFacts.IsError(bound))
                    continue;
                if (!TypeFacts.IsReference(bound) || bound is ArrayTypeSymbol || bounds.Count != 0 && (bounds[0] is TypeParameterSymbol || !TypeFacts.IsInterface(bound)))
                    Report("CNJ_GENERIC010", $"'{TypeFacts.Display(bound)}' cannot be a bound here, only the first bound can be a class and a type parameter can only be the single bound.", boundSyntax.Span);
                else if (bounds.Exists(b => b == bound || TypeRelations.GetDefinition(b) is NamedTypeSymbol definition && definition == TypeRelations.GetDefinition(bound)))
                    Report("CNJ_GENERIC010", $"The bound '{TypeFacts.Display(bound)}' is repeated.", boundSyntax.Span);
                else if (bound is TypeParameterSymbol other && DependsOn(other, _typeParameters[i]))
                    Report("CNJ_GENERIC010", $"The bound of '{_typeParameters[i].Name}' refers to itself.", boundSyntax.Span);
                else
                    bounds.Add(bound);
            }

            bounds.ForEach(_typeParameters[i].AddConstraintType);
        }

        static bool DependsOn(TypeParameterSymbol parameter, TypeParameterSymbol other)
            => parameter == other || parameter.ConstraintTypes.Any(b => b is TypeParameterSymbol bound && DependsOn(bound, other));
    }

    // Access

    ///<param name="receiverType">The type through which an instance member is used, absent for static members and for 'super'</param>
    protected bool IsAccessible(Symbol symbol, TypeSymbol? receiverType)
    {
        switch (symbol.DeclaredAccessibility)
        {
            case Accessibility.Public or Accessibility.NotApplicable:
                return true;
            case Accessibility.Private:
                return ContainingType is not null && symbol.ContainingSymbol is NamedTypeSymbol owner &&
                    TypeFacts.GetOutermostType(owner) == TypeFacts.GetOutermostType(ContainingType);
            case Accessibility.Internal:
                return IsInSamePackage(symbol);
            case Accessibility.ProtectedOrInternal:
                return IsInSamePackage(symbol) || IsAccessibleToSubclass(symbol, receiverType);
            case Accessibility.Protected:
                return IsAccessibleToSubclass(symbol, receiverType);
            default:
                return false;
        }
    }

    // Packages of references have no package access, their internal members belong to another assembly
    private bool IsInSamePackage(Symbol symbol) => !symbol.IsFromMetadata && MemberLookup.GetSourcePackage(symbol) == File.Package;

    private bool IsAccessibleToSubclass(Symbol symbol, TypeSymbol? receiverType)
    {
        if (KnownTypes.GetDeclaringType(symbol) is not NamedTypeSymbol owner)
            return false;

        for (NamedTypeSymbol? type = ContainingType; type is not null; type = type.ContainingSymbol as NamedTypeSymbol)
        {
            if (Relations.AsSuper(type, owner.OriginalDefinition) is not null && (receiverType is null || Relations.AsSuper(receiverType, type) is not null))
                return true;
        }

        return false;
    }

    // Annotations

    ///<returns>Whether '@Override' is one of the annotations</returns>
    public bool BindAnnotations(SyntaxList<AnnotationSyntax> annotations)
    {
        bool isOverride = false;
        foreach (AnnotationSyntax annotation in annotations)
        {
            TypeSymbol type = BindType(annotation.Name);
            if (TypeFacts.IsError(type))
                continue;
            if (type is not NamedTypeSymbol named || !IsAttribute(named))
                Report("CNJ_TYPE002", $"'{TypeFacts.Display(type)}' is not an annotation type.", annotation.Name.Span);
            else if (GetQualifiedName(named) == "java.lang.Override")
                isOverride = true;
        }

        return isOverride;
    }

    private static bool IsAttribute(NamedTypeSymbol type)
    {
        for (TypeSymbol? current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current is NamedTypeSymbol named && GetQualifiedName(named) == "System.Attribute")
                return true;
        }

        return false;
    }
}
