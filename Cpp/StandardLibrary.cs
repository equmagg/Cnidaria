using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;

namespace Cnidaria.Cpp;

///<summary>Provides the headers of the C++ standard library and what every C++ program links with</summary>
public static class StandardLibrary
{
    private const string ResourcePrefix = "Cnidaria.Cpp.StandardLibrary.";
    private const string HeaderPrefix = ResourcePrefix + "include.";

    // Headers of C++ that hold nothing but an include of the C header, such as <cassert> for <assert.h>
    private static readonly ImmutableArray<string> CHeaders = ["assert", "errno", "float", "limits", "signal"];

    private static readonly ImmutableArray<string> Sources = ["new", "exception"];
    private static readonly ImmutableArray<string> CSources = ["support"];

    /// <summary>The headers by the names programs include them with</summary>
    public static ImmutableArray<C.IncludeFile> Headers { get; } = [
        .. typeof(StandardLibrary).Assembly.GetManifestResourceNames()
            .Where(static name => name.StartsWith(HeaderPrefix, StringComparison.Ordinal))
            .Select(static name => new C.IncludeFile(name[HeaderPrefix.Length..], Read(name))),
        .. CHeaders.Select(static name => new C.IncludeFile($"c{name}", $"#include <{name}.h>\n")),
        new C.IncludeFile("cstdarg", "#include <stdarg.h>\nnamespace std { using ::va_list; }\n")];

    /// <summary>Gets the library units for a target, which the linker trims to what a program uses</summary>
    public static ImmutableArray<C.TranslationUnit> CreateUnits(C.CompilationOptions options)
    {
        IEnumerable<SyntaxTree> trees = Sources.Select(name => SyntaxTree.ParseText(Read($"{ResourcePrefix}src.{name}.cpp"), Compilation.CreatePreprocessorOptions($"libcxx/{name}.cpp", options.Target, cancellationToken: options.CancellationToken)));
        (ImmutableArray<C.GimpleTranslationUnit> units, ImmutableArray<IDiagnostic> diagnostics) = Compilation.Create(trees, options).GetTranslationUnits();
        if (diagnostics.Any(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
            throw new InvalidOperationException($"The C++ library does not compile:{Environment.NewLine}{string.Join(Environment.NewLine, diagnostics.Select(static diagnostic => diagnostic.Message))}");
        return [.. units, .. CSources.Select(static name => new C.SourceFile($"libcxx/{name}.c", Read($"{ResourcePrefix}src.{name}.c")))];
    }

    private static string Read(string name)
    {
        using Stream stream = typeof(StandardLibrary).Assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
