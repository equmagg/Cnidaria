using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Provides the libraries every Java compilation refers to</summary>
internal static class StandardLibrary
{
    public const string ModuleName = "java";

    private static readonly Lazy<EcmaMetadata> Library32 = new(static () => Compile(TargetInfo.Default32Bit), LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Lazy<EcmaMetadata> Library64 = new(static () => Compile(TargetInfo.Default64Bit), LazyThreadSafetyMode.ExecutionAndPublication);

    ///<summary>Returns the system library, the extended library and the Java library in this order</summary>
    public static ImmutableArray<EcmaMetadata> GetReferences(TargetInfo target)
        => target.Is32Bit
            ? [CSharp.StandardLibrary32Bit, CSharp.ExtendedLibrary32Bit.meta, GetLibrary(target)]
            : [CSharp.StandardLibrary64Bit, CSharp.ExtendedLibrary64Bit.meta, GetLibrary(target)];

    ///<summary>Returns the Java library, which programs in other languages need as well when they use a module from Java</summary>
    public static EcmaMetadata GetLibrary(TargetInfo target) => (target.Is32Bit ? Library32 : Library64).Value;

    private static EcmaMetadata Compile(TargetInfo target)
    {
        (byte[]? image, var diagnostics) = CSharp.CompileProjectSources(
            [
                ReadSource("java.lang.cs"), ReadSource("java.io.cs"), ReadSource("java.util.cs"), ReadSource("java.util.concurrent.cs"), ReadSource("java.util.function.cs"),
                ReadSource("FloatingText.cs"), ReadSource("RuntimeSupport.cs"),
            ],
            target, library: true, moduleName: ModuleName);
        if (image is null)
            throw new InvalidOperationException("Java library errors:\n" + string.Join("\n", diagnostics.Select(static d => d.ToString())));

        return new EcmaMetadata(image);
    }

    private static (string Path, string Text) ReadSource(string file)
    {
        using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Cnidaria.Java.Library." + file)
            ?? throw new FileNotFoundException($"Embedded resource not found: {file}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return (file, reader.ReadToEnd());
    }
}
