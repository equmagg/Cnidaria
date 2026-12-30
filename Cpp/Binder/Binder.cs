using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;

namespace Cnidaria.Cpp;

///<summary>Gives meaning to the syntax of one translation unit</summary>
///<remarks>
///A name is visible only after its declaration, so declarations and function bodies are bound in one pass in source order.
///Function bodies, default arguments and member initializers inside a class wait until the outermost class is complete
///</remarks>
internal sealed partial class Binder
{
    private sealed class FunctionContext(FunctionSymbol function)
    {
        public FunctionSymbol Function { get; } = function;

        /// <summary>Gets the lambda expression whose body the function is</summary>
        public LambdaContext? Lambda { get; init; }
        public Dictionary<string, LabelSymbol> Labels { get; } = new(StringComparer.Ordinal);
        public List<(LabelSymbol Label, SyntaxNode Syntax, ProtectedRegion? Region)> Gotos { get; } = [];
        public Dictionary<LabelSymbol, ProtectedRegion?> LabelRegions { get; } = [];

        /// <summary>Set by the first return statement of a function whose return type is a placeholder</summary>
        public QualifiedType? DeducedReturnType { get; set; }
        public int LoopDepth { get; set; }

        /// <summary>Gets the scope around the innermost try block, whose variables a handler can still see</summary>
        public Scope? TryScope { get; set; }
        public ProtectedRegion? Region { get; set; }

        /// <summary>Tells that the current code runs only at compile time, so that calls of consteval functions wait for a call around them</summary>
        public bool IsImmediate { get; set; } = function.IsConsteval;
        public SwitchContext? Switch { get; set; }
    }

    /// <summary>A try block or a handler, which no jump from outside can enter</summary>
    private sealed class ProtectedRegion(ProtectedRegion? parent)
    {
        public ProtectedRegion? Parent { get; } = parent;
    }

    private sealed class SwitchContext(TypeSymbol type, SwitchContext? parent, ProtectedRegion? region)
    {
        public ProtectedRegion? Region { get; } = region;
        public TypeSymbol Type { get; } = type;
        public SwitchContext? Parent { get; } = parent;
        public List<(Int128 Lower, Int128 Upper)> Cases { get; } = [];
        public bool HasDefault { get; set; }
    }

    // What waits for the end of the outermost class
    private sealed class ClassQueue
    {
        public Queue<Action> Initializers { get; } = [];
        public Queue<Action> Bodies { get; } = [];
    }

    private readonly record struct State(
        Scope Scope,
        FunctionContext? Function,
        QualifiedType? ThisType,
        LanguageLinkage Linkage,
        ClassContext? Class,
        ClassQueue? Queue,
        bool IsUnevaluated,
        SemanticData Data,
        bool IsPattern,
        bool IsLazy,
        PackExpansion? Expansion,
        Symbol? Instantiated);

    private readonly SemanticModel _model;
    private readonly TypeFacts _facts;
    private readonly CancellationToken _cancellationToken;
    private readonly TypeCatalog _types = new();
    private readonly NamespaceSymbol _global = new(string.Empty, null, isInline: false);
    private readonly List<C.SemanticDiagnostic> _allDiagnostics = [];
    private readonly ImmutableArray<BoundFunctionDefinition>.Builder _functions = ImmutableArray.CreateBuilder<BoundFunctionDefinition>();
    private readonly ImmutableArray<BoundVariableDeclaration>.Builder _variables = ImmutableArray.CreateBuilder<BoundVariableDeclaration>();
    private readonly Dictionary<FunctionSymbol, BoundFunctionDefinition> _bodies = [];
    private readonly Queue<FunctionSymbol> _usedSpecialMembers = [];

    // Differs from the list of all diagnostics while something is only tried
    private List<C.SemanticDiagnostic> _diagnostics;
    private SemanticData _data;
    private Scope _scope;
    private FunctionContext? _function;
    private LanguageLinkage _linkage;
    private ClassContext? _class;
    private ClassQueue? _queue;
    private bool _isUnevaluated;

    // Set by anything that is bound and is not known to be 'noexcept'
    private bool _canThrow;

    // The declarator whose bound a new-expression binds on its own
    private ArrayDeclaratorSyntax? _allocatedArray;

    // The class 'this' points to, with the qualifiers of the member function
    private QualifiedType? _thisType;

    private Binder(SemanticModel model, SemanticData data)
    {
        _model = model;
        _data = data;
        _diagnostics = _allDiagnostics;
        _facts = new TypeFacts(model.Compilation.Options.Target);
        _cancellationToken = model.Compilation.Options.CancellationToken;
        _scope = _global.Scope;
    }

    public static BoundTree Bind(SemanticModel model, SemanticData data)
    {
        var binder = new Binder(model, data);
        binder.DeclareBuiltins();
        data.Scopes[model.SyntaxTree.Root] = binder._global.Scope;
        foreach (DeclarationSyntax member in model.SyntaxTree.Root.Members)
            binder.BindNamespaceMember(member);

        while (true)
        {
            binder._cancellationToken.ThrowIfCancellationRequested();
            if (binder._usedSpecialMembers.TryDequeue(out FunctionSymbol? function))
                binder.DefineSpecialMember(function);
            else if (binder._pendingFunctions.TryDequeue(out function))
                binder.DefinePending(function);
            else
                break;
        }

        return new BoundTree(
            model,
            binder._global,
            binder._functions.ToImmutable(),
            binder._variables.ToImmutable(),
            [.. binder._allDiagnostics],
            binder._types);
    }

    private void DeclareBuiltins()
    {
        _global.Scope.Declare(new TypeAliasSymbol("__int128_t", TypeCatalog.Builtin(BuiltinTypeKind.Int128)));
        _global.Scope.Declare(new TypeAliasSymbol("__uint128_t", TypeCatalog.Builtin(BuiltinTypeKind.UnsignedInt128)));

        QualifiedType pointer = _types.PointerTo(TypeCatalog.Void);
        foreach (SyntaxKind kind in (ReadOnlySpan<SyntaxKind>)[SyntaxKind.NewKeyword, SyntaxKind.DeleteKeyword])
        {
            foreach (string suffix in (ReadOnlySpan<string>)["", "[]"])
            {
                if (kind == SyntaxKind.NewKeyword)
                {
                    DeclareAllocationFunction($"operator new{suffix}", kind, pointer, isNoexcept: false, _facts.SizeType);
                    continue;
                }

                DeclareAllocationFunction($"operator delete{suffix}", kind, TypeCatalog.Void, isNoexcept: true, pointer);
                DeclareAllocationFunction($"operator delete{suffix}", kind, TypeCatalog.Void, isNoexcept: true, pointer, _facts.SizeType);
            }
        }
    }

    private void DeclareAllocationFunction(string name, SyntaxKind kind, QualifiedType returnType, bool isNoexcept, params ImmutableArray<QualifiedType> parameters)
        => _global.Scope.Declare(new FunctionSymbol(
            name,
            _types.Function(returnType, parameters, isNoexcept: isNoexcept),
            [.. parameters.Select(static (type, index) => new ParameterSymbol(string.Empty, type, index))],
            FunctionKind.Operator)
        {
            ContainingSymbol = _global,
            OperatorKind = kind,
            IsImplicit = true,
        });

    private State SaveState()
        => new(_scope, _function, _thisType, _linkage, _class, _queue, _isUnevaluated, _data, _isPattern, _isLazy, _expansion, _instantiated);

    private void RestoreState(in State state)
        => (_scope, _function, _thisType, _linkage, _class, _queue, _isUnevaluated, _data, _isPattern, _isLazy, _expansion, _instantiated) = state;

    /// <summary>Runs an action once the outermost class is complete, or at once outside of classes</summary>
    private void Defer(bool isBody, Action action)
    {
        if (_queue is null)
        {
            action();
            return;
        }

        Func<bool> captured = Capture(() => { action(); return true; });
        (isBody ? _queue.Bodies : _queue.Initializers).Enqueue(() => captured());
    }

    /// <summary>Makes a function that binds something later as if it was bound here</summary>
    private Func<T> Capture<T>(Func<T> bind)
    {
        State state = SaveState() with { Class = null, Queue = null, IsUnevaluated = false };
        return () =>
        {
            State current = SaveState();
            RestoreState(state);
            T result = bind();
            RestoreState(current);
            return result;
        };
    }

    // Names

    /// <summary>Holds what a name in the source can refer to</summary>
    private readonly record struct NameResult(string Name, ImmutableArray<Symbol> Symbols, bool IsQualified, Symbol? Qualifier, bool HasErrors)
    {
        public ClassSymbol? NamingClass => Qualifier as ClassSymbol;

        /// <summary>Gets the arguments for the function templates the name stands for, default when it has none</summary>
        public ImmutableArray<TemplateArgument> Arguments { get; init; }
    }

    private static bool IsTypeName(Symbol symbol) => symbol is TypeSymbol or TypeAliasSymbol or ClassTemplateSymbol or ParameterPackSymbol or ErrorSymbol;

    private static bool IsQualifierName(Symbol symbol)
        => symbol is TypeSymbol or TypeAliasSymbol or NamespaceSymbol or NamespaceAliasSymbol or ParameterPackSymbol or ErrorSymbol;

    /// <summary>Looks up a possibly qualified name without reporting that it has no declaration</summary>
    private NameResult LookupName(NameSyntax name, Func<Symbol, bool>? filter = null)
    {
        Symbol? qualifier = null;
        var qualified = name as QualifiedNameSyntax;
        if (qualified is not null)
        {
            qualifier = qualified.Left is null ? _global : BindQualifier(qualified.Left);
            if (qualifier is null)
                return new NameResult(string.Empty, [], true, null, HasErrors: true);
            name = qualified.Right;
        }

        var template = name as TemplateNameSyntax;
        if (GetSimpleName(template?.Name ?? name) is not string text)
            return new NameResult(string.Empty, [], qualified is not null, null, HasErrors: true);

        // What the arguments belong to decides what the whole name is
        if (template is not null)
            filter = null;
        ImmutableArray<Symbol> symbols = qualifier is null ? NameLookup.Lookup(_scope, text, filter) : LookupIn(qualifier, text, filter);
        if (symbols.IsEmpty && (qualifier is null || qualifier == _global) && DeclareVectorName(text) is Symbol declared && (filter is null || filter(declared)))
            symbols = [declared];
        if (symbols is [ParameterPackSymbol pack])
            symbols = [SelectElement(name, pack)];
        var result = new NameResult(text, symbols, qualified is not null, qualifier, HasErrors: false);
        return template is null ? result : ApplyArguments(template, result);
    }

    private ImmutableArray<Symbol> LookupIn(Symbol qualifier, string name, Func<Symbol, bool>? filter = null) => qualifier switch
    {
        NamespaceSymbol @namespace => NameLookup.LookupQualified(@namespace, name, filter),
        ClassSymbol @class => NameLookup.LookupMember(@class, name, filter),
        EnumSymbol enumeration => enumeration.Scope.LookupLocal(name),
        TypeSymbol type when type.IsDependent => [GetDependentMember(type, name)],
        _ => [],
    };

    /// <summary>Gets the name lookup uses, or null after reporting one that is not supported</summary>
    private string? GetSimpleName(NameSyntax name)
    {
        switch (name)
        {
            case IdentifierNameSyntax identifier:
                return identifier.IdentifierToken.Text.Length == 0 ? null : identifier.IdentifierToken.Text;

            case OperatorNameSyntax @operator:
                return GetOperatorName(@operator, out _);

            case ConversionFunctionNameSyntax conversion:
                return $"operator {BindTypeId(conversion.Type)}";

            case LiteralOperatorNameSyntax literal:
                return GetLiteralOperatorName(literal.SuffixToken?.Text ?? literal.LiteralToken.Suffix.ToString());

            default:
                Report(name, "Expected a name.");
                return null;
        }
    }

    private static string GetLiteralOperatorName(string suffix) => $"operator\"\"{suffix}";

    private static string GetOperatorName(OperatorNameSyntax name, out SyntaxKind kind)
    {
        kind = name.OperatorTokens[0].Kind;
        return kind switch
        {
            SyntaxKind.NewKeyword => name.OperatorTokens.Length > 1 ? "operator new[]" : "operator new",
            SyntaxKind.DeleteKeyword => name.OperatorTokens.Length > 1 ? "operator delete[]" : "operator delete",
            SyntaxKind.OpenParenToken => "operator()",
            SyntaxKind.OpenBracketToken => "operator[]",
            _ => GetOperatorName(kind),
        };
    }

    private static string GetOperatorName(SyntaxKind kind) => "operator" + SyntaxFacts.GetPunctuatorText(kind);

    /// <summary>Binds what stands in front of '::' to a namespace, class or enumeration</summary>
    private Symbol? BindQualifier(NameSyntax name)
    {
        if (name is DecltypeNameSyntax decltype)
            return GetQualifierType(name, BindDecltype(decltype.Specifier));

        NameResult result = LookupName(name, IsQualifierName);
        if (result.HasErrors)
            return null;

        if (result.Symbols.IsEmpty)
        {
            ReportUnknownName(name, result);
            return null;
        }

        Symbol symbol = result.Symbols[0];
        _data.References[name] = symbol;
        return symbol switch
        {
            ErrorSymbol => null,
            NamespaceSymbol => symbol,
            NamespaceAliasSymbol alias => alias.Target,
            _ => GetQualifierType(name, GetNamedType(symbol)),
        };
    }

    private Symbol? GetQualifierType(NameSyntax name, QualifiedType type)
    {
        if (type.Type is EnumSymbol || type.Type.IsDependent)
            return type.Type;

        if (type.Type is ClassSymbol @class)
        {
            EnsureComplete(@class, name);
            if (@class.IsComplete || @class.IsBeingDefined)
                return @class;

            Report(name, $"Incomplete type '{@class}' has no members yet.");
            return null;
        }

        if (!type.Type.IsError)
            Report(name, $"'{type}' is not a class, namespace or enumeration.");
        return null;
    }

    private NamespaceSymbol? BindNamespaceName(NameSyntax name)
    {
        NameResult result = LookupName(name, static symbol => symbol is NamespaceSymbol or NamespaceAliasSymbol);
        if (result.HasErrors)
            return null;

        if (result.Symbols.IsEmpty)
        {
            Report(name, $"'{result.Name}' is not a namespace.");
            return null;
        }

        _data.References[name] = result.Symbols[0];
        return result.Symbols[0] as NamespaceSymbol ?? ((NamespaceAliasSymbol)result.Symbols[0]).Target;
    }

    private static QualifiedType GetNamedType(Symbol symbol) => symbol switch
    {
        TypeAliasSymbol alias => alias.Type,
        TypeSymbol type => new QualifiedType(type),
        ClassTemplateSymbol template => new QualifiedType(template.Placeholder),
        _ => TypeCatalog.Error,
    };

    /// <summary>Gets the type a name stands for, or null when it stands for something else</summary>
    private QualifiedType? TryBindTypeName(NameSyntax name)
    {
        if (name is DecltypeNameSyntax decltype)
            return BindDecltype(decltype.Specifier);

        if (name is not (IdentifierNameSyntax or TemplateNameSyntax) && (name is not QualifiedNameSyntax qualified || qualified.Right is not (IdentifierNameSyntax or TemplateNameSyntax)))
            return null;

        NameResult result = LookupName(name);
        if (result.HasErrors)
            return TypeCatalog.Error;

        return !result.Symbols.IsEmpty && result.Symbols.All(IsTypeName) ? UseType(name, result) : null;
    }

    private QualifiedType BindTypeName(NameSyntax name, Func<Symbol, bool>? filter = null)
    {
        if (name is DecltypeNameSyntax decltype)
            return BindDecltype(decltype.Specifier);

        NameResult result = LookupName(name, filter);
        if (result.HasErrors)
            return TypeCatalog.Error;

        if (result.Symbols.IsEmpty)
        {
            ReportUnknownName(name, result);
            return TypeCatalog.Error;
        }

        if (!result.Symbols.All(IsTypeName))
        {
            Report(name, $"'{result.Name}' is not a type.");
            return TypeCatalog.Error;
        }

        return UseType(name, result);
    }

    private QualifiedType UseType(NameSyntax name, NameResult result)
    {
        Symbol symbol = result.Symbols[0];
        QualifiedType type = GetNamedType(symbol);
        if (result.Symbols.Any(other => GetNamedType(other) != type))
        {
            Report(name, $"'{result.Name}' is ambiguous.");
            return TypeCatalog.Error;
        }

        _data.References[name] = symbol;
        CheckAccess(name, symbol, result.NamingClass);
        return type;
    }

    private void ReportUnknownName(SyntaxNode node, in NameResult result)
    {
        if (result.Name.StartsWith("__builtin_", StringComparison.Ordinal))
            ReportUnsupported(node, $"The built-in '{result.Name}' is");
        else if (result.Qualifier is Symbol qualifier && qualifier != _global)
            Report(node, $"'{result.Name}' is not a member of '{qualifier.QualifiedName}'.");
        else
            Report(node, $"'{result.Name}' has not been declared.");
    }

    // Access control

    private void CheckAccess(SyntaxNode? node, Symbol member, ClassSymbol? namingClass, ClassSymbol? objectClass = null)
    {
        if (member.ContainingClass is ClassSymbol declaringClass && !IsAccessible(member, namingClass ?? declaringClass, objectClass))
            Report(node, $"'{member}' is {member.Accessibility.ToString().ToLowerInvariant()} here.");
    }

    private bool IsAccessible(Symbol member, ClassSymbol namingClass, ClassSymbol? objectClass)
    {
        // The members of an anonymous union are those of the class around it
        while (!ReferenceEquals(member.ContainingClass, namingClass) && member.ContainingClass?.AnonymousField is FieldSymbol holder)
            member = holder;

        Accessibility? accessibility = GetAccessibilityIn(member, namingClass);
        if (accessibility == Accessibility.Public || (accessibility is not null && IsMemberOrFriendOf(namingClass)))
            return true;

        // A derived class reaches protected members only through objects of its own type
        if (accessibility == Accessibility.Protected && IsInClassDerivedFrom(namingClass, (member is FieldSymbol || (member is FunctionSymbol function && (function.HasThis || function.HasExplicitObject))) ? objectClass : null))
            return true;

        return !ReferenceEquals(member.ContainingClass, namingClass)
            && namingClass.Bases.Any(@base => IsBaseAccessible(namingClass, @base) && GetAccessibilityIn(member, @base.Type) is not null && IsAccessible(member, @base.Type, objectClass));
    }

    private static Accessibility? GetAccessibilityIn(Symbol member, ClassSymbol @class)
    {
        if (ReferenceEquals(member.ContainingClass, @class))
            return member.Accessibility;
        if (@class.UsingAccessibility.TryGetValue(member, out Accessibility declared))
            return declared;

        Accessibility? best = null;
        foreach (BaseClass @base in @class.Bases)
        {
            if (GetAccessibilityIn(member, @base.Type) is Accessibility inherited and not Accessibility.Private)
            {
                Accessibility accessibility = inherited > @base.Accessibility ? inherited : @base.Accessibility;
                if (best is null || accessibility < best)
                    best = accessibility;
            }
        }

        // A private member of a base is found, but only the base itself can use it
        return best;
    }

    private bool IsBaseAccessible(ClassSymbol derived, BaseClass @base)
        => @base.Accessibility == Accessibility.Public
            || IsMemberOrFriendOf(derived)
            || (@base.Accessibility == Accessibility.Protected && IsInClassDerivedFrom(derived, null));

    /// <summary>Tests whether some path of accessible bases leads to a base class</summary>
    private bool CanReachBase(ClassSymbol derived, ClassSymbol target)
        => ReferenceEquals(derived, target)
            || derived.Bases.Any(@base => @base.Type.GetDistanceTo(target) >= 0 && IsBaseAccessible(derived, @base) && CanReachBase(@base.Type, target));

    private bool IsMemberOrFriendOf(ClassSymbol @class)
    {
        if (_function is not null && IsFriend(_function.Function, _function.Function.PrimaryTemplate))
            return true;

        for (Scope? scope = _scope; scope is not null; scope = scope.Parent)
        {
            if (scope.Owner is ClassSymbol owner && (ReferenceEquals(owner, @class) || IsFriend(owner, owner.Template)))
                return true;
        }

        return false;

        bool IsFriend(Symbol symbol, Symbol? template) => @class.Friends.Contains(symbol) || (template is not null && @class.Friends.Contains(template));
    }

    private bool IsInClassDerivedFrom(ClassSymbol @class, ClassSymbol? objectClass)
    {
        for (Scope? scope = _scope; scope is not null; scope = scope.Parent)
        {
            if (scope.Owner is ClassSymbol owner && owner.IsDerivedFrom(@class) && (objectClass is null || objectClass.GetDistanceTo(owner) >= 0))
                return true;
        }

        return false;
    }

    // Diagnostics

    private void Report(SyntaxNode? node, string message)
        => _diagnostics.Add(C.SemanticDiagnostic.Error(_instantiated is null ? message : $"{message} [in '{_instantiated.QualifiedName}']", GetSpan(node)));

    private void ReportUnsupported(SyntaxNode? node, string subject)
        => Report(node, $"{subject} not supported yet.");

    private BoundErrorExpression Error(SyntaxNode? node, string message)
    {
        Report(node, message);
        return new BoundErrorExpression(node);
    }

    /// <summary>Gets the token a diagnostic about a node points at</summary>
    internal static TextSpan GetSpan(SyntaxNode? node)
    {
        while (true)
        {
            switch (node)
            {
                case null: return default;

                case IdentifierNameSyntax name: return name.IdentifierToken.Span;
                case TemplateNameSyntax name: node = name.Name; continue;
                case QualifiedNameSyntax name: node = name.Right; continue;
                case DecltypeNameSyntax name: node = name.Specifier; continue;
                case DestructorNameSyntax name: return name.TildeToken.Span;
                case OperatorNameSyntax name: return name.OperatorKeyword.Span;
                case ConversionFunctionNameSyntax name: return name.OperatorKeyword.Span;
                case LiteralOperatorNameSyntax name: return name.OperatorKeyword.Span;

                case AttributeListSyntax attribute: return attribute.FirstOpenBracketToken.Span;
                case VendorAttributeSyntax attribute: return attribute.Keyword.Span;
                case AlignasSpecifierSyntax attribute: return attribute.AlignasKeyword.Span;
                case AttributeSyntax attribute: return attribute.NameToken.Span;

                case KeywordSpecifierSyntax specifier: return specifier.Keyword.Span;
                case ExplicitSpecifierSyntax specifier: return specifier.ExplicitKeyword.Span;
                case NamedTypeSpecifierSyntax specifier: node = specifier.Name; continue;
                case ConstrainedAutoSpecifierSyntax specifier: node = specifier.Constraint; continue;
                case DecltypeSpecifierSyntax specifier: return specifier.DecltypeKeyword.Span;
                case TypeOperatorSpecifierSyntax specifier: return specifier.Keyword.Span;
                case ElaboratedTypeSpecifierSyntax specifier: node = specifier.Name; continue;
                case ClassSpecifierSyntax specifier when specifier.Name is null: return specifier.Keyword.Span;
                case ClassSpecifierSyntax specifier: node = specifier.Name; continue;
                case BaseSpecifierSyntax specifier: node = specifier.Name; continue;
                case EnumSpecifierSyntax specifier when specifier.Name is null: return specifier.EnumKeyword.Span;
                case EnumSpecifierSyntax specifier: node = specifier.Name; continue;
                case EnumeratorSyntax enumerator: return enumerator.IdentifierToken.Span;
                case TypeIdSyntax type: node = type.Specifiers.IsEmpty ? type.Declarator : type.Specifiers[0]; continue;
                case PackExpansionSyntax pack: node = pack.Pattern; continue;

                case NameDeclaratorSyntax declarator: node = declarator.Name; continue;
                case PointerDeclaratorSyntax declarator when declarator.Declarator is null: return declarator.OperatorToken.Span;
                case PointerDeclaratorSyntax declarator: node = declarator.Declarator; continue;
                case PackDeclaratorSyntax declarator: return declarator.EllipsisToken.Span;
                case ParenthesizedDeclaratorSyntax declarator: node = declarator.Declarator; continue;
                case ArrayDeclaratorSyntax declarator when declarator.Declarator is null: return declarator.OpenBracketToken.Span;
                case ArrayDeclaratorSyntax declarator: node = declarator.Declarator; continue;
                case FunctionDeclaratorSyntax declarator when declarator.Declarator is null: return declarator.ParameterList.OpenParenToken.Span;
                case FunctionDeclaratorSyntax declarator: node = declarator.Declarator; continue;
                case StructuredBindingDeclaratorSyntax declarator: return declarator.OpenBracketToken.Span;
                case ParameterSyntax parameter when parameter.Declarator is null && parameter.Specifiers is [SpecifierSyntax first, ..]: node = first; continue;
                case ParameterSyntax parameter: node = parameter.Declarator; continue;
                case SpecialFunctionBodySyntax body: return body.Keyword.Span;
                case InitDeclaratorSyntax declarator when declarator.Declarator is null: node = declarator.BitFieldWidth; continue;
                case InitDeclaratorSyntax declarator: node = declarator.Declarator; continue;

                case EqualsInitializerSyntax initializer: return initializer.EqualsToken.Span;
                case ParenthesizedInitializerSyntax initializer: return initializer.OpenParenToken.Span;
                case BracedInitializerSyntax initializer: node = initializer.List; continue;
                case InitializerListSyntax list: return list.OpenBraceToken.Span;
                case InitializerListItemSyntax item: node = item.Value; continue;
                case MemberInitializerSyntax initializer: node = initializer.Name; continue;
                case FieldDesignatorSyntax designator: return designator.NameToken.Span;
                case ArrayDesignatorSyntax designator: return designator.OpenBracketToken.Span;

                case SimpleDeclarationSyntax simple when simple.Declarators is [InitDeclaratorSyntax first, ..]: node = first; continue;
                case SimpleDeclarationSyntax simple when simple.Specifiers is [SpecifierSyntax first, ..]: node = first; continue;
                case SimpleDeclarationSyntax declaration: return declaration.SemicolonToken.Span;
                case FunctionDefinitionSyntax definition: node = definition.Declarator; continue;
                case ConditionDeclarationSyntax declaration: node = declaration.Declarator; continue;
                case AttributedDeclarationSyntax declaration: node = declaration.Declaration; continue;
                case ExtensionDeclarationSyntax declaration: node = declaration.Declaration; continue;
                case StaticAssertDeclarationSyntax declaration: return declaration.StaticAssertKeyword.Span;
                case AliasDeclarationSyntax declaration: return declaration.IdentifierToken.Span;
                case UsingDeclarationSyntax declaration: return declaration.UsingKeyword.Span;
                case UsingDeclaratorSyntax declarator: node = declarator.Name; continue;
                case UsingDirectiveSyntax directive: node = directive.Name; continue;
                case UsingEnumDeclarationSyntax declaration: node = declaration.Name; continue;
                case NamespaceDefinitionSyntax definition: return definition.NamespaceKeyword.Span;
                case NamespaceNamePartSyntax part: return part.IdentifierToken.Span;
                case NamespaceAliasSyntax alias: return alias.IdentifierToken.Span;
                case LinkageDeclarationSyntax declaration: return declaration.LanguageToken.Span;
                case TemplateDeclarationSyntax declaration: return declaration.TemplateKeyword.Span;
                case ExplicitInstantiationSyntax declaration: return declaration.TemplateKeyword.Span;
                case ConceptDefinitionSyntax definition: return definition.IdentifierToken.Span;
                case TypeParameterSyntax parameter: return (parameter.IdentifierToken ?? parameter.Keyword)?.Span ?? default;
                case TemplateTemplateParameterSyntax parameter: return parameter.TemplateKeyword.Span;
                case AsmDeclarationSyntax declaration: return declaration.AsmKeyword.Span;
                case GlobalModuleFragmentSyntax declaration: return declaration.ModuleKeyword.Span;
                case ModuleDeclarationSyntax declaration: return declaration.ModuleKeyword.Span;
                case PrivateModuleFragmentSyntax declaration: return declaration.ModuleKeyword.Span;
                case ImportDeclarationSyntax declaration: return declaration.ImportKeyword.Span;
                case ExportDeclarationSyntax declaration: return declaration.ExportKeyword.Span;

                case CompoundStatementSyntax statement: return statement.OpenBraceToken.Span;
                case DeclarationStatementSyntax statement: node = statement.Declaration; continue;
                case AttributedStatementSyntax statement: node = statement.Statement; continue;
                case ExpressionStatementSyntax statement when statement.Expression is null: return statement.SemicolonToken.Span;
                case ExpressionStatementSyntax statement: node = statement.Expression; continue;
                case IfStatementSyntax statement: return statement.IfKeyword.Span;
                case IfConstevalStatementSyntax statement: return statement.IfKeyword.Span;
                case SwitchStatementSyntax statement: return statement.SwitchKeyword.Span;
                case WhileStatementSyntax statement: return statement.WhileKeyword.Span;
                case DoStatementSyntax statement: return statement.DoKeyword.Span;
                case ForStatementSyntax statement: return statement.ForKeyword.Span;
                case RangeForStatementSyntax statement: return statement.ForKeyword.Span;
                case BreakStatementSyntax statement: return statement.BreakKeyword.Span;
                case ContinueStatementSyntax statement: return statement.ContinueKeyword.Span;
                case GotoStatementSyntax statement: return statement.IdentifierToken.Span;
                case IndirectGotoStatementSyntax statement: return statement.GotoKeyword.Span;
                case ReturnStatementSyntax statement: return statement.Keyword.Span;
                case LabelStatementSyntax statement: return statement.IdentifierToken.Span;
                case CaseStatementSyntax statement: return statement.CaseKeyword.Span;
                case DefaultStatementSyntax statement: return statement.DefaultKeyword.Span;
                case TryStatementSyntax statement: return statement.TryKeyword.Span;
                case CatchClauseSyntax clause: return clause.CatchKeyword.Span;

                case LiteralExpressionSyntax expression: return expression.LiteralToken.Span;
                case StringLiteralExpressionSyntax expression: return expression.LiteralTokens[0].Span;
                case ThisExpressionSyntax expression: return expression.ThisKeyword.Span;
                case ParenthesizedExpressionSyntax expression: node = expression.Expression; continue;
                case UnaryExpressionSyntax expression: return expression.OperatorToken.Span;
                case PostfixUnaryExpressionSyntax expression: return expression.OperatorToken.Span;
                case BinaryExpressionSyntax expression: return expression.OperatorToken.Span;
                case AssignmentExpressionSyntax expression: return expression.OperatorToken.Span;
                case ConditionalExpressionSyntax expression: return expression.QuestionToken.Span;
                case CastExpressionSyntax expression: return expression.OpenParenToken.Span;
                case CompoundLiteralExpressionSyntax expression: return expression.OpenParenToken.Span;
                case NamedCastExpressionSyntax expression: return expression.Keyword.Span;
                case ConstructionExpressionSyntax expression: node = expression.Type; continue;
                case CallExpressionSyntax expression: node = expression.Expression; continue;
                case ElementAccessExpressionSyntax expression: return expression.OpenBracketToken.Span;
                case MemberAccessExpressionSyntax expression: node = expression.Name; continue;
                case TypeQueryExpressionSyntax expression: return expression.Keyword.Span;
                case SizeofPackExpressionSyntax expression: return expression.SizeofKeyword.Span;
                case OffsetofExpressionSyntax expression: return expression.Keyword.Span;
                case NewExpressionSyntax expression: return expression.NewKeyword.Span;
                case DeleteExpressionSyntax expression: return expression.DeleteKeyword.Span;
                case ThrowExpressionSyntax expression: return expression.ThrowKeyword.Span;
                case YieldExpressionSyntax expression: return expression.YieldKeyword.Span;
                case FoldExpressionSyntax expression: return expression.EllipsisToken.Span;
                case LambdaExpressionSyntax expression: return expression.OpenBracketToken.Span;
                case LambdaCaptureSyntax capture: return capture.NameToken.Span;
                case RequiresExpressionSyntax expression: return expression.RequiresKeyword.Span;
                case StatementExpressionSyntax expression: return expression.OpenParenToken.Span;
                case LabelAddressExpressionSyntax expression: return expression.OperatorToken.Span;
                case InvalidExpressionSyntax expression: return expression.Token.Span;

                default: return default;
            }
        }
    }
}
