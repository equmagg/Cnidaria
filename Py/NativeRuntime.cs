using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Cnidaria.Python;

public static class PythonNativeRuntime
{
    private static readonly string[] SourceNames = ["Object.c", "Number.c", "Containers.c", "Protocol.c", "Call.c", "Builtins.c", "Code.c", "Eval.c", "Type.c", "Descriptor.c", "Generator.c"];
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static C.IIncludeResolver CreateIncludeResolver(C.IIncludeResolver? fallback = null) => new Includes(fallback);

    public static ImmutableArray<C.SourceFile> CreateSources(
        IEnumerable<PythonModule> modules, string? mainModule = null, IEnumerable<string>? extensionModules = null)
    {
        ArgumentNullException.ThrowIfNull(modules);
        PythonModule[] entries = modules.ToArray();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (PythonModule module in entries)
        {
            ArgumentNullException.ThrowIfNull(module);
            if (!names.Add(module.Name))
                throw new ArgumentException($"Duplicate Python module '{module.Name}'.", nameof(modules));
        }
        if (mainModule is not null && !names.Contains(mainModule))
            throw new ArgumentException($"Python entry module '{mainModule}' is not included.", nameof(mainModule));
        var writer = new ImageWriter();
        var definitions = new List<string>();
        foreach (PythonModule module in entries)
            definitions.Add($"{{ {Literal(module.Name)}, &{writer.Code(module.CodeObject)}, {(module.IsPackage ? 1 : 0)} }}");
        writer.Text.AppendLine("static const _PyModuleDef python_modules[] = {");
        writer.Text.AppendLine(definitions.Count == 0 ? "{ 0 }" : string.Join(",\n", definitions));
        writer.Text.AppendLine("};");
        string[] extensions = extensionModules?.Distinct(StringComparer.Ordinal).ToArray() ?? [];
        foreach (string extension in extensions)
        {
            if (extension.Length == 0 || !IsIdentifierStart(extension[0]) || extension.Any(c => !IsIdentifierStart(c) && !char.IsAsciiDigit(c)))
                throw new ArgumentException($"Invalid Python extension identifier '{extension}'.", nameof(extensionModules));
            writer.Text.AppendLine($"extern PyObject* PyInit_{extension}(void);");
        }
        writer.Text.AppendLine("int CnidariaPython_Initialize(void)\n{");
        writer.Text.AppendLine("    if (Py_IsInitialized()) return 0;");
        foreach (string extension in extensions)
            writer.Text.AppendLine($"    if (PyImport_AppendInittab({Literal(extension)}, PyInit_{extension}) < 0) return -1;");
        writer.Text.AppendLine($"    _PySetModules(python_modules, {entries.Length});");
        writer.Text.AppendLine("    Py_Initialize();\n    return PyErr_Occurred() == NULL ? 0 : -1;\n}");
        writer.Text.AppendLine("PyObject* CnidariaPython_Import(const char* name)\n{\n    if (CnidariaPython_Initialize() < 0) return NULL;\n    return PyImport_ImportModule(name);\n}");
        if (mainModule is not null)
        {
            writer.Text.AppendLine("int main(void)\n{");
            writer.Text.AppendLine($"    PyObject* module = CnidariaPython_Import({Literal(mainModule)});");
            writer.Text.AppendLine("    int result = module == NULL ? 1 : 0;\n    Py_XDECREF(module);\n    if (PyErr_Occurred() != NULL) PyErr_Print();\n    Py_FinalizeEx();\n    return result;\n}");
        }
        var sources = ImmutableArray.CreateBuilder<C.SourceFile>();
        foreach (string name in SourceNames)
            sources.Add(new C.SourceFile("/python-runtime/" + name, Read(name)));
        sources.Add(new C.SourceFile("/python-runtime/Image.c", writer.Text.ToString().ReplaceLineEndings(Environment.NewLine)));
        return sources.ToImmutable();
    }

    private static bool IsIdentifierStart(char value) => char.IsAsciiLetter(value) || value == '_';

    private static string Read(string name)
    {
        using Stream stream = typeof(PythonNativeRuntime).Assembly.GetManifestResourceStream("Cnidaria.Py.Runtime." + name)
            ?? throw new FileNotFoundException($"Python runtime resource '{name}' is missing.");
        using var reader = new StreamReader(stream, Utf8);
        return reader.ReadToEnd();
    }

    private static string Literal(string value)
    {
        var result = new StringBuilder("\"");
        foreach (byte item in Utf8.GetBytes(value))
            result.Append('\\').Append(Convert.ToString(item, 8).PadLeft(3, '0'));
        return result.Append('"').ToString();
    }

    private sealed class Includes(C.IIncludeResolver? fallback) : C.IIncludeResolver
    {
        public bool TryResolveInclude(C.IncludeDirective directive, out C.IncludeFile file)
        {
            if (directive.Name is "Python.h" or "Runtime.h" or "Opcode.h")
            {
                string text;
                if (directive.Name == "Opcode.h")
                {
                    var builder = new StringBuilder();
                    foreach (PythonOpcode opcode in Enum.GetValues<PythonOpcode>())
                        builder.AppendLine($"#define PY_{opcode} {(byte)opcode}");
                    builder.Append("static const unsigned char _PyOpcodeCaches[256] = {");
                    builder.Append(string.Join(",", Enumerable.Range(0, 256).Select(i => CPython3146OpcodeProfile.GetInlineCacheEntries((PythonOpcode)i))));
                    text = builder.AppendLine("};").ToString();
                }
                else
                    text = Read(directive.Name);
                file = new C.IncludeFile("/python-runtime/" + directive.Name, text);
                return true;
            }
            file = default;
            return fallback is not null && fallback.TryResolveInclude(directive, out file);
        }
    }

    private sealed class ImageWriter
    {
        internal readonly StringBuilder Text = new("#include \"Runtime.h\"\n");
        private readonly Dictionary<PythonCodeObject, string> _codes = new();
        private int _next;

        private string Bytes(IEnumerable<byte> values)
        {
            string name = "python_bytes_" + _next++;
            byte[] data = values.ToArray();
            Text.AppendLine($"static const unsigned char {name}[] = {{ {(data.Length == 0 ? "0" : string.Join(",", data))} }};");
            return name;
        }

        private string Strings(IEnumerable<string> values)
        {
            string name = "python_names_" + _next++;
            string[] data = values.Select(Literal).ToArray();
            Text.AppendLine($"static const char* const {name}[] = {{ {(data.Length == 0 ? "0" : string.Join(",", data))} }};");
            return name;
        }

        private string Constants(IEnumerable<PythonConstant> values)
        {
            string name = "python_constants_" + _next++;
            string[] data = values.Select(Constant).ToArray();
            Text.AppendLine($"static const _PyConstantDef {name}[] = {{ {(data.Length == 0 ? "{ 0 }" : string.Join(",", data))} }};");
            return name;
        }

        private string Constant(PythonConstant constant)
        {
            string fields = constant switch
            {
                PythonNoneConstant => "0, NULL, 0, 0, NULL, NULL",
                BooleanConstant boolean => $"1, NULL, {(boolean.Value ? 1 : 0)}, 0, NULL, NULL",
                IntegerConstant integer => $"2, {Literal(integer.Value.ToString(CultureInfo.InvariantCulture))}, 0, 0, NULL, NULL",
                FloatConstant number => $"3, NULL, 0, {BitConverter.DoubleToUInt64Bits(number.Value)}ULL, NULL, NULL",
                StringConstant text => $"5, {Literal(text.Value)}, {Utf8.GetByteCount(text.Value)}, 0, NULL, NULL",
                TupleConstant tuple => $"7, NULL, {tuple.Items.Length}, 0, {Constants(tuple.Items)}, NULL",
                CodeConstant code => $"9, NULL, 0, 0, NULL, &{Code(code.Value)}",
                _ => throw new NotSupportedException($"Native Python constant kind {constant.Kind} is not implemented.")
            };
            return $"{{ {fields} }}";
        }

        internal string Code(PythonCodeObject code)
        {
            if (_codes.TryGetValue(code, out string? existing))
                return existing;
            if (code.Version != PythonBytecodeVersion.CPython3_14_6)
                throw new NotSupportedException($"Unsupported Python bytecode version {code.Version}.");
            string name = "python_code_" + _next++;
            _codes.Add(code, name);
            string instructions = Bytes(code.Bytecode);
            string constants = Constants(code.Constants);
            string names = Strings(code.Names);
            string locals = Strings(code.LocalsPlusNames);
            string kinds = Bytes(code.LocalsPlusKinds.Select(k => (byte)k));
            string exceptions = Bytes(code.ExceptionTable);
            Text.AppendLine($"static const _PyCodeDef {name} = {{");
            Text.AppendLine($"{instructions}, {code.Bytecode.Length}, {constants}, {code.Constants.Length},");
            Text.AppendLine($"{names}, {code.Names.Length}, {locals}, {kinds}, {code.LocalsPlusNames.Length}, {code.StackSize},");
            Text.AppendLine($"{code.ArgumentCount}, {code.PositionalOnlyArgumentCount}, {code.KeywordOnlyArgumentCount}, {(int)code.Flags},");
            Text.AppendLine($"{Literal(code.QualifiedName)}, {exceptions}, {code.ExceptionTable.Length}");
            Text.AppendLine("};");
            return name;
        }
    }
}
