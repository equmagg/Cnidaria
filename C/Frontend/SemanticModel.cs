using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Cnidaria.C;

/// <summary>Describes a semantic diagnostic and its source span</summary>
public readonly struct SemanticDiagnostic : IDiagnostic
{
    public DiagnosticSeverity Severity { get; }
    public string Message => _message;
    public TextSpan Position { get; }
    private readonly string _message;

    public SemanticDiagnostic(DiagnosticSeverity severity, string? message, TextSpan position)
    {
        Severity = severity;
        _message = message ?? string.Empty;
        Position = position;
    }

    /// <summary>Formats the diagnostic with its source location</summary>
    public string GetMessage(string source) => _message + $" {Position.ToString(source)}";

    /// <summary>Creates an error diagnostic</summary>
    public static SemanticDiagnostic Error(string message, TextSpan position)
        => new SemanticDiagnostic(DiagnosticSeverity.Error, message, position);

    /// <summary>Creates a warning diagnostic</summary>
    public static SemanticDiagnostic Warning(string message, TextSpan position)
        => new SemanticDiagnostic(DiagnosticSeverity.Warning, message, position);

    /// <summary>Creates an informational diagnostic</summary>
    public static SemanticDiagnostic MessageInfo(string message, TextSpan position)
        => new SemanticDiagnostic(DiagnosticSeverity.Message, message, position);
}

/// <summary>C syntax tree root</summary>
/// <remarks>Owns source text, and the parsed translation unit</remarks>
public sealed class SyntaxTree
{
    public string Text { get; }
    public string? FilePath { get; }
    public PreprocessorOptions PreprocessorOptions { get; }
    public ParseResult ParseResult { get; }

    public TranslationUnitSyntax Root => ParseResult.Root;
    public ImmutableArray<SyntaxDiagnostic> Diagnostics => ParseResult.Diagnostics;

    private SyntaxTree(string text, PreprocessorOptions options, ParseResult parseResult)
    {
        Text = text ?? throw new ArgumentNullException(nameof(text));
        PreprocessorOptions = options ?? throw new ArgumentNullException(nameof(options));
        FilePath = options.FilePath;
        ParseResult = parseResult ?? throw new ArgumentNullException(nameof(parseResult));
    }

    /// <summary>Parses source text</summary>
    public static SyntaxTree ParseText(string text, PreprocessorOptions? options = null)
    {
        var effectiveOptions = options ?? PreprocessorOptions.CreateDefault();
        var parseResult = Parser.Parse(text, effectiveOptions);
        return new SyntaxTree(text, effectiveOptions, parseResult);
    }

    /// <summary>Parses source text with an in-memory include environment</summary>
    public static SyntaxTree ParseSource(
        string text,
        string? filePath = null,
        IEnumerable<IncludeFile>? includeFiles = null,
        IEnumerable<string>? includeSearchPaths = null,
        IIncludeResolver? includeResolver = null,
        IReadOnlyDictionary<string, string>? predefinedMacros = null,
        PreprocessorEnvironment? environment = null,
        bool includeStandardHeaders = true,
        CancellationToken cancellationToken = default)
    {
        var effectiveOptions = PreprocessorOptions.CreateForInMemoryFiles(
            filePath: filePath,
            includeFiles: includeFiles,
            includeSearchPaths: includeSearchPaths,
            includeResolver: includeResolver,
            predefinedMacros: predefinedMacros,
            environment: environment,
            includeStandardHeaders: includeStandardHeaders,
            cancellationToken: cancellationToken);

        return ParseText(text, effectiveOptions);
    }
}

/// <summary>Groups target and whole-compilation transformation options</summary>
public sealed class CompilationOptions
{
    public TargetInfo Target { get; }
    public InliningOptions Inlining { get; }
    public TrimmingOptions Trimming { get; }
    public GimplePipelineOptions Gimple { get; }
    /// <summary>Gets the token that stops the compilation between its stages with an <see cref="OperationCanceledException"/></summary>
    public CancellationToken CancellationToken { get; }

    public CompilationOptions(
        TargetInfo? target = null,
        InliningOptions? inlining = null,
        TrimmingOptions? trimming = null,
        GimplePipelineOptions? gimple = null,
        CancellationToken cancellationToken = default)
    {
        Target = target ?? TargetInfo.Default;
        Inlining = inlining ?? InliningOptions.Default;
        Trimming = trimming ?? TrimmingOptions.Default;
        Gimple = gimple ?? GimplePipelineOptions.Default;
        CancellationToken = cancellationToken;
    }
}

/// <summary>Represents an immutable set of syntax trees compiled for one target</summary>
/// <remarks>Declaration collection is lazy and shared by all semantic models from this instance</remarks>
public sealed class Compilation
{
    private readonly Lazy<SemanticState> _semanticState;
    private readonly Lazy<BoundTree>[] _boundTrees;

    public string? AssemblyName { get; }
    public ImmutableArray<SyntaxTree> SyntaxTrees { get; }
    public CompilationOptions Options { get; }

    private Compilation(
        string? assemblyName,
        ImmutableArray<SyntaxTree> syntaxTrees,
        CompilationOptions options)
    {
        AssemblyName = assemblyName;
        SyntaxTrees = syntaxTrees;
        Options = options ?? new CompilationOptions();

        _semanticState = new Lazy<SemanticState>(
            () => DeclarationCollector.Collect(this),
            isThreadSafe: true);

        // Diagnostics and lowering both need a tree bound, and binding it twice would only repeat the work
        _boundTrees = new Lazy<BoundTree>[syntaxTrees.Length];
        for (var i = 0; i < syntaxTrees.Length; i++)
        {
            var tree = syntaxTrees[i];
            _boundTrees[i] = new Lazy<BoundTree>(() => Binder.BindTree(new SemanticModel(this, tree)), isThreadSafe: true);
        }
    }

    internal BoundTree GetBoundTree(SyntaxTree syntaxTree)
        => _boundTrees[SyntaxTrees.IndexOf(syntaxTree)].Value;

    /// <summary>Gets the lazily collected declaration state</summary>
    internal SemanticState SemanticState => _semanticState.Value;

    /// <summary>Gets the translation-unit scope shared by all syntax trees</summary>
    public Scope GlobalScope => SemanticState.GlobalScope;

    /// <summary>Gets diagnostics produced while collecting declarations</summary>
    public ImmutableArray<SemanticDiagnostic> SemanticDiagnostics
        => SemanticState.Diagnostics;

    /// <summary>Creates a single-source compilation for the selected target</summary>
    public static Compilation Create(
        string text,
        TargetInfo? target)
        => Create(text, null, new CompilationOptions(target));

    /// <summary>Creates a single-source compilation</summary>
    public static Compilation Create(
        string text,
        string? assemblyName = null,
        CompilationOptions? options = null,
        PreprocessorOptions? preprocessorOptions = null)
    {
        options ??= new CompilationOptions();
        return Create(
            new[] { SyntaxTree.ParseText(text, preprocessorOptions
            ?? new PreprocessorOptions(environment: PreprocessorEnvironment.ForTarget(options.Target), cancellationToken: options.CancellationToken)) },
            assemblyName,
            options);
    }

    /// <summary>Creates a single-source compilation with an in-memory include environment</summary>
    public static Compilation CreateFromSource(
        string text,
        string? filePath = null,
        IEnumerable<IncludeFile>? includeFiles = null,
        IEnumerable<string>? includeSearchPaths = null,
        IIncludeResolver? includeResolver = null,
        IReadOnlyDictionary<string, string>? predefinedMacros = null,
        PreprocessorEnvironment? environment = null,
        bool includeStandardHeaders = true,
        string? assemblyName = null,
        CompilationOptions? options = null)
    {
        options ??= new CompilationOptions();
        return Create(
            new[]
            {
                SyntaxTree.ParseSource(
                    text,
                    filePath,
                    includeFiles,
                    includeSearchPaths,
                    includeResolver,
                    predefinedMacros,
                    environment ?? PreprocessorEnvironment.ForTarget(options.Target),
                    includeStandardHeaders,
                    options.CancellationToken)
            },
            assemblyName,
            options);
    }

    /// <summary>Creates a compilation from pre-parsed syntax trees</summary>
    public static Compilation Create(
        IEnumerable<SyntaxTree> syntaxTrees,
        string? assemblyName = null,
        CompilationOptions? options = null)
    {
        if (syntaxTrees is null)
            throw new ArgumentNullException(nameof(syntaxTrees));

        return new Compilation(
            assemblyName,
            syntaxTrees.ToImmutableArray(),
            options ?? new CompilationOptions());
    }

    /// <summary>Creates a compilation with additional syntax trees</summary>
    public Compilation AddSyntaxTrees(params SyntaxTree[] syntaxTrees)
    {
        if (syntaxTrees is null)
            throw new ArgumentNullException(nameof(syntaxTrees));

        return new Compilation(
            AssemblyName,
            SyntaxTrees.AddRange(syntaxTrees),
            Options);
    }

    /// <summary>Creates a semantic view for a syntax tree in this compilation</summary>
    public SemanticModel GetSemanticModel(SyntaxTree syntaxTree)
    {
        if (syntaxTree is null)
            throw new ArgumentNullException(nameof(syntaxTree));

        if (!SyntaxTrees.Contains(syntaxTree))
            throw new ArgumentException("The syntax tree is not part of this compilation.", nameof(syntaxTree));

        return new SemanticModel(this, syntaxTree);
    }

    /// <summary>Collects syntax, declaration, and binding diagnostics</summary>
    /// <remarks>Binding diagnostics are appended after the declaration diagnostics already present in each bound tree</remarks>
    public ImmutableArray<IDiagnostic> GetDiagnostics()
    {
        var builder = ImmutableArray.CreateBuilder<IDiagnostic>();

        foreach (var tree in SyntaxTrees)
        {
            foreach (var diagnostic in tree.Diagnostics)
                builder.Add(diagnostic);
        }

        var semanticDiagnostics = SemanticDiagnostics;
        foreach (var diagnostic in semanticDiagnostics)
            builder.Add(diagnostic);

        foreach (var tree in SyntaxTrees)
        {
            var boundDiagnostics = GetSemanticModel(tree).GetBoundTree().Diagnostics;
            for (var i = semanticDiagnostics.Length; i < boundDiagnostics.Length; i++)
                builder.Add(boundDiagnostics[i]);
        }

        return builder.ToImmutable();
    }
}

/// <summary>Provides semantic queries and lowering entry points for one syntax tree</summary>
public sealed class SemanticModel
{
    private readonly Compilation _compilation;
    private readonly SyntaxTree _syntaxTree;

    internal SemanticModel(Compilation compilation, SyntaxTree syntaxTree)
    {
        _compilation = compilation ?? throw new ArgumentNullException(nameof(compilation));
        _syntaxTree = syntaxTree ?? throw new ArgumentNullException(nameof(syntaxTree));
    }

    public Compilation Compilation => _compilation;
    public SyntaxTree SyntaxTree => _syntaxTree;
    public TranslationUnitSyntax Root => _syntaxTree.Root;

    /// <summary>Binds the syntax tree into a typed semantic tree</summary>
    public BoundTree GetBoundTree() => _compilation.GetBoundTree(_syntaxTree);

    /// <summary>Lowers the bound tree into explicit control-flow form</summary>
    public GimpleTree GetGimpleTree() => GimpleTree.Lower(this);

    /// <summary>Gets the symbol introduced by a declaration syntax node</summary>
    public Symbol? GetDeclaredSymbol(SyntaxNode node)
    {
        if (node is null)
            throw new ArgumentNullException(nameof(node));

        return _compilation.SemanticState.GetDeclaredSymbol(node);
    }

    /// <summary>Gets the symbol referenced by an expression</summary>
    public Symbol? GetSymbolInfo(ExpressionSyntax expression)
    {
        if (expression is null)
            throw new ArgumentNullException(nameof(expression));

        return _compilation.SemanticState.GetReferencedSymbol(expression);
    }

    /// <summary>Gets the lexical scope associated with a syntax node</summary>
    public Scope? GetScope(SyntaxNode node)
    {
        if (node is null)
            throw new ArgumentNullException(nameof(node));

        return _compilation.SemanticState.GetScope(node);
    }

    /// <summary>Looks up an ordinary identifier from the scope of a syntax node</summary>
    public Symbol? LookupOrdinaryName(string name, SyntaxNode context)
    {
        if (name is null)
            throw new ArgumentNullException(nameof(name));
        if (context is null)
            throw new ArgumentNullException(nameof(context));

        return GetScope(context)?.LookupOrdinary(name);
    }

    /// <summary>Looks up a tag name from the scope of a syntax node</summary>
    public TagSymbol? LookupTag(string name, SyntaxNode context)
    {
        if (name is null)
            throw new ArgumentNullException(nameof(name));
        if (context is null)
            throw new ArgumentNullException(nameof(context));

        return GetScope(context)?.LookupTag(name);
    }
}

/// <summary>Stores declaration, reference, and scope maps shared by semantic models</summary>
internal sealed class SemanticState
{
    private readonly Dictionary<SyntaxNode, Symbol> _declaredSymbols;
    private readonly Dictionary<ExpressionSyntax, Symbol> _referencedSymbols;
    private readonly Dictionary<SyntaxNode, Scope> _scopes;

    public Scope GlobalScope { get; }
    public ImmutableArray<SemanticDiagnostic> Diagnostics { get; }

    /// <summary>Takes over the maps the declaration collector built, which nothing else holds afterwards</summary>
    public SemanticState(
        Scope globalScope,
        Dictionary<SyntaxNode, Symbol> declaredSymbols,
        Dictionary<ExpressionSyntax, Symbol> referencedSymbols,
        Dictionary<SyntaxNode, Scope> scopes,
        ImmutableArray<SemanticDiagnostic> diagnostics)
    {
        GlobalScope = globalScope ?? throw new ArgumentNullException(nameof(globalScope));
        _declaredSymbols = declaredSymbols;
        _referencedSymbols = referencedSymbols;
        _scopes = scopes;
        Diagnostics = diagnostics;
    }

    public Symbol? GetDeclaredSymbol(SyntaxNode node)
        => _declaredSymbols.TryGetValue(node, out var symbol) ? symbol : null;

    public Symbol? GetReferencedSymbol(ExpressionSyntax expression)
        => _referencedSymbols.TryGetValue(expression, out var symbol) ? symbol : null;

    public Scope? GetScope(SyntaxNode node)
        => _scopes.TryGetValue(node, out var scope) ? scope : null;
}

/// <summary>Describes the target-dependent signedness of plain char</summary>
public enum CharSignedness : byte { Signed, Unsigned, ImplementationDefined }


/// <summary>Defines the size and alignment of a primitive target type</summary>
public readonly struct PrimitiveLayout
{
    public int Size { get; }
    public int Alignment { get; }

    public PrimitiveLayout(int size, int alignment)
    {
        if (size <= 0)
            throw new ArgumentOutOfRangeException(nameof(size));
        if (alignment <= 0)
            throw new ArgumentOutOfRangeException(nameof(alignment));

        Size = size;
        Alignment = alignment;
    }
}

/// <summary>Defines target data layout, architecture, operating system, and features</summary>
/// <summary>Where one member sits within its containing tag</summary>
public readonly struct FieldPlacement
{
    /// <summary>Offset of the storage the member is read and written through</summary>
    public int ByteOffset { get; }
    /// <summary>Position of the least significant bit within that storage, zero for a whole member</summary>
    public int BitOffset { get; }
    /// <summary>Declared width, or zero when the member occupies whole bytes or names nothing</summary>
    public int BitWidth { get; }
    public bool IsBitField { get; }

    private FieldPlacement(int byteOffset, int bitOffset, int bitWidth, bool isBitField)
    {
        ByteOffset = byteOffset;
        BitOffset = bitOffset;
        BitWidth = bitWidth;
        IsBitField = isBitField;
    }

    public static FieldPlacement ForMember(int byteOffset)
        => new FieldPlacement(byteOffset, 0, 0, isBitField: false);

    public static FieldPlacement ForBitField(int byteOffset, int bitOffset, int bitWidth)
        => new FieldPlacement(byteOffset, bitOffset, bitWidth, isBitField: true);
}

/// <summary>Size, alignment and member placement of one tag, computed once for every consumer</summary>
public sealed class TagLayout
{
    public static TagLayout Empty { get; } = new TagLayout(0, 1, new Dictionary<FieldSymbol, FieldPlacement>());

    public int Size { get; }
    public int Alignment { get; }

    private readonly Dictionary<FieldSymbol, FieldPlacement> _placements;

    internal TagLayout(int size, int alignment, Dictionary<FieldSymbol, FieldPlacement> placements)
    {
        Size = size;
        Alignment = Math.Max(1, alignment);
        _placements = placements;
    }

    public FieldPlacement PlacementOf(FieldSymbol field)
        => field is not null && _placements.TryGetValue(field, out var placement)
            ? placement
            : FieldPlacement.ForMember(0);
}

public sealed class TargetInfo
{
    public static TargetInfo RegisterBytecode32 { get; } = CreateRegisterBytecode(pointerSize: 4);
    public static TargetInfo RegisterBytecode64 { get; } = CreateRegisterBytecode(pointerSize: 8);
    public static TargetInfo RiscV32 { get; } = ForArchitecture(TargetArchitectureKind.RiscV32);
    public static TargetInfo RiscV64 { get; } = ForArchitecture(TargetArchitectureKind.RiscV64);
    public static TargetInfo X86 { get; } = ForArchitecture(TargetArchitectureKind.I386);
    public static TargetInfo X64 { get; } = ForArchitecture(TargetArchitectureKind.X86_64);
    public static TargetInfo Arm32 { get; } = ForArchitecture(TargetArchitectureKind.Arm32, OperatingSystemKind.None,
        TargetArchitectureFeatures.ArmVfp | TargetArchitectureFeatures.ArmVfpD32 | TargetArchitectureFeatures.ArmNeon);
    public static TargetInfo Arm64 { get; } = ForArchitecture(TargetArchitectureKind.Arm64);
    public static TargetInfo Arm64Linux { get; } = ForArchitecture(TargetArchitectureKind.Arm64, OperatingSystemKind.Linux);
    public static TargetInfo Arm64Windows { get; } = ForArchitecture(TargetArchitectureKind.Arm64, OperatingSystemKind.Windows);
    public static TargetInfo RV64GLinux { get; } = ForArchitecture(TargetArchitectureKind.RiscV64, 
        OperatingSystemKind.Linux, TargetArchitectureFeatures.RiscVG);
    public static TargetInfo RVA32Linux { get; } = ForArchitecture(TargetArchitectureKind.RiscV64, 
        OperatingSystemKind.Linux, TargetArchitectureFeatures.RVA23);
    public static TargetInfo RVA32Zacas { get; } = ForArchitecture(TargetArchitectureKind.RiscV64, 
        OperatingSystemKind.Linux, TargetArchitectureFeatures.RVA23 | TargetArchitectureFeatures.RiscVZacas);
    public static TargetInfo X64Windows { get; } = ForArchitecture(TargetArchitectureKind.X86_64, OperatingSystemKind.Windows);
    public static TargetInfo X64Linux { get; } = ForArchitecture(TargetArchitectureKind.X86_64, OperatingSystemKind.Linux);
    public static TargetInfo Default => RegisterBytecode32;

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<TagSymbol, TagLayout> _tagLayouts = new();

    /// <summary>Creates the canonical data model for an architecture and operating system</summary>
    /// <remarks>Mandatory baseline features are added before the target layout is created</remarks>
    public static TargetInfo ForArchitecture(
        TargetArchitectureKind architecture,
        OperatingSystemKind operatingSystem = OperatingSystemKind.None,
        TargetArchitectureFeatures features = TargetArchitectureFeatures.None)
    {
        if (architecture is TargetArchitectureKind.I386 or TargetArchitectureKind.X86_64)
            features |= TargetArchitectureFeatures.X86Sse2;
        if (architecture == TargetArchitectureKind.Arm64)
            features |= TargetArchitectureFeatures.ArmVfp | TargetArchitectureFeatures.ArmVfpD32
                | TargetArchitectureFeatures.ArmNeon | TargetArchitectureFeatures.ArmHardFloat;
        if (architecture == TargetArchitectureKind.Arm32 && operatingSystem == OperatingSystemKind.Windows)
            features |= TargetArchitectureFeatures.ArmVfp | TargetArchitectureFeatures.ArmVfpD32
                | TargetArchitectureFeatures.ArmNeon | TargetArchitectureFeatures.ArmHardFloat;
        if (architecture is TargetArchitectureKind.RiscV32 or TargetArchitectureKind.RiscV64)
            features |= TargetArchitectureFeatures.RiscVM | TargetArchitectureFeatures.RiscVF | TargetArchitectureFeatures.RiscVA;
        if (architecture == TargetArchitectureKind.RiscV64)
            features |= TargetArchitectureFeatures.RiscVD;
        return architecture switch
        {
            TargetArchitectureKind.RegisterBytecode => RegisterBytecode32.WithFeatures(features),
            TargetArchitectureKind.RegisterBytecode64 => RegisterBytecode64.WithFeatures(features),
            TargetArchitectureKind.RiscV32 => CreateILP32(TargetArchitectureKind.RiscV32, features, operatingSystem),
            TargetArchitectureKind.I386 => CreateILP32(TargetArchitectureKind.I386, features, operatingSystem),
            TargetArchitectureKind.Arm32 => CreateArm32(features, operatingSystem),
            TargetArchitectureKind.RiscV64 => CreateLP64(TargetArchitectureKind.RiscV64, features, operatingSystem),
            TargetArchitectureKind.X86_64 => operatingSystem == OperatingSystemKind.Windows
                ? CreateWindowsX64(features)
                : CreateLP64(TargetArchitectureKind.X86_64, features, operatingSystem),
            TargetArchitectureKind.Arm64 => operatingSystem == OperatingSystemKind.Windows
                ? CreateWindowsArm64(features)
                : CreateArm64(features, operatingSystem),
            TargetArchitectureKind.Wasm32 => CreateILP32(TargetArchitectureKind.Wasm32, features, operatingSystem),
            TargetArchitectureKind.Wasm64 => CreateLP64(TargetArchitectureKind.Wasm64, features, operatingSystem),
            _ => throw new ArgumentOutOfRangeException(nameof(architecture)),
        };
    }

    public TargetArchitectureKind Architecture { get; }
    public TargetArchitectureFeatures ArchitectureFeatures { get; }
    public OperatingSystemKind OperatingSystem { get; }
    public int PointerSize { get; }
    public int PointerAlignment { get; }
    public int RegisterSize { get; }
    public int RegisterAlignment { get; }

    public PrimitiveLayout CharLayout { get; }
    public PrimitiveLayout ShortLayout { get; }
    public PrimitiveLayout IntLayout { get; }
    public PrimitiveLayout LongLayout { get; }
    public PrimitiveLayout LongLongLayout { get; }
    public PrimitiveLayout FloatLayout { get; }
    public PrimitiveLayout DoubleLayout { get; }
    public PrimitiveLayout LongDoubleLayout { get; }
    public PrimitiveLayout BoolLayout { get; }
    public TargetEndianness Endianness { get; }
    public CharSignedness CharSignedness { get; }
    public bool IsCharSigned => CharSignedness != CharSignedness.Unsigned;
    public bool Is32Bit => PointerSize == 4;
    public bool Is64Bit => PointerSize == 8;
    public bool IsRegisterBytecode => Architecture is TargetArchitectureKind.RegisterBytecode or TargetArchitectureKind.RegisterBytecode64;
    public bool IsRiscV => Architecture is TargetArchitectureKind.RiscV32 or TargetArchitectureKind.RiscV64;
    public bool IsX86 => Architecture is TargetArchitectureKind.I386 or TargetArchitectureKind.X86_64;
    public bool IsArm => Architecture is TargetArchitectureKind.Arm32 or TargetArchitectureKind.Arm64;

    /// <summary>Whether a plain load or store of main memory may be misaligned, which the RVA profiles promise through Zicclsm</summary>
    public bool SupportsMisalignedAccess => !IsRiscV || HasFeature(TargetArchitectureFeatures.RVA22);

    /// <summary>Tests whether every requested architecture feature is enabled</summary>
    public bool HasFeature(TargetArchitectureFeatures feature)
        => (ArchitectureFeatures & feature) == feature;

    /// <summary>Creates an explicit target data layout</summary>
    public TargetInfo(
        int pointerSize,
        int pointerAlignment,
        int registerSize,
        int registerAlignment,
        PrimitiveLayout charLayout,
        PrimitiveLayout shortLayout,
        PrimitiveLayout intLayout,
        PrimitiveLayout longLayout,
        PrimitiveLayout longLongLayout,
        PrimitiveLayout floatLayout,
        PrimitiveLayout doubleLayout,
        PrimitiveLayout longDoubleLayout,
        PrimitiveLayout boolLayout,
        TargetEndianness endianness,
        CharSignedness charSignedness,
        TargetArchitectureKind architecture = TargetArchitectureKind.RegisterBytecode,
        OperatingSystemKind operatingSystem = OperatingSystemKind.None,
        TargetArchitectureFeatures features = TargetArchitectureFeatures.None)
    {
        if (pointerSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(pointerSize));
        if (pointerAlignment <= 0)
            throw new ArgumentOutOfRangeException(nameof(pointerAlignment));
        if (registerSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(registerSize));
        if (registerAlignment <= 0)
            throw new ArgumentOutOfRangeException(nameof(registerAlignment));

        if (architecture is TargetArchitectureKind.I386 or TargetArchitectureKind.X86_64)
            features |= TargetArchitectureFeatures.X86Sse2;
        if (architecture == TargetArchitectureKind.Arm64)
            features |= TargetArchitectureFeatures.ArmVfp | TargetArchitectureFeatures.ArmVfpD32
                | TargetArchitectureFeatures.ArmNeon | TargetArchitectureFeatures.ArmHardFloat;
        if (architecture == TargetArchitectureKind.Arm32 && operatingSystem == OperatingSystemKind.Windows)
            features |= TargetArchitectureFeatures.ArmVfp | TargetArchitectureFeatures.ArmVfpD32
                | TargetArchitectureFeatures.ArmNeon | TargetArchitectureFeatures.ArmHardFloat;
        if (architecture is TargetArchitectureKind.RiscV32 or TargetArchitectureKind.RiscV64)
            features |= TargetArchitectureFeatures.RiscVM;

        Architecture = architecture;
        ArchitectureFeatures = features;
        PointerSize = pointerSize;
        PointerAlignment = pointerAlignment;
        RegisterSize = registerSize;
        RegisterAlignment = registerAlignment;
        CharLayout = charLayout;
        ShortLayout = shortLayout;
        IntLayout = intLayout;
        LongLayout = longLayout;
        LongLongLayout = longLongLayout;
        FloatLayout = floatLayout;
        DoubleLayout = doubleLayout;
        LongDoubleLayout = longDoubleLayout;
        BoolLayout = boolLayout;
        Endianness = endianness;
        OperatingSystem = operatingSystem;
        CharSignedness = charSignedness;
    }


    /// <summary>Creates a target description with the supplied feature set</summary>
    /// <remarks>The supplied set replaces optional features while the constructor restores mandatory baselines</remarks>
    public TargetInfo WithFeatures(TargetArchitectureFeatures features)
        => new TargetInfo(
            PointerSize,
            PointerAlignment,
            RegisterSize,
            RegisterAlignment,
            CharLayout,
            ShortLayout,
            IntLayout,
            LongLayout,
            LongLongLayout,
            FloatLayout,
            DoubleLayout,
            LongDoubleLayout,
            BoolLayout,
            Endianness,
            CharSignedness,
            Architecture,
            OperatingSystem,
            features);

    private static TargetInfo CreateRegisterBytecode(int pointerSize)
        => new TargetInfo(
            pointerSize: pointerSize,
            pointerAlignment: 4,
            registerSize: 8,
            registerAlignment: 8,
            charLayout: new PrimitiveLayout(1, 1),
            shortLayout: new PrimitiveLayout(2, 2),
            intLayout: new PrimitiveLayout(4, 4),
            longLayout: new PrimitiveLayout(8, 8),
            longLongLayout: new PrimitiveLayout(8, 8),
            floatLayout: new PrimitiveLayout(4, 4),
            doubleLayout: new PrimitiveLayout(8, 8),
            longDoubleLayout: new PrimitiveLayout(8, 8),
            boolLayout: new PrimitiveLayout(1, 1),
            endianness: TargetEndianness.Little,
            charSignedness: CharSignedness.Signed,
            architecture: TargetArchitectureKind.RegisterBytecode);

    private static TargetInfo CreateILP32(TargetArchitectureKind architecture, TargetArchitectureFeatures features, OperatingSystemKind operatingSystem)
        => new TargetInfo(
            pointerSize: 4,
            pointerAlignment: 4,
            registerSize: 4,
            registerAlignment: 4,
            charLayout: new PrimitiveLayout(1, 1),
            shortLayout: new PrimitiveLayout(2, 2),
            intLayout: new PrimitiveLayout(4, 4),
            longLayout: new PrimitiveLayout(4, 4),
            longLongLayout: new PrimitiveLayout(8, 8),
            floatLayout: new PrimitiveLayout(4, 4),
            doubleLayout: new PrimitiveLayout(8, 8),
            longDoubleLayout: new PrimitiveLayout(8, 8),
            boolLayout: new PrimitiveLayout(1, 1),
            endianness: TargetEndianness.Little,
            charSignedness: PlainCharSignedness(architecture),
            architecture: architecture,
            operatingSystem: operatingSystem,
            features: features);

    private static TargetInfo CreateLP64(TargetArchitectureKind architecture, TargetArchitectureFeatures features, OperatingSystemKind operatingSystem)
        => new TargetInfo(
            pointerSize: 8,
            pointerAlignment: 8,
            registerSize: 8,
            registerAlignment: 8,
            charLayout: new PrimitiveLayout(1, 1),
            shortLayout: new PrimitiveLayout(2, 2),
            intLayout: new PrimitiveLayout(4, 4),
            longLayout: new PrimitiveLayout(8, 8),
            longLongLayout: new PrimitiveLayout(8, 8),
            floatLayout: new PrimitiveLayout(4, 4),
            doubleLayout: new PrimitiveLayout(8, 8),
            longDoubleLayout: new PrimitiveLayout(8, 8),
            boolLayout: new PrimitiveLayout(1, 1),
            endianness: TargetEndianness.Little,
            charSignedness: PlainCharSignedness(architecture),
            architecture: architecture,
            operatingSystem: operatingSystem,
            features: features);

    private static CharSignedness PlainCharSignedness(TargetArchitectureKind architecture)
        => architecture is TargetArchitectureKind.RiscV32 or TargetArchitectureKind.RiscV64
            ? CharSignedness.Unsigned
            : CharSignedness.Signed;

    private static TargetInfo CreateArm32(TargetArchitectureFeatures features, OperatingSystemKind operatingSystem)
        => new TargetInfo(
            pointerSize: 4,
            pointerAlignment: 4,
            registerSize: 4,
            registerAlignment: 4,
            charLayout: new PrimitiveLayout(1, 1),
            shortLayout: new PrimitiveLayout(2, 2),
            intLayout: new PrimitiveLayout(4, 4),
            longLayout: new PrimitiveLayout(4, 4),
            longLongLayout: new PrimitiveLayout(8, 8),
            floatLayout: new PrimitiveLayout(4, 4),
            doubleLayout: new PrimitiveLayout(8, 8),
            longDoubleLayout: new PrimitiveLayout(8, 8),
            boolLayout: new PrimitiveLayout(1, 1),
            endianness: TargetEndianness.Little,
            charSignedness: operatingSystem == OperatingSystemKind.Windows ? CharSignedness.Signed : CharSignedness.Unsigned,
            architecture: TargetArchitectureKind.Arm32,
            operatingSystem: operatingSystem,
            features: features);

    private static TargetInfo CreateArm64(TargetArchitectureFeatures features, OperatingSystemKind operatingSystem)
        => new TargetInfo(
            pointerSize: 8,
            pointerAlignment: 8,
            registerSize: 8,
            registerAlignment: 8,
            charLayout: new PrimitiveLayout(1, 1),
            shortLayout: new PrimitiveLayout(2, 2),
            intLayout: new PrimitiveLayout(4, 4),
            longLayout: new PrimitiveLayout(8, 8),
            longLongLayout: new PrimitiveLayout(8, 8),
            floatLayout: new PrimitiveLayout(4, 4),
            doubleLayout: new PrimitiveLayout(8, 8),
            longDoubleLayout: new PrimitiveLayout(8, 8),
            boolLayout: new PrimitiveLayout(1, 1),
            endianness: TargetEndianness.Little,
            charSignedness: operatingSystem is OperatingSystemKind.Windows or OperatingSystemKind.MacOs ? CharSignedness.Signed : CharSignedness.Unsigned,
            architecture: TargetArchitectureKind.Arm64,
            operatingSystem: operatingSystem,
            features: features);

    private static TargetInfo CreateWindowsArm64(TargetArchitectureFeatures features)
        => new TargetInfo(
            pointerSize: 8,
            pointerAlignment: 8,
            registerSize: 8,
            registerAlignment: 8,
            charLayout: new PrimitiveLayout(1, 1),
            shortLayout: new PrimitiveLayout(2, 2),
            intLayout: new PrimitiveLayout(4, 4),
            longLayout: new PrimitiveLayout(4, 4),
            longLongLayout: new PrimitiveLayout(8, 8),
            floatLayout: new PrimitiveLayout(4, 4),
            doubleLayout: new PrimitiveLayout(8, 8),
            longDoubleLayout: new PrimitiveLayout(8, 8),
            boolLayout: new PrimitiveLayout(1, 1),
            endianness: TargetEndianness.Little,
            charSignedness: CharSignedness.Signed,
            architecture: TargetArchitectureKind.Arm64,
            operatingSystem: OperatingSystemKind.Windows,
            features: features);

    private static TargetInfo CreateWindowsX64(TargetArchitectureFeatures features)
        => new TargetInfo(
            pointerSize: 8,
            pointerAlignment: 8,
            registerSize: 8,
            registerAlignment: 8,
            charLayout: new PrimitiveLayout(1, 1),
            shortLayout: new PrimitiveLayout(2, 2),
            intLayout: new PrimitiveLayout(4, 4),
            longLayout: new PrimitiveLayout(4, 4),
            longLongLayout: new PrimitiveLayout(8, 8),
            floatLayout: new PrimitiveLayout(4, 4),
            doubleLayout: new PrimitiveLayout(8, 8),
            longDoubleLayout: new PrimitiveLayout(8, 8),
            boolLayout: new PrimitiveLayout(1, 1),
            endianness: TargetEndianness.Little,
            charSignedness: CharSignedness.Signed,
            architecture: TargetArchitectureKind.X86_64,
            operatingSystem: OperatingSystemKind.Windows,
             features: features);

    /// <summary>Gets the storage size of a qualified type in bytes</summary>
    public int SizeOf(QualifiedType type)
        => SizeOf(type.Type);

    /// <summary>Gets the required alignment of a qualified type in bytes</summary>
    /// <remarks>An atomic object of a size the hardware accesses at once is aligned to its size</remarks>
    public int AlignOf(QualifiedType type)
    {
        int alignment = AlignOf(type.Type);
        if ((type.Qualifiers & TypeQualifiers.Atomic) == 0)
            return alignment;
        int size = SizeOf(type.Type);
        return size <= 16 && BitOperations.IsPow2(size) ? Math.Max(alignment, size) : alignment;
    }

    /// <summary>Gets the storage size of a type in bytes</summary>
    /// <remarks>Incomplete arrays, functions, and incomplete tags have size zero</remarks>
    public int SizeOf(CType type)
    {
        if (type is null)
            throw new ArgumentNullException(nameof(type));

        switch (type)
        {
            case BuiltinType builtin:
                return GetPrimitiveLayout(builtin.BuiltinKind).Size;

            case VectorType vector:
                return vector.IsScalable ? throw new InvalidOperationException("A scalable vector has no static storage size") : vector.FixedSize;

            case RVVectorType vector:
                return Math.Max(1, TargetRegisterInfo.VectorRegisterSize(this) * vector.RegisterCount);

            case PointerType:
                return PointerSize;

            case ArrayType array when array.Length.HasValue:
                return checked(SizeOf(array.ElementType) * (int)array.Length.Value);

            case VariableArrayType:
                throw new InvalidOperationException("A variable length array has no size at compile time.");

            case ArrayType:
                return 0;

            case EnumType:
                return IntLayout.Size;

            case FunctionType:
                return 0;

            case TagType tag:
                return SizeOfTag(tag.Symbol);

            case CErrorType:
                return 0;

            default:
                return 0;
        }
    }

    /// <summary>Gets the required alignment of a type in bytes</summary>
    /// <remarks>Error and function types use alignment one to keep recovery paths total</remarks>
    public int AlignOf(CType type)
    {
        if (type is null)
            throw new ArgumentNullException(nameof(type));

        switch (type)
        {
            case BuiltinType builtin:
                return GetPrimitiveLayout(builtin.BuiltinKind).Alignment;

            case VectorType vector:
                return vector.IsScalable ? 16 : vector.FixedSize;

            case RVVectorType:
                return Math.Max(1, TargetRegisterInfo.VectorRegisterSize(this));

            case PointerType:
                return PointerAlignment;

            case ArrayType array:
                return AlignOf(array.ElementType);

            case EnumType:
                return IntLayout.Alignment;

            case FunctionType:
                return 1;

            case TagType tag:
                return AlignOfTag(tag.Symbol);

            case CErrorType:
                return 1;

            default:
                return 1;
        }
    }

    /// <summary>Gets the alignment of an object, which its declaration can make stricter than that of its type</summary>
    public int AlignOf(TypedSymbol symbol) => Math.Max(AlignOf(symbol.Type), symbol.Alignment);

    private int SizeOfTag(TagSymbol symbol)
        => symbol is null || !symbol.IsComplete ? 0 : GetTagLayout(symbol).Size;

    private int AlignOfTag(TagSymbol symbol)
        => symbol is null || !symbol.IsComplete ? 1 : GetTagLayout(symbol).Alignment;

    /// <summary>Gets where every member of a tag sits, computed once and shared by every consumer</summary>
    public TagLayout GetTagLayout(TagSymbol symbol)
    {
        if (symbol is null)
            throw new ArgumentNullException(nameof(symbol));

        // Not cached: an incomplete tag gets its layout once the body closes
        if (!symbol.IsComplete)
            return TagLayout.Empty;

        return _tagLayouts.GetValue(symbol, ComputeTagLayout);
    }

    /// <summary>Gets where one member sits within its containing tag</summary>
    public FieldPlacement GetFieldPlacement(FieldSymbol field)
    {
        if (field is null)
            throw new ArgumentNullException(nameof(field));

        return GetTagLayout(field.ContainingTag).PlacementOf(field);
    }

    private TagLayout ComputeTagLayout(TagSymbol symbol)
    {
        if (!symbol.IsComplete)
            return TagLayout.Empty;
        if (symbol.PrescribedLayout is not null)
            return symbol.PrescribedLayout;

        var placements = new Dictionary<FieldSymbol, FieldPlacement>(ReferenceEqualityComparer.Instance);
        var alignment = 1;

        if (symbol.TagKind == TagKind.Union)
        {
            var size = 0;
            foreach (var field in symbol.Fields)
            {
                alignment = Math.Max(alignment, AlignOf(field));
                size = Math.Max(size, MemberStorageSize(field));
                placements[field] = field.IsBitField
                    ? FieldPlacement.ForBitField(0, 0, Math.Min(field.BitWidth!.Value, MemberStorageBits(field)))
                    : FieldPlacement.ForMember(0);
            }

            return new TagLayout(AlignTo(size, alignment), alignment, placements);
        }

        var bitCursor = 0;
        foreach (var field in symbol.Fields)
        {
            alignment = Math.Max(alignment, AlignOf(field));
            if (!field.IsBitField)
            {
                var memberAlignment = AlignOf(field);
                var byteOffset = AlignTo(BytesFor(bitCursor), memberAlignment);
                placements[field] = FieldPlacement.ForMember(byteOffset);
                bitCursor = checked((byteOffset + SizeOf(field.Type)) * 8);
                continue;
            }

            var unitBits = MemberStorageBits(field);
            var width = Math.Min(field.BitWidth!.Value, unitBits);
            if (width == 0)
            {
                // A zero width names no member and closes the unit the ones before it were sharing
                bitCursor = AlignTo(bitCursor, unitBits);
                placements[field] = FieldPlacement.ForBitField(BytesFor(bitCursor), 0, 0);
                continue;
            }

            // A bit-field may not straddle a boundary of the type it was declared with
            if (checked(bitCursor % unitBits) + width > unitBits)
                bitCursor = AlignTo(bitCursor, unitBits);

            var unitOffset = checked(bitCursor / unitBits * SizeOf(field.Type));
            placements[field] = FieldPlacement.ForBitField(unitOffset, checked(bitCursor - unitOffset * 8), width);
            bitCursor = checked(bitCursor + width);
        }

        return new TagLayout(AlignTo(BytesFor(bitCursor), alignment), alignment, placements);
    }

    private int MemberStorageSize(FieldSymbol field)
        => Math.Max(1, SizeOf(field.Type));

    private int MemberStorageBits(FieldSymbol field)
        => checked(MemberStorageSize(field) * 8);

    private static int BytesFor(int bits)
        => checked((bits + 7) / 8);

    private static int AlignTo(int value, int alignment)
    {
        if (alignment <= 1)
            return value;

        var remainder = value % alignment;
        return remainder == 0 ? value : checked(value + alignment - remainder);
    }

    private PrimitiveLayout GetPrimitiveLayout(BuiltinTypeKind kind)
    {
        switch (kind)
        {
            case BuiltinTypeKind.Void:
                return new PrimitiveLayout(1, 1);
            case BuiltinTypeKind.Bool:
                return BoolLayout;
            case BuiltinTypeKind.Char:
            case BuiltinTypeKind.SignedChar:
            case BuiltinTypeKind.UnsignedChar:
                return CharLayout;
            case BuiltinTypeKind.Short:
            case BuiltinTypeKind.UnsignedShort:
                return ShortLayout;
            case BuiltinTypeKind.Int:
            case BuiltinTypeKind.UnsignedInt:
                return IntLayout;
            case BuiltinTypeKind.Long:
            case BuiltinTypeKind.UnsignedLong:
                return LongLayout;
            case BuiltinTypeKind.LongLong:
            case BuiltinTypeKind.UnsignedLongLong:
                return LongLongLayout;
            case BuiltinTypeKind.Float:
                return FloatLayout;
            case BuiltinTypeKind.Double:
                return DoubleLayout;
            case BuiltinTypeKind.LongDouble:
                return LongDoubleLayout;
            case BuiltinTypeKind.Int128:
            case BuiltinTypeKind.UnsignedInt128:
                return new PrimitiveLayout(16, 16);
            default:
                return IntLayout;
        }
    }
}

/// <summary>Identifies qualifiers applied to a type occurrence</summary>
[Flags]
public enum TypeQualifiers : byte
{
    None = 0,
    Const = 1,
    Volatile = 2,
    Restrict = 4,
    Atomic = 8
}

/// <summary>Identifies the semantic category of a type</summary>
public enum TypeKind : byte
{
    Error,
    Builtin,
    Pointer,
    Array,
    Function,
    Struct,
    Union,
    Enum,
    Vector
}

/// <summary>Identifies a built-in scalar or void type</summary>
public enum BuiltinTypeKind : byte
{
    Void,
    Bool,
    Char,
    SignedChar,
    UnsignedChar,
    Short,
    UnsignedShort,
    Int,
    UnsignedInt,
    Long,
    UnsignedLong,
    LongLong,
    UnsignedLongLong,
    Float,
    Double,
    LongDouble,
    Int128,
    UnsignedInt128
}

/// <summary>Pairs a semantic type with qualifiers applied at this occurrence</summary>
public readonly struct QualifiedType : IEquatable<QualifiedType>
{
    public CType Type { get; }
    public TypeQualifiers Qualifiers { get; }

    public QualifiedType(CType type, TypeQualifiers qualifiers = TypeQualifiers.None)
    {
        Type = type ?? CErrorType.Instance;
        Qualifiers = qualifiers;
    }

    /// <summary>Gets whether the type represents semantic recovery</summary>
    public bool IsError => Type is CErrorType;

    /// <summary>Formats the type and its qualifiers for diagnostics</summary>
    public string ToDisplayString()
    {
        if (Qualifiers == TypeQualifiers.None)
            return Type.ToDisplayString();

        return Type.ToDisplayString() + " " + Qualifiers.ToString().ToLowerInvariant();
    }

    public override string ToString()
        => ToDisplayString();

    public bool Equals(QualifiedType other)
        => ReferenceEquals(Type, other.Type) && Qualifiers == other.Qualifiers;

    public override bool Equals(object? obj)
        => obj is QualifiedType other && Equals(other);

    public override int GetHashCode()
        => HashCode.Combine(RuntimeHelpers.GetHashCode(Type), Qualifiers);
}

/// <summary>Base class for semantic types</summary>
public abstract class CType
{
    public abstract TypeKind Kind { get; }
    public abstract string ToDisplayString();

    public override string ToString()
        => ToDisplayString();
}

/// <summary>Represents an invalid or unresolved type while preserving tree shape</summary>
public sealed class CErrorType : CType
{
    public static CErrorType Instance { get; } = new CErrorType();

    private CErrorType()
    {
    }

    public override TypeKind Kind => TypeKind.Error;

    public override string ToDisplayString()
        => "<error-type>";
}

/// <summary>Represents a built-in scalar or void type</summary>
public sealed class BuiltinType : CType
{
    public BuiltinTypeKind BuiltinKind { get; }

    public override TypeKind Kind => TypeKind.Builtin;

    public BuiltinType(BuiltinTypeKind kind)
    {
        BuiltinKind = kind;
    }

    public override string ToDisplayString()
    {
        switch (BuiltinKind)
        {
            case BuiltinTypeKind.Void:
                return "void";
            case BuiltinTypeKind.Bool:
                return "_Bool";
            case BuiltinTypeKind.Char:
                return "char";
            case BuiltinTypeKind.SignedChar:
                return "signed char";
            case BuiltinTypeKind.UnsignedChar:
                return "unsigned char";
            case BuiltinTypeKind.Short:
                return "short";
            case BuiltinTypeKind.UnsignedShort:
                return "unsigned short";
            case BuiltinTypeKind.Int:
                return "int";
            case BuiltinTypeKind.UnsignedInt:
                return "unsigned int";
            case BuiltinTypeKind.Long:
                return "long";
            case BuiltinTypeKind.UnsignedLong:
                return "unsigned long";
            case BuiltinTypeKind.LongLong:
                return "long long";
            case BuiltinTypeKind.UnsignedLongLong:
                return "unsigned long long";
            case BuiltinTypeKind.Float:
                return "float";
            case BuiltinTypeKind.Double:
                return "double";
            case BuiltinTypeKind.LongDouble:
                return "long double";
            case BuiltinTypeKind.Int128:
                return "__int128";
            case BuiltinTypeKind.UnsignedInt128:
                return "unsigned __int128";
            default:
                return "<builtin>";
        }
    }
}

/// <summary>A vector of scalar elements, either a fixed byte width or one scalable register</summary>
public sealed class VectorType : CType
{
    public QualifiedType ElementType { get; }
    public int ElementSize { get; }
    public int FixedSize { get; }
    public bool IsScalable => FixedSize == 0;
    public bool IsMask { get; }
    // Mixed-width operations share a lane count by using a fraction of the register for narrower elements
    public int RegisterScaleLog2 { get; }
    // An accumulator carried across scalable iterations needs the lanes past a short last vl left as they were
    public bool KeepsTail { get; }
    public int PayloadSize => FixedSize >> -RegisterScaleLog2;
    public override TypeKind Kind => TypeKind.Vector;

    internal VectorType(QualifiedType elementType, int elementSize, int fixedSize, bool isMask = false, int registerScaleLog2 = 0, bool keepsTail = false)
    {
        ElementType = elementType;
        ElementSize = elementSize;
        FixedSize = fixedSize;
        IsMask = isMask;
        RegisterScaleLog2 = registerScaleLog2;
        KeepsTail = keepsTail;
    }

    public override string ToDisplayString()
        => (IsMask ? "mask<" : "vector<") + ElementType.ToDisplayString() + ", " +
            (IsScalable ? "scalable/" + (1 << -RegisterScaleLog2) : (PayloadSize / ElementSize).ToString()) + ">";
}

/// <summary>Describes a scalable vector built-in and its element properties</summary>
public sealed class RVVectorType : CType
{
    // Every built-in the V extension defines, spelt the one way the intrinsics spell it
    private static readonly FrozenDictionary<string, RVVectorType> Builtins = CreateBuiltins();

    public int ElementWidth { get; }
    public int LengthMultiplierLog2 { get; }
    public bool IsMask { get; }
    public bool IsFloating { get; }
    public bool IsUnsigned { get; }
    public string BuiltinName { get; }

    /// <summary>Counts the fields a segment tuple holds, which is one for a plain vector</summary>
    public int SegmentCount { get; }

    /// <summary>Counts the vector registers one field of this type occupies</summary>
    public int FieldRegisterCount => IsMask || LengthMultiplierLog2 <= 0 ? 1 : 1 << LengthMultiplierLog2;

    /// <summary>Counts the vector registers one value of this type occupies</summary>
    public int RegisterCount => SegmentCount * FieldRegisterCount;

    public override TypeKind Kind => TypeKind.Vector;

    private RVVectorType(string builtinName, int elementWidth, int lengthMultiplierLog2, bool isMask, bool isFloating, bool isUnsigned, int segmentCount = 1)
    {
        BuiltinName = builtinName;
        ElementWidth = elementWidth;
        LengthMultiplierLog2 = lengthMultiplierLog2;
        IsMask = isMask;
        IsFloating = isFloating;
        IsUnsigned = isUnsigned;
        SegmentCount = segmentCount;
    }

    public override string ToDisplayString()
        => BuiltinName;

    /// <summary>Tests whether an identifier names a vector built-in</summary>
    public static bool IsBuiltinName(string name)
        => Parse(name) is not null;

    /// <summary>Maps a vector built-in name to its canonical type</summary>
    public static bool TryParseBuiltinName(string name, out RVVectorType type)
    {
        type = Parse(name)!;
        return type is not null;
    }

    private static RVVectorType? Parse(string name)
        => name is not null && name.StartsWith("__rvv_", StringComparison.Ordinal) && Builtins.TryGetValue(name, out var type) ? type : null;

    private static FrozenDictionary<string, RVVectorType> CreateBuiltins()
    {
        var names = new List<string>();
        foreach (var ratio in new[] { 1, 2, 4, 8, 16, 32, 64 })
            names.Add($"__rvv_bool{ratio}_t");
        foreach (var prefix in new[] { "int", "uint", "float" })
        {
            foreach (var width in new[] { 8, 16, 32, 64 })
            {
                foreach (var multiplier in new[] { "mf8", "mf4", "mf2", "m1", "m2", "m4", "m8" })
                {
                    names.Add($"__rvv_{prefix}{width}{multiplier}_t");
                    for (var segments = 2; segments <= 8; segments++)
                        names.Add($"__rvv_{prefix}{width}{multiplier}x{segments}_t");
                }
            }
        }

        var builtins = new Dictionary<string, RVVectorType>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (Create(name) is RVVectorType type)
                builtins.Add(name, type);
        }
        return builtins.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static RVVectorType? Create(string name)
    {
        if (!name.StartsWith("__rvv_", StringComparison.Ordinal) || !name.EndsWith("_t", StringComparison.Ordinal))
            return null;

        var body = name.Substring("__rvv_".Length, name.Length - "__rvv_".Length - "_t".Length);
        if (body.StartsWith("bool", StringComparison.Ordinal))
        {
            return TryParseUnsigned(body.Substring("bool".Length), out var ratio) && ratio is 1 or 2 or 4 or 8 or 16 or 32 or 64
                ? new RVVectorType(name, 1, 0, isMask: true, isFloating: false, isUnsigned: true)
                : null;
        }

        bool floating = body.StartsWith("float", StringComparison.Ordinal);
        bool unsigned = body.StartsWith("uint", StringComparison.Ordinal);
        var prefix = floating ? "float" : unsigned ? "uint" : "int";
        if (!body.StartsWith(prefix, StringComparison.Ordinal))
            return null;

        var multiplierIndex = body.IndexOf('m', prefix.Length);
        if (multiplierIndex < 0)
            return null;

        if (!TryParseUnsigned(body.Substring(prefix.Length, multiplierIndex - prefix.Length), out var elementWidth))
            return null;
        if (elementWidth is not (8 or 16 or 32 or 64) || (floating && elementWidth is not (32 or 64)))
            return null;

        var multiplier = body.Substring(multiplierIndex + 1);
        // A segment tuple spells the count of fields it holds after its length multiplier
        var segments = 1;
        var segmentIndex = multiplier.IndexOf('x');
        if (segmentIndex >= 0)
        {
            if (!TryParseUnsigned(multiplier.Substring(segmentIndex + 1), out segments) || segments is < 2 or > 8)
                return null;
            multiplier = multiplier.Substring(0, segmentIndex);
        }

        var fractional = multiplier.StartsWith("f", StringComparison.Ordinal);
        if (!TryParseUnsigned(fractional ? multiplier.Substring(1) : multiplier, out var scale) || scale is not (1 or 2 or 4 or 8))
            return null;
        if (fractional && scale == 1)
            return null;

        var log2 = System.Numerics.BitOperations.Log2((uint)scale);
        if (fractional)
            log2 = -log2;

        // A group must hold at least one element and no more than ELEN of them
        var elementsPerGroup = log2 <= 0 ? elementWidth << -log2 : elementWidth >> log2;
        if (elementsPerGroup is < 1 or > 64)
            return null;

        if (segments * (log2 <= 0 ? 1 : 1 << log2) > 8)
            return null;

        return new RVVectorType(name, elementWidth, log2, isMask: false, isFloating: floating, isUnsigned: unsigned, segments);
    }

    private static bool TryParseUnsigned(string text, out int value)
        => int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value);
}

/// <summary>Represents a pointer to a qualified type</summary>
public sealed class PointerType : CType
{
    public QualifiedType PointeeType { get; }

    public PointerType(QualifiedType pointeeType)
    {
        PointeeType = pointeeType;
    }

    public override TypeKind Kind => TypeKind.Pointer;

    public override string ToDisplayString()
        => PointeeType.ToDisplayString() + "*";
}

/// <summary>Represents an array with an optional constant length</summary>
/// <remarks>A null length denotes an incomplete array type</remarks>
public class ArrayType : CType
{
    public QualifiedType ElementType { get; }
    public long? Length { get; }

    public ArrayType(QualifiedType elementType, long? length)
    {
        ElementType = elementType;
        Length = length;
    }

    public override TypeKind Kind => TypeKind.Array;

    public override string ToDisplayString()
        => ElementType.ToDisplayString() + "[" + (Length.HasValue ? Length.Value.ToString() : string.Empty) + "]";

    public static bool HasVariableSize(QualifiedType type)
    {
        for (var current = type.Type; current is ArrayType array; current = array.ElementType.Type)
        {
            if (array is VariableArrayType)
                return true;
        }
        return false;
    }

    public static bool IsVariablyModified(QualifiedType type)
    {
        for (var current = type.Type; ;)
        {
            switch (current)
            {
                case VariableArrayType:
                    return true;
                case ArrayType array:
                    current = array.ElementType.Type;
                    break;
                case PointerType pointer:
                    current = pointer.PointeeType.Type;
                    break;
                default:
                    return false;
            }
        }
    }
}

public sealed class VariableArrayType : ArrayType
{
    public ExpressionSyntax LengthSyntax { get; }
    public Scope LengthScope { get; }

    public VariableArrayType(QualifiedType elementType, ExpressionSyntax lengthSyntax, Scope lengthScope)
        : base(elementType, null)
    {
        LengthSyntax = lengthSyntax;
        LengthScope = lengthScope;
    }

    public override string ToDisplayString()
        => ElementType.ToDisplayString() + "[*]";
}

/// <summary>Represents a function signature</summary>
/// <remarks>Parameter types are meaningful only when a prototype is present</remarks>
public sealed class FunctionType : CType
{
    public QualifiedType ReturnType { get; }
    public ImmutableArray<ParameterSymbol> Parameters { get; }
    public bool HasPrototype { get; }
    public bool IsVariadic { get; }

    public FunctionType(
        QualifiedType returnType,
        ImmutableArray<ParameterSymbol> parameters,
        bool hasPrototype,
        bool isVariadic)
    {
        ReturnType = returnType;
        Parameters = parameters.IsDefault ? ImmutableArray<ParameterSymbol>.Empty : parameters;
        HasPrototype = hasPrototype;
        IsVariadic = isVariadic;
    }

    public override TypeKind Kind => TypeKind.Function;

    public override string ToDisplayString()
    {
        var parameters = HasPrototype
            ? string.Join(", ", Parameters.Select(static p => p.Type.ToDisplayString()))
            : string.Empty;

        if (IsVariadic)
            parameters = parameters.Length == 0 ? "..." : parameters + ", ...";

        return ReturnType.ToDisplayString() + " (" + parameters + ")";
    }
}

/// <summary>Identifies the declaration category of a tag symbol</summary>
public enum TagKind : byte { Struct, Union, Enum }

/// <summary>Represents a struct, union, or enum through its tag symbol</summary>
public sealed class TagType : CType
{
    public TagSymbol Symbol { get; }

    public TagType(TagSymbol symbol)
    {
        Symbol = symbol ?? throw new ArgumentNullException(nameof(symbol));
    }

    public override TypeKind Kind
    {
        get
        {
            switch (Symbol.TagKind)
            {
                case TagKind.Struct:
                    return TypeKind.Struct;
                case TagKind.Union:
                    return TypeKind.Union;
                default:
                    return TypeKind.Enum;
            }
        }
    }

    public override string ToDisplayString()
        => Symbol.TagKind.ToString().ToLowerInvariant() + " " + Symbol.Name;
}

/// <summary>Represents an enum through its tag symbol</summary>
public sealed class EnumType : CType
{
    public TagSymbol Symbol { get; }

    public EnumType(TagSymbol symbol)
    {
        Symbol = symbol ?? throw new ArgumentNullException(nameof(symbol));
    }

    public override TypeKind Kind => TypeKind.Enum;

    public override string ToDisplayString()
        => "enum " + Symbol.Name;
}

/// <summary>Provides canonical built-in types and factories for composite types</summary>
public sealed class TypeCatalog
{
    public static TypeCatalog Instance { get; } = new TypeCatalog();

    public BuiltinType Void { get; } = new BuiltinType(BuiltinTypeKind.Void);
    public BuiltinType Bool { get; } = new BuiltinType(BuiltinTypeKind.Bool);
    public BuiltinType Char { get; } = new BuiltinType(BuiltinTypeKind.Char);
    public BuiltinType SignedChar { get; } = new BuiltinType(BuiltinTypeKind.SignedChar);
    public BuiltinType UnsignedChar { get; } = new BuiltinType(BuiltinTypeKind.UnsignedChar);
    public BuiltinType Short { get; } = new BuiltinType(BuiltinTypeKind.Short);
    public BuiltinType UnsignedShort { get; } = new BuiltinType(BuiltinTypeKind.UnsignedShort);
    public BuiltinType Int { get; } = new BuiltinType(BuiltinTypeKind.Int);
    public BuiltinType UnsignedInt { get; } = new BuiltinType(BuiltinTypeKind.UnsignedInt);
    public BuiltinType Long { get; } = new BuiltinType(BuiltinTypeKind.Long);
    public BuiltinType UnsignedLong { get; } = new BuiltinType(BuiltinTypeKind.UnsignedLong);
    public BuiltinType LongLong { get; } = new BuiltinType(BuiltinTypeKind.LongLong);
    public BuiltinType UnsignedLongLong { get; } = new BuiltinType(BuiltinTypeKind.UnsignedLongLong);
    public BuiltinType Float { get; } = new BuiltinType(BuiltinTypeKind.Float);
    public BuiltinType Double { get; } = new BuiltinType(BuiltinTypeKind.Double);
    public BuiltinType LongDouble { get; } = new BuiltinType(BuiltinTypeKind.LongDouble);
    public BuiltinType Int128 { get; } = new BuiltinType(BuiltinTypeKind.Int128);
    public BuiltinType UnsignedInt128 { get; } = new BuiltinType(BuiltinTypeKind.UnsignedInt128);

    private TypeCatalog() { }

    private readonly ConcurrentDictionary<(CType Element, int ElementSize, int Size), VectorType> _vectors = new();

    /// <summary>Gets the one fixed-width vector type of an element and byte size</summary>
    public VectorType VectorOf(QualifiedType elementType, int elementSize, int size)
        => _vectors.GetOrAdd((elementType.Type, elementSize, size), static key => new VectorType(new QualifiedType(key.Element), key.ElementSize, key.Size));

    /// <summary>Creates a pointer type</summary>
    public PointerType PointerTo(QualifiedType pointee)
        => new PointerType(pointee);

    /// <summary>Creates a complete or incomplete array type</summary>
    public ArrayType ArrayOf(QualifiedType elementType, long? length)
        => new ArrayType(elementType, length);

    /// <summary>Creates a function type</summary>
    public FunctionType FunctionReturning(
        QualifiedType returnType,
        ImmutableArray<ParameterSymbol> parameters,
        bool hasPrototype,
        bool isVariadic)
    {
        return new FunctionType(returnType, parameters, hasPrototype, isVariadic);
    }

    /// <summary>Gets a qualified canonical built-in type</summary>
    public QualifiedType Builtin(BuiltinTypeKind kind, TypeQualifiers qualifiers = TypeQualifiers.None)
    {
        switch (kind)
        {
            case BuiltinTypeKind.Void:
                return new QualifiedType(Void, qualifiers);
            case BuiltinTypeKind.Bool:
                return new QualifiedType(Bool, qualifiers);
            case BuiltinTypeKind.Char:
                return new QualifiedType(Char, qualifiers);
            case BuiltinTypeKind.SignedChar:
                return new QualifiedType(SignedChar, qualifiers);
            case BuiltinTypeKind.UnsignedChar:
                return new QualifiedType(UnsignedChar, qualifiers);
            case BuiltinTypeKind.Short:
                return new QualifiedType(Short, qualifiers);
            case BuiltinTypeKind.UnsignedShort:
                return new QualifiedType(UnsignedShort, qualifiers);
            case BuiltinTypeKind.Int:
                return new QualifiedType(Int, qualifiers);
            case BuiltinTypeKind.UnsignedInt:
                return new QualifiedType(UnsignedInt, qualifiers);
            case BuiltinTypeKind.Long:
                return new QualifiedType(Long, qualifiers);
            case BuiltinTypeKind.UnsignedLong:
                return new QualifiedType(UnsignedLong, qualifiers);
            case BuiltinTypeKind.LongLong:
                return new QualifiedType(LongLong, qualifiers);
            case BuiltinTypeKind.UnsignedLongLong:
                return new QualifiedType(UnsignedLongLong, qualifiers);
            case BuiltinTypeKind.Float:
                return new QualifiedType(Float, qualifiers);
            case BuiltinTypeKind.Double:
                return new QualifiedType(Double, qualifiers);
            case BuiltinTypeKind.LongDouble:
                return new QualifiedType(LongDouble, qualifiers);
            case BuiltinTypeKind.Int128:
                return new QualifiedType(Int128, qualifiers);
            case BuiltinTypeKind.UnsignedInt128:
                return new QualifiedType(UnsignedInt128, qualifiers);
            default:
                return new QualifiedType(CErrorType.Instance, qualifiers);
        }
    }

}


/// <summary>Stores ordinary identifiers, tags, and labels for one lexical scope</summary>
public sealed class Scope
{
    private readonly Dictionary<string, Symbol> _ordinarySymbols = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TagSymbol> _tagSymbols = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LabelSymbol> _labelSymbols = new(StringComparer.Ordinal);

    public Scope? Parent { get; }
    public SyntaxNode? DeclaringSyntax { get; }

    public Scope(Scope? parent, SyntaxNode? declaringSyntax)
    {
        Parent = parent;
        DeclaringSyntax = declaringSyntax;
    }

    public IEnumerable<Symbol> OrdinarySymbols => _ordinarySymbols.Values;
    public IEnumerable<TagSymbol> Tags => _tagSymbols.Values;
    public IEnumerable<LabelSymbol> Labels => _labelSymbols.Values;

    /// <summary>Adds an ordinary symbol when the current scope has no matching name</summary>
    public bool TryDeclareOrdinary(Symbol symbol, out Symbol? existing)
    {
        if (symbol is null)
            throw new ArgumentNullException(nameof(symbol));

        if (_ordinarySymbols.TryGetValue(symbol.Name, out existing))
            return false;

        _ordinarySymbols.Add(symbol.Name, symbol);
        return true;
    }

    /// <summary>Replaces the ordinary symbol associated with its name in this scope</summary>
    public void ReplaceOrdinary(Symbol symbol)
    {
        if (symbol is null)
            throw new ArgumentNullException(nameof(symbol));

        _ordinarySymbols[symbol.Name] = symbol;
    }

    /// <summary>Adds a tag when the current scope has no matching name</summary>
    public bool TryDeclareTag(TagSymbol symbol, out TagSymbol? existing)
    {
        if (symbol is null)
            throw new ArgumentNullException(nameof(symbol));

        if (_tagSymbols.TryGetValue(symbol.Name, out existing))
            return false;

        _tagSymbols.Add(symbol.Name, symbol);
        return true;
    }

    /// <summary>Adds a label when the current scope has no matching name</summary>
    public bool TryDeclareLabel(LabelSymbol symbol, out LabelSymbol? existing)
    {
        if (symbol is null)
            throw new ArgumentNullException(nameof(symbol));

        if (_labelSymbols.TryGetValue(symbol.Name, out existing))
            return false;

        _labelSymbols.Add(symbol.Name, symbol);
        return true;
    }

    /// <summary>Looks up an ordinary identifier through the parent chain</summary>
    public Symbol? LookupOrdinary(string name)
    {
        for (var scope = this; scope is not null; scope = scope.Parent)
        {
            if (scope._ordinarySymbols.TryGetValue(name, out var symbol))
                return symbol;
        }

        return null;
    }

    /// <summary>Looks up a tag declared in this scope itself</summary>
    public TagSymbol? LookupOwnTag(string name)
        => _tagSymbols.TryGetValue(name, out var symbol) ? symbol : null;

    /// <summary>Looks up a tag through the parent chain</summary>
    public TagSymbol? LookupTag(string name)
    {
        for (var scope = this; scope is not null; scope = scope.Parent)
        {
            if (scope._tagSymbols.TryGetValue(name, out var symbol))
                return symbol;
        }

        return null;
    }

    /// <summary>Looks up a label through the parent chain</summary>
    public LabelSymbol? LookupLabel(string name)
    {
        for (var scope = this; scope is not null; scope = scope.Parent)
        {
            if (scope._labelSymbols.TryGetValue(name, out var symbol))
                return symbol;
        }

        return null;
    }
}
