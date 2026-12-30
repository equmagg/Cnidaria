using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Associates parsed Java source with its path and text</summary>
public sealed class SyntaxTree
{
    public CompilationUnitSyntax Root { get; }
    public string FilePath { get; }
    public string Text { get; }
    public ImmutableArray<SyntaxDiagnostic> Diagnostics { get; }

    private SyntaxTree(CompilationUnitSyntax root, string filePath, string text, ImmutableArray<SyntaxDiagnostic> diagnostics)
    {
        Root = root;
        FilePath = filePath;
        Text = text;
        Diagnostics = diagnostics;
    }

    public static SyntaxTree ParseText(string text, string filePath = "")
    {
        var parser = new Parser(text);
        CompilationUnitSyntax root = parser.Parse();
        return new SyntaxTree(root, filePath, text, [.. parser.LexerDiagnostics.Concat(parser.Diagnostics).OrderBy(static d => d.Index)]);
    }
}

///<summary>Describes an error found while binding</summary>
public sealed class SemanticDiagnostic(string id, string message, SyntaxTree syntaxTree, TextSpan position) : IDiagnostic
{
    public string Id { get; } = id;
    public string Message { get; } = message;
    public SyntaxTree SyntaxTree { get; } = syntaxTree;
    public TextSpan Position { get; } = position;
    public DiagnosticSeverity Severity => DiagnosticSeverity.Error;

    public override string ToString()
        => $"{SyntaxTree.FilePath}({TextSpan.GetLineAndColumn(SyntaxTree.Text, Position.Start).line}): {Id}: {Message}";

    public string GetMessage(string source) => $"{Id}: {TextSpan.GetLineAndColumn(source, Position.Start).line}: {Message}";
}

///<summary>Carries the settings of a compilation</summary>
public sealed class CompilationOptions(TargetInfo? target = null, CancellationToken cancellationToken = default, ImmutableArray<EcmaMetadata> references = default)
{
    public TargetInfo Target { get; } = target ?? TargetInfo.Default;
    public CancellationToken CancellationToken { get; } = cancellationToken;
    ///<summary>The C# and Java libraries that the sources use beside the standard ones, each one after those whose types it names</summary>
    public ImmutableArray<EcmaMetadata> References { get; } = references.IsDefault ? [] : references;
}

///<summary>Owns the source trees, the symbols and the bound bodies of one module</summary>
public sealed class Compilation
{
    private readonly Dictionary<NamespaceSymbol, Dictionary<string, NamespaceSymbol>> _childNamespaces = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<SourceTypeSymbol, Binder> _binderByType = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<SyntaxTree, SemanticModel> _semanticModels = [];
    private readonly List<SemanticDiagnostic> _declarationDiagnostics = [];
    private List<Action>? _deferredChecks = [];
    private ImmutableArray<BoundTypeBody> _bodies;
    private ImmutableArray<SemanticDiagnostic> _diagnostics;

    private Compilation(ImmutableArray<SyntaxTree> syntaxTrees, CompilationOptions options)
    {
        SyntaxTrees = syntaxTrees;
        Options = options;
        References = new MetadataReferenceSet(GetReferences());
        TypeManager = new TypeManager(References, hasTupleElementNames: false);
        SourceNamespace = new SourceNamespaceSymbol("", null);

        var declarations = new DeclarationsBinder(this, _declarationDiagnostics);
        SourceTypes = declarations.DeclareTypes();
        declarations.DeclareImportedTypes();
        GlobalNamespace = new MergedNamespaceSymbol(SourceNamespace, TypeManager.CoreGlobalNamespace);
        TypeManager.BindWellKnownArrayInterfaces(GlobalNamespace);
        KnownTypes = new KnownTypes(TypeManager, FindNamespace, declarations.ImportedTypes);

        declarations.BindDeclarations();
        (EntryType, EntryPoint) = declarations.FindEntryPoint();
    }

    ///<summary>Returns the libraries that a program needs beside its own module</summary>
    internal ImmutableArray<EcmaMetadata> GetReferences() => [.. StandardLibrary.GetReferences(Options.Target), .. Options.References];

    public ImmutableArray<SyntaxTree> SyntaxTrees { get; }
    public CompilationOptions Options { get; }
    ///<summary>The packages declared in source and the namespaces of the references</summary>
    public NamespaceSymbol GlobalNamespace { get; }
    ///<summary>The first launchable main method, an instance method when only such a method exists</summary>
    public MethodSymbol? EntryPoint { get; }

    ///<summary>The type to launch, which can inherit its main method</summary>
    internal SourceTypeSymbol? EntryType { get; }
    internal MetadataReferenceSet References { get; }
    internal SourceNamespaceSymbol SourceNamespace { get; }
    ///<summary>Every type of the source outside of methods in declaration order, containing types come first</summary>
    internal ImmutableArray<SourceTypeSymbol> SourceTypes { get; }
    internal TypeManager TypeManager { get; }
    internal KnownTypes KnownTypes { get; }
    internal Conversions Conversions => KnownTypes.Conversions;
    internal TypeRelations Relations => KnownTypes.Relations;
    internal MemberLookup MemberLookup => KnownTypes.MemberLookup;
    internal bool HasDeclarationErrors => _declarationDiagnostics.Count != 0;
    ///<summary>The symbols that declarations introduce, and the types that their signatures refer to</summary>
    internal BindingRecorder Declarations { get; } = new();

    public static Compilation Create(IEnumerable<SyntaxTree> syntaxTrees, CompilationOptions? options = null)
        => new([.. syntaxTrees], options ?? new CompilationOptions());

    ///<summary>Returns the errors of the declarations and of all bodies, but not the errors of the parser</summary>
    public ImmutableArray<SemanticDiagnostic> GetDiagnostics()
    {
        BindBodies();
        return _diagnostics;
    }

    internal ImmutableArray<BoundTypeBody> GetBodies()
    {
        BindBodies();
        return _bodies;
    }

    public SemanticModel GetSemanticModel(SyntaxTree syntaxTree)
    {
        if (!SyntaxTrees.Contains(syntaxTree))
            throw new ArgumentException("The syntax tree is not part of the compilation.", nameof(syntaxTree));
        if (!_semanticModels.TryGetValue(syntaxTree, out SemanticModel? model))
            _semanticModels.Add(syntaxTree, model = new SemanticModel(this, syntaxTree));

        return model;
    }

    private void BindBodies()
    {
        if (!_diagnostics.IsDefault)
            return;

        List<SemanticDiagnostic> diagnostics = [.. _declarationDiagnostics];
        List<BoundTypeBody> bodies = new(SourceTypes.Length);
        foreach (SourceTypeSymbol type in SourceTypes)
        {
            Options.CancellationToken.ThrowIfCancellationRequested();
            if (!type.IsUnsupported)
                LocalScopeBinder.BindType(GetBinder(type), diagnostics, recorder: null, bodies);
        }

        _bodies = [.. bodies];
        _diagnostics = [.. diagnostics.OrderBy(d => SyntaxTrees.IndexOf(d.SyntaxTree)).ThenBy(static d => d.Position.Start)];
    }

    internal Optional<object> EvaluateConstant(SourceFieldSymbol field)
    {
        if (!field.IsReadOnly || field.Initializer is null || !TypeFacts.IsPrimitive(field.Type) && !TypeFacts.IsString(field.Type))
            return Optional<object>.None;

        return LocalScopeBinder.EvaluateConstant(GetBinder(field.DeclaringType), field);
    }

    ///<summary>Runs a check that needs the supertypes of all types, right away when they are known</summary>
    internal void CheckLater(Action check)
    {
        if (_deferredChecks is null)
            check();
        else
            _deferredChecks.Add(check);
    }

    ///<param name="isLast">Whether nothing has to be checked later from now on</param>
    internal void RunDeferredChecks(bool isLast)
    {
        List<Action> checks = _deferredChecks ?? [];
        _deferredChecks = isLast ? null : [];
        checks.ForEach(static c => c());
    }

    internal void SetBinder(SourceTypeSymbol type, Binder binder) => _binderByType.Add(type, binder);
    internal Binder GetBinder(SourceTypeSymbol type) => _binderByType[type];

    internal NamespaceSymbol? FindNamespace(string fullName)
    {
        NamespaceSymbol? current = GlobalNamespace;
        foreach (string name in fullName.Split('.'))
        {
            current = FindNamespace(current, name);
            if (current is null)
                return null;
        }

        return current;
    }

    internal NamespaceSymbol? FindNamespace(NamespaceSymbol parent, string name)
    {
        if (!_childNamespaces.TryGetValue(parent, out Dictionary<string, NamespaceSymbol>? children))
            _childNamespaces.Add(parent, children = parent.GetNamespaceMembers().ToDictionary(static n => n.Name, StringComparer.Ordinal));

        return children.GetValueOrDefault(name);
    }
}

///<summary>Remembers what syntax nodes were bound to</summary>
internal sealed class BindingRecorder
{
    ///<summary>Expressions before the conversion to the type that their context needs, and statements</summary>
    public Dictionary<SyntaxNode, BoundNode> BoundNodes { get; } = [];
    public Dictionary<SyntaxNode, BoundExpression> ConvertedExpressions { get; } = [];
    public Dictionary<SyntaxNode, Symbol> DeclaredSymbols { get; } = [];
    public Dictionary<SyntaxNode, TypeSymbol> Types { get; } = [];
    public Dictionary<SyntaxNode, (ImmutableArray<Symbol> Symbols, CandidateReason Reason)> Candidates { get; } = [];
}

///<summary>Answers semantic questions about one syntax tree</summary>
public sealed class SemanticModel
{
    private readonly Lazy<BindingRecorder> _bodies;

    internal SemanticModel(Compilation compilation, SyntaxTree syntaxTree)
    {
        Compilation = compilation;
        SyntaxTree = syntaxTree;
        _bodies = new Lazy<BindingRecorder>(BindBodies);
    }

    public Compilation Compilation { get; }
    public SyntaxTree SyntaxTree { get; }

    private BindingRecorder BindBodies()
    {
        var recorder = new BindingRecorder();
        foreach (SourceTypeSymbol type in Compilation.SourceTypes)
        {
            if (type.SyntaxTree == SyntaxTree && !type.IsUnsupported)
                LocalScopeBinder.BindType(Compilation.GetBinder(type), diagnostics: [], recorder, bodies: []);
        }

        return recorder;
    }

    ///<summary>Returns the errors of this syntax tree, but not the errors of the parser</summary>
    public ImmutableArray<SemanticDiagnostic> GetDiagnostics()
        => [.. Compilation.GetDiagnostics().Where(d => d.SyntaxTree == SyntaxTree)];

    ///<summary>Returns the symbol that a declaration, a declarator or a parameter introduces</summary>
    public Symbol? GetDeclaredSymbol(SyntaxNode declaration)
        => Compilation.Declarations.DeclaredSymbols.GetValueOrDefault(declaration) ?? _bodies.Value.DeclaredSymbols.GetValueOrDefault(declaration);

    ///<summary>Returns the symbol that an expression or a type refers to</summary>
    public SymbolInfo GetSymbolInfo(SyntaxNode syntax)
    {
        if (FindType(syntax) is TypeSymbol type)
            return TypeFacts.IsError(type) ? SymbolInfo.None : new SymbolInfo(type, [], CandidateReason.None);
        if (_bodies.Value.Candidates.TryGetValue(syntax, out (ImmutableArray<Symbol> Symbols, CandidateReason Reason) candidates))
            return new SymbolInfo(null, candidates.Symbols, candidates.Reason);

        Symbol? symbol = GetBoundNode(syntax) switch
        {
            BoundLocalExpression local => local.Local,
            BoundParameterExpression parameter => parameter.Parameter,
            BoundFieldExpression field => field.Field,
            BoundPropertyExpression property => property.Property,
            BoundCapturedVariableExpression captured => captured.Variable,
            BoundLambdaExpression lambda => lambda.ReferencedMethodOpt,
            BoundCallExpression call => call.Method,
            BoundObjectCreationExpression creation => creation.Constructor,
            BoundTypeExpression typeExpression => typeExpression.Type,
            BoundNamespaceExpression package => package.Namespace,
            _ => null,
        };
        return symbol is null ? SymbolInfo.None : new SymbolInfo(symbol, [], CandidateReason.None);
    }

    ///<summary>Returns the type of an expression, before and after the conversion that its context needs</summary>
    public TypeInfo GetTypeInfo(SyntaxNode syntax)
    {
        if (FindType(syntax) is TypeSymbol type)
            return new TypeInfo(type, type);
        if (GetBoundNode(syntax) is not BoundExpression expression)
            return default;

        TypeSymbol converted = _bodies.Value.ConvertedExpressions.TryGetValue(syntax, out BoundExpression? conversion) ? conversion.Type : expression.Type;
        return new TypeInfo(expression.Type, converted);
    }

    public Optional<object> GetConstantValue(ExpressionSyntax expression)
        => GetBoundNode(expression) is BoundExpression bound ? bound.ConstantValueOpt : default;

    ///<summary>Returns the bound form of an expression or a statement inside of a body</summary>
    internal BoundNode? GetBoundNode(SyntaxNode syntax) => _bodies.Value.BoundNodes.GetValueOrDefault(syntax);

    private TypeSymbol? FindType(SyntaxNode syntax)
        => Compilation.Declarations.Types.GetValueOrDefault(syntax) ?? _bodies.Value.Types.GetValueOrDefault(syntax);
}
