using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Text;

namespace Cnidaria;

internal sealed class BuildCompileRequest
{
    private readonly Func<string, byte[]> _read;

    internal BuildCompileRequest(
        string module,
        BuildOutputKind outputKind,
        TargetArchitectureKind architecture,
        OperatingSystemKind operatingSystem,
        TargetArchitectureFeatures features,
        string configuration,
        IReadOnlyList<BuildSource> sources,
        IReadOnlyList<BuildSource> nativeLibraries,
        IReadOnlyList<BuildSource> references,
        IReadOnlyDictionary<string, string> properties,
        Func<string, byte[]> read,
        CancellationToken cancellationToken)
    {
        Module = module;
        OutputKind = outputKind;
        Architecture = architecture;
        OperatingSystem = operatingSystem;
        Features = features;
        Configuration = configuration;
        Sources = sources;
        NativeLibraries = nativeLibraries;
        References = references;
        Properties = properties;
        _read = read;
        CancellationToken = cancellationToken;
    }

    internal string Module { get; }
    internal BuildOutputKind OutputKind { get; }
    internal TargetArchitectureKind Architecture { get; }
    internal OperatingSystemKind OperatingSystem { get; }
    internal TargetArchitectureFeatures Features { get; }
    internal string Configuration { get; }
    internal IReadOnlyList<BuildSource> Sources { get; }
    internal IReadOnlyList<BuildSource> NativeLibraries { get; }
    ///<summary>The metadata libraries of the same project that the sources use</summary>
    internal IReadOnlyList<BuildSource> References { get; }
    internal IReadOnlyDictionary<string, string> Properties { get; }
    internal CancellationToken CancellationToken { get; }

    internal byte[] ReadFile(string path) => _read(BuildPath.Normalize(path));
}

internal readonly record struct BuildCompilerOutput(byte[]? Bytes, IReadOnlyList<string> Diagnostics)
{
    internal static BuildCompilerOutput Failure(string message) => new(null, new[] { message });
}

internal static class BuildCompilation
{
    internal static Language Resolve(string path, string? explicitCompiler)
    {
        if (explicitCompiler is not null)
        {
            if (explicitCompiler.Equals("c", StringComparison.OrdinalIgnoreCase))
                return Language.C;
            if (explicitCompiler.Equals("rust", StringComparison.OrdinalIgnoreCase) || explicitCompiler.Equals("rs", StringComparison.OrdinalIgnoreCase))
                return Language.Rust;
            if (explicitCompiler.Equals("csharp", StringComparison.OrdinalIgnoreCase) ||
                explicitCompiler.Equals("cs", StringComparison.OrdinalIgnoreCase))
                return Language.Cs;
            if (explicitCompiler.Equals("java", StringComparison.OrdinalIgnoreCase))
                return Language.Java;

            if (explicitCompiler.Equals("python", StringComparison.OrdinalIgnoreCase) || explicitCompiler.Equals("py", StringComparison.OrdinalIgnoreCase))
                return Language.Python;

            if (explicitCompiler.Equals("cpp", StringComparison.OrdinalIgnoreCase) || explicitCompiler.Equals("c++", StringComparison.OrdinalIgnoreCase))
                return Language.Cpp;

            throw new BuildException($"Unknown compiler '{explicitCompiler}'.");
        }

        if (path.EndsWith(".c", StringComparison.OrdinalIgnoreCase))
            return Language.C;
        if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            return Language.Cs;
        if (path.EndsWith(".java", StringComparison.OrdinalIgnoreCase))
            return Language.Java;
        if (path.EndsWith(".rs", StringComparison.OrdinalIgnoreCase))
            return Language.Rust;

        if (path.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
            return Language.Python;

        if (path.EndsWith(".cpp", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".cc", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".cxx", StringComparison.OrdinalIgnoreCase))
            return Language.Cpp;

        throw new BuildException($"Cannot infer compiler from '{path}'. Specify Compiler explicitly.");
    }

    internal static BuildBackend Backend(Language language) => language switch
    {
        Language.C or Language.Cpp or Language.Rust or Language.Python => BuildBackend.Unmanaged,
        Language.Cs or Language.Java => BuildBackend.Managed,
        _ => throw new ArgumentOutOfRangeException(nameof(language))
    };

    internal static BuildCompilerOutput Compile(Language language, BuildCompileRequest request)
    {
        try
        {
            return language switch
            {
                Language.C => CompileC(request),
                Language.Cpp => CompileCpp(request),
                Language.Rust => CompileRust(request),
                Language.Cs => CompileCSharp(request),
                Language.Java => CompileJava(request),
                Language.Python => CompilePython(request),
                _ => throw new ArgumentOutOfRangeException(nameof(language))
            };
        }
        catch (Exception exception) when (exception is NotSupportedException or InvalidOperationException or KeyNotFoundException or OverflowException or ArgumentException)
        {
            return BuildCompilerOutput.Failure(exception.Message);
        }
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static string Decode(ReadOnlySpan<byte> bytes)
    {
        return StrictUtf8.GetString(bytes).TrimStart('\uFEFF');
    }

    private static BuildCompilerOutput CompileC(BuildCompileRequest request)
    {
        if (request.OutputKind == BuildOutputKind.Library)
            return BuildCompilerOutput.Failure("The C compiler does not emit relocatable or static libraries.");
        var sources = request.Sources.Select(s => new C.SourceFile(s.Path, Decode(s.Contents.Span))).ToArray();
        return CompileUnmanaged(request, sources, CreateUnmanagedOptions(request));
    }

    private const string CppLibraryInitializer = "__cxx_global_init";

    private static BuildCompilerOutput CompileCpp(BuildCompileRequest request)
    {
        if (request.OutputKind == BuildOutputKind.Library)
            return BuildCompilerOutput.Failure("The C++ compiler does not emit relocatable or static libraries.");

        C.StaticLinkerOptions options = CreateUnmanagedOptions(request);
        C.CompilationOptions compilationOptions = options.CompilationOptions;
        ILookup<bool, BuildSource> sources = request.Sources.ToLookup(static source => source.Language == Language.Cpp);
        Cpp.Compilation compilation = Cpp.Compilation.Create(
            sources[true].Select(source => Cpp.SyntaxTree.ParseText(
                Decode(source.Contents.Span),
                Cpp.Compilation.CreatePreprocessorOptions(source.Path, compilationOptions.Target, options.IncludeFiles, options.IncludeSearchPaths, options.IncludeResolver, options.PredefinedMacros, request.CancellationToken))),
            compilationOptions);
        string[] diagnostics = [.. compilation.SyntaxTrees.SelectMany(tree => compilation.GetSemanticModel(tree).GetDiagnostics().Select(diagnostic => $"{tree.FilePath}: {diagnostic.GetMessage(tree.Text)}"))];
        // The loader of an ELF object calls the function that DT_INIT names
        string? libraryInitializer = request.OutputKind == BuildOutputKind.SharedLibrary && request.OperatingSystem == OperatingSystemKind.Linux && !compilationOptions.Target.IsRegisterBytecode
            ? CppLibraryInitializer
            : null;
        (ImmutableArray<C.GimpleTranslationUnit> units, ImmutableArray<IDiagnostic> lowering) = compilation.GetTranslationUnits(libraryInitializer);
        if (units.IsEmpty)
            return Emit([.. diagnostics, .. lowering.Skip(diagnostics.Length).Select(static diagnostic => diagnostic.Message)], null);

        BuildCompilerOutput output = CompileUnmanaged(
            request,
            [.. units, .. sources[false].Select(static source => new C.SourceFile(source.Path, Decode(source.Contents.Span)))],
            options.WithLibraries(Cpp.StandardLibrary.CreateUnits(compilationOptions)),
            libraryInitializer);
        return output with { Diagnostics = [.. diagnostics, .. output.Diagnostics] };
    }

    private static C.StaticLinkerOptions CreateUnmanagedOptions(BuildCompileRequest request, bool python = false)
    {
        var search = request.Properties.TryGetValue("IncludePath", out var include) ?
            include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(p => BuildPath.Normalize(p, request.Properties["ProjectDir"])).ToArray() : Array.Empty<string>();
        var target = C.TargetInfo.ForArchitecture(request.Architecture, request.OperatingSystem, request.Features);
        var shared = request.OutputKind == BuildOutputKind.SharedLibrary;
        var release = request.Configuration.Equals("Release", StringComparison.OrdinalIgnoreCase);
        var optimizer = release ? C.SsaOptimizationOptions.Default : new C.SsaOptimizationOptions(
            enableConstantFolding: false, enableCopyPropagation: false,
            enableBranchFolding: false, enableDeadCodeElimination: false,
            enableCommonSubexpressionElimination: false, enableLoopInvariantCodeMotion: false,
            enableInductionVariables: false, enableAssertionPropagation: false);
        C.IIncludeResolver resolver = new VirtualIncludeResolver(request, search);
        if (python)
            resolver = Python.PythonNativeRuntime.CreateIncludeResolver(resolver);
        return new C.StaticLinkerOptions(target,
            includeSearchPaths: search, includeResolver: resolver,
            linkStandardLibrary: !shared || target.IsRegisterBytecode || request.OperatingSystem == OperatingSystemKind.Windows,
            emitStartup: !shared, allowUndefinedSymbols: shared,
            positionIndependentCode: shared && !target.IsRegisterBytecode,
            inlining: new C.InliningOptions(enabled: release),
            gimple: new C.GimplePipelineOptions(optimization: optimizer),
            entryFunctionName: request.Properties.TryGetValue("EntryPoint", out var entry) ? entry : "main",
            cancellationToken: request.CancellationToken);
    }

    private static BuildCompilerOutput CompileUnmanaged(BuildCompileRequest request, IEnumerable<C.TranslationUnit> sources, C.StaticLinkerOptions options, string? initSymbol = null)
    {
        var target = options.CompilationOptions.Target;
        bool shared = request.OutputKind == BuildOutputKind.SharedLibrary;
        if (shared && !target.IsRegisterBytecode && request.OperatingSystem is not (OperatingSystemKind.Linux or OperatingSystemKind.Windows))
            return BuildCompilerOutput.Failure("Native shared libraries require Linux ELF or Windows PE; bytecode libraries require an RBC target.");
        request.CancellationToken.ThrowIfCancellationRequested();
        if (target.IsX86)
        {
            var result = C.StaticLinker.LinkX86(sources, options);
            return Emit(result.Diagnostics.Select(x => x.ToString()), result.Program is null ? null :
                shared ? request.OperatingSystem == OperatingSystemKind.Windows
                    ? result.Program.ToWindowsDynamicLibraryBytes(request.Module + ".dll")
                    : result.Program.ToSharedObjectBytes("lib" + request.Module + ".so", initSymbol: initSymbol)
                    : result.Program.ToExecutableBytes());
        }
        if (target.IsArm)
        {
            var result = C.StaticLinker.LinkArm(sources, options);
            return Emit(result.Diagnostics.Select(x => x.ToString()), result.Program is null ? null :
                shared ? request.OperatingSystem == OperatingSystemKind.Windows
                    ? result.Program.ToWindowsDynamicLibraryBytes(request.Module + ".dll")
                    : result.Program.ToSharedObjectBytes("lib" + request.Module + ".so", initSymbol: initSymbol)
                    : result.Program.ToExecutableBytes());
        }
        if (target.IsRiscV)
        {
            var result = C.StaticLinker.LinkRiscV(sources, options);
            return Emit(result.Diagnostics.Select(x => x.ToString()), result.Program is null ? null :
                shared ? result.Program.ToSharedObjectBytes("lib" + request.Module + ".so", initSymbol: initSymbol) : result.Program.ToExecutableBytes());
        }
        if (target.IsRegisterBytecode)
        {
            var result = C.StaticLinker.LinkRegisterBytecode(sources, options);
            return Emit(result.Diagnostics.Select(x => x.ToString()), result.Program is null ? null :
                shared ? result.Program.ToLibrary(request.Module).ToBytes() : result.Program.Image.ToExecutableBytes());
        }
        return BuildCompilerOutput.Failure($"Unmanaged code generation is not available for {request.Architecture}.");
    }

    private static BuildCompilerOutput CompilePython(BuildCompileRequest request)
    {
        if (request.OutputKind == BuildOutputKind.Library)
            return BuildCompilerOutput.Failure("Python emits executables or native shared libraries, not metadata libraries.");
        BuildSource[] python = request.Sources.Where(s => s.Language == Language.Python).ToArray();
        if (python.Length == 0)
            return BuildCompilerOutput.Failure("A Python module requires at least one Python source.");
        string? entry = null;
        if (request.OutputKind == BuildOutputKind.Executable)
        {
            if (request.Properties.TryGetValue("PythonEntryPoint", out string? selected))
                entry = BuildPath.Normalize(selected, request.Properties["ProjectDir"]);
            else if (python.Length == 1)
                entry = python[0].Path;
            else
            {
                BuildSource[] candidates = python.Where(s => System.IO.Path.GetFileName(s.Path) is "main.py" or "__main__.py").ToArray();
                if (candidates.Length != 1)
                    return BuildCompilerOutput.Failure("Select a unique main.py or __main__.py, or set PythonEntryPoint.");
                entry = candidates[0].Path;
            }
            if (!python.Any(s => s.Path == entry))
                return BuildCompilerOutput.Failure($"PythonEntryPoint '{entry}' is not a Compile item.");
        }
        string root = request.Properties["ProjectDir"].TrimEnd('/') + "/";
        var modules = new List<Python.PythonModule>();
        var diagnostics = new List<string>();
        foreach (BuildSource source in python)
        {
            request.CancellationToken.ThrowIfCancellationRequested();
            if (!source.Path.StartsWith(root, StringComparison.Ordinal))
                return BuildCompilerOutput.Failure($"Python source '{source.Path}' is outside ProjectDir.");
            string name = source.Path[root.Length..];
            int extension = name.LastIndexOf('.');
            if (extension > name.LastIndexOf('/'))
                name = name[..extension];
            name = name.Replace('/', '.');
            bool package = name.EndsWith(".__init__", StringComparison.Ordinal);
            if (package)
                name = name[..^9];
            if (source.Path == entry)
                name = "__main__";
            Python.EmitResult emitted = Python.PythonEmitter.Emit(Decode(source.Contents.Span), new Python.EmitOptions
            {
                FileName = source.Path,
                ModuleName = name,
                OptimizationLevel = request.Configuration.Equals("Release", StringComparison.OrdinalIgnoreCase) ? 1 : 0,
                EmitNoMonitoringFlag = true,
                CancellationToken = request.CancellationToken
            });
            foreach (Python.EmitDiagnostic diagnostic in emitted.Diagnostics)
                diagnostics.Add($"{source.Path}: {diagnostic.Severity}: {diagnostic.Message}");
            if (!emitted.Success || emitted.CodeObject is null)
                return new BuildCompilerOutput(null, diagnostics);
            modules.Add(new Python.PythonModule(name, emitted.CodeObject, package));
        }
        string[] extensions = request.Properties.TryGetValue("PythonExtensions", out string? configured) ?
            configured.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
        var sources = new List<C.SourceFile>(Python.PythonNativeRuntime.CreateSources(modules,
            entry is null ? null : "__main__", extensions));
        foreach (BuildSource source in request.Sources.Except(python))
            sources.Add(new C.SourceFile(source.Path, Decode(source.Contents.Span)));
        BuildCompilerOutput output = CompileUnmanaged(request, sources, CreateUnmanagedOptions(request, python: true));
        return new BuildCompilerOutput(output.Bytes, diagnostics.Concat(output.Diagnostics).ToArray());
    }

    private static BuildCompilerOutput CompileRust(BuildCompileRequest request)
    {
        if (request.OutputKind == BuildOutputKind.Library)
            return BuildCompilerOutput.Failure("Rust metadata/static libraries are not implemented; use SharedLibrary for C ABI exports.");
        string root;
        if (request.Properties.TryGetValue("CrateRoot", out string? selected))
            root = BuildPath.Normalize(selected, request.Properties["ProjectDir"]);
        else if (request.Sources.Count == 1) root = request.Sources[0].Path;
        else
        {
            string filename = request.OutputKind == BuildOutputKind.Executable ? "main.rs" : "lib.rs";
            var candidates = request.Sources.Where(s => System.IO.Path.GetFileName(s.Path) == filename).ToArray();
            if (candidates.Length != 1) return BuildCompilerOutput.Failure($"Select a unique {filename} or set CrateRoot for Rust module '{request.Module}'.");
            root = candidates[0].Path;
        }
        var sources = request.Sources.ToDictionary(s => s.Path, StringComparer.Ordinal);
        if (!sources.TryGetValue(root, out BuildSource source)) return BuildCompilerOutput.Failure($"CrateRoot '{root}' is not a Compile item.");
        var used = new HashSet<string>(StringComparer.Ordinal) { root };
        var modules = new Dictionary<string, Rust.SyntaxTree>(StringComparer.Ordinal);
        Rust.SyntaxTree tree = Rust.SyntaxTree.ParseText(Decode(source.Contents.Span), filePath: root);
        string directory = BuildPath.Directory(root);
        void Modules(IEnumerable<Rust.ItemSyntax> items, string prefix, int depth)
        {
            if (depth > 256) throw new BuildException("Rust module nesting exceeds the binding limit.");
            foreach (Rust.ModuleItemSyntax module in items.OfType<Rust.ModuleItemSyntax>())
            {
                request.CancellationToken.ThrowIfCancellationRequested();
                string identifier = Rust.Binder.Name(module.Identifier);
                if (identifier.Length == 0) continue;
                string name = prefix.Length == 0 ? identifier : prefix + "::" + identifier;
                if (module.Body is not null) { Modules(module.Body.Items, name, depth + 1); continue; }
                string path = BuildPath.Normalize(name.Replace("::", "/"), directory);
                var found = new List<BuildSource>();
                foreach (string candidate in new[] { path + ".rs", path + "/mod.rs" })
                {
                    if (sources.TryGetValue(candidate, out BuildSource included)) found.Add(included);
                    else
                    {
                        try { found.Add(new BuildSource(candidate, request.ReadFile(candidate))); }
                        catch (System.IO.FileNotFoundException) { }
                        catch (System.IO.DirectoryNotFoundException) { }
                    }
                }
                if (found.Count > 1) throw new BuildException($"Rust module '{name}' has both .rs and mod.rs sources.");
                if (found.Count == 0) continue;
                BuildSource moduleSource = found[0];
                if (!used.Add(moduleSource.Path)) throw new BuildException($"Rust module source '{moduleSource.Path}' is used more than once.");
                Rust.SyntaxTree moduleTree = Rust.SyntaxTree.ParseText(Decode(moduleSource.Contents.Span), filePath: moduleSource.Path);
                modules.Add(name, moduleTree);
                Modules(moduleTree.Root.Items, name, depth + 1);
            }
        }
        Modules(tree.Root.Items, "", 0);
        foreach (BuildSource included in request.Sources)
            if (!used.Contains(included.Path)) return BuildCompilerOutput.Failure($"Rust source '{included.Path}' is not referenced by the crate root.");
        var options = CreateUnmanagedOptions(request);
        var compilation = Rust.Compilation.Create(tree, new Rust.CompilationOptions
        {
            CrateName = request.Module, PointerWidth = options.CompilationOptions.Target.PointerSize * 8,
            TargetArchitecture = options.CompilationOptions.Target.Architecture,
            IsLibrary = request.OutputKind != BuildOutputKind.Executable,
            OverflowChecks = !request.Configuration.Equals("Release", StringComparison.OrdinalIgnoreCase),
            CancellationToken = request.CancellationToken
        }, modules);
        var lowered = compilation.GetGimpleTree(options.CompilationOptions);
        if (lowered.Tree is null) return Emit(lowered.Diagnostics.Select(d => d.ToString() ?? d.GetMessage("")), null);
        return CompileUnmanaged(request, [new C.GimpleTranslationUnit(root, lowered.Tree)], options);
    }

    private static BuildCompilerOutput Emit(IEnumerable<string> diagnostics, byte[]? bytes) =>
        new(bytes, diagnostics.ToArray());

    private sealed class VirtualIncludeResolver : C.IIncludeResolver
    {
        private readonly BuildCompileRequest _request;
        private readonly string[] _search;
        public VirtualIncludeResolver(BuildCompileRequest request, string[] search)
        {
            _request = request;
            _search = search;
        }
        public bool TryResolveInclude(C.IncludeDirective directive, out C.IncludeFile file)
        {
            file = default;
            if (string.IsNullOrWhiteSpace(directive.Name) || directive.Name[0] == '/' ||
                directive.Name.StartsWith("\\", StringComparison.Ordinal) || directive.Name.Contains(':'))
                return false;
            var directories = new List<string>();
            if (!directive.IsAngled && directive.CurrentFilePath?.Length > 0)
                directories.Add(BuildPath.Directory(directive.CurrentFilePath));
            directories.AddRange(_search);
            foreach (var root in directories)
            {
                string path;
                try { path = BuildPath.Normalize(directive.Name, root); }
                catch (BuildException) { continue; }
                try
                {
                    var contents = _request.ReadFile(path);
                    file = new C.IncludeFile(path, Decode(contents));
                    return true;
                }
                catch (System.IO.FileNotFoundException) { }
                catch (System.IO.DirectoryNotFoundException) { }
            }
            return false;
        }
    }

    ///<summary>Returns the reason why a managed language cannot produce the requested output</summary>
    private static string? CheckManagedOutput(BuildCompileRequest request)
    {
        if (request.OutputKind == BuildOutputKind.SharedLibrary)
            return "The managed compiler cannot emit native shared libraries.";

        return request.OutputKind == BuildOutputKind.Library && request.NativeLibraries.Count != 0
            ? "NativeReference requires a managed executable, not a metadata library."
            : null;
    }

    private static string[]? GetNeededLibraries(BuildCompileRequest request, Cs.TargetInfo target)
        => target.IsRegisterBytecode ? null : [.. request.NativeLibraries.Select(static l => System.IO.Path.GetFileName(l.Path))];

    private static Cs.RegisterBytecodeLibrary[]? GetBytecodeLibraries(BuildCompileRequest request, Cs.TargetInfo target)
        => target.IsRegisterBytecode ? [.. request.NativeLibraries.Select(static l => Cs.RegisterBytecodeLibrary.FromBytes(l.Contents.ToArray()))] : null;

    private static ImmutableArray<Cs.EcmaMetadata> GetReferences(BuildCompileRequest request)
        => [.. request.References.Select(static r => new Cs.EcmaMetadata(r.Contents.ToArray()))];

    private static bool UsesJavaLibrary(Cs.EcmaMetadata module)
        => Enumerable.Range(1, module.GetRowCount(Cs.MetadataTableKind.AssemblyRef)).Any(row => module.GetString(module.GetAssemblyRef(row).Name) == Java.StandardLibrary.ModuleName);

    private static BuildCompilerOutput CompileJava(BuildCompileRequest request)
    {
        if (CheckManagedOutput(request) is string failure)
            return BuildCompilerOutput.Failure(failure);

        Cs.TargetInfo target = Cs.TargetInfo.ForArchitecture(request.Architecture, request.OperatingSystem, request.Features);
        ImmutableArray<Java.SyntaxTree> trees = [.. request.Sources.Select(static s => Java.SyntaxTree.ParseText(Decode(s.Contents.Span), s.Path))];
        string[] syntaxErrors = [.. trees.SelectMany(static t => t.Diagnostics.Select(d => $"{t.FilePath}: {d.GetMessage(t.Text)}"))];
        if (syntaxErrors.Length != 0)
            return Emit(syntaxErrors, null);

        Java.Compilation compilation = Java.Compilation.Create(trees, new Java.CompilationOptions(target, request.CancellationToken, GetReferences(request)));
        ImmutableArray<Java.SemanticDiagnostic> errors = compilation.GetDiagnostics();
        if (!errors.IsEmpty)
            return Emit(errors.Select(static d => d.ToString()), null);

        bool library = request.OutputKind == BuildOutputKind.Library;
        if (!library && compilation.EntryPoint is null)
            return BuildCompilerOutput.Failure($"The Java module '{request.Module}' has no main method.");

        byte[] module = Java.ModuleEmitter.Emit(compilation, request.Module, library);
        if (library)
            return Emit([], module);

        var diagnostics = new List<IDiagnostic>();
        byte[]? executable = Cs.CSharp.CompileModule(
            module, compilation.GetReferences(), target, GetNeededLibraries(request, target), GetBytecodeLibraries(request, target),
            diagnostics, request.CancellationToken);
        return Emit(diagnostics.Select(static d => d.Message), executable);
    }

    private static BuildCompilerOutput CompileCSharp(BuildCompileRequest request)
    {
        if (CheckManagedOutput(request) is string failure)
            return BuildCompilerOutput.Failure(failure);

        var sources = request.Sources.Select(s => (s.Path, Decode(s.Contents.Span))).ToImmutableArray();
        var target = Cs.TargetInfo.ForArchitecture(request.Architecture, request.OperatingSystem, request.Features);
        ImmutableArray<Cs.EcmaMetadata> references = GetReferences(request);
        if (references.Any(UsesJavaLibrary))
            references = references.Insert(0, Java.StandardLibrary.GetLibrary(target));
        request.CancellationToken.ThrowIfCancellationRequested();
        var (bytes, diagnostics) = Cs.CSharp.CompileProjectSources(sources, target,
            library: request.OutputKind == BuildOutputKind.Library, moduleName: request.Module,
            neededLibraries: GetNeededLibraries(request, target),
            bytecodeLibraries: GetBytecodeLibraries(request, target),
            references: references,
            cancellationToken: request.CancellationToken);
        return new BuildCompilerOutput(bytes, diagnostics.Select(d => d.Message).ToArray());
    }
}
