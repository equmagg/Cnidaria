using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace Cnidaria.Cpp;

///<summary>Holds the text and syntax of one translation unit</summary>
public sealed class SyntaxTree
{
    private SyntaxTree(string text, C.PreprocessorOptions options, ParseResult parseResult)
    {
        Text = text;
        PreprocessorOptions = options;
        Root = parseResult.Root;
        Diagnostics = parseResult.Diagnostics;
        DeclaresRiscVVectorIntrinsics = parseResult.DeclaresRiscVVectorIntrinsics;
    }

    public string Text { get; }
    public string? FilePath => PreprocessorOptions.FilePath;
    public C.PreprocessorOptions PreprocessorOptions { get; }
    public TranslationUnitSyntax Root { get; }
    public ImmutableArray<C.SyntaxDiagnostic> Diagnostics { get; }
    internal bool DeclaresRiscVVectorIntrinsics { get; }

    public static SyntaxTree ParseText(string text, C.PreprocessorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        options ??= C.PreprocessorOptions.CreateDefault();
        return new SyntaxTree(text, options, Parser.Parse(text, options));
    }
}

///<summary>Represents translation units compiled for one target</summary>
///<remarks>Each unit has its own global namespace and types, as only the linker brings them together</remarks>
public sealed class Compilation
{
    private readonly ImmutableDictionary<SyntaxTree, SemanticModel> _models;

    private Compilation(ImmutableArray<SyntaxTree> syntaxTrees, C.CompilationOptions options)
    {
        SyntaxTrees = syntaxTrees;
        Options = options;
        _models = syntaxTrees.ToImmutableDictionary(static tree => tree, tree => new SemanticModel(this, tree));
    }

    public ImmutableArray<SyntaxTree> SyntaxTrees { get; }
    public C.CompilationOptions Options { get; }

    public static Compilation Create(IEnumerable<SyntaxTree> syntaxTrees, C.CompilationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(syntaxTrees);
        return new Compilation([.. syntaxTrees], options ?? new C.CompilationOptions());
    }

    /// <summary>Creates a compilation of one source text, preprocessed for the target of the options</summary>
    public static Compilation Create(string text, C.CompilationOptions? options = null, C.PreprocessorOptions? preprocessorOptions = null)
    {
        options ??= new C.CompilationOptions();
        return Create([SyntaxTree.ParseText(text, preprocessorOptions ?? CreatePreprocessorOptions(null, options.Target, cancellationToken: options.CancellationToken))], options);
    }

    /// <summary>Creates options that find the headers of the C++ library and, behind them, those of the C library</summary>
    public static C.PreprocessorOptions CreatePreprocessorOptions(
        string? filePath,
        C.TargetInfo target,
        IEnumerable<C.IncludeFile>? includeFiles = null,
        IEnumerable<string>? includeSearchPaths = null,
        C.IIncludeResolver? includeResolver = null,
        IReadOnlyDictionary<string, string>? predefinedMacros = null,
        CancellationToken cancellationToken = default)
        => new(
            filePath,
            C.PreprocessorEnvironment.ForTarget(target),
            predefinedMacros,
            includeSearchPaths,
            includeResolver,
            [.. includeFiles ?? [], .. StandardLibrary.Headers],
            cancellationToken: cancellationToken);

    public SemanticModel GetSemanticModel(SyntaxTree syntaxTree)
    {
        ArgumentNullException.ThrowIfNull(syntaxTree);
        return _models.TryGetValue(syntaxTree, out SemanticModel? model)
            ? model
            : throw new ArgumentException("The syntax tree is not part of this compilation.", nameof(syntaxTree));
    }

    /// <summary>Gets the diagnostics of the parser and binder for every translation unit</summary>
    public ImmutableArray<IDiagnostic> GetDiagnostics()
        => [.. SyntaxTrees.SelectMany(tree => GetSemanticModel(tree).GetDiagnostics())];

    /// <summary>Lowers every translation unit for the C backend, or none if there are errors</summary>
    /// <param name="libraryInitializer">
    /// The name of a function to define that initializes the variables of a library, which the loader has to call.
    /// Without it, 'main' initializes them.
    /// </param>
    public (ImmutableArray<C.GimpleTranslationUnit> Units, ImmutableArray<IDiagnostic> Diagnostics) GetTranslationUnits(string? libraryInitializer = null)
    {
        ImmutableArray<IDiagnostic> diagnostics = GetDiagnostics();
        if (diagnostics.Any(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
            return ([], diagnostics);

        var units = new List<Gimplifier>();
        foreach (SyntaxTree tree in SyntaxTrees)
        {
            try
            {
                units.Add(Gimplifier.Lower(GetSemanticModel(tree).GetBoundTree(), Options, units.Count.ToString(CultureInfo.InvariantCulture)));
            }
            catch (LoweringException exception)
            {
                return ([], diagnostics.Add(C.SemanticDiagnostic.Error(exception.Message, Binder.GetSpan(exception.Syntax))));
            }
        }

        string[] initializers = [.. units.Select(static unit => unit.InitializerName).OfType<string>()];
        if (libraryInitializer is null && initializers.Length != 0 && !units.Any(static unit => unit.HasMain))
            return ([], diagnostics.Add(C.SemanticDiagnostic.Error("Variables that are initialized at run time need a function 'main' written in C++.", default)));

        return ([.. units.Select((unit, index) => new C.GimpleTranslationUnit(
            SyntaxTrees[index].FilePath ?? string.Create(CultureInfo.InvariantCulture, $"unit{index}.cpp"),
            libraryInitializer is null ? unit.Finish(initializers) : unit.Finish([], index == 0 ? (libraryInitializer, initializers) : null)))], diagnostics);
    }

    /// <summary>Compiles and links a program from this compilation and units in other languages</summary>
    public (byte[]? Image, ImmutableArray<IDiagnostic> Diagnostics) Emit(C.StaticLinkerOptions options, IEnumerable<C.TranslationUnit>? otherUnits = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        (ImmutableArray<C.GimpleTranslationUnit> units, ImmutableArray<IDiagnostic> diagnostics) = GetTranslationUnits();
        if (units.IsEmpty)
            return (null, diagnostics);

        C.TranslationUnit[] inputs = [.. units, .. otherUnits ?? []];
        options = options.WithLibraries(StandardLibrary.CreateUnits(Options));
        C.TargetInfo target = Options.Target;
        byte[]? image;
        ImmutableArray<C.LinkerDiagnostic> linking;
        if (target.IsX86)
        {
            C.StaticLinkResult<X86.X86Program> result = C.StaticLinker.LinkX86(inputs, options);
            (image, linking) = (result.Program?.ToExecutableBytes(), result.Diagnostics);
        }
        else if (target.IsRiscV)
        {
            C.StaticLinkResult<RiscV.RiscVProgram> result = C.StaticLinker.LinkRiscV(inputs, options);
            (image, linking) = (result.Program?.ToExecutableBytes(), result.Diagnostics);
        }
        else if (target.IsArm)
        {
            C.StaticLinkResult<Arm.ArmProgram> result = C.StaticLinker.LinkArm(inputs, options);
            (image, linking) = (result.Program?.ToExecutableBytes(), result.Diagnostics);
        }
        else if (target.IsRegisterBytecode)
        {
            C.StaticLinkResult<C.RegisterBytecodeProgram> result = C.StaticLinker.LinkRegisterBytecode(inputs, options);
            (image, linking) = (result.Program?.Image.ToExecutableBytes(), result.Diagnostics);
        }
        else
        {
            throw new ArgumentException("No code generator is available for the selected target.", nameof(options));
        }

        return (image, [.. diagnostics, .. linking.Select(static diagnostic => (IDiagnostic)new CodeGenerationDiagnostic(diagnostic))]);
    }

    private readonly record struct CodeGenerationDiagnostic(C.LinkerDiagnostic Diagnostic) : IDiagnostic
    {
        public string Message => Diagnostic.Message;
        public DiagnosticSeverity Severity => Diagnostic.Severity;
        public TextSpan Position => Diagnostic.Position;
        public string GetMessage(string source) => Diagnostic.ToString();
        public override string ToString() => Diagnostic.ToString();
    }
}

///<summary>Answers questions about the meaning of one translation unit</summary>
public sealed class SemanticModel
{
    private readonly Lazy<BoundTree> _boundTree;
    private readonly SemanticData _data = new();

    internal SemanticModel(Compilation compilation, SyntaxTree syntaxTree)
    {
        Compilation = compilation;
        SyntaxTree = syntaxTree;
        _boundTree = new Lazy<BoundTree>(() => Binder.Bind(this, _data), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public Compilation Compilation { get; }
    public SyntaxTree SyntaxTree { get; }
    public NamespaceSymbol GlobalNamespace => _boundTree.Value.GlobalNamespace;

    /// <summary>Binds the translation unit on first use</summary>
    public BoundTree GetBoundTree() => _boundTree.Value;

    public ImmutableArray<IDiagnostic> GetDiagnostics()
        => [.. SyntaxTree.Diagnostics.Cast<IDiagnostic>(), .. GetBoundTree().Diagnostics.Cast<IDiagnostic>()];

    /// <summary>Gets the symbol a declarator, class, enumerator, parameter, label or other declaration introduces</summary>
    public Symbol? GetDeclaredSymbol(SyntaxNode node) => Data.Declarations.GetValueOrDefault(node);

    /// <summary>Gets the symbol a name or expression refers to after overload resolution</summary>
    public Symbol? GetSymbolInfo(SyntaxNode node)
        => Data.References.GetValueOrDefault(node) ?? GetReferencedSymbol(Data.Expressions.GetValueOrDefault(node));

    /// <summary>Gets the type of an expression before the conversions its context applies</summary>
    public QualifiedType? GetTypeInfo(ExpressionSyntax node)
        => Data.Types.TryGetValue(node, out QualifiedType type) ? type : Data.Expressions.GetValueOrDefault(node)?.Type;

    public ConstantValue? GetConstantValue(ExpressionSyntax node) => Data.Expressions.GetValueOrDefault(node)?.ConstantValue;

    /// <summary>Gets the bound form of an expression before the conversions its context applies</summary>
    public BoundExpression? GetBoundExpression(ExpressionSyntax node) => Data.Expressions.GetValueOrDefault(node);

    /// <summary>Gets the scope a block, class, namespace, function or statement opens</summary>
    public Scope? GetScope(SyntaxNode node) => Data.Scopes.GetValueOrDefault(node);

    /// <summary>Gets what a name means at the end of the scope a node opens</summary>
    public ImmutableArray<Symbol> LookupSymbols(SyntaxNode node, string name)
        => GetScope(node) is Scope scope ? NameLookup.Lookup(scope, name) : [];

    private SemanticData Data
    {
        get
        {
            _ = _boundTree.Value;
            return _data;
        }
    }

    private static Symbol? GetReferencedSymbol(BoundExpression? expression) => expression switch
    {
        BoundSymbolExpression name => name.Symbol,
        BoundFieldAccess access => access.Field,
        BoundMemberPointer pointer => pointer.Member,
        BoundCall call => call.Function,
        BoundConstruction construction => construction.Constructor,
        _ => null,
    };
}

///<summary>Collects what the binder finds out about syntax nodes</summary>
internal sealed class SemanticData
{
    public Dictionary<SyntaxNode, Symbol> Declarations { get; } = [];
    public Dictionary<SyntaxNode, Symbol> References { get; } = [];
    public Dictionary<SyntaxNode, QualifiedType> Types { get; } = [];
    public Dictionary<SyntaxNode, BoundExpression> Expressions { get; } = [];
    public Dictionary<SyntaxNode, Scope> Scopes { get; } = [];
}

///<summary>Finds the declarations a name can refer to</summary>
internal static class NameLookup
{
    /// <summary>Looks a name up from a scope outwards, stopping at the first one that knows it</summary>
    public static ImmutableArray<Symbol> Lookup(Scope scope, string name, Func<Symbol, bool>? filter = null)
    {
        // A using directive shows the names of its namespace in the innermost namespace around both
        List<(NamespaceSymbol Source, NamespaceSymbol Target)>? directives = null;
        for (Scope? current = scope; current is not null; current = current.Parent)
        {
            foreach (NamespaceSymbol used in current.UsingDirectives)
                AddDirective(used, current.Namespace, ref directives);

            ImmutableArray<Symbol> found = current.Owner switch
            {
                ClassSymbol @class => LookupMember(@class, name, filter),
                NamespaceSymbol @namespace => LookupNamespace(@namespace, name, filter, directives),
                _ => Select(current.LookupLocal(name), filter),
            };
            if (!found.IsEmpty)
                return found;
        }

        return [];
    }

    /// <summary>Looks a name up after 'N::'</summary>
    public static ImmutableArray<Symbol> LookupQualified(NamespaceSymbol @namespace, string name, Func<Symbol, bool>? filter = null)
        => LookupQualified(@namespace, name, filter, []);

    private static ImmutableArray<Symbol> LookupQualified(NamespaceSymbol @namespace, string name, Func<Symbol, bool>? filter, HashSet<NamespaceSymbol> visited)
    {
        if (!visited.Add(@namespace))
            return [];

        var result = new List<Symbol>();
        AddDeclared(@namespace, name, filter, result);
        if (result.Count == 0)
        {
            foreach (NamespaceSymbol used in @namespace.Scope.UsingDirectives)
                AddDistinct(result, LookupQualified(used, name, filter, visited));
        }

        return HideTypes(result);
    }

    /// <summary>Looks a name up in a class and, when it does not declare the name, in its bases</summary>
    public static ImmutableArray<Symbol> LookupMember(ClassSymbol @class, string name, Func<Symbol, bool>? filter = null)
    {
        ImmutableArray<Symbol> found = Select(@class.Scope.LookupLocal(name), filter);
        if (!found.IsEmpty || @class.Bases.IsEmpty)
            return found;

        var result = new List<Symbol>();
        if (@class.VirtualBases.IsEmpty)
        {
            foreach (BaseClass @base in @class.Bases)
                AddDistinct(result, LookupMember(@base.Type, name, filter));
            return [.. result];
        }

        // A class hides the names of its virtual bases even from a class that reaches them another way too
        var declarations = new Dictionary<ClassSymbol, ImmutableArray<Symbol>>();
        Collect(@class);
        foreach ((ClassSymbol owner, ImmutableArray<Symbol> symbols) in declarations)
        {
            if (!declarations.Keys.Any(other => other.IsDerivedFrom(owner)) || @class.CountSubobjects(owner) > 1)
                AddDistinct(result, symbols);
        }

        return [.. result];

        void Collect(ClassSymbol current)
        {
            foreach (BaseClass @base in current.Bases)
            {
                ImmutableArray<Symbol> symbols = Select(@base.Type.Scope.LookupLocal(name), filter);
                if (symbols.IsEmpty)
                    Collect(@base.Type);
                else
                    declarations.TryAdd(@base.Type, symbols);
            }
        }
    }

    private static ImmutableArray<Symbol> LookupNamespace(
        NamespaceSymbol @namespace,
        string name,
        Func<Symbol, bool>? filter,
        List<(NamespaceSymbol Source, NamespaceSymbol Target)>? directives)
    {
        var result = new List<Symbol>();
        AddDeclared(@namespace, name, filter, result);
        if (directives is not null)
        {
            foreach ((NamespaceSymbol source, NamespaceSymbol target) in directives)
            {
                if (ReferenceEquals(target, @namespace))
                    AddDeclared(source, name, filter, result);
            }
        }

        return HideTypes(result);
    }

    private static void AddDirective(NamespaceSymbol used, NamespaceSymbol from, ref List<(NamespaceSymbol Source, NamespaceSymbol Target)>? directives)
    {
        NamespaceSymbol target = from;
        while (!target.Encloses(used))
            target = (NamespaceSymbol)target.ContainingSymbol!;

        directives ??= [];
        if (directives.Contains((used, target)))
            return;

        directives.Add((used, target));
        foreach (NamespaceSymbol next in used.Scope.UsingDirectives)
            AddDirective(next, from, ref directives);
    }

    private static void AddDeclared(NamespaceSymbol @namespace, string name, Func<Symbol, bool>? filter, List<Symbol> result)
    {
        AddDistinct(result, Select(@namespace.Scope.LookupLocal(name), filter));
        foreach (NamespaceSymbol used in @namespace.Scope.UsingDirectives)
        {
            if (used.IsInline && ReferenceEquals(used.ContainingSymbol, @namespace))
                AddDeclared(used, name, filter, result);
        }
    }

    private static void AddDistinct(List<Symbol> result, ImmutableArray<Symbol> symbols)
    {
        foreach (Symbol symbol in symbols)
        {
            if (!result.Contains(symbol))
                result.Add(symbol);
        }
    }

    private static ImmutableArray<Symbol> Select(ImmutableArray<Symbol> symbols, Func<Symbol, bool>? filter)
    {
        return symbols.Length switch
        {
            0 => symbols,
            1 => IsVisible(symbols[0]) ? symbols : [],
            _ => HideTypes([.. symbols.Where(IsVisible)]),
        };

        bool IsVisible(Symbol symbol) => (symbol is not FunctionSymbol function || !function.IsHiddenFriend) && (filter is null || filter(symbol));
    }

    // A variable or function hides a class or enumeration of the same name
    private static ImmutableArray<Symbol> HideTypes(List<Symbol> symbols)
        => symbols.Count > 1 && symbols.Exists(static symbol => symbol is not (TypeSymbol or TypeAliasSymbol))
            ? [.. symbols.Where(static symbol => symbol is not (ClassSymbol or EnumSymbol))]
            : [.. symbols];
}
