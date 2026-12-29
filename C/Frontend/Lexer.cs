using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Cnidaria.X86;

namespace Cnidaria.C;

// Diagnostics and lexical primitives

/// <summary>A narrow literal keeps an escaped byte above 0x7F as a lone low surrogate from U+DC80 to U+DCFF, which decoded source never holds</summary>
internal static class NarrowStringEncoding
{
    public static char EncodeByte(int value)
    {
        var octet = value & 0xFF;
        return octet < 0x80 ? (char)octet : (char)(0xDC00 | octet);
    }

    public static int GetByteCount(string text)
        => GetBytes(text).Length;

    public static byte[] GetBytes(string text)
    {
        var bytes = new List<byte>(text.Length);
        var runStart = 0;
        for (var index = 0; index <= text.Length; index++)
        {
            if (index < text.Length && !IsKeptByte(text, index))
                continue;
            bytes.AddRange(System.Text.Encoding.UTF8.GetBytes(text.Substring(runStart, index - runStart)));
            if (index < text.Length)
                bytes.Add((byte)text[index]);
            runStart = index + 1;
        }
        return bytes.ToArray();
    }

    // A narrow literal joined to a wide one reads each kept byte as the code unit of that value
    public static string ToWide(string text)
    {
        var builder = new System.Text.StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
            builder.Append(IsKeptByte(text, index) ? (char)(text[index] & 0xFF) : text[index]);
        return builder.ToString();
    }

    // No Unicode writer accepts a lone surrogate, so printed text shows each kept byte as an \x escape
    public static string EscapeKeptBytes(string text)
    {
        System.Text.StringBuilder? builder = null;
        for (int index = 0; index < text.Length; index++)
        {
            if (IsKeptByte(text, index))
            {
                builder ??= new System.Text.StringBuilder(text, 0, index, text.Length + 8);
                builder.Append("\\x").Append(((int)text[index] & 0xFF).ToString("x2", CultureInfo.InvariantCulture));
            }
            else
            {
                builder?.Append(text[index]);
            }
        }
        return builder?.ToString() ?? text;
    }

    // A low surrogate after a high one is half of a character, never a kept byte
    private static bool IsKeptByte(string text, int index)
        => text[index] is >= '\uDC80' and <= '\uDCFF' && (index == 0 || !char.IsHighSurrogate(text[index - 1]));
}


///<summary>Stores a diagnostic and its source span</summary>
public readonly struct SyntaxDiagnostic : IDiagnostic
{
    public DiagnosticSeverity Severity { get; }
    public string Message => _message;
    public TextSpan Position { get; }
    private readonly string _message;
    public SyntaxDiagnostic(DiagnosticSeverity severity, string? message, TextSpan position)
    {
        Severity = severity;
        _message = message ?? string.Empty;
        Position = position;
    }

    public SyntaxDiagnostic(string? message, TextSpan position)
        : this(DiagnosticSeverity.Error, message, position)
    {
    }

    public string GetMessage(string source) => $"{_message} {Position.ToString(source)}";

    public static SyntaxDiagnostic Error(string message, TextSpan position)
        => new SyntaxDiagnostic(DiagnosticSeverity.Error, message, position);

    public static SyntaxDiagnostic Warning(string message, TextSpan position)
        => new SyntaxDiagnostic(DiagnosticSeverity.Warning, message, position);

    public static SyntaxDiagnostic MessageInfo(string message, TextSpan position)
        => new SyntaxDiagnostic(DiagnosticSeverity.Message, message, position);
}


///<summary>Stores trivia text with its source position</summary>
public readonly struct SyntaxTrivia
{
    public readonly SyntaxKind Kind;
    public readonly int Position;
    public readonly string Text;

    public SyntaxTrivia(SyntaxKind kind, int position, string text)
    {
        Kind = kind;
        Position = position;
        Text = text;
    }
}

///<summary>Stores a token, decoded value and surrounding trivia</summary>
public struct SyntaxToken
{
    public readonly SyntaxKind Kind;
    public readonly int Position;
    public readonly string Text;
    public readonly object? Value;
    public readonly ImmutableArray<SyntaxTrivia> LeadingTrivia;
    public ImmutableArray<SyntaxTrivia> TrailingTrivia;
    /// <summary>Gets a number unique among the tokens of one translation unit, since positions restart in every included file</summary>
    public readonly int Ordinal;

    public TextSpan Span => new TextSpan(Position, Text.Length);

    public SyntaxToken(
        SyntaxKind kind,
        int position,
        string text,
        object? value,
        ImmutableArray<SyntaxTrivia> leadingTrivia,
        ImmutableArray<SyntaxTrivia> trailingTrivia,
        int ordinal = 0)
    {
        Kind = kind;
        Position = position;
        Text = text;
        Value = value;
        LeadingTrivia = leadingTrivia;
        TrailingTrivia = trailingTrivia;
        Ordinal = ordinal;
    }
}

// Classification output

///<summary>Tracks ordinary identifiers and typedef names by lexical scope</summary>
public sealed class TypeNameTable
{
    private readonly Stack<Dictionary<string, bool>> _scopes = new();

    public TypeNameTable()
    {
        _scopes.Push(new Dictionary<string, bool>(StringComparer.Ordinal));
    }

    ///<summary>Pushes an empty identifier scope</summary>
    public void BeginScope()
    {
        _scopes.Push(new Dictionary<string, bool>(StringComparer.Ordinal));
    }

    ///<summary>Pops the current identifier scope</summary>
    public void EndScope()
    {
        if (_scopes.Count == 1)
            throw new InvalidOperationException("Cannot pop global typedef scope.");

        _scopes.Pop();
    }

    ///<summary>Declares a typedef name in the current scope</summary>
    public void DeclareTypedef(string name)
    {
        Declare(name, isTypedefName: true);
    }

    ///<summary>Declares an ordinary identifier that can hide a typedef name</summary>
    public void DeclareOrdinaryIdentifier(string name)
    {
        Declare(name, isTypedefName: false);
    }

    private void Declare(string name, bool isTypedefName)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Name cannot be empty.", nameof(name));

        _scopes.Peek()[name] = isTypedefName;
    }

    ///<summary>Tests the visible declaration of an identifier</summary>
    public bool IsTypeName(string name)
    {
        if (RVVectorType.IsBuiltinName(name))
            return true;

        foreach (var scope in _scopes)
        {
            if (scope.TryGetValue(name, out var isTypedefName))
                return isTypedefName;
        }

        return false;
    }
}

// Preprocessor configuration and include resolution

///<summary>Defines target-dependent predefined macros</summary>
public sealed class PreprocessorEnvironment
{
    public string OperatingSystem { get; }
    public string Architecture { get; }
    public IReadOnlyDictionary<string, string> ExtraPredefinedMacros { get; }
    public static PreprocessorEnvironment Default => new(null!, null!, null);
    public PreprocessorEnvironment(
        string operatingSystem,
        string architecture,
        IReadOnlyDictionary<string, string>? extraPredefinedMacros = null)
    {
        OperatingSystem = string.IsNullOrWhiteSpace(operatingSystem)
            ? "unknown"
            : operatingSystem.Trim().ToLowerInvariant();

        Architecture = string.IsNullOrWhiteSpace(architecture)
            ? "unknown"
            : architecture.Trim().ToLowerInvariant();

        ExtraPredefinedMacros = new ReadOnlyDictionary<string, string>(
            extraPredefinedMacros is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(extraPredefinedMacros, StringComparer.Ordinal));
    }
    private static readonly (X86IsaFlags Flag, string[] Names)[] X86IsaMacros =
    [
        (X86IsaFlags.Sse3, ["__SSE3__"]),
        (X86IsaFlags.Ssse3, ["__SSSE3__"]),
        (X86IsaFlags.Sse41, ["__SSE4_1__"]),
        (X86IsaFlags.Sse42, ["__SSE4_2__"]),
        (X86IsaFlags.Popcnt, ["__POPCNT__"]),
        (X86IsaFlags.Lzcnt, ["__LZCNT__"]),
        (X86IsaFlags.Avx, ["__AVX__"]),
        (X86IsaFlags.Avx2, ["__AVX2__"]),
        (X86IsaFlags.Bmi1, ["__BMI__"]),
        (X86IsaFlags.Bmi2, ["__BMI2__"]),
        (X86IsaFlags.Fma, ["__FMA__"]),
        (X86IsaFlags.Avx512F, ["__AVX512F__", "__AVX512VL__"]),
        (X86IsaFlags.Avx512BW, ["__AVX512BW__"]),
        (X86IsaFlags.Avx512DQ, ["__AVX512DQ__"]),
        (X86IsaFlags.Avx512CD, ["__AVX512CD__"]),
        (X86IsaFlags.Avx512Vbmi, ["__AVX512VBMI__"]),
        (X86IsaFlags.Avx512Vbmi2, ["__AVX512VBMI2__"]),
        (X86IsaFlags.Aes, ["__AES__"]),
        (X86IsaFlags.Pclmulqdq, ["__PCLMUL__"]),
        (X86IsaFlags.Vpclmulqdq, ["__VPCLMULQDQ__"]),
        (X86IsaFlags.Gfni, ["__GFNI__"]),
        (X86IsaFlags.AvxVnni, ["__AVXVNNI__"]),
    ];

    ///<summary>Creates predefined macros from target properties</summary>
    public static PreprocessorEnvironment ForTarget(
        TargetInfo target, IReadOnlyDictionary<string, string>? extraPredefinedMacros = null)
    {
        if (target is null)
            throw new ArgumentNullException(nameof(target));

        var macros = extraPredefinedMacros is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(extraPredefinedMacros, StringComparer.Ordinal);

        var architecture = target.Architecture switch
        {
            TargetArchitectureKind.RiscV32 => "riscv32",
            TargetArchitectureKind.RiscV64 => "riscv64",
            TargetArchitectureKind.I386 => "x86",
            TargetArchitectureKind.X86_64 => "x64",
            TargetArchitectureKind.Arm32 => "arm",
            TargetArchitectureKind.Arm64 => "arm64",
            _ => target.PointerSize == 8 ? "unknown64" : "unknown32",
        };

        macros["__SIZEOF_POINTER__"] = target.PointerSize.ToString();
        macros["__CHAR_BIT__"] = "8";
        macros["__ATOMIC_RELAXED"] = "0";
        macros["__ATOMIC_CONSUME"] = "1";
        macros["__ATOMIC_ACQUIRE"] = "2";
        macros["__ATOMIC_RELEASE"] = "3";
        macros["__ATOMIC_ACQ_REL"] = "4";
        macros["__ATOMIC_SEQ_CST"] = "5";
        macros["__SIZEOF_SHORT__"] = target.ShortLayout.Size.ToString();
        macros["__SIZEOF_INT__"] = target.IntLayout.Size.ToString();
        macros["__SIZEOF_LONG__"] = target.LongLayout.Size.ToString();
        macros["__SIZEOF_LONG_LONG__"] = target.LongLongLayout.Size.ToString();
        macros["__SIZEOF_INT128__"] = "16";
        macros["__SIZEOF_FLOAT__"] = target.FloatLayout.Size.ToString();
        macros["__SIZEOF_DOUBLE__"] = target.DoubleLayout.Size.ToString();
        macros["__SIZEOF_LONG_DOUBLE__"] = target.LongDoubleLayout.Size.ToString();
        if (target.CharSignedness == CharSignedness.Unsigned)
            macros["__CHAR_UNSIGNED__"] = "1";

        var operatingSystem = target.OperatingSystem switch
        {
            OperatingSystemKind.None => "unknown",
            OperatingSystemKind.Windows => "windows",
            OperatingSystemKind.Linux => "linux",
            OperatingSystemKind.MacOs => "macos",
            OperatingSystemKind.FreeBsd => "freebsd",
            OperatingSystemKind.Unix => "unix",
            _ => "unknown"
        };

        if (target.IsRiscV)
        {
            macros["__riscv"] = "1";
            macros["__riscv_xlen"] = (target.PointerSize * 8).ToString();
            if ((target.ArchitectureFeatures & TargetArchitectureFeatures.RiscVM) != 0)
                macros["__riscv_mul"] = "1";
            if ((target.ArchitectureFeatures & TargetArchitectureFeatures.RiscVA) != 0)
            {
                macros["__riscv_atomic"] = "1";
                macros["__riscv_zaamo"] = "1000000";
                macros["__riscv_zalrsc"] = "1000000";
            }
            if ((target.ArchitectureFeatures & TargetArchitectureFeatures.RiscVZaamo) != 0)
                macros["__riscv_zaamo"] = "1000000";
            if ((target.ArchitectureFeatures & TargetArchitectureFeatures.RiscVZalrsc) != 0)
                macros["__riscv_zalrsc"] = "1000000";
            if ((target.ArchitectureFeatures & TargetArchitectureFeatures.RiscVZacas) != 0)
            {
                macros["__riscv_zaamo"] = "1000000";
                macros["__riscv_zacas"] = "1000000";
            }
            if ((target.ArchitectureFeatures & TargetArchitectureFeatures.RiscVZicond) != 0)
                macros["__riscv_zicond"] = "1000000";
            if ((target.ArchitectureFeatures & TargetArchitectureFeatures.RiscVF) != 0)
                macros["__riscv_flen"] = "32";
            if ((target.ArchitectureFeatures & TargetArchitectureFeatures.RiscVD) != 0)
                macros["__riscv_flen"] = "64";
            if ((target.ArchitectureFeatures & TargetArchitectureFeatures.RiscVC) != 0)
                macros["__riscv_compressed"] = "1";
            if ((target.ArchitectureFeatures & TargetArchitectureFeatures.RiscVV) != 0)
            {
                macros["__riscv_vector"] = "1";
                macros["__riscv_v"] = "1000000";
            }
            if ((target.ArchitectureFeatures & TargetArchitectureFeatures.RiscVD) != 0)
                macros["__riscv_float_abi_double"] = "1";
            else if ((target.ArchitectureFeatures & TargetArchitectureFeatures.RiscVF) != 0)
                macros["__riscv_float_abi_single"] = "1";
            else
                macros["__riscv_float_abi_soft"] = "1";
        }

        if (target.Architecture == TargetArchitectureKind.Arm32)
        {
            macros["__ARM_ARCH"] = "7";
            macros["__ARM_ARCH_7A__"] = "1";
            macros["__ARM_ARCH_ISA_ARM"] = "1";
            macros["__ARM_ARCH_ISA_THUMB"] = "2";
            macros["__ARM_ARCH_PROFILE"] = "'A'";
            macros["__ARM_32BIT_STATE"] = "1";
            macros["__ARM_EABI__"] = "1";
            macros["__ARM_PCS"] = "1";
            macros[target.Endianness == TargetEndianness.Little ? "__ARMEL__" : "__ARMEB__"] = "1";
            if (target.HasFeature(TargetArchitectureFeatures.ArmVfp))
            {
                macros["__VFP_FP__"] = "1";
                macros["__ARM_FP"] = "12";
            }
            if (target.HasFeature(TargetArchitectureFeatures.ArmNeon))
            {
                macros["__ARM_NEON"] = "1";
                macros["__ARM_NEON__"] = "1";
                macros["__ARM_NEON_FP"] = "4";
            }
            if (target.HasFeature(TargetArchitectureFeatures.ArmVfpD32))
                macros["__ARM_VFPV3_D32__"] = "1";
            if (target.HasFeature(TargetArchitectureFeatures.ArmHardFloat))
                macros["__ARM_PCS_VFP"] = "1";
            else
                macros["__SOFTFP__"] = "1";
            if (target.OperatingSystem == OperatingSystemKind.Windows)
            {
                macros["_M_ARM_FP"] = "31";
                macros["_M_ARM_NT"] = "1";
                macros["_M_ARMT"] = "_M_ARM";
                macros["_M_THUMB"] = "_M_ARM";
            }
        }

        if (target.Architecture == TargetArchitectureKind.Arm64)
        {
            macros["__ARM_ARCH"] = "8";
            macros["__ARM_ARCH_8A__"] = "1";
            macros["__ARM_ARCH_ISA_A64"] = "1";
            macros["__ARM_ARCH_PROFILE"] = "'A'";
            macros["__ARM_PCS_AAPCS64"] = "1";
            macros["__ARM_FP"] = "14";
            macros["__ARM_FEATURE_FMA"] = "1";
            macros["__ARM_NEON"] = "1";
            macros["__ARM_NEON__"] = "1";
            macros["__ARM_NEON_FP"] = "14";
            macros[target.Endianness == TargetEndianness.Little ? "__AARCH64EL__" : "__AARCH64EB__"] = "1";
        }

        if (target.IsX86 &&
            (target.ArchitectureFeatures & TargetArchitectureFeatures.X86Sse2) != 0)
        {
            macros["__SSE__"] = "1";
            macros["__SSE2__"] = "1";
            macros["_M_IX86_FP"] = "2";
        }

        if (target.IsX86)
        {
            X86IsaFlags isa = X86Target.FromTargetInfo(target).Isa;
            foreach ((X86IsaFlags flag, string[] names) in X86IsaMacros)
            {
                if ((isa & flag) == flag)
                {
                    foreach (string name in names)
                        macros[name] = "1";
                }
            }
        }

        return new PreprocessorEnvironment(operatingSystem, architecture, macros);
    }

    internal IReadOnlyDictionary<string, string> CreatePredefinedMacros()
    {
        var macros = new Dictionary<string, string>(StringComparer.Ordinal);

        switch (OperatingSystem)
        {
            case "windows":
                macros["_WIN32"] = "1";
                macros["__WIN32__"] = "1";
                if (Architecture is "x64" or "arm64")
                    macros["_WIN64"] = "1";
                break;

            case "linux":
                macros["__linux__"] = "1";
                macros["__linux"] = "1";
                macros["linux"] = "1";
                macros["__unix__"] = "1";
                break;

            case "macos":
            case "darwin":
                macros["__APPLE__"] = "1";
                macros["__MACH__"] = "1";
                break;

            case "freebsd":
                macros["__FreeBSD__"] = "1";
                macros["__unix__"] = "1";
                break;

            case "unix":
                macros["__unix__"] = "1";
                break;
        }

        switch (Architecture)
        {
            case "x86":
            case "i386":
                macros["__i386__"] = "1";
                macros["_M_IX86"] = "600";
                break;

            case "x64":
            case "x86_64":
            case "amd64":
                macros["__x86_64__"] = "1";
                macros["__amd64__"] = "1";
                macros["_M_X64"] = "100";
                macros["_M_AMD64"] = "100";
                break;

            case "arm":
                macros["__arm__"] = "1";
                if (OperatingSystem == "windows")
                    macros["_M_ARM"] = "7";
                macros["__ARM_ARCH"] = "7";
                macros["__ARM_ARCH_7A__"] = "1";
                macros["__ARM_32BIT_STATE"] = "1";
                macros["__ARM_EABI__"] = "1";
                macros["__ARMEL__"] = "1";
                break;

            case "arm64":
            case "aarch64":
                macros["__aarch64__"] = "1";
                if (OperatingSystem == "windows")
                    macros["_M_ARM64"] = "1";
                macros["__ARM_ARCH"] = "8";
                macros["__ARM_ARCH_8A__"] = "1";
                macros["__ARM_ARCH_ISA_A64"] = "1";
                macros["__AARCH64EL__"] = "1";
                break;

            case "wasm":
            case "wasm32":
                macros["__wasm__"] = "1";
                macros["__wasm32__"] = "1";
                break;

            case "riscv32":
            case "rv32":
                macros["__riscv"] = "1";
                macros["__riscv_xlen"] = "32";
                break;

            case "riscv64":
            case "rv64":
                macros["__riscv"] = "1";
                macros["__riscv_xlen"] = "64";
                break;
        }

        foreach (var pair in ExtraPredefinedMacros)
            macros[pair.Key] = pair.Value;

        return new ReadOnlyDictionary<string, string>(macros);
    }
}

///<summary>Describes an include request and its search context</summary>
public sealed class IncludeDirective
{
    public string Name { get; }
    public bool IsAngled { get; }
    public string? CurrentFilePath { get; }
    public IReadOnlyList<string> IncludeSearchPaths { get; }
    /// <summary>Gets whether the search goes on after the directory the including file was found in</summary>
    public bool IsNext { get; }

    public IncludeDirective(
        string name,
        bool isAngled,
        string? currentFilePath,
        IReadOnlyList<string> includeSearchPaths,
        bool isNext = false)
    {
        IsNext = isNext;
        Name = name ?? throw new ArgumentNullException(nameof(name));
        IsAngled = isAngled;
        CurrentFilePath = currentFilePath;
        IncludeSearchPaths = includeSearchPaths ?? ImmutableArray<string>.Empty;
    }
}

///<summary>Stores resolved include text and path</summary>
public readonly struct IncludeFile
{
    public readonly string Path { get; }
    public readonly string Text { get; }

    public IncludeFile(string path, string text)
    {
        Path = path ?? throw new ArgumentNullException(nameof(path));
        Text = text ?? throw new ArgumentNullException(nameof(text));
    }
    public bool Exists => !string.IsNullOrEmpty(Path);
}

///<summary>Resolves include directives to source text</summary>
public interface IIncludeResolver
{
    bool TryResolveInclude(IncludeDirective directive, out IncludeFile file);
}

///<summary>Rejects every include request</summary>
public sealed class NullIncludeResolver : IIncludeResolver
{
    public static readonly NullIncludeResolver Instance = new();

    private NullIncludeResolver()
    {
    }

    public bool TryResolveInclude(IncludeDirective directive, out IncludeFile file)
    {
        file = default;
        return false;
    }
}

///<summary>Queries include resolvers in declaration order</summary>
public sealed class CompositeIncludeResolver : IIncludeResolver
{
    private readonly ImmutableArray<IIncludeResolver> _resolvers;

    public CompositeIncludeResolver(IEnumerable<IIncludeResolver> resolvers)
    {
        if (resolvers is null)
            throw new ArgumentNullException(nameof(resolvers));

        _resolvers = resolvers
            .Where(static resolver => resolver is not null && resolver is not NullIncludeResolver)
            .Distinct()
            .ToImmutableArray();
    }

    public CompositeIncludeResolver(params IIncludeResolver[] resolvers)
        : this((IEnumerable<IIncludeResolver>)resolvers)
    {
    }

    public bool TryResolveInclude(IncludeDirective directive, out IncludeFile file)
    {
        foreach (var resolver in _resolvers)
        {
            if (resolver.TryResolveInclude(directive, out file))
                return true;
        }

        file = default;
        return false;
    }
}

///<summary>Loads includes from configured filesystem roots</summary>
public sealed class FileSystemIncludeResolver : IIncludeResolver
{
    private readonly int _maxBytes;

    public FileSystemIncludeResolver(int maxBytes = 4 * 1024 * 1024)
    {
        _maxBytes = maxBytes <= 0 ? 4 * 1024 * 1024 : maxBytes;
    }

    public bool TryResolveInclude(IncludeDirective directive, out IncludeFile file)
    {
        file = default;

        if (!IsSafeRelativeIncludeName(directive.Name))
            return false;

        foreach (var root in EnumerateRoots(directive))
        {
            if (TryReadUnderRoot(root, directive.Name, out file))
                return true;
        }

        return false;
    }

    private static IEnumerable<string> EnumerateRoots(IncludeDirective directive)
    {
        IEnumerable<string> roots = directive.IncludeSearchPaths
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(static path => EnsureTrailingSeparator(System.IO.Path.GetFullPath(path)))
            .Distinct();
        if (directive.CurrentFilePath is null)
            return roots;

        string currentPath = System.IO.Path.GetFullPath(directive.CurrentFilePath);
        if (directive.IsNext)
        {
            // One root can lie inside another, the innermost is the one that found the file
            List<string> searched = roots.ToList();
            string? current = searched.Where(root => IsUnderRoot(currentPath, root)).MaxBy(static root => root.Length);
            return current is null ? searched : searched.Skip(searched.IndexOf(current) + 1);
        }

        string? currentDirectory = System.IO.Path.GetDirectoryName(currentPath);
        return directive.IsAngled || string.IsNullOrWhiteSpace(currentDirectory) ? roots : roots.Prepend(currentDirectory);
    }

    // Canonical paths prevent include names from escaping their search root
    private bool TryReadUnderRoot(string root, string relativeName, out IncludeFile file)
    {
        file = default;

        try
        {
            var fullRoot = EnsureTrailingSeparator(System.IO.Path.GetFullPath(root));
            var candidate = System.IO.Path.GetFullPath(System.IO.Path.Combine(fullRoot, relativeName));

            if (!IsUnderRoot(candidate, fullRoot))
                return false;

            var info = new FileInfo(candidate);
            if (!info.Exists || info.Length > _maxBytes)
                return false;

            file = new IncludeFile(candidate, File.ReadAllText(candidate));
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsSafeRelativeIncludeName(string name)
    {
        if (string.IsNullOrEmpty(name))
            return false;

        if (name.IndexOf('\0') >= 0)
            return false;

        if (System.IO.Path.IsPathRooted(name))
            return false;

        return true;
    }

    private static bool IsUnderRoot(string candidate, string root)
    {
        var comparison = IsFileSystemCaseInsensitive
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var fullRoot = EnsureTrailingSeparator(System.IO.Path.GetFullPath(root));
        var fullCandidate = System.IO.Path.GetFullPath(candidate);

        return fullCandidate.StartsWith(fullRoot, comparison);
    }

    private static string EnsureTrailingSeparator(string path)
    {
        if (path.EndsWith(System.IO.Path.DirectorySeparatorChar) ||
            path.EndsWith(System.IO.Path.AltDirectorySeparatorChar))
            return path;

        return path + System.IO.Path.DirectorySeparatorChar;
    }

    private static bool IsFileSystemCaseInsensitive
        => RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ||
           RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
}

///<summary>Resolves normalized virtual paths from memory</summary>
public sealed class InMemoryIncludeResolver : IIncludeResolver
{
    private readonly Dictionary<string, IncludeFile> _files = new(StringComparer.Ordinal);

    public InMemoryIncludeResolver()
    {
    }

    public InMemoryIncludeResolver(IEnumerable<IncludeFile> files)
    {
        if (files is null)
            throw new ArgumentNullException(nameof(files));

        foreach (var file in files)
            Add(file);
    }

    public InMemoryIncludeResolver(IReadOnlyDictionary<string, string> files)
    {
        if (files is null)
            throw new ArgumentNullException(nameof(files));

        foreach (var pair in files)
            Add(pair.Key, pair.Value);
    }

    public void Add(string path, string text)
        => Add(new IncludeFile(path, text));

    public void Add(IncludeFile file)
    {
        if (string.IsNullOrWhiteSpace(file.Path))
            throw new ArgumentException("An in-memory include file must have a non-empty path.", nameof(file));

        var normalizedPath = NormalizeVirtualPath(file.Path);
        _files[normalizedPath] = new IncludeFile(normalizedPath, file.Text ?? string.Empty);
    }

    public bool TryResolveInclude(IncludeDirective directive, out IncludeFile file)
    {
        if (directive is null)
            throw new ArgumentNullException(nameof(directive));

        if (directive.IsNext)
            return TryResolveNext(directive, out file);

        if (TryGet(directive.Name, out file))
            return true;

        if (!directive.IsAngled && directive.CurrentFilePath is not null)
        {
            var currentDirectory = GetVirtualDirectoryName(directive.CurrentFilePath);
            if (!string.IsNullOrEmpty(currentDirectory) &&
                TryGet(CombineVirtualPath(currentDirectory, directive.Name), out file))
            {
                return true;
            }
        }

        foreach (var includeDirectory in directive.IncludeSearchPaths)
        {
            if (string.IsNullOrWhiteSpace(includeDirectory))
                continue;

            if (TryGet(CombineVirtualPath(includeDirectory, directive.Name), out file))
                return true;
        }

        file = default;
        return false;
    }

    private bool TryResolveNext(IncludeDirective directive, out IncludeFile file)
    {
        string? currentPath = directive.CurrentFilePath is null ? null : NormalizeVirtualPath(directive.CurrentFilePath);
        var candidates = new List<IncludeFile>();
        foreach (string directory in directive.IncludeSearchPaths.Prepend(string.Empty))
        {
            if (TryGet(CombineVirtualPath(directory, directive.Name), out IncludeFile candidate))
                candidates.Add(candidate);
        }

        file = candidates.ElementAtOrDefault(candidates.FindLastIndex(candidate => candidate.Path == currentPath) + 1);
        return file.Exists;
    }

    private bool TryGet(string path, out IncludeFile file)
        => _files.TryGetValue(NormalizeVirtualPath(path), out file);

    private static string CombineVirtualPath(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(left))
            return NormalizeVirtualPath(right);
        if (string.IsNullOrWhiteSpace(right))
            return NormalizeVirtualPath(left);

        return NormalizeVirtualPath(left.TrimEnd('/', '\\') + "/" + right.TrimStart('/', '\\'));
    }

    private static string GetVirtualDirectoryName(string path)
    {
        var normalized = NormalizeVirtualPath(path);
        var index = normalized.LastIndexOf('/');
        return index <= 0 ? string.Empty : normalized.Substring(0, index);
    }

    private static string NormalizeVirtualPath(string path)
    {
        if (path is null)
            throw new ArgumentNullException(nameof(path));

        var normalized = path.Replace('\\', '/').Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized.Substring(2);

        while (normalized.Contains("//", StringComparison.Ordinal))
            normalized = normalized.Replace("//", "/", StringComparison.Ordinal);

        if (!normalized.Contains("/.", StringComparison.Ordinal))
            return normalized;

        var parts = new List<string>();
        foreach (string part in normalized.Split('/'))
        {
            if (part == ".." && parts.Count > 0 && parts[^1] is not ("" or ".."))
                parts.RemoveAt(parts.Count - 1);
            else if (part != ".")
                parts.Add(part);
        }

        return string.Join('/', parts);
    }
}

///<summary>Controls predefined macros, includes and lexer resource limits</summary>
public sealed class PreprocessorOptions
{
    public string? FilePath { get; }
    public PreprocessorEnvironment Environment { get; }
    public IReadOnlyDictionary<string, string> PredefinedMacros { get; }
    public IReadOnlyList<string> IncludeSearchPaths { get; }
    public IIncludeResolver IncludeResolver { get; }
    public int MaxIncludeDepth { get; }
    public int MaxInputLength { get; }
    public int MaxTokenLength { get; }
    public int MaxIncludeBytes { get; }
    public int MaxMacroExpansionDepth { get; }
    public int MaxMacroExpansionTokens { get; }
    public bool IncludeStandardHeaders { get; }

    /// <summary>Whether tokens carry their whitespace, comments and directives, which parsing does not need</summary>
    public bool PreserveTrivia { get; }
    public CancellationToken CancellationToken { get; }

    public PreprocessorOptions(
        string? filePath = null,
        PreprocessorEnvironment? environment = null,
        IReadOnlyDictionary<string, string>? predefinedMacros = null,
        IEnumerable<string>? includeSearchPaths = null,
        IIncludeResolver? includeResolver = null,
        IEnumerable<IncludeFile>? includeFiles = null,
        int maxIncludeDepth = 200,
        int maxInputLength = 4 * 1024 * 1024,
        int maxTokenLength = 246 * 1024,
        int maxIncludeBytes = 1 * 1024 * 1024,
        int maxMacroExpansionDepth = 200,
        int maxMacroExpansionTokens = 1_000_000,
        bool includeStandardHeaders = true,
        bool preserveTrivia = false,
        CancellationToken cancellationToken = default)
    {
        FilePath = filePath;
        CancellationToken = cancellationToken;
        PreserveTrivia = preserveTrivia;
        Environment = environment ?? PreprocessorEnvironment.Default;
        IncludeSearchPaths = includeSearchPaths?.ToImmutableArray() ?? ImmutableArray<string>.Empty;
        IncludeStandardHeaders = includeStandardHeaders;
        IncludeResolver = CreateIncludeResolver(includeFiles, includeResolver, includeStandardHeaders);
        MaxIncludeDepth = maxIncludeDepth <= 0 ? 200 : maxIncludeDepth;
        MaxInputLength = maxInputLength <= 0 ? 16 * 1024 * 1024 : maxInputLength;
        MaxTokenLength = maxTokenLength <= 0 ? 1024 * 1024 : maxTokenLength;
        MaxIncludeBytes = maxIncludeBytes <= 0 ? 4 * 1024 * 1024 : maxIncludeBytes;
        MaxMacroExpansionDepth = maxMacroExpansionDepth <= 0 ? 200 : maxMacroExpansionDepth;
        MaxMacroExpansionTokens = maxMacroExpansionTokens <= 0 ? 1_000_000 : maxMacroExpansionTokens;

        var macros = new Dictionary<string, string>(Environment.CreatePredefinedMacros(), StringComparer.Ordinal);
        if (predefinedMacros is not null)
        {
            foreach (var pair in predefinedMacros)
                macros[pair.Key] = pair.Value;
        }

        PredefinedMacros = new ReadOnlyDictionary<string, string>(macros);
    }

    public static PreprocessorOptions CreateDefault(string? filePath = null)
        => new PreprocessorOptions(filePath: filePath);
    public static PreprocessorOptions CreateForTarget(
        TargetInfo target,
        string? filePath = null,
        IEnumerable<IncludeFile>? includeFiles = null,
        IEnumerable<string>? includeSearchPaths = null,
        IIncludeResolver? includeResolver = null,
        IReadOnlyDictionary<string, string>? predefinedMacros = null,
        bool includeStandardHeaders = true,
        bool preserveTrivia = false)
    {
        if (target is null)
            throw new ArgumentNullException(nameof(target));

        var environment = PreprocessorEnvironment.ForTarget(target);
        return new PreprocessorOptions(
            filePath,
            environment,
            predefinedMacros,
            includeSearchPaths,
            includeResolver,
            includeFiles,
            includeStandardHeaders: includeStandardHeaders,
            preserveTrivia: preserveTrivia);
    }
    public static PreprocessorOptions CreateForInMemoryFiles(
        string? filePath = null,
        IEnumerable<IncludeFile>? includeFiles = null,
        IEnumerable<string>? includeSearchPaths = null,
        IIncludeResolver? includeResolver = null,
        IReadOnlyDictionary<string, string>? predefinedMacros = null,
        PreprocessorEnvironment? environment = null,
        bool includeStandardHeaders = true,
        CancellationToken cancellationToken = default)
    {
        return new PreprocessorOptions(
            filePath: filePath,
            environment: environment,
            predefinedMacros: predefinedMacros,
            includeSearchPaths: includeSearchPaths,
            includeFiles: includeFiles,
            includeResolver: includeResolver,
            includeStandardHeaders: includeStandardHeaders,
            cancellationToken: cancellationToken);
    }

    private static IIncludeResolver CreateIncludeResolver(
        IEnumerable<IncludeFile>? includeFiles,
        IIncludeResolver? includeResolver,
        bool includeStandardHeaders)
    {
        var resolvers = ImmutableArray.CreateBuilder<IIncludeResolver>();
        if (includeFiles is not null)
            resolvers.Add(new InMemoryIncludeResolver(includeFiles));
        if (includeResolver is not null && includeResolver is not NullIncludeResolver)
            resolvers.Add(includeResolver);
        if (includeStandardHeaders)
            resolvers.Add(StandardHeaders.CreateResolver());

        if (resolvers.Count == 0)
            return NullIncludeResolver.Instance;

        if (resolvers.Count == 1)
            return resolvers[0];

        return new CompositeIncludeResolver(resolvers);
    }
}

// Keyword and punctuator lookup

public static class SyntaxFacts
{
    private static readonly Dictionary<string, SyntaxKind> s_punctuatorKinds = new(StringComparer.Ordinal)
    {
        ["("] = SyntaxKind.OpenParenToken,
        [")"] = SyntaxKind.CloseParenToken,

        ["{"] = SyntaxKind.OpenBraceToken,
        ["}"] = SyntaxKind.CloseBraceToken,

        ["["] = SyntaxKind.OpenBracketToken,
        ["]"] = SyntaxKind.CloseBracketToken,

        [";"] = SyntaxKind.SemicolonToken,
        [":"] = SyntaxKind.ColonToken,
        [","] = SyntaxKind.CommaToken,
        ["."] = SyntaxKind.DotToken,
        ["->"] = SyntaxKind.ArrowToken,
        ["?"] = SyntaxKind.QuestionToken,
        ["..."] = SyntaxKind.EllipsisToken,

        ["+"] = SyntaxKind.PlusToken,
        ["++"] = SyntaxKind.PlusPlusToken,
        ["+="] = SyntaxKind.PlusEqualsToken,

        ["-"] = SyntaxKind.MinusToken,
        ["--"] = SyntaxKind.MinusMinusToken,
        ["-="] = SyntaxKind.MinusEqualsToken,

        ["*"] = SyntaxKind.StarToken,
        ["*="] = SyntaxKind.StarEqualsToken,

        ["/"] = SyntaxKind.SlashToken,
        ["/="] = SyntaxKind.SlashEqualsToken,

        ["%"] = SyntaxKind.PercentToken,
        ["%="] = SyntaxKind.PercentEqualsToken,

        ["&"] = SyntaxKind.AmpersandToken,
        ["&&"] = SyntaxKind.AmpersandAmpersandToken,
        ["&="] = SyntaxKind.AmpersandEqualsToken,

        ["|"] = SyntaxKind.PipeToken,
        ["||"] = SyntaxKind.PipePipeToken,
        ["|="] = SyntaxKind.PipeEqualsToken,

        ["^"] = SyntaxKind.HatToken,
        ["^="] = SyntaxKind.HatEqualsToken,

        ["~"] = SyntaxKind.TildeToken,

        ["!"] = SyntaxKind.BangToken,
        ["!="] = SyntaxKind.BangEqualsToken,

        ["="] = SyntaxKind.EqualsToken,
        ["=="] = SyntaxKind.EqualsEqualsToken,

        ["<"] = SyntaxKind.LessThanToken,
        ["<="] = SyntaxKind.LessThanEqualsToken,
        ["<<"] = SyntaxKind.LessThanLessThanToken,
        ["<<="] = SyntaxKind.LessThanLessThanEqualsToken,

        [">"] = SyntaxKind.GreaterThanToken,
        [">="] = SyntaxKind.GreaterThanEqualsToken,
        [">>"] = SyntaxKind.GreaterThanGreaterThanToken,
        [">>="] = SyntaxKind.GreaterThanGreaterThanEqualsToken,

        ["#"] = SyntaxKind.HashToken,
        ["##"] = SyntaxKind.HashHashToken,

        ["<:"] = SyntaxKind.OpenBracketDigraphToken,
        [":>"] = SyntaxKind.CloseBracketDigraphToken,
        ["<%"] = SyntaxKind.OpenBraceDigraphToken,
        ["%>"] = SyntaxKind.CloseBraceDigraphToken,
        ["%:"] = SyntaxKind.HashDigraphToken,
        ["%:%:"] = SyntaxKind.HashHashDigraphToken,
    };

    private static readonly Dictionary<string, SyntaxKind> s_keywordKinds = new(StringComparer.Ordinal)
    {
        ["auto"] = SyntaxKind.AutoKeyword,
        ["break"] = SyntaxKind.BreakKeyword,
        ["case"] = SyntaxKind.CaseKeyword,
        ["char"] = SyntaxKind.CharKeyword,
        ["const"] = SyntaxKind.ConstKeyword,
        ["continue"] = SyntaxKind.ContinueKeyword,
        ["default"] = SyntaxKind.DefaultKeyword,
        ["do"] = SyntaxKind.DoKeyword,
        ["double"] = SyntaxKind.DoubleKeyword,
        ["else"] = SyntaxKind.ElseKeyword,
        ["enum"] = SyntaxKind.EnumKeyword,
        ["extern"] = SyntaxKind.ExternKeyword,
        ["float"] = SyntaxKind.FloatKeyword,
        ["for"] = SyntaxKind.ForKeyword,
        ["goto"] = SyntaxKind.GotoKeyword,
        ["if"] = SyntaxKind.IfKeyword,
        ["int"] = SyntaxKind.IntKeyword,
        ["long"] = SyntaxKind.LongKeyword,
        ["__int128"] = SyntaxKind.Int128Keyword,
        ["register"] = SyntaxKind.RegisterKeyword,
        ["return"] = SyntaxKind.ReturnKeyword,
        ["short"] = SyntaxKind.ShortKeyword,
        ["signed"] = SyntaxKind.SignedKeyword,
        ["sizeof"] = SyntaxKind.SizeofKeyword,
        ["static"] = SyntaxKind.StaticKeyword,
        ["struct"] = SyntaxKind.StructKeyword,
        ["switch"] = SyntaxKind.SwitchKeyword,
        ["typedef"] = SyntaxKind.TypedefKeyword,
        ["union"] = SyntaxKind.UnionKeyword,
        ["unsigned"] = SyntaxKind.UnsignedKeyword,
        ["void"] = SyntaxKind.VoidKeyword,
        ["volatile"] = SyntaxKind.VolatileKeyword,
        ["while"] = SyntaxKind.WhileKeyword,

        ["inline"] = SyntaxKind.InlineKeyword,
        ["restrict"] = SyntaxKind.RestrictKeyword,

        ["_Bool"] = SyntaxKind.UnderscoreBoolKeyword,
        ["_Complex"] = SyntaxKind.UnderscoreComplexKeyword,
        ["_Imaginary"] = SyntaxKind.UnderscoreImaginaryKeyword,

        ["_Alignas"] = SyntaxKind.UnderscoreAlignasKeyword,
        ["_Alignof"] = SyntaxKind.UnderscoreAlignofKeyword,
        ["_Atomic"] = SyntaxKind.UnderscoreAtomicKeyword,
        ["_Generic"] = SyntaxKind.UnderscoreGenericKeyword,
        ["_Noreturn"] = SyntaxKind.UnderscoreNoreturnKeyword,
        ["_Static_assert"] = SyntaxKind.UnderscoreStaticAssertKeyword,
        ["_Thread_local"] = SyntaxKind.UnderscoreThreadLocalKeyword,

        ["alignas"] = SyntaxKind.AlignasKeyword,
        ["alignof"] = SyntaxKind.AlignofKeyword,
        ["bool"] = SyntaxKind.BoolKeyword,
        ["constexpr"] = SyntaxKind.ConstexprKeyword,
        ["false"] = SyntaxKind.FalseKeyword,
        ["nullptr"] = SyntaxKind.NullptrKeyword,
        ["static_assert"] = SyntaxKind.StaticAssertKeyword,
        ["thread_local"] = SyntaxKind.ThreadLocalKeyword,
        ["true"] = SyntaxKind.TrueKeyword,
        ["typeof"] = SyntaxKind.TypeofKeyword,
        ["typeof_unqual"] = SyntaxKind.TypeofUnqualKeyword,

        ["_BitInt"] = SyntaxKind.UnderscoreBitIntKeyword,

        ["asm"] = SyntaxKind.AsmKeyword,
        ["fortran"] = SyntaxKind.FortranKeyword,

        ["_Decimal32"] = SyntaxKind.UnderscoreDecimal32Keyword,
        ["_Decimal64"] = SyntaxKind.UnderscoreDecimal64Keyword,
        ["_Decimal128"] = SyntaxKind.UnderscoreDecimal128Keyword,

        ["__extension__"] = SyntaxKind.ExtensionKeyword,
        ["__attribute__"] = SyntaxKind.AttributeKeyword,
        ["__declspec"] = SyntaxKind.DeclspecKeyword,

        ["__builtin_offsetof"] = SyntaxKind.BuiltinOffsetofKeyword,
        ["__builtin_types_compatible_p"] = SyntaxKind.BuiltinTypesCompatiblePKeyword,
        ["__builtin_choose_expr"] = SyntaxKind.BuiltinChooseExprKeyword,

        ["__asm"] = SyntaxKind.AsmExtensionKeyword,
        ["__asm__"] = SyntaxKind.AsmExtensionKeyword,

        ["__inline"] = SyntaxKind.InlineExtensionKeyword,
        ["__inline__"] = SyntaxKind.InlineExtensionKeyword,

        ["__restrict"] = SyntaxKind.RestrictExtensionKeyword,
        ["__restrict__"] = SyntaxKind.RestrictExtensionKeyword,

        ["__typeof"] = SyntaxKind.TypeofExtensionKeyword,
        ["__typeof__"] = SyntaxKind.TypeofExtensionKeyword,

        ["__volatile"] = SyntaxKind.VolatileExtensionKeyword,
        ["__volatile__"] = SyntaxKind.VolatileExtensionKeyword,

        ["__const"] = SyntaxKind.ConstExtensionKeyword,
        ["__const__"] = SyntaxKind.ConstExtensionKeyword,
    };

    public static readonly IReadOnlyDictionary<string, SyntaxKind> PunctuatorKinds = s_punctuatorKinds;
    public static readonly IReadOnlyDictionary<string, SyntaxKind> KeywordKinds = s_keywordKinds;

    public static SyntaxKind GetKeywordKind(string text)
    {
        if (s_keywordKinds.TryGetValue(text, out var kind))
            return kind;

        return SyntaxKind.IdentifierToken;
    }

    public static bool TryGetPunctuatorKind(string text, out SyntaxKind kind)
        => s_punctuatorKinds.TryGetValue(text, out kind);

    /// <summary>Reads an integer constant whose bit pattern fits 64 bits</summary>
    internal static bool TryParseIntegerLiteral(string text, out long bits)
    {
        bool isParsed = Preprocessor.TryParseInteger(text, out ulong value, out _, out bool overflows) && !overflows;
        bits = isParsed ? unchecked((long)value) : 0;
        return isParsed;
    }

    internal static double? TryParseFloatingLiteral(string text)
    {
        string digits = text.Replace("'", string.Empty);
        if (digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return TryParseHexadecimalFloat(digits.AsSpan(2).TrimEnd("fFlL"));

        return double.TryParse(digits.AsSpan().TrimEnd("fFdDlL"), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : null;
    }

    private static double? TryParseHexadecimalFloat(ReadOnlySpan<char> text)
    {
        int exponentStart = text.IndexOfAny('p', 'P');
        if (exponentStart < 0 || !int.TryParse(text[(exponentStart + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int exponent))
            return null;

        ulong significand = 0;
        long scale = exponent;
        bool isFraction = false;
        foreach (char ch in text[..exponentStart])
        {
            if (ch == '.')
            {
                isFraction = true;
                continue;
            }

            if (!char.IsAsciiHexDigit(ch))
                return null;

            uint digit = (uint)Convert.ToInt32(ch.ToString(), 16);
            if (significand >> 60 == 0)
            {
                significand = (significand << 4) | digit;
                scale -= isFraction ? 4 : 0;
            }
            else
            {
                // Digits past the kept bits only decide which way the value rounds
                significand |= digit != 0 ? 1u : 0u;
                scale += isFraction ? 0 : 4;
            }
        }

        return Math.ScaleB(significand, (int)Math.Clamp(scale, -10000, 10000));
    }

    public static int MaxPunctuatorTextLength { get; } =
        s_punctuatorKinds.Keys.Max(static text => text.Length);

    internal static readonly PreprocessorDialect Dialect = new(
        isCpp: false,
        s_punctuatorKinds.Select(static pair => KeyValuePair.Create(pair.Key, (ushort)pair.Value)),
        alternativeTokens: [],
        standardAttributes: ImmutableDictionary<string, int>.Empty);
}

///<summary>Turns preprocessed input into C tokens</summary>
public sealed class Lexer
{
    private readonly Preprocessor _preprocessor;
    private readonly TypeNameTable _typeNames;
    private int _lastOrdinal;

    public Lexer(string text, TypeNameTable typeNames)
        : this(text, typeNames, PreprocessorOptions.CreateDefault())
    {
    }

    public Lexer(string text, TypeNameTable typeNames, PreprocessorOptions? options)
    {
        _typeNames = typeNames ?? throw new ArgumentNullException(nameof(typeNames));
        _preprocessor = new Preprocessor(text, options ?? PreprocessorOptions.CreateDefault(), SyntaxFacts.Dialect);
    }

    public IReadOnlyList<SyntaxDiagnostic> Diagnostics => _preprocessor.Diagnostics;

    public PreprocessorOptions Options => _preprocessor.Options;

    public string? CurrentFilePath => _preprocessor.CurrentFilePath;

    /// <summary>Gets whether a pragma asked for the RISC-V vector intrinsics to be declared on first use</summary>
    public bool DeclaresRiscVVectorIntrinsics => _preprocessor.DeclaresRiscVVectorIntrinsics;

    ///<summary>Defines or replaces an object-like macro</summary>
    public void DefineObjectMacro(string name, string replacementText = "1")
        => _preprocessor.DefineObjectMacro(name, replacementText);

    ///<summary>Removes a macro definition</summary>
    public bool UndefineMacro(string name)
        => _preprocessor.UndefineMacro(name);

    ///<summary>Tests whether a macro is currently defined</summary>
    public bool IsMacroDefined(string name)
        => _preprocessor.IsMacroDefined(name);

    ///<summary>Returns the next active token after preprocessing</summary>
    public SyntaxToken NextToken()
    {
        PreprocessingToken token = _preprocessor.Next();
        SyntaxKind kind;
        object? value = null;

        switch (token.Kind)
        {
            case PreprocessingTokenKind.EndOfFile:
                kind = SyntaxKind.EndOfFileToken;
                break;

            case PreprocessingTokenKind.Identifier:
                kind = GetNameKind(token.Name!);
                if (kind is SyntaxKind.IdentifierToken or SyntaxKind.TypedefNameToken)
                    value = token.Text;
                break;

            case PreprocessingTokenKind.Number:
                kind = LooksLikeFloatingLiteral(token.Text) ? SyntaxKind.FloatingLiteralToken : SyntaxKind.IntegerLiteralToken;
                if (kind == SyntaxKind.FloatingLiteralToken)
                    ValidateFloatingLiteral(token.Text, token.Span);
                else
                    ValidateIntegerLiteral(token.Text, token.Span);
                value = token.Text;
                break;

            case PreprocessingTokenKind.StringLiteral:
                var stringLiteral = new QuotedLiteral(token.Text);
                kind = stringLiteral.Encoding switch
                {
                    LiteralEncoding.Wide => SyntaxKind.WideStringLiteralToken,
                    LiteralEncoding.Utf8 => SyntaxKind.Utf8StringLiteralToken,
                    LiteralEncoding.Utf16 => SyntaxKind.Utf16StringLiteralToken,
                    LiteralEncoding.Utf32 => SyntaxKind.Utf32StringLiteralToken,
                    _ => SyntaxKind.StringLiteralToken,
                };
                value = _preprocessor.DecodeQuotedLiteral(token.Text, stringLiteral, token.Span);
                break;

            case PreprocessingTokenKind.CharacterLiteral:
                var characterLiteral = new QuotedLiteral(token.Text);
                kind = characterLiteral.Encoding switch
                {
                    LiteralEncoding.Wide => SyntaxKind.WideCharacterLiteralToken,
                    LiteralEncoding.Utf8 => SyntaxKind.Utf8CharacterLiteralToken,
                    LiteralEncoding.Utf16 => SyntaxKind.Utf16CharacterLiteralToken,
                    LiteralEncoding.Utf32 => SyntaxKind.Utf32CharacterLiteralToken,
                    _ => SyntaxKind.CharacterLiteralToken,
                };
                int character = _preprocessor.DecodeCharacterLiteral(token.Text, characterLiteral, token.Span, out bool isMulticharacter);
                value = isMulticharacter || character is < 0 or > char.MaxValue ? (object)character : (char)character;
                break;

            case PreprocessingTokenKind.Punctuator:
                kind = (SyntaxKind)token.PunctuatorKind;
                break;

            default:
                kind = SyntaxKind.BadToken;
                Error(token.Span, Preprocessor.DescribeInvalidToken(token.Text));
                break;
        }

        return new SyntaxToken(
            kind,
            token.Span.Start,
            token.Text,
            value,
            ConvertTrivia(token.LeadingTrivia),
            ConvertTrivia(token.TrailingTrivia),
            kind == SyntaxKind.EndOfFileToken ? 0 : ++_lastOrdinal);
    }

    private SyntaxKind GetNameKind(PreprocessingName name)
    {
        if (name.KeywordKind < 0)
            name.KeywordKind = (int)SyntaxFacts.GetKeywordKind(name.Text);

        var kind = (SyntaxKind)name.KeywordKind;
        return kind == SyntaxKind.IdentifierToken && _typeNames.IsTypeName(name.Text) ? SyntaxKind.TypedefNameToken : kind;
    }

    private static ImmutableArray<SyntaxTrivia> ConvertTrivia(ImmutableArray<PreprocessingTrivia> trivia)
        => trivia.IsDefaultOrEmpty ? [] : ImmutableArray.CreateRange(trivia, static item => new SyntaxTrivia(
            item.Kind switch
            {
                PreprocessingTriviaKind.Whitespace => SyntaxKind.WhitespaceTrivia,
                PreprocessingTriviaKind.EndOfLine => SyntaxKind.EndOfLineTrivia,
                PreprocessingTriviaKind.SingleLineComment => SyntaxKind.SingleLineCommentTrivia,
                PreprocessingTriviaKind.MultiLineComment => SyntaxKind.MultiLineCommentTrivia,
                PreprocessingTriviaKind.LineContinuation => SyntaxKind.LineContinuationTrivia,
                PreprocessingTriviaKind.Directive => SyntaxKind.DirectiveTrivia,
                PreprocessingTriviaKind.DisabledText => SyntaxKind.DisabledTextTrivia,
                _ => SyntaxKind.BomTrivia,
            },
            item.Position,
            item.Text));

    private void ValidateIntegerLiteral(string text, TextSpan span)
    {
        string body = StripIntegerSuffix(text, out _);

        if (body.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            string digits = body[2..].Replace("'", string.Empty);
            if (digits.Length == 0 || digits.Any(static ch => !char.IsAsciiHexDigit(ch)))
                Error(span, "Invalid hexadecimal integer literal.");

            return;
        }

        if (body.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
        {
            string digits = body[2..].Replace("'", string.Empty);
            if (digits.Length == 0 || digits.Any(static ch => ch is not ('0' or '1')))
                Error(span, "Invalid binary integer literal.");

            return;
        }

        bool isOctal = body.Length > 1 && body[0] == '0';
        foreach (char ch in body)
        {
            if (ch != '\'' && (ch < '0' || ch > (isOctal ? '7' : '9')))
            {
                Error(span, isOctal ? "Invalid octal integer literal." : "Invalid decimal integer literal.");
                return;
            }
        }
    }

    private void ValidateFloatingLiteral(string text, TextSpan span)
    {
        string lower = text.ToLowerInvariant();

        if (lower.StartsWith("0x", StringComparison.Ordinal))
        {
            int p = lower.IndexOf('p');
            if (p < 0)
            {
                Error(span, "Hexadecimal floating literal requires a binary exponent.");
                return;
            }

            string exponent = StripFloatingSuffix(lower[(p + 1)..].TrimStart('+', '-'));
            if (exponent.Length == 0 || exponent.Any(static ch => !char.IsDigit(ch)))
                Error(span, "Expected exponent digits in hexadecimal floating literal.");

            return;
        }

        int e = lower.IndexOf('e');
        if (e >= 0)
        {
            string exponent = StripFloatingSuffix(lower[(e + 1)..].TrimStart('+', '-'));
            if (exponent.Length == 0 || exponent.Any(static ch => !char.IsDigit(ch)))
                Error(span, "Expected exponent digits in floating literal.");
        }
    }

    private static bool LooksLikeFloatingLiteral(string text)
    {
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return text.IndexOf('.') >= 0 || text.IndexOf('p') >= 0 || text.IndexOf('P') >= 0;

        return text.IndexOf('.') >= 0 ||
               text.IndexOf('e') >= 0 ||
               text.IndexOf('E') >= 0 ||
               text.EndsWith("F", StringComparison.OrdinalIgnoreCase) ||
               text.EndsWith("D", StringComparison.OrdinalIgnoreCase);
    }

    private static string StripIntegerSuffix(string text, out string suffix)
    {
        int index = text.Length;

        while (index > 0)
        {
            if (text[index - 1] is 'u' or 'U' or 'l' or 'L')
                index--;
            else if (index >= 2 && text[(index - 2)..index] is "wb" or "WB")
                index -= 2;
            else
                break;
        }

        suffix = text[index..];
        return text[..index];
    }

    private static string StripFloatingSuffix(string text)
    {
        if (text.Length == 0)
            return text;

        return text[^1] is 'f' or 'F' or 'l' or 'L' or 'd' or 'D'
            ? text[..^1]
            : text;
    }

    private void Error(TextSpan span, string message)
        => _preprocessor.Error(span, message);
}
