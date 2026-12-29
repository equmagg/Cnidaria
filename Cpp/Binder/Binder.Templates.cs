using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;

namespace Cnidaria.Cpp;

internal sealed partial class Binder
{
    // Templates keep their syntax and are bound anew for every set of arguments, except for signatures, which also serve as patterns for deduction

    private const int MaxInstantiationDepth = 512;

    // Repeats a pattern for the elements of the packs it names
    private sealed class PackExpansion
    {
        public int Index { get; set; }

        /// <summary>Set by the first pack the pattern names</summary>
        public int? Count { get; set; }
    }

    private readonly Dictionary<(int Ordinal, bool IsPack), TemplateParameterTypeSymbol> _parameterTypes = [];
    private readonly Dictionary<Symbol, Dictionary<ImmutableArray<TemplateArgument>, DependentClassTypeSymbol>> _dependentClasses = [];
    private readonly Dictionary<(TypeSymbol? Qualifier, string Name), DependentTypeSymbol> _dependentTypes = [];
    private readonly Dictionary<(QualifiedType Element, TemplateParameterTypeSymbol? Length), DependentArrayTypeSymbol> _dependentArrays = [];
    private readonly Dictionary<QualifiedType, PackExpansionTypeSymbol> _packTypes = [];
    private readonly Queue<FunctionSymbol> _pendingFunctions = [];

    private PackExpansion? _expansion;

    // Set while types stand for template parameters instead of being known
    private bool _isPattern;

    // Set while bodies wait until something uses them
    private bool _isLazy;

    // What is being bound from a template, for diagnostics
    private Symbol? _instantiated;
    private int _instantiationDepth;

    // Contexts

    /// <summary>Runs an action without reporting what goes wrong, and tells whether anything did</summary>
    private T Try<T>(Func<T> bind, out bool hasErrors)
    {
        List<C.SemanticDiagnostic> diagnostics = _diagnostics;
        _diagnostics = [];
        T result = bind();
        hasErrors = _diagnostics.Exists(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        _diagnostics = diagnostics;
        return result;
    }

    /// <summary>Binds something in the context of its template instead of the current one</summary>
    private void Instantiate(Symbol symbol, SyntaxNode? syntax, Scope scope, Action bind)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (_instantiationDepth == MaxInstantiationDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            Report(syntax, $"The templates around '{symbol.QualifiedName}' are nested too deeply.");
            return;
        }

        State state = SaveState();
        ArrayDeclaratorSyntax? allocatedArray = _allocatedArray;
        bool canThrow = _canThrow;
        _allocatedArray = null;

        // The body of a lambda still belongs to what is around it
        LambdaContext? lambda = symbol is FunctionSymbol function ? FindLambda(function) : null;
        RestoreState(new State(scope, null, lambda?.State.ThisType, LanguageLinkage.Cpp, null, null, false, new SemanticData(), false, true, lambda?.State.Expansion, symbol));
        _instantiationDepth++;
        bind();
        _instantiationDepth--;
        _allocatedArray = allocatedArray;
        _canThrow = canThrow;
        RestoreState(state);
    }

    // Binds in the scope of a template without leaving the current context
    private T BindIn<T>(Scope scope, Func<T> bind)
    {
        State state = SaveState();
        _scope = scope;
        T result = bind();
        RestoreState(state);
        return result;
    }

    private T BindPattern<T>(Scope scope, Func<T> bind)
    {
        State state = SaveState();
        (_scope, _isPattern, _data, _isUnevaluated, _expansion) = (scope, true, new SemanticData(), true, null);
        T result = bind();
        RestoreState(state);
        return result;
    }

    // Declarations

    private void DeclareTemplate(TemplateDeclarationSyntax syntax)
    {
        DeclarationSyntax declaration = Unwrap(syntax.Declaration);
        if (syntax.ParameterList.Parameters.IsEmpty)
        {
            DeclareExplicitSpecialization(declaration);
            return;
        }

        var definition = new TemplateDefinition(BindTemplateParameters(syntax.ParameterList), syntax, declaration, _scope);
        switch (declaration)
        {
            case ConceptDefinitionSyntax concept:
                Declare(concept, new ConceptSymbol(concept.IdentifierToken.Text, definition));
                break;

            case AliasDeclarationSyntax alias:
                Declare(alias, new AliasTemplateSymbol(alias.IdentifierToken.Text, definition));
                break;

            case SimpleDeclarationSyntax simple when simple.Declarators.IsEmpty:
                DeclareClassTemplate(simple, definition);
                break;

            case FunctionDefinitionSyntax function:
                DeclareTemplateEntity(definition, function.Declarator);
                break;

            case SimpleDeclarationSyntax simple when simple.Declarators is [InitDeclaratorSyntax declarator]:
                DeclareTemplateEntity(definition, declarator);
                break;

            // The members of a member template defined outside of its class
            case TemplateDeclarationSyntax template when template.Declaration is DeclarationSyntax inner && FindDeclarator(Unwrap(inner)) is InitDeclaratorSyntax declarator:
                DeclareTemplateEntity(definition, declarator);
                break;

            default:
                Report(syntax, "This declaration cannot be a template.");
                break;
        }
    }

    private static DeclarationSyntax Unwrap(DeclarationSyntax syntax)
    {
        while (true)
        {
            switch (syntax)
            {
                case AttributedDeclarationSyntax attributed: syntax = attributed.Declaration; break;
                case ExtensionDeclarationSyntax extension: syntax = extension.Declaration; break;
                default: return syntax;
            }
        }
    }

    private static InitDeclaratorSyntax? FindDeclarator(DeclarationSyntax syntax) => syntax switch
    {
        FunctionDefinitionSyntax function => function.Declarator,
        SimpleDeclarationSyntax simple when simple.Declarators is [InitDeclaratorSyntax declarator, ..] => declarator,
        _ => null,
    };

    private static ImmutableArray<SpecifierSyntax> GetSpecifiers(DeclarationSyntax syntax) => syntax switch
    {
        FunctionDefinitionSyntax function => function.Specifiers,
        SimpleDeclarationSyntax simple => simple.Specifiers,
        _ => [],
    };

    private ImmutableArray<TemplateParameterSymbol> BindTemplateParameters(TemplateParameterListSyntax syntax, int start = 0)
    {
        var parameters = ImmutableArray.CreateBuilder<TemplateParameterSymbol>(syntax.Parameters.Length);
        foreach (SyntaxNode node in syntax.Parameters)
        {
            int ordinal = start + parameters.Count;
            switch (node)
            {
                case TypeParameterSyntax type:
                    parameters.Add(new TemplateParameterSymbol(type.IdentifierToken?.Text ?? string.Empty, TemplateParameterKind.Type, ordinal, type.EllipsisToken is not null)
                    {
                        Constraint = type.Constraint,
                        Default = type.Default,
                    });
                    break;

                case TemplateTemplateParameterSyntax template:
                    parameters.Add(new TemplateParameterSymbol(template.IdentifierToken?.Text ?? string.Empty, TemplateParameterKind.Template, ordinal, template.EllipsisToken is not null)
                    {
                        Default = template.Default,
                    });
                    break;

                case ParameterSyntax value:
                    string name = (FindName(value.Declarator) as IdentifierNameSyntax)?.IdentifierToken.Text ?? string.Empty;

                    // Only the binder knows that a name in front of the parameter is a concept
                    NameSyntax? concept = value.Specifiers is [NamedTypeSpecifierSyntax named] && IsConceptName(named.Name) ? named.Name : null;
                    parameters.Add(new TemplateParameterSymbol(name, concept is null ? TemplateParameterKind.Value : TemplateParameterKind.Type, ordinal, FindPack(value.Declarator) is not null)
                    {
                        Constraint = concept,
                        ValueSyntax = concept is null ? value : null,
                        Default = value.Default?.Value,
                    });
                    break;
            }

            parameters[^1].DeclaringSyntax = node;
        }

        return parameters.MoveToImmutable();
    }

    private bool IsConceptName(NameSyntax name)
    {
        if (name is TemplateNameSyntax template)
            name = template.Name;
        if (name is QualifiedNameSyntax qualified && qualified.Right is TemplateNameSyntax right)
            name = new QualifiedNameSyntax(qualified.Left, qualified.ColonColonToken, null, right.Name);
        return Try(() => LookupName(name), out _).Symbols is [ConceptSymbol];
    }

    private static PackDeclaratorSyntax? FindPack(DeclaratorSyntax? declarator)
    {
        while (true)
        {
            switch (declarator)
            {
                case PackDeclaratorSyntax pack: return pack;
                case PointerDeclaratorSyntax pointer: declarator = pointer.Declarator; break;
                case ParenthesizedDeclaratorSyntax parenthesized: declarator = parenthesized.Declarator; break;
                case ArrayDeclaratorSyntax array: declarator = array.Declarator; break;
                case FunctionDeclaratorSyntax function: declarator = function.Declarator; break;
                default: return null;
            }
        }
    }

    private void DeclareClassTemplate(SimpleDeclarationSyntax syntax, TemplateDefinition definition)
    {
        SpecifierSyntax? specifier = syntax.Specifiers.FirstOrDefault(static specifier => specifier is ClassSpecifierSyntax or ElaboratedTypeSpecifierSyntax);
        (NameSyntax? name, SyntaxKind keyword) = specifier switch
        {
            ClassSpecifierSyntax @class => (@class.Name, @class.Keyword.Kind),
            ElaboratedTypeSpecifierSyntax type => (type.Name, type.Keyword.Kind),
            _ => (null, SyntaxKind.None),
        };
        bool isFriend = syntax.Specifiers.Any(static specifier => specifier is KeywordSpecifierSyntax keyword && keyword.Keyword.Kind == SyntaxKind.FriendKeyword);
        bool isDefinition = specifier is ClassSpecifierSyntax;
        switch (name)
        {
            case IdentifierNameSyntax identifier:
                Scope scope = isFriend ? _scope.Namespace.Scope : _scope.Declaring;
                string text = identifier.IdentifierToken.Text;
                var template = scope.LookupLocal(text).FirstOrDefault(static symbol => symbol is ClassTemplateSymbol) as ClassTemplateSymbol;
                if (template is null)
                {
                    template = new ClassTemplateSymbol(text, GetClassKind(keyword), definition);
                    Declare(syntax, template, scope);
                }
                else
                {
                    if (isDefinition && FindClassSpecifier(template.Definition) is not null)
                        Report(name, $"'{template}' is already defined.");
                    MergeDefaults(template.Parameters, definition.Parameters);
                    if (isDefinition)
                        template.Definition = definition;
                }

                if (isFriend)
                    _class?.Symbol.Friends.Add(template);
                break;

            case QualifiedNameSyntax qualified when qualified.Right is TemplateNameSyntax right && !IsInTemplate(definition, qualified.Left):
                AddPartialSpecialization(right, new QualifiedNameSyntax(qualified.Left, qualified.ColonColonToken, null, right.Name));
                break;

            case QualifiedNameSyntax qualified when qualified.Left is NameSyntax left:
                DeclareOuterMember(definition, left);
                break;

            case TemplateNameSyntax specialized:
                AddPartialSpecialization(specialized, specialized.Name);
                break;

            default:
                ReportUnsupported(syntax, "Templates of this form are");
                break;
        }

        void AddPartialSpecialization(TemplateNameSyntax specialized, NameSyntax templateName)
        {
            if (FindTemplate(templateName) is ClassTemplateSymbol primary
                && BindPartialArguments(specialized, definition, primary.Definition) is ImmutableArray<TemplateArgument> arguments
                && isDefinition)
            {
                primary.PartialSpecializations.Add(new PartialSpecialization(definition, arguments));
            }
        }
    }

    // Tells whether the parameters of a definition are already needed to name what its declaration is a member of
    private bool IsInTemplate(TemplateDefinition definition, NameSyntax? qualifier)
        => qualifier is not null
            && Try(() => BindPattern(DeclareArguments(definition, GetPatternArguments(definition.Parameters)), () => BindQualifier(qualifier)), out _) is DependentTypeSymbol or DependentClassTypeSymbol;

    private static void MergeDefaults(ImmutableArray<TemplateParameterSymbol> earlier, ImmutableArray<TemplateParameterSymbol> later)
    {
        foreach ((TemplateParameterSymbol first, TemplateParameterSymbol second) in earlier.Zip(later))
        {
            second.Default ??= first.Default;
            first.Default ??= second.Default;
        }
    }

    private static ClassSpecifierSyntax? FindClassSpecifier(TemplateDefinition definition)
        => GetSpecifiers(definition.Declaration).OfType<ClassSpecifierSyntax>().FirstOrDefault();

    /// <summary>Finds the template a name in front of arguments stands for</summary>
    private Symbol? FindTemplate(NameSyntax name)
    {
        NameResult result = LookupName(name, static symbol => symbol is TemplateSymbol or ErrorSymbol || (symbol is ClassSymbol @class && @class.Template is not null));
        if (result.HasErrors)
            return null;
        switch (result.Symbols)
        {
            case [ErrorSymbol, ..]: return null;
            case [ClassSymbol @class, ..] when @class.Template is ClassTemplateSymbol template: return template;
            case [Symbol symbol, ..]: return symbol;
        }

        Report(name, $"'{result.Name}' is not a template.");
        return null;
    }

    private ImmutableArray<TemplateArgument>? BindPartialArguments(TemplateNameSyntax name, TemplateDefinition definition, TemplateDefinition primary)
        => BindPattern(DeclareArguments(definition, GetPatternArguments(definition.Parameters)), () => BindTemplateArguments(name.Arguments) is ImmutableArray<TemplateArgument> given
            ? NormalizeArguments(name, primary, given)
            : null);

    /// <summary>Declares a function or variable template, or keeps the definition of a member for the classes made from its template</summary>
    private void DeclareTemplateEntity(TemplateDefinition definition, InitDeclaratorSyntax declarator)
    {
        NameSyntax? name = FindName(declarator.Declarator);
        if (name is QualifiedNameSyntax qualified && qualified.Left is NameSyntax left)
        {
            Symbol? qualifier = Try(() => BindPattern(DeclareArguments(definition, GetPatternArguments(definition.Parameters)), () => BindQualifier(left)), out bool hasErrors);
            if (qualifier is DependentTypeSymbol or DependentClassTypeSymbol)
            {
                DeclareOuterMember(definition, left);
                return;
            }

            if (hasErrors)
            {
                BindQualifier(left);
                return;
            }
        }

        if (definition.Declaration is TemplateDeclarationSyntax)
        {
            Report(declarator, "There are more template parameters than templates around the declaration.");
            return;
        }

        if (IsFunctionDeclarator(declarator.Declarator))
            DeclareFunctionTemplate(definition, declarator);
        else
            DeclareVariableTemplate(definition, declarator, name);
    }

    private static bool IsFunctionDeclarator(DeclaratorSyntax? declarator)
    {
        while (true)
        {
            switch (declarator)
            {
                case FunctionDeclaratorSyntax function when IsNameDeclarator(function.Declarator): return true;
                case FunctionDeclaratorSyntax function: declarator = function.Declarator; break;
                case PointerDeclaratorSyntax pointer: declarator = pointer.Declarator; break;
                case ParenthesizedDeclaratorSyntax parenthesized: declarator = parenthesized.Declarator; break;
                case ArrayDeclaratorSyntax array: declarator = array.Declarator; break;
                default: return false;
            }
        }
    }

    private static bool IsNameDeclarator(DeclaratorSyntax? declarator)
        => (declarator is ParenthesizedDeclaratorSyntax parenthesized ? parenthesized.Declarator : declarator) is NameDeclaratorSyntax;

    // The leftmost template of the qualifier is the one the parameters belong to
    private void DeclareOuterMember(TemplateDefinition definition, NameSyntax qualifier)
    {
        TemplateNameSyntax? name = null;
        NameSyntax? templateName = null;
        for (NameSyntax? current = qualifier; current is not null;)
        {
            NameSyntax right = current is QualifiedNameSyntax qualified ? qualified.Right : current;
            if (right is TemplateNameSyntax template)
            {
                name = template;
                templateName = current is QualifiedNameSyntax outer ? new QualifiedNameSyntax(outer.Left, outer.ColonColonToken, null, template.Name) : template.Name;
            }

            current = (current as QualifiedNameSyntax)?.Left;
        }

        if (name is null || FindTemplate(templateName!) is not ClassTemplateSymbol primary
            || BindPartialArguments(name, definition, primary.Definition) is not ImmutableArray<TemplateArgument> arguments)
        {
            Report(qualifier, "Expected the name of a class template.");
            return;
        }

        List<TemplateDefinition> members = primary.Members;
        TemplateDefinition source = primary.Definition;
        if (primary.PartialSpecializations.Find(specialized => specialized.Arguments.AsSpan().SequenceEqual(arguments.AsSpan())) is PartialSpecialization specialization)
            (members, source) = (specialization.Members, specialization.Definition);
        members.Add(definition);

        foreach (ClassSymbol @class in primary.Classes.Values.ToArray())
        {
            if (@class.IsComplete && ReferenceEquals(@class.Definition, source))
                BindOuterMember(definition, @class);
        }
    }

    private void BindOuterMember(TemplateDefinition definition, ClassSymbol @class)
        => Instantiate(@class, @class.DeclaringSyntax, DeclareArguments(definition, @class.DefinitionArguments), () => BindNamespaceMember(definition.Declaration));

    private void DeclareVariableTemplate(TemplateDefinition definition, InitDeclaratorSyntax declarator, NameSyntax? name)
    {
        switch (name)
        {
            case IdentifierNameSyntax identifier:
                Declare(declarator, new VariableTemplateSymbol(identifier.IdentifierToken.Text, definition), _scope.Declaring);
                break;

            case TemplateNameSyntax specialized when FindTemplate(specialized.Name) is VariableTemplateSymbol primary:
                if (BindPartialArguments(specialized, definition, primary.Definition) is ImmutableArray<TemplateArgument> arguments)
                    primary.PartialSpecializations.Add(new PartialSpecialization(definition, arguments));
                break;

            default:
                ReportUnsupported(declarator, "Templates of this form are");
                break;
        }
    }

    // Functions that are templates

    /// <summary>Finds the parameters that are templates themselves because of 'auto'</summary>
    private static ImmutableArray<TemplateParameterSymbol> AddPlaceholders(ImmutableArray<TemplateParameterSymbol> parameters, ParameterListSyntax? syntax)
    {
        foreach (ParameterSyntax parameter in syntax?.Parameters ?? [])
        {
            foreach (SpecifierSyntax specifier in parameter.Specifiers)
            {
                if (specifier is ConstrainedAutoSpecifierSyntax || (specifier is KeywordSpecifierSyntax keyword && keyword.Keyword.Kind == SyntaxKind.AutoKeyword))
                {
                    parameters = parameters.Add(new TemplateParameterSymbol(string.Empty, TemplateParameterKind.Type, parameters.Length, FindPack(parameter.Declarator) is not null)
                    {
                        Placeholder = specifier,
                        Constraint = (specifier as ConstrainedAutoSpecifierSyntax)?.Constraint,
                    });
                }
            }
        }

        return parameters;
    }

    private static ParameterListSyntax? FindParameterList(DeclaratorSyntax? declarator)
    {
        while (true)
        {
            switch (declarator)
            {
                case FunctionDeclaratorSyntax function when IsNameDeclarator(function.Declarator): return function.ParameterList;
                case FunctionDeclaratorSyntax function: declarator = function.Declarator; break;
                case PointerDeclaratorSyntax pointer: declarator = pointer.Declarator; break;
                case ParenthesizedDeclaratorSyntax parenthesized: declarator = parenthesized.Declarator; break;
                default: return null;
            }
        }
    }

    /// <summary>Declares a function with 'auto' among its parameters as a template, and gives false for any other</summary>
    private bool TryDeclareAbbreviatedTemplate(DeclarationSyntax syntax, InitDeclaratorSyntax declarator)
    {
        ParameterListSyntax? list = FindParameterList(declarator.Declarator);
        if (list is null || AddPlaceholders([], list).IsEmpty)
            return false;

        DeclareFunctionTemplate(new TemplateDefinition([], null, syntax, _scope), declarator);
        return true;
    }

    private void DeclareFunctionTemplate(TemplateDefinition definition, InitDeclaratorSyntax declarator)
    {
        definition = definition with { Parameters = AddPlaceholders(definition.Parameters, FindParameterList(declarator.Declarator)) };
        if (IsDeductionGuide(definition.Declaration))
        {
            DeclareDeductionGuide(definition, declarator);
            return;
        }

        if (BindTemplatePattern(definition, declarator) is not (SpecifierInfo specifiers, DeclaratorInfo info))
            return;

        FunctionSymbol? function = DeclareFunction(declarator, specifiers, info, definition.Declaration is FunctionDefinitionSyntax, new FunctionTemplate(definition));
        if (function is not null && specifiers.IsFriend)
            _class?.Symbol.Friends.Add(function);
    }

    /// <summary>Binds the signature of a function template to the types arguments are deduced from</summary>
    private (SpecifierInfo Specifiers, DeclaratorInfo Info)? BindTemplatePattern(TemplateDefinition definition, InitDeclaratorSyntax declarator)
    {
        Scope scope = DeclareArguments(definition, GetPatternArguments(definition.Parameters));
        ImmutableArray<SpecifierSyntax> syntax = GetSpecifiers(definition.Declaration);

        // What a pattern cannot know is no error, so problems count only when there is no function in the end
        List<C.SemanticDiagnostic> diagnostics = _diagnostics;
        _diagnostics = [];
        (SpecifierInfo specifiers, DeclaratorInfo info) = BindPattern(scope, () =>
        {
            SpecifierInfo specifiers = BindSpecifiers(syntax);
            return (specifiers, BindDeclarator(declarator.Declarator, specifiers));
        });
        List<C.SemanticDiagnostic> problems = _diagnostics;
        _diagnostics = diagnostics;

        if (info.HasErrors || info.Type.Type is not FunctionTypeSymbol)
        {
            _diagnostics.AddRange(problems);
            if (problems.Count == 0)
                Report(declarator, "Expected a function.");
            DeclareError(info.Name);
            return null;
        }

        return (specifiers, info);
    }

    // Two templates that differ in what a pattern leaves open are the same only if one of them completes the other
    private static bool AreSameTemplates(FunctionSymbol first, FunctionSymbol second)
    {
        if (first.Template is null || second.Template is null)
            return first.Template is null && second.Template is null;

        TemplateDefinition left = first.Template.Definition, right = second.Template.Definition;
        if (left.Parameters.Length != right.Parameters.Length || first.FunctionType.ReturnType != second.FunctionType.ReturnType)
            return false;
        if (left.Parameters.Zip(right.Parameters).Any(static pair => pair.First.ParameterKind != pair.Second.ParameterKind || pair.First.IsPack != pair.Second.IsPack))
            return false;

        bool isOpen = IsOpenType(first.FunctionType) || IsOpen(first, left) || IsOpen(second, right);
        return !isOpen || (first.Template.Body is null) != (second.Template.Body is null);

        static bool IsOpen(FunctionSymbol function, TemplateDefinition definition)
            => definition.Syntax?.RequiresClause is not null
                || FindDeclarator(definition.Declaration)?.RequiresClause is not null
                || definition.Parameters.Any(static parameter => parameter.Constraint is not null || (parameter.ValueSyntax is ParameterSyntax syntax && syntax.Declarator is null));
    }

    // Parameters and arguments

    private TemplateParameterTypeSymbol GetParameterType(TemplateParameterSymbol parameter)
    {
        if (!_parameterTypes.TryGetValue((parameter.Ordinal, parameter.IsPack), out TemplateParameterTypeSymbol? type))
            _parameterTypes.Add((parameter.Ordinal, parameter.IsPack), type = new TemplateParameterTypeSymbol(parameter.Name.Length == 0 ? "auto" : parameter.Name, parameter.Ordinal, parameter.IsPack));
        return type;
    }

    private ImmutableArray<TemplateArgument> GetPatternArguments(ImmutableArray<TemplateParameterSymbol> parameters)
        => [.. parameters.Select(parameter => parameter.ParameterKind == TemplateParameterKind.Type
            ? TemplateArgument.FromType(new QualifiedType(GetParameterType(parameter)))
            : TemplateArgument.FromParameter(GetParameterType(parameter)))];

    /// <summary>Opens a scope in which the names of the parameters mean the arguments given so far</summary>
    private static Scope DeclareArguments(TemplateDefinition definition, ImmutableArray<TemplateArgument> arguments)
    {
        var scope = new Scope(ScopeKind.Template, definition.Scope);
        for (int i = 0; i < arguments.Length; i++)
        {
            TemplateParameterSymbol parameter = definition.Parameters[i];
            Symbol symbol = MakeArgumentSymbol(parameter, arguments[i]);
            if (parameter.Placeholder is not null)
                (scope.Placeholders ??= []).Add(parameter.Placeholder, symbol);
            else if (parameter.Name.Length != 0)
                scope.Declare(parameter.Name, symbol);
        }

        return scope;
    }

    private static Symbol MakeArgumentSymbol(TemplateParameterSymbol parameter, TemplateArgument argument)
    {
        string name = parameter.Name;
        switch (argument.Kind)
        {
            case TemplateArgumentKind.Type:
                return new TypeAliasSymbol(name, argument.Type);

            case TemplateArgumentKind.Value:
                return new TemplateValueSymbol(name, argument.Type, argument.Value);

            case TemplateArgumentKind.Address:
                return new TemplateValueSymbol(name, argument.Type, null, (TypedSymbol)argument.Symbol!);

            case TemplateArgumentKind.Template:
                return argument.Symbol!;

            case TemplateArgumentKind.Pack:
                return new ParameterPackSymbol(name, [.. argument.Elements.Select(element => MakeArgumentSymbol(parameter, element))]);

            case TemplateArgumentKind.Parameter:
                return parameter.ParameterKind == TemplateParameterKind.Template ? argument.Type.Type : new TemplateValueSymbol(name, argument.Type, null);

            case TemplateArgumentKind.Expansion when argument.Elements[0].Kind == TemplateArgumentKind.Type:
                return new TypeAliasSymbol(name, new QualifiedType(new PackExpansionTypeSymbol(argument.Elements[0].Type)));

            case TemplateArgumentKind.Expansion when argument.Elements[0].Kind == TemplateArgumentKind.Parameter:
                return new TemplateValueSymbol(name, new QualifiedType(new PackExpansionTypeSymbol(argument.Elements[0].Type)), null);

            default:
                return new TemplateValueSymbol(name, TypeCatalog.Error, null);
        }
    }

    /// <summary>Repeats a pattern for every element of the packs it names</summary>
    private ImmutableArray<T> ExpandPack<T>(SyntaxNode syntax, Func<T> bind, out bool isPattern)
    {
        PackExpansion? outer = _expansion;
        var expansion = new PackExpansion();
        _expansion = expansion;
        isPattern = false;
        var results = ImmutableArray.CreateBuilder<T>();
        do
        {
            int count = _diagnostics.Count;
            T result = bind();
            if (expansion.Count is null)
            {
                isPattern = _isPattern;
                if (isPattern)
                    results.Add(result);
                else if (_diagnostics.Count == count)
                    Report(syntax, "There is no parameter pack to expand here.");
                break;
            }

            // The first round is what finds out that there are no elements
            if (expansion.Count == 0)
                _diagnostics.RemoveRange(count, _diagnostics.Count - count);
            else
                results.Add(result);
            expansion.Index++;
        }
        while (expansion.Index < expansion.Count);

        _expansion = outer;
        return results.ToImmutable();
    }

    private Symbol SelectElement(NameSyntax? syntax, ParameterPackSymbol pack)
    {
        if (_expansion is null)
        {
            Report(syntax, $"The parameter pack '{pack.Name}' has to be expanded.");
            return new ErrorSymbol(pack.Name);
        }

        _expansion.Count ??= pack.Elements.Length;
        if (_expansion.Count != pack.Elements.Length)
            Report(syntax, "The expanded parameter packs differ in length.");
        return _expansion.Index < pack.Elements.Length ? pack.Elements[_expansion.Index] : new ErrorSymbol(pack.Name);
    }

    private Symbol? FindPlaceholder(SpecifierSyntax syntax)
    {
        for (Scope? scope = _scope; scope is not null; scope = scope.Parent)
        {
            if (scope.Placeholders?.TryGetValue(syntax, out Symbol? symbol) == true)
                return symbol is ParameterPackSymbol pack ? SelectElement(null, pack) : symbol;
        }

        return null;
    }

    private ImmutableArray<TemplateArgument>? BindTemplateArguments(ImmutableArray<ExpressionSyntax> syntax)
    {
        var arguments = ImmutableArray.CreateBuilder<TemplateArgument>(syntax.Length);
        bool hasErrors = false;
        foreach (ExpressionSyntax argument in syntax)
        {
            if (argument is not PackExpansionSyntax expansion)
            {
                Add(BindTemplateArgument(argument));
                continue;
            }

            foreach (TemplateArgument? element in ExpandPack(argument, () => BindTemplateArgument(expansion.Pattern), out bool isPattern))
                Add(isPattern && element is not null ? TemplateArgument.Expand(element) : element);
        }

        return hasErrors ? null : arguments.ToImmutable();

        void Add(TemplateArgument? argument)
        {
            hasErrors |= argument is null;
            if (argument is not null)
                arguments.Add(argument);
        }
    }

    private TemplateArgument? BindTemplateArgument(ExpressionSyntax syntax)
    {
        NameSyntax? name = syntax switch
        {
            TypeIdSyntax typeId when typeId.Declarator is null && typeId.Specifiers is [NamedTypeSpecifierSyntax named] => named.Name,
            NameSyntax plain and not DecltypeNameSyntax => plain,
            _ => null,
        };
        if (name is not null)
        {
            NameResult result = LookupName(name);
            if (result.HasErrors)
                return null;

            switch (result.Symbols)
            {
                case [ClassTemplateSymbol or AliasTemplateSymbol]: return TemplateArgument.FromTemplate(result.Symbols[0]);
                case [TemplateParameterTypeSymbol parameter]: return TemplateArgument.FromParameter(parameter);
                case [TemplateValueSymbol unknown] when unknown.Value is null && unknown.Target is null && unknown.Type.Type is TemplateParameterTypeSymbol parameter: return TemplateArgument.FromParameter(parameter);
                case [TemplateValueSymbol unknown] when unknown.Type.Type is PackExpansionTypeSymbol pack && pack.Pattern.Type is TemplateParameterTypeSymbol parameter:
                    return TemplateArgument.Expand(TemplateArgument.FromParameter(parameter));
                case [DependentTypeSymbol] when syntax is NameSyntax: return TemplateArgument.Unknown;
                case [_, ..] when result.Symbols.All(IsTypeName): return FromType(UseType(name, result));
            }
        }
        else if (TryBindTypeOperand(syntax) is QualifiedType type)
        {
            return FromType(type);
        }

        if (_isPattern)
        {
            BoundExpression pattern = Try(() => ToRValue(BindExpression(syntax)), out bool hasErrors);
            return !hasErrors && !pattern.HasErrors && pattern.ConstantValue is ConstantValue known ? TemplateArgument.FromValue(pattern.Type, known) : TemplateArgument.Unknown;
        }

        BoundExpression value = BindExpression(syntax);
        if (value is BoundOverloadGroup group && GetOnlyFunction(group) is null)
            return TemplateArgument.FromGroup(group);

        value = ResolveGroup(value);
        BoundExpression target = value is BoundUnaryExpression address && address.Operator == UnaryOperatorKind.AddressOf ? address.Operand : value;
        if (target is BoundSymbolExpression symbol && symbol.ConstantValue is null && (symbol.Symbol is FunctionSymbol || (symbol.Symbol is VariableSymbol variable && !variable.IsAutomatic)))
            return TemplateArgument.FromAddress((TypedSymbol)symbol.Symbol, symbol.Symbol.Type);

        value = EvaluateConstant(ToRValue(ConvertClassOperand(value, static type => type.IsScalar)));
        if (value.HasErrors)
            return null;
        if (value is BoundMemberPointer member)
            return TemplateArgument.FromAddress(member.Member, member.Type);
        if (value.ConstantValue is ConstantValue constant)
            return TemplateArgument.FromValue(value.Type, constant);

        Report(syntax, "A template argument has to be a type or a constant expression.");
        return null;

        static TemplateArgument? FromType(QualifiedType type) => type.Type switch
        {
            ErrorTypeSymbol => null,
            PackExpansionTypeSymbol pack => TemplateArgument.Expand(TemplateArgument.FromType(pack.Pattern)),
            _ => TemplateArgument.FromType(type),
        };
    }

    private static ImmutableArray<TemplateArgument> Flatten(ImmutableArray<TemplateArgument> arguments)
        => arguments.Any(static argument => argument.Kind == TemplateArgumentKind.Pack)
            ? [.. arguments.SelectMany(static argument => argument.Kind == TemplateArgumentKind.Pack ? Flatten(argument.Elements) : [argument])]
            : arguments;

    /// <summary>Fits arguments to the parameters of a template, so that there is exactly one for each of them</summary>
    private ImmutableArray<TemplateArgument>? NormalizeArguments(SyntaxNode? syntax, TemplateDefinition definition, ImmutableArray<TemplateArgument> given)
    {
        given = Flatten(given);
        var arguments = ImmutableArray.CreateBuilder<TemplateArgument>(definition.Parameters.Length);
        int next = 0;
        foreach (TemplateParameterSymbol parameter in definition.Parameters)
        {
            if (parameter.IsPack)
            {
                var elements = ImmutableArray.CreateBuilder<TemplateArgument>();
                for (; next < given.Length; next++)
                {
                    if (ConvertArgument(syntax, definition, parameter, given[next], arguments) is not TemplateArgument element)
                        return null;
                    elements.Add(element);
                }

                arguments.Add(TemplateArgument.FromPack(elements.ToImmutable()));
                continue;
            }

            TemplateArgument? argument;
            if (next < given.Length)
            {
                // An expansion in a pattern can stand for any number of arguments
                argument = given[next].Kind == TemplateArgumentKind.Expansion ? TemplateArgument.Unknown : ConvertArgument(syntax, definition, parameter, given[next++], arguments);
            }
            else if (parameter.Default is not null)
            {
                argument = BindDefault(syntax, definition, parameter, arguments.ToImmutable());
            }
            else
            {
                Report(syntax, "There are fewer template arguments than the template needs.");
                return null;
            }

            if (argument is null)
                return null;
            arguments.Add(argument);
        }

        if (next < given.Length && given[next].Kind != TemplateArgumentKind.Expansion)
        {
            Report(syntax, "There are more template arguments than the template takes.");
            return null;
        }

        return arguments.ToImmutable();
    }

    private TemplateArgument? BindDefault(SyntaxNode? syntax, TemplateDefinition definition, TemplateParameterSymbol parameter, ImmutableArray<TemplateArgument> arguments)
        => BindIn(DeclareArguments(definition, arguments), () => BindTemplateArgument(parameter.Default!)) is TemplateArgument argument
            ? ConvertArgument(syntax, definition, parameter, argument, arguments)
            : null;

    private TemplateArgument? ConvertArgument(SyntaxNode? syntax, TemplateDefinition definition, TemplateParameterSymbol parameter, TemplateArgument argument, IReadOnlyList<TemplateArgument> previous)
    {
        if (argument.Kind == TemplateArgumentKind.Expansion)
        {
            return ConvertArgument(syntax, definition, parameter, argument.Elements[0], previous) is TemplateArgument pattern ? TemplateArgument.Expand(pattern) : null;
        }

        if (argument.Kind == TemplateArgumentKind.Unknown)
            return argument;

        switch (parameter.ParameterKind)
        {
            case TemplateParameterKind.Type when argument.Kind == TemplateArgumentKind.Type:
                return argument;

            case TemplateParameterKind.Template when argument.Kind is TemplateArgumentKind.Template or TemplateArgumentKind.Parameter:
                return argument;

            // Inside of a class its name stands for the class and its template
            case TemplateParameterKind.Template when argument.Type.Type is ClassSymbol @class && @class.Template is ClassTemplateSymbol template:
                return TemplateArgument.FromTemplate(template);

            case TemplateParameterKind.Value when argument.Kind is TemplateArgumentKind.Parameter:
                return argument;

            case TemplateParameterKind.Value when argument.Kind is TemplateArgumentKind.Value or TemplateArgumentKind.Address or TemplateArgumentKind.Overloads:
                return ConvertValueArgument(syntax, definition, parameter, argument, previous);

            default:
                Report(syntax, $"The template argument '{argument}' is not {parameter.ParameterKind switch
                {
                    TemplateParameterKind.Type => "a type",
                    TemplateParameterKind.Value => "a value",
                    _ => "a template",
                }}.");
                return null;
        }
    }

    private TemplateArgument? ConvertValueArgument(SyntaxNode? syntax, TemplateDefinition definition, TemplateParameterSymbol parameter, TemplateArgument argument, IReadOnlyList<TemplateArgument> previous)
    {
        QualifiedType type = BindIn(DeclareArguments(definition, [.. previous]), () =>
        {
            ParameterSyntax value = parameter.ValueSyntax!;
            SpecifierInfo specifiers = BindSpecifiers(value.Specifiers);
            return _types.Decay(BindDeclarator(value.Declarator, specifiers).Type);
        });
        if (type.Type.IsError)
            return null;
        if (argument.Group is BoundOverloadGroup group)
        {
            if (FindGroupTarget(group, type) is not FunctionSymbol chosen)
            {
                Report(syntax, $"No overload of '{group.Name}' matches '{type}'.");
                return null;
            }

            argument = TemplateArgument.FromAddress(chosen, chosen.HasThis ? _types.MemberPointerTo(chosen.ContainingClass!, chosen.Type) : chosen.Type);
        }

        if (type.Type.IsDependent || ContainsPlaceholder(type))
        {
            return argument.Kind == TemplateArgumentKind.Address && argument.Symbol is TypedSymbol target && !type.Type.IsReference && !TemplateArgument.IsNonstaticMember(target)
                ? TemplateArgument.FromAddress(target, _types.PointerTo(target.Type))
                : argument;
        }

        if (argument.Kind == TemplateArgumentKind.Address)
        {
            var target = (TypedSymbol)argument.Symbol!;
            if (TemplateArgument.IsNonstaticMember(target) && Classify(new BoundMemberPointer(syntax, target, argument.Type), type, allowUser: false).Exists && !type.Type.IsBool)
                return TemplateArgument.FromAddress(target, type.Unqualified);

            QualifiedType referred = (type.Type as ReferenceTypeSymbol)?.ReferredType ?? (type.Type as PointerTypeSymbol)?.PointeeType ?? type;
            bool isMatch = ReferenceEquals(referred.Type, target.Type.Type)
                || (target.Type.Type is FunctionTypeSymbol function && ReferenceEquals(_types.WithNoexcept(function, false), referred.Type));
            if (isMatch)
                return TemplateArgument.FromAddress(target, type);
        }
        else if (Classify(new BoundLiteral(syntax, argument.Type, argument.Value!.Value), type, allowUser: false).Exists || (argument.Type.Type.IsNullPointer && type.Type is PointerTypeSymbol or MemberPointerTypeSymbol))
        {
            if (ReferenceEquals(argument.Type.Type, type.Type))
                return argument;

            ConstantValue value = argument.Value!.Value;
            ConstantValue? converted = type.Type.IsBool ? ConstantValue.FromBool(!value.IsZero) : type.Type is PointerTypeSymbol or MemberPointerTypeSymbol ? value : FoldConversion(value, argument.Type.Type, type.Type);
            if (converted is ConstantValue result && (type.Type is PointerTypeSymbol or MemberPointerTypeSymbol || result.IsFloating != value.IsFloating
                || value.IsFloating || ToBigInteger(value, argument.Type.Type) == ToBigInteger(result, type.Type)))
            {
                return TemplateArgument.FromValue(type, result);
            }
        }

        Report(syntax, $"The template argument '{argument}' does not fit '{type}'.");
        return null;
    }

    // Names with arguments

    /// <summary>Applies template arguments to what a name in front of them refers to</summary>
    private NameResult ApplyArguments(TemplateNameSyntax syntax, NameResult result)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (result.HasErrors || result.Symbols is [ErrorSymbol, ..])
            return result;

        NameResult failure = result with { Symbols = [], HasErrors = true };
        if (BindTemplateArguments(syntax.Arguments) is not ImmutableArray<TemplateArgument> given)
            return failure;

        // The arguments of a call can still lead to a function
        if (result.Symbols.IsEmpty)
        {
            return result.Name switch
            {
                "__make_integer_seq" => MakeSequence(),
                "__type_pack_element" => SelectType(),
                _ => result with { Arguments = given },
            };
        }

        switch (result.Symbols[0])
        {
            case FunctionSymbol:
                ImmutableArray<Symbol> functions = [.. result.Symbols.Where(static symbol => symbol is FunctionSymbol function && function.IsTemplate)];
                if (functions.IsEmpty)
                    Report(syntax, $"'{result.Name}' is not a template.");
                return functions.IsEmpty ? failure : result with { Symbols = functions, Arguments = given };

            case ClassSymbol @class when @class.Template is ClassTemplateSymbol template:
                return Use(Specialize(syntax, template, given));

            case ClassTemplateSymbol template:
                return Use(Specialize(syntax, template, given));

            case TemplateParameterTypeSymbol parameter:
                return Use(GetDependentClass(parameter, given));

            case DependentTypeSymbol dependent:
                return Use(dependent);

            case AliasTemplateSymbol alias:
                return Use(BindAlias(syntax, alias, given));

            case VariableTemplateSymbol variable:
                return Use(SpecializeVariable(syntax, variable, given));

            case ConceptSymbol concept:
                if (NormalizeArguments(syntax, concept.Definition, given) is not ImmutableArray<TemplateArgument> arguments)
                    return failure;
                return Use(arguments.Any(static argument => argument.IsDependent)
                    ? new TemplateValueSymbol(concept.Name, TypeCatalog.Error, null)
                    : new TemplateValueSymbol(concept.Name, TypeCatalog.Bool, ConstantValue.FromBool(IsSatisfied(concept, arguments))));

            default:
                Report(syntax, $"'{result.Name}' is not a template.");
                return failure;
        }

        NameResult Use(Symbol? symbol) => symbol is null ? failure : result with { Symbols = [symbol] };

        // Gives a template the numbers from zero up to a count
        NameResult MakeSequence()
        {
            given = Flatten(given);
            if (given.Any(static argument => argument.IsDependent))
                return Use(new DependentTypeSymbol(result.Name, null));
            if (given is [TemplateArgument sequence, TemplateArgument type, TemplateArgument count] && sequence.Symbol is ClassTemplateSymbol template
                && type.Kind == TemplateArgumentKind.Type && count.Value is ConstantValue length && length.Integer >= 0 && length.Integer < 1 << 20)
            {
                return Use(Specialize(syntax, template, [type, .. Enumerable.Range(0, (int)length.Integer).Select(index => TemplateArgument.FromValue(type.Type, ConstantValue.FromInteger(index)))]));
            }

            Report(syntax, "Expected a template, a type and a count.");
            return failure;
        }

        NameResult SelectType()
        {
            given = Flatten(given);
            if (given.Any(static argument => argument.IsDependent))
                return Use(new DependentTypeSymbol(result.Name, null));
            if (given is [TemplateArgument index, ..] && index.Value is ConstantValue position && position.Integer >= 0 && position.Integer < given.Length - 1)
                return Use(new TypeAliasSymbol(result.Name, given[(int)position.Integer + 1].Type));

            Report(syntax, "The index is outside of the types.");
            return failure;
        }
    }

    private DependentClassTypeSymbol GetDependentClass(Symbol template, ImmutableArray<TemplateArgument> arguments)
    {
        if (!_dependentClasses.TryGetValue(template, out Dictionary<ImmutableArray<TemplateArgument>, DependentClassTypeSymbol>? classes))
            _dependentClasses.Add(template, classes = new(TemplateArgumentsComparer.Instance));
        if (!classes.TryGetValue(arguments, out DependentClassTypeSymbol? type))
            classes.Add(arguments, type = new DependentClassTypeSymbol(template, arguments));
        return type;
    }

    private DependentTypeSymbol GetDependentMember(TypeSymbol? qualifier, string name)
    {
        if (!_dependentTypes.TryGetValue((qualifier, name), out DependentTypeSymbol? type))
            _dependentTypes.Add((qualifier, name), type = new DependentTypeSymbol(name, qualifier));
        return type;
    }

    private QualifiedType GetDependentArray(QualifiedType element, TemplateParameterTypeSymbol? length)
    {
        if (!_dependentArrays.TryGetValue((element, length), out DependentArrayTypeSymbol? type))
            _dependentArrays.Add((element, length), type = new DependentArrayTypeSymbol(element, length));
        return new QualifiedType(type);
    }

    private QualifiedType GetPackType(QualifiedType pattern)
    {
        if (!_packTypes.TryGetValue(pattern, out PackExpansionTypeSymbol? type))
            _packTypes.Add(pattern, type = new PackExpansionTypeSymbol(pattern));
        return new QualifiedType(type);
    }

    private Symbol? BindAlias(SyntaxNode? syntax, AliasTemplateSymbol alias, ImmutableArray<TemplateArgument> given)
    {
        TemplateDefinition definition = alias.Definition;
        if (NormalizeArguments(syntax, definition, given) is not ImmutableArray<TemplateArgument> arguments)
            return null;

        TypeIdSyntax body = ((AliasDeclarationSyntax)definition.Declaration).Type;
        if (arguments.Any(static argument => argument.IsDependent))
        {
            QualifiedType pattern = Try(() => BindPattern(DeclareArguments(definition, arguments), () => BindTypeId(body)), out _);

            // An alias that drops an argument still fails when the argument does not exist
            return new TypeAliasSymbol(alias.Name, pattern.Type.IsDependent ? pattern : new QualifiedType(new DependentTypeSymbol(alias.Name, null)));
        }

        if (!alias.Types.TryGetValue(arguments, out QualifiedType type))
        {
            if (!AreConstraintsSatisfied(definition, arguments))
            {
                Report(syntax, $"The constraints of '{alias.QualifiedName}{TemplateArgument.Format(arguments)}' are not satisfied.");
                return null;
            }

            int count = _diagnostics.Count;
            type = TypeCatalog.Error;
            Instantiate(alias, syntax, DeclareArguments(definition, arguments), () => type = BindTypeId(body));
            if (type.Type.IsError)
            {
                if (_diagnostics.Count == count)
                    Report(syntax, $"'{alias.QualifiedName}{TemplateArgument.Format(arguments)}' is not a type.");
                return null;
            }

            alias.Types[arguments] = type;
        }

        return new TypeAliasSymbol(alias.Name, type) { ContainingSymbol = alias.ContainingSymbol, Accessibility = alias.Accessibility };
    }

    // Classes

    private TypeSymbol? Specialize(SyntaxNode? syntax, ClassTemplateSymbol template, ImmutableArray<TemplateArgument> given)
    {
        if (NormalizeArguments(syntax, template.Definition, given) is not ImmutableArray<TemplateArgument> arguments)
            return null;
        if (arguments.Any(static argument => argument.IsDependent))
            return GetDependentClass(template, arguments);
        if (template.Classes.TryGetValue(arguments, out ClassSymbol? @class))
            return @class;

        if (!AreConstraintsSatisfied(template.Definition, arguments))
        {
            Report(syntax, $"The constraints of '{template.QualifiedName}{TemplateArgument.Format(arguments)}' are not satisfied.");
            return null;
        }

        return MakeSpecialization(template, arguments);
    }

    private static ClassSymbol MakeSpecialization(ClassTemplateSymbol template, ImmutableArray<TemplateArgument> arguments)
    {
        var @class = new ClassSymbol(template.Name, template.ClassKind, template.ContainingSymbol!, template.Definition.Scope)
        {
            Template = template,
            TemplateArguments = arguments,
            Accessibility = template.Accessibility,
            DeclaringSyntax = template.DeclaringSyntax,
            IsPending = true,
        };
        template.Classes.Add(arguments, @class);
        return @class;
    }

    /// <summary>Binds a class from its template if it has not been needed so far</summary>
    private void EnsureComplete(TypeSymbol type, SyntaxNode? syntax = null)
    {
        while (type is ArrayTypeSymbol array)
            type = array.ElementType.Type;
        if (type is not ClassSymbol @class || !@class.IsPending || @class.IsBeingDefined)
            return;

        ClassTemplateSymbol template = @class.Template!;
        (TemplateDefinition definition, ImmutableArray<TemplateArgument> arguments, List<TemplateDefinition> members) = (template.Definition, @class.TemplateArguments, template.Members);
        if (ChoosePartial(syntax, template.PartialSpecializations, @class.TemplateArguments, template.Definition) is (PartialSpecialization specialized, ImmutableArray<TemplateArgument> deduced))
            (definition, arguments, members) = (specialized.Definition, deduced, specialized.Members);
        if (FindClassSpecifier(definition) is not ClassSpecifierSyntax specifier)
            return;

        @class.IsPending = false;
        @class.Definition = definition;
        @class.DefinitionArguments = arguments;
        Scope scope = DeclareArguments(definition, arguments);
        @class.Scope.Parent = scope;

        // Problems inside of the class are errors even where a failed deduction is none
        List<C.SemanticDiagnostic> diagnostics = _diagnostics;
        _diagnostics = _allDiagnostics;
        Instantiate(@class, syntax, scope, () => DefineClass(specifier, @class));
        foreach (TemplateDefinition member in members.ToArray())
            BindOuterMember(member, @class);
        _diagnostics = diagnostics;
    }

    /// <summary>Finds the partial specialization that is the closest match for some arguments</summary>
    private (PartialSpecialization, ImmutableArray<TemplateArgument>)? ChoosePartial(
        SyntaxNode? syntax,
        List<PartialSpecialization> specializations,
        ImmutableArray<TemplateArgument> arguments,
        TemplateDefinition primary)
    {
        var matches = new List<(PartialSpecialization Specialization, ImmutableArray<TemplateArgument> Arguments)>();
        foreach (PartialSpecialization specialization in specializations)
        {
            if (MatchPartial(specialization, arguments, primary) is ImmutableArray<TemplateArgument> deduced)
                matches.Add((specialization, deduced));
        }

        if (matches.Count == 0)
            return null;
        foreach ((PartialSpecialization, ImmutableArray<TemplateArgument>) match in matches)
        {
            if (matches.TrueForAll(other => ReferenceEquals(other.Specialization, match.Item1) || IsMoreSpecialized(match.Item1, other.Specialization)))
                return match;
        }

        Report(syntax, $"Several partial specializations match '{TemplateArgument.Format(arguments)}'.");
        return matches[0];
    }

    private ImmutableArray<TemplateArgument>? MatchPartial(PartialSpecialization specialization, ImmutableArray<TemplateArgument> arguments, TemplateDefinition primary)
    {
        TemplateDefinition definition = specialization.Definition;
        var deduction = new Deduction(definition.Parameters.Length);
        if (!MatchArguments(deduction, specialization.Arguments, arguments))
            return null;

        ImmutableArray<TemplateArgument>? deduced = Try(() => FinishDeduction(definition, deduction), out bool hasErrors);
        if (hasErrors || deduced is not ImmutableArray<TemplateArgument> result)
            return null;

        // What the pattern leaves open only shows once the parameters are known
        if (specialization.Arguments.Any(IsOpen) && GetPartialName(definition) is TemplateNameSyntax name)
        {
            ImmutableArray<TemplateArgument>? actual = Try(() => BindIn(DeclareArguments(definition, result), () => BindTemplateArguments(name.Arguments) is ImmutableArray<TemplateArgument> given
                ? NormalizeArguments(name, primary, given)
                : null), out hasErrors);
            if (hasErrors || actual is null || !actual.Value.AsSpan().SequenceEqual(arguments.AsSpan()))
                return null;
        }

        return AreConstraintsSatisfied(definition, result) ? result : null;

    }

    // Tests for patterns that leave out a part they cannot express
    private static bool IsOpen(TemplateArgument argument) => argument.Kind switch
    {
        TemplateArgumentKind.Unknown => true,
        TemplateArgumentKind.Type => IsOpenType(argument.Type.Type),
        TemplateArgumentKind.Pack or TemplateArgumentKind.Expansion => argument.Elements.Any(IsOpen),
        _ => false,
    };

    private static bool IsOpenType(TypeSymbol type) => type switch
    {
        DependentTypeSymbol => true,
        DependentClassTypeSymbol @class => @class.Arguments.Any(IsOpen),
        DependentArrayTypeSymbol array => array.Length is null || IsOpenType(array.ElementType.Type),
        PackExpansionTypeSymbol pack => IsOpenType(pack.Pattern.Type),
        PointerTypeSymbol pointer => IsOpenType(pointer.PointeeType.Type),
        MemberPointerTypeSymbol member => IsOpenType(member.ClassType) || IsOpenType(member.MemberType.Type),
        ReferenceTypeSymbol reference => IsOpenType(reference.ReferredType.Type),
        ArrayTypeSymbol array => IsOpenType(array.ElementType.Type),
        FunctionTypeSymbol function => IsOpenType(function.ReturnType.Type) || function.ParameterTypes.Any(static parameter => IsOpenType(parameter.Type)),
        _ => false,
    };

    private static TemplateNameSyntax? GetPartialName(TemplateDefinition definition)
        => (FindClassSpecifier(definition)?.Name ?? FindName(FindDeclarator(definition.Declaration)?.Declarator)) as TemplateNameSyntax;

    // Variables

    private Symbol? SpecializeVariable(SyntaxNode? syntax, VariableTemplateSymbol template, ImmutableArray<TemplateArgument> given)
    {
        if (NormalizeArguments(syntax, template.Definition, given) is not ImmutableArray<TemplateArgument> arguments)
            return null;
        if (arguments.Any(static argument => argument.IsDependent))
            return new TemplateValueSymbol(template.Name, TypeCatalog.Error, null);
        if (template.Variables.TryGetValue(arguments, out Symbol? known))
            return known;

        TemplateDefinition definition = template.Definition;
        ImmutableArray<TemplateArgument> deduced = arguments;
        if (ChoosePartial(syntax, template.PartialSpecializations, arguments, template.Definition) is (PartialSpecialization specialized, ImmutableArray<TemplateArgument> matched))
            (definition, deduced) = (specialized.Definition, matched);
        if (!AreConstraintsSatisfied(template.Definition, arguments))
        {
            Report(syntax, $"The constraints of '{template.QualifiedName}{TemplateArgument.Format(arguments)}' are not satisfied.");
            return null;
        }

        template.Variables.Add(arguments, new ErrorSymbol(template.Name));
        Instantiate(template, syntax, DeclareArguments(definition, deduced), () => DefineVariable(template, arguments, definition.Declaration, isInline: true));
        return template.Variables[arguments];
    }

    private void DefineVariable(VariableTemplateSymbol template, ImmutableArray<TemplateArgument> arguments, DeclarationSyntax declaration, bool isInline)
    {
        InitDeclaratorSyntax declarator = FindDeclarator(declaration)!;
        SpecifierInfo specifiers = BindSpecifiers(GetSpecifiers(declaration));
        DeclaratorInfo info = BindDeclarator(declarator.Declarator, specifiers);
        if (info.HasErrors)
            return;

        QualifiedType type = specifiers.IsConstexpr ? _types.Qualify(info.Type, TypeQualifiers.Const) : info.Type;
        var variable = new VariableSymbol(template.Name, type)
        {
            ContainingSymbol = template.ContainingSymbol,
            DeclaringSyntax = declarator,
            Accessibility = template.Accessibility,
            StorageClass = specifiers.StorageClass,
            TemplateArguments = arguments,
            IsInline = isInline || specifiers.IsInline,
            IsConstexpr = specifiers.IsConstexpr,
            IsThreadLocal = specifiers.IsThreadLocal,
            Alignment = specifiers.Alignment,
            IsDefined = true,
        };
        template.Variables[arguments] = variable;
        _variables.Add(new BoundVariableDeclaration(declarator, variable, BindVariableInitializer(declarator, variable)));
    }

    // Functions

    /// <summary>Declares the function a template gives for some arguments, or gives null when they do not fit</summary>
    private FunctionSymbol? InstantiateFunction(FunctionSymbol template, ImmutableArray<TemplateArgument> arguments)
    {
        FunctionTemplate source = template.Template!;
        if (source.Functions.TryGetValue(arguments, out FunctionSymbol? function))
            return function;

        // A signature that depends on itself does not fit either
        source.Functions.Add(arguments, null);
        TemplateDefinition definition = source.Definition;
        if (!AreConstraintsSatisfied(definition, arguments))
            return null;

        Scope? parameterScope = null;
        function = Try(() =>
        {
            FunctionSymbol? result = null;
            Instantiate(template, template.DeclaringSyntax, DeclareArguments(definition, arguments), () =>
            {
                _isUnevaluated = true;
                result = BindSignature(template, definition, out parameterScope);
                if (result is not null && FindDeclarator(definition.Declaration)?.RequiresClause is RequiresClauseSyntax clause
                    && !BindIn(parameterScope!, () => IsConstraintSatisfied(clause.Constraint)))
                {
                    result = null;
                }
            });
            return result;
        }, out bool hasErrors);
        if (function is null || hasErrors)
            return null;

        function.PrimaryTemplate = template;
        function.TemplateArguments = arguments;
        function.IsInline = true;
        function.IsDeleted = (definition.Declaration as FunctionDefinitionSyntax)?.Body is SpecialFunctionBodySyntax body && body.Keyword.Kind == SyntaxKind.DeleteKeyword;
        if (template.InheritedFrom is FunctionSymbol origin && InstantiateFunction(origin, arguments) is FunctionSymbol inherited)
            MakeInherited(function, inherited);
        else
            function.PendingBody = () => BindTemplateBody(function, source, parameterScope!);
        source.Functions[arguments] = function;
        return function;
    }

    private FunctionSymbol? BindSignature(FunctionSymbol template, TemplateDefinition definition, out Scope? parameterScope)
    {
        parameterScope = null;
        InitDeclaratorSyntax declarator = FindDeclarator(definition.Declaration)!;
        if (template.Template!.IsGuide)
            return BindGuide(template.Name, definition, declarator);

        SpecifierInfo specifiers = BindSpecifiers(GetSpecifiers(definition.Declaration));
        DeclaratorInfo info = BindDeclarator(declarator.Declarator, specifiers);
        if (info.HasErrors || info.Type.Type is not FunctionTypeSymbol)
            return null;

        parameterScope = info.ParameterScope;
        FunctionSymbol? function = CreateFunction(declarator, specifiers, info, isDefinition: true, GetMemberScope(template.ContainingSymbol)!);

        // A constructor that takes its own class by value would need itself for the argument
        if (function is not null && function.IsConstructor && function.RequiredParameterCount == 1 && ReferenceEquals(function.Parameters[0].Type.Type, function.ContainingClass))
            return null;
        if (function is not null)
        {
            function.Accessibility = template.Accessibility;
            function.SpecialMember = SpecialMember.None;
            function.IsStatic = template.IsStatic;
            function.IsConstexpr |= template.IsConstexpr;
            function.IsHiddenFriend = template.IsHiddenFriend;
        }

        return function;
    }

    private void BindTemplateBody(FunctionSymbol function, FunctionTemplate source, Scope parameterScope)
    {
        if (source.Body is not TemplateDefinition definition || definition.Declaration is not FunctionDefinitionSyntax syntax || syntax.Body is not BlockFunctionBodySyntax body)
            return;

        function.IsDefined = true;
        Instantiate(function, syntax, parameterScope, () =>
        {
            // The definition can name its parameters differently from the first declaration
            if (!ReferenceEquals(definition, source.Definition))
            {
                _scope = DeclareArguments(definition, function.TemplateArguments);
                if (BindSignature(function.PrimaryTemplate!, definition, out Scope? scope) is not FunctionSymbol written)
                    return;
                parameterScope = scope!;
                CopyDefaults(function.Parameters, written.Parameters);
                function.Parameters = written.Parameters;
            }

            BindFunctionBody(body, syntax, function, parameterScope);
        });
    }

    /// <summary>Binds the body of a function made from a template</summary>
    private void DefinePending(FunctionSymbol function)
    {
        Action? pending = function.PendingBody;
        if (pending is null)
            return;

        function.PendingBody = null;
        List<C.SemanticDiagnostic> diagnostics = _diagnostics;
        _diagnostics = _allDiagnostics;
        pending();
        _diagnostics = diagnostics;
    }

    private static void CopyDefaults(ImmutableArray<ParameterSymbol> from, ImmutableArray<ParameterSymbol> to)
    {
        foreach ((ParameterSymbol previous, ParameterSymbol current) in from.Zip(to))
            (current.HasDefault, current.Default, current.PendingDefault) = (previous.HasDefault, previous.Default, previous.PendingDefault);
    }

    // Explicit specializations and instantiations

    private void DeclareExplicitSpecialization(DeclarationSyntax syntax)
    {
        SpecifierSyntax? specifier = GetSpecifiers(syntax).FirstOrDefault(static specifier => specifier is ClassSpecifierSyntax or ElaboratedTypeSpecifierSyntax);
        InitDeclaratorSyntax? declarator = FindDeclarator(syntax);
        if (declarator is null)
        {
            NameSyntax? name = (specifier as ClassSpecifierSyntax)?.Name ?? (specifier as ElaboratedTypeSpecifierSyntax)?.Name;
            if ((name is QualifiedNameSyntax qualified ? qualified.Right : name) is not TemplateNameSyntax)
                name = null;
            if (name is null || BindTypeName(name).Type is not ClassSymbol @class || @class.Template is null)
            {
                Report(syntax, "Expected a class template with its arguments.");
                return;
            }

            if (!@class.IsPending && @class.Definition is not null)
            {
                Report(name, $"'{@class}' was already made from its template.");
                return;
            }

            @class.IsPending = false;
            @class.Scope.Parent = _scope;
            if (specifier is ClassSpecifierSyntax definition)
                DefineClass(definition, @class);
            return;
        }

        NameSyntax? declared = FindName(declarator.Declarator);
        if (declared is TemplateNameSyntax variableName && !IsFunctionDeclarator(declarator.Declarator))
        {
            if (FindTemplate(variableName.Name) is VariableTemplateSymbol variable
                && BindTemplateArguments(variableName.Arguments) is ImmutableArray<TemplateArgument> given
                && NormalizeArguments(variableName, variable.Definition, given) is ImmutableArray<TemplateArgument> arguments)
            {
                DefineVariable(variable, arguments, syntax, isInline: false);
            }

            return;
        }

        if (!IsFunctionDeclarator(declarator.Declarator))
        {
            BindNamespaceMember(syntax);
            return;
        }

        SpecifierInfo specifiers = BindSpecifiers(GetSpecifiers(syntax));
        DeclaratorInfo info = BindDeclarator(declarator.Declarator, specifiers);
        if (info.HasErrors || info.Type.Type is not FunctionTypeSymbol type)
            return;

        if (FindSpecializedFunction(info, type) is not FunctionSymbol function)
        {
            Report(declarator, "No function template matches the specialization.");
            return;
        }

        function.PendingBody = null;
        function.IsInline = specifiers.IsInline || specifiers.IsConstexpr;
        function.IsConstexpr = specifiers.IsConstexpr;
        if (syntax is not FunctionDefinitionSyntax body)
            return;

        CopyDefaults(function.Parameters, info.Parameters);
        function.Parameters = info.Parameters;
        function.DeclaringSyntax = declarator;
        DefineFunction(body, function, info.ParameterScope!);
    }

    private FunctionSymbol? FindSpecializedFunction(DeclaratorInfo info, FunctionTypeSymbol type)
    {
        NameSyntax name = info.Name is QualifiedNameSyntax qualified ? qualified.Right : info.Name!;
        ImmutableArray<TemplateArgument> given = [];
        if (name is TemplateNameSyntax template)
        {
            if (BindTemplateArguments(template.Arguments) is not ImmutableArray<TemplateArgument> arguments)
                return null;
            given = arguments;
            name = template.Name;
        }

        Scope scope = info.Qualifier is null ? _scope.Declaring : GetMemberScope(info.Qualifier)!;
        string? text = info.FunctionKind == FunctionKind.Destructor ? GetDestructorName(name) : GetSimpleName(name);
        if (text is null)
            return null;

        IEnumerable<FunctionSymbol> functions = (scope.Owner as ClassSymbol, info.FunctionKind) switch
        {
            (ClassSymbol @class, FunctionKind.Constructor) => @class.Constructors,
            (ClassSymbol @class, FunctionKind.Destructor) when @class.Destructor is FunctionSymbol destructor => [destructor],
            _ => scope.LookupLocal(text).OfType<FunctionSymbol>(),
        };
        var found = new List<FunctionSymbol>();
        foreach (FunctionSymbol function in functions)
        {
            if (function.IsTemplate ? DeduceFromType(function, given, type) is FunctionSymbol made && (found.Count == 0 || IsMoreSpecialized(function, found[0].PrimaryTemplate!)) : function.FunctionType.HasSameParameters(type) && function.PendingBody is not null)
            {
                found.Clear();
                found.Add(function.IsTemplate ? DeduceFromType(function, given, type)! : function);
            }
        }

        return found.FirstOrDefault();
    }

    private void BindExplicitInstantiation(ExplicitInstantiationSyntax syntax)
    {
        // Another unit has the definitions, but the ones made here on demand are as good
        if (syntax.ExternKeyword is not null)
            return;

        DeclarationSyntax declaration = Unwrap(syntax.Declaration);
        if (declaration is SimpleDeclarationSyntax simple && simple.Declarators.IsEmpty)
        {
            if (simple.Specifiers.OfType<ElaboratedTypeSpecifierSyntax>().FirstOrDefault() is not ElaboratedTypeSpecifierSyntax type || BindTypeName(type.Name).Type is not ClassSymbol @class)
            {
                Report(syntax, "Expected a class template with its arguments.");
                return;
            }

            EnsureComplete(@class, syntax);
            foreach (FunctionSymbol function in @class.Scope.Symbols.OfType<FunctionSymbol>().Concat(@class.Constructors).Concat(@class.Conversions))
                MarkUsed(function);
            return;
        }

        if (FindDeclarator(declaration) is not InitDeclaratorSyntax declarator)
            return;

        SpecifierInfo specifiers = BindSpecifiers(GetSpecifiers(declaration));
        DeclaratorInfo info = BindDeclarator(declarator.Declarator, specifiers);
        if (info.HasErrors || info.Type.Type is not FunctionTypeSymbol signature)
            return;
        if (FindSpecializedFunction(info, signature) is FunctionSymbol instance)
            MarkUsed(instance);
        else
            Report(declarator, "No function template matches the instantiation.");
    }

    // Constraints

    private bool AreConstraintsSatisfied(TemplateDefinition definition, ImmutableArray<TemplateArgument> arguments)
    {
        RequiresClauseSyntax? clause = definition.Syntax?.RequiresClause;
        if (clause is null && !definition.Parameters.Any(static parameter => parameter.Constraint is not null))
            return true;

        return BindConstraint(DeclareArguments(definition, arguments), () =>
        {
            foreach ((TemplateParameterSymbol parameter, TemplateArgument argument) in definition.Parameters.Zip(arguments))
            {
                if (parameter.Constraint is NameSyntax constraint && !Flatten([argument]).All(element => IsConceptSatisfied(constraint, element)))
                    return false;
            }

            return clause is null || IsConstraintSatisfied(clause.Constraint);
        });
    }

    private bool BindConstraint(Scope scope, Func<bool> bind)
    {
        State state = SaveState();
        (_scope, _isPattern, _data, _isUnevaluated, _expansion) = (scope, false, new SemanticData(), true, null);
        bool result = Try(bind, out bool hasErrors) && !hasErrors;
        RestoreState(state);
        return result;
    }

    private bool IsConstraintSatisfied(ExpressionSyntax syntax)
    {
        switch (syntax)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return IsConstraintSatisfied(parenthesized.Expression);
            case BinaryExpressionSyntax conjunction when conjunction.OperatorToken.Kind == SyntaxKind.AmpersandAmpersandToken:
                return IsConstraintSatisfied(conjunction.Left) && IsConstraintSatisfied(conjunction.Right);
            case BinaryExpressionSyntax disjunction when disjunction.OperatorToken.Kind == SyntaxKind.PipePipeToken:
                return IsConstraintSatisfied(disjunction.Left) || IsConstraintSatisfied(disjunction.Right);
        }

        BoundExpression value = Try(() => EvaluateConstant(BindConstantCondition(syntax)), out bool hasErrors);
        return !hasErrors && value.ConstantValue?.IsZero == false;
    }

    private bool IsSatisfied(ConceptSymbol concept, ImmutableArray<TemplateArgument> arguments)
    {
        if (concept.Results.TryGetValue(arguments, out bool result))
            return result;

        concept.Results[arguments] = false;
        TemplateDefinition definition = concept.Definition;
        result = RuntimeHelpers.TryEnsureSufficientExecutionStack()
            && BindConstraint(DeclareArguments(definition, arguments), () => IsConstraintSatisfied(((ConceptDefinitionSyntax)definition.Declaration).Constraint));
        concept.Results[arguments] = result;
        return result;
    }

    /// <summary>Tests a concept whose first argument is left out where it is written</summary>
    private bool IsConceptSatisfied(NameSyntax syntax, TemplateArgument first)
    {
        TemplateNameSyntax? template = syntax as TemplateNameSyntax ?? (syntax as QualifiedNameSyntax)?.Right as TemplateNameSyntax;
        NameSyntax name = (syntax, template) switch
        {
            (_, null) => syntax,
            (QualifiedNameSyntax qualified, _) => new QualifiedNameSyntax(qualified.Left, qualified.ColonColonToken, null, template.Name),
            _ => template.Name,
        };
        if (LookupName(name).Symbols is not [ConceptSymbol concept])
        {
            Report(syntax, "Expected the name of a concept.");
            return false;
        }

        ImmutableArray<TemplateArgument>? given = template is null ? [] : BindTemplateArguments(template.Arguments);
        return given is not null
            && NormalizeArguments(syntax, concept.Definition, [first, .. given.Value]) is ImmutableArray<TemplateArgument> arguments
            && IsSatisfied(concept, arguments);
    }

    private BoundExpression BindRequires(RequiresExpressionSyntax syntax)
    {
        if (_isPattern)
            return new BoundErrorExpression(syntax);

        State state = SaveState();
        _scope = new Scope(ScopeKind.Parameters, _scope);
        (_isUnevaluated, _data) = (true, new SemanticData());
        bool isSatisfied = Try(() =>
        {
            bool hasErrors = false;
            if (syntax.ParameterList is not null)
                BindParameters(syntax.ParameterList, out hasErrors);
            return !hasErrors && syntax.Requirements.All(IsRequirementMet);
        }, out bool hasProblems) && !hasProblems;
        RestoreState(state);
        return MakeInteger(syntax, TypeCatalog.Bool, isSatisfied ? 1 : 0);
    }

    private bool IsRequirementMet(RequirementSyntax syntax)
    {
        bool isMet = Try(() =>
        {
            switch (syntax)
            {
                case SimpleRequirementSyntax simple:
                    return !ResolveGroup(BindExpression(simple.Expression)).HasErrors;

                case TypeRequirementSyntax type:
                    return !BindTypeName(type.Name).Type.IsError;

                case NestedRequirementSyntax nested:
                    return IsConstraintSatisfied(nested.Constraint);

                case CompoundRequirementSyntax compound:
                    _canThrow = false;
                    BoundExpression expression = ResolveGroup(BindExpression(compound.Expression));
                    if (expression.HasErrors || (compound.NoexceptKeyword is not null && _canThrow))
                        return false;
                    return compound.TypeConstraint is null || IsConceptSatisfied(compound.TypeConstraint, TemplateArgument.FromType(GetReferenceType(expression)));

                default:
                    return false;
            }
        }, out bool hasErrors);
        return isMet && !hasErrors;
    }

    /// <summary>Collects the parts of the constraints on a template that have to hold together</summary>
    private HashSet<object> GetConstraintParts(TemplateDefinition definition)
    {
        var parts = new HashSet<object>();
        foreach (TemplateParameterSymbol parameter in definition.Parameters)
        {
            if (parameter.Constraint is not null)
                AddConceptPart(parts, definition.Scope, parameter.Constraint);
        }

        if (definition.Syntax?.RequiresClause is RequiresClauseSyntax clause)
            AddConstraintParts(parts, definition.Scope, clause.Constraint);
        if (FindDeclarator(definition.Declaration)?.RequiresClause is RequiresClauseSyntax trailing)
            AddConstraintParts(parts, definition.Scope, trailing.Constraint);
        return parts;
    }

    private HashSet<object> GetConstraintParts(FunctionSymbol function)
    {
        var parts = new HashSet<object>();
        if (function.Constraint is not null)
            AddConstraintParts(parts, GetMemberScope(function.ContainingSymbol)!, function.Constraint);
        return parts;
    }

    private void AddConstraintParts(HashSet<object> parts, Scope scope, ExpressionSyntax syntax)
    {
        switch (syntax)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                AddConstraintParts(parts, scope, parenthesized.Expression);
                break;

            case BinaryExpressionSyntax conjunction when conjunction.OperatorToken.Kind == SyntaxKind.AmpersandAmpersandToken:
                AddConstraintParts(parts, scope, conjunction.Left);
                AddConstraintParts(parts, scope, conjunction.Right);
                break;

            case NameSyntax name:
                AddConceptPart(parts, scope, name);
                break;

            default:
                parts.Add(syntax);
                break;
        }
    }

    private void AddConceptPart(HashSet<object> parts, Scope scope, NameSyntax syntax)
    {
        NameSyntax name = syntax switch
        {
            TemplateNameSyntax template => template.Name,
            QualifiedNameSyntax qualified when qualified.Right is TemplateNameSyntax right => new QualifiedNameSyntax(qualified.Left, qualified.ColonColonToken, null, right.Name),
            _ => syntax,
        };
        if (Try(() => BindIn(scope, () => LookupName(name)), out _).Symbols is not [ConceptSymbol concept])
            parts.Add(syntax);
        else if (parts.Add(concept))
            AddConstraintParts(parts, concept.Definition.Scope, ((ConceptDefinitionSyntax)concept.Definition.Declaration).Constraint);
    }
}
