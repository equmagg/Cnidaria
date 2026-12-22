using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;

namespace Cnidaria.Cpp;

///<summary>Provides the headers of the C++ standard library and what every C++ program links with</summary>
public static class StandardLibrary
{
    private const string ResourcePrefix = "Cnidaria.Cpp.StandardLibrary.";
    private const string HeaderPrefix = ResourcePrefix + "include.";

    /// <summary>The headers by the names programs include them with</summary>
    public static ImmutableArray<C.IncludeFile> Headers { get; } = [.. typeof(StandardLibrary).Assembly.GetManifestResourceNames()
        .Where(static name => name.StartsWith(HeaderPrefix, StringComparison.Ordinal))
        .Select(static name => new C.IncludeFile(name[HeaderPrefix.Length..], Read(name)))];

    /// <summary>Gets the library units for a target, which the linker trims to what a program uses</summary>
    public static ImmutableArray<C.TranslationUnit> CreateUnits(C.CompilationOptions options)
    {
        SyntaxTree tree = SyntaxTree.ParseText(Read(ResourcePrefix + "src.new.cpp"), Compilation.CreatePreprocessorOptions("libcxx/new.cpp", options.Target));
        (ImmutableArray<C.GimpleTranslationUnit> units, ImmutableArray<IDiagnostic> diagnostics) = Compilation.Create([tree], options).GetTranslationUnits();
        if (diagnostics.Any(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
            throw new InvalidOperationException($"The C++ library does not compile:{Environment.NewLine}{string.Join(Environment.NewLine, diagnostics.Select(static diagnostic => diagnostic.Message))}");
        return [.. units, new C.SourceFile("libcxx/support.c", Read(ResourcePrefix + "src.support.c"))];
    }

    private static string Read(string name)
    {
        using Stream stream = typeof(StandardLibrary).Assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
