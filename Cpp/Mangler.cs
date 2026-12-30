using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Cnidaria.Cpp;

///<summary>Gives how far a pointer moves: a fixed distance and one that a table has at an offset, unless that is zero</summary>
internal readonly record struct CallOffset(long Fixed, long Entry)
{
    public bool IsZero => Fixed == 0 && Entry == 0;
}

///<summary>Gives declarations the names the linker knows them by, as the Itanium C++ ABI spells them</summary>
internal sealed class Mangler
{
    // One mangled name, in which every component after the first use is a reference to an earlier one
    private sealed class Writer(Mangler mangler)
    {
        private readonly StringBuilder _text = new();
        private readonly Dictionary<object, int> _substitutions = [];

        public override string ToString() => _text.ToString();

        public Writer Append(string text)
        {
            _text.Append(text);
            return this;
        }

        public Writer AppendEncoding(FunctionSymbol function, string? variant)
        {
            // The types of a template tell which of several templates with the same name a function is from
            FunctionTypeSymbol type = (function.PrimaryTemplate ?? function).FunctionType;
            AppendName(function, variant);
            if (function.PrimaryTemplate is not null && function.FunctionKind is FunctionKind.Ordinary or FunctionKind.Operator)
                AppendType(type.ReturnType);
            AppendParameters(type);
            return this;
        }

        public Writer AppendName(Symbol symbol, string? variant = null)
        {
            if (GetContainingFunction(symbol) is FunctionSymbol function)
            {
                Append("Z").AppendEncoding(function, "C1").Append("E");
                if (ReferenceEquals(symbol.ContainingSymbol, function))
                    AppendUnqualifiedName(symbol, variant);
                else
                    AppendNestedName(symbol, variant);
                return Append(mangler.GetDiscriminator(symbol, function));
            }

            if (symbol.ContainingSymbol is null || (symbol.ContainingSymbol is NamespaceSymbol @namespace && (@namespace.IsGlobal || @namespace.IsStd)))
                AppendLastName(symbol, variant);
            else
                AppendNestedName(symbol, variant);
            return this;
        }

        /// <summary>Appends the name of a member behind that of what is around it, followed by its template arguments</summary>
        private void AppendLastName(Symbol symbol, string? variant)
        {
            ImmutableArray<TemplateArgument> arguments = symbol switch
            {
                FunctionSymbol function => function.TemplateArguments,
                ClassSymbol @class => @class.TemplateArguments,
                VariableSymbol variable => variable.TemplateArguments,
                _ => [],
            };

            // Templates with one name share it, whatever their arguments are
            bool isTemplate = !arguments.IsEmpty || symbol is TemplateSymbol || (symbol as ClassSymbol)?.Template is not null;
            (Symbol? Container, string Name)? key = isTemplate ? (symbol.ContainingSymbol, symbol.Name) : null;
            if (key is null || !TrySubstitute(key))
            {
                if (symbol.ContainingSymbol is Symbol container and not FunctionSymbol && !(container is NamespaceSymbol @namespace && @namespace.IsGlobal))
                    AppendPrefix(container);
                AppendUnqualifiedName(symbol, variant);
                if (key is not null)
                    AddSubstitution(key);
            }

            if (!arguments.IsEmpty)
                AppendArguments(arguments);
        }

        private void AppendArguments(ImmutableArray<TemplateArgument> arguments)
        {
            Append("I");
            foreach (TemplateArgument argument in arguments)
                AppendArgument(argument);
            Append("E");
        }

        private void AppendArgument(TemplateArgument argument)
        {
            switch (argument.Kind)
            {
                case TemplateArgumentKind.Type:
                    AppendType(argument.Type);
                    break;

                case TemplateArgumentKind.Value:
                    Append("L").AppendType(argument.Type);
                    AppendValue(argument.Value!.Value);
                    Append("E");
                    break;

                case TemplateArgumentKind.Address:
                    // A pointer to a member that was made to fit another class is spelled as a cast
                    var member = argument.Type.Type as MemberPointerTypeSymbol;
                    bool isAddress = member is not null || argument.Type.Type is PointerTypeSymbol;
                    if (member is not null && !ReferenceEquals(member.ClassType, Binder.GetMemberClass((TypedSymbol)argument.Symbol!)))
                        Append("Xcv").AppendType(argument.Type).Append("adL_Z");
                    else
                        Append(isAddress ? "XadL_Z" : "L_Z");
                    if (argument.Symbol is FunctionSymbol function)
                        AppendEncoding(function, null);
                    else
                        AppendName(argument.Symbol!);
                    Append(isAddress ? "EE" : "E");
                    break;

                case TemplateArgumentKind.Template:
                    AppendTemplateName(argument.Symbol!);
                    break;

                case TemplateArgumentKind.Pack:
                    Append("J");
                    foreach (TemplateArgument element in argument.Elements)
                        AppendArgument(element);
                    Append("E");
                    break;

                case TemplateArgumentKind.Parameter:
                    Append("X").AppendType(argument.Type).Append("E");
                    break;

                case TemplateArgumentKind.Expansion:
                    Append("Dp");
                    AppendArgument(argument.Elements[0]);
                    break;

                default:
                    AppendVendorName("unknown");
                    break;
            }
        }

        private void AppendTemplateName(Symbol template)
        {
            if (template is TypeSymbol parameter)
                AppendType(new QualifiedType(parameter));
            else
                AppendName(template);
        }

        private void AppendValue(ConstantValue value)
        {
            if (value.IsFloating)
                _text.Append(CultureInfo.InvariantCulture, $"{BitConverter.DoubleToInt64Bits(value.Floating):x16}");
            else if (value.Integer < 0)
                _text.Append(CultureInfo.InvariantCulture, $"n{-value.Integer}");
            else
                _text.Append(CultureInfo.InvariantCulture, $"{value.Integer}");
        }

        // Spells what has no name of its own in a pattern
        private void AppendVendorName(string name)
        {
            Append("u");
            AppendSourceName(string.Concat(name.Select(static ch => char.IsAsciiLetterOrDigit(ch) ? ch : '_')), isInternal: false);
        }

        private void AppendNestedName(Symbol symbol, string? variant)
        {
            Append("N");
            if (symbol is FunctionSymbol function)
            {
                if (function.HasExplicitObject)
                    Append("H");
                AppendQualifiers(function.FunctionType.Qualifiers);
                AppendReferenceQualifier(function.FunctionType.ReferenceQualifier);
            }

            AppendLastName(symbol, variant);
            Append("E");
        }

        private void AppendPrefix(Symbol symbol)
        {
            if (IsStd(symbol))
            {
                Append("St");
                return;
            }

            if (TrySubstitute(symbol))
                return;

            AppendLastName(symbol, null);
            AddSubstitution(symbol);
        }

        private void AppendUnqualifiedName(Symbol symbol, string? variant)
        {
            switch (symbol)
            {
                case FunctionSymbol function when function.FunctionKind != FunctionKind.Ordinary:
                    if (function.HasInternalLinkage && !function.IsMember)
                        Append("L");
                    AppendSpecialName(function, variant);
                    break;

                case NamespaceSymbol @namespace when @namespace.IsUnnamed:
                    Append("12_GLOBAL__N_1");
                    break;

                case ClassSymbol @class when @class.CallOperator is FunctionSymbol function:
                    Append("Ul").AppendParameters(function.FunctionType);
                    Append(@class.ClosureOrdinal == 0 ? "E_" : string.Create(CultureInfo.InvariantCulture, $"E{@class.ClosureOrdinal - 1}_"));
                    break;

                case TypeSymbol type when type.Name.Length == 0:
                    int ordinal = mangler.GetUnnamedOrdinal(symbol);
                    Append(ordinal == 0 ? "Ut_" : string.Create(CultureInfo.InvariantCulture, $"Ut{ordinal - 1}_"));
                    break;

                default:
                    bool isInternal = symbol switch
                    {
                        FunctionSymbol function => function.HasInternalLinkage && !function.IsMember,
                        VariableSymbol variable => variable.HasInternalLinkage,
                        _ => false,
                    };
                    AppendSourceName(symbol.Name, isInternal);
                    break;
            }
        }

        private void AppendSourceName(string name, bool isInternal)
        {
            if (isInternal)
                Append("L");
            _text.Append(CultureInfo.InvariantCulture, $"{Encoding.UTF8.GetByteCount(name)}").Append(name);
        }

        private void AppendSpecialName(FunctionSymbol function, string? variant)
        {
            switch (function.FunctionKind)
            {
                case FunctionKind.Constructor:
                    Append(variant ?? "C1");
                    break;

                case FunctionKind.Destructor:
                    Append(variant is null or "C1" ? "D1" : variant);
                    break;

                case FunctionKind.Conversion:
                    Append("cv").AppendType(function.FunctionType.ReturnType);
                    break;

                default:
                    if (function.OperatorKind == SyntaxKind.None)
                        AppendLiteralOperator(function.Name);
                    else
                        Append(GetOperatorCode(function));
                    break;
            }
        }

        private void AppendLiteralOperator(string name)
        {
            Append("li");
            AppendSourceName(name[(name.LastIndexOf('"') + 1)..], isInternal: false);
        }

        private void AppendParameters(FunctionTypeSymbol type)
        {
            if (type.ParameterTypes.IsEmpty && !type.IsVariadic)
                Append("v");
            foreach (QualifiedType parameter in type.ParameterTypes)
                AppendType(parameter.Type is ArrayTypeSymbol ? parameter : parameter.Unqualified);
            if (type.IsVariadic)
                Append("z");
        }

        private void AppendQualifiers(TypeQualifiers qualifiers)
        {
            if ((qualifiers & TypeQualifiers.Volatile) != 0)
                Append("V");
            if ((qualifiers & TypeQualifiers.Const) != 0)
                Append("K");
        }

        private void AppendReferenceQualifier(ReferenceQualifier qualifier)
            => Append(qualifier switch
            {
                ReferenceQualifier.LValue => "R",
                ReferenceQualifier.RValue => "O",
                _ => string.Empty,
            });

        public Writer AppendType(QualifiedType type)
        {
            if (type.Qualifiers != TypeQualifiers.None)
            {
                if (TrySubstitute(type))
                    return this;
                AppendQualifiers(type.Qualifiers);
                AppendType(type.Unqualified);
                AddSubstitution(type);
                return this;
            }

            if (type.Type is BuiltinTypeSymbol builtin)
                return Append(GetBuiltinCode(builtin.BuiltinKind));

            // Clang spells the vendor types of this extension out each time
            if (type.Type is VectorTypeSymbol vector)
            {
                _text.Append(CultureInfo.InvariantCulture, $"u{vector.Name.Length}{vector.Name}");
                return this;
            }

            if (TrySubstitute(type.Type))
                return this;

            switch (type.Type)
            {
                case PointerTypeSymbol pointer:
                    Append("P").AppendType(pointer.PointeeType);
                    break;

                case MemberPointerTypeSymbol member:
                    Append("M").AppendType(new QualifiedType(member.ClassType)).AppendType(member.MemberType);
                    break;

                case ReferenceTypeSymbol reference:
                    Append(reference.IsRValue ? "O" : "R").AppendType(reference.ReferredType);
                    break;

                case ArrayTypeSymbol array:
                    _text.Append(CultureInfo.InvariantCulture, $"A{array.Length}_");
                    AppendType(array.ElementType);
                    break;

                case FunctionTypeSymbol function:
                    AppendQualifiers(function.Qualifiers);
                    if (function.IsNoexcept)
                        Append("Do");
                    Append("F").AppendType(function.ReturnType);
                    AppendParameters(function);
                    AppendReferenceQualifier(function.ReferenceQualifier);
                    Append("E");
                    break;

                case TemplateParameterTypeSymbol parameter:
                    Append(parameter.Ordinal == 0 ? "T_" : string.Create(CultureInfo.InvariantCulture, $"T{parameter.Ordinal - 1}_"));
                    break;

                case DependentClassTypeSymbol @class:
                    AppendTemplateName(@class.Template);
                    AppendArguments(@class.Arguments);
                    break;

                case DependentArrayTypeSymbol array:
                    Append("A");
                    if (array.Length is not null)
                        AppendType(new QualifiedType(array.Length));
                    Append("_").AppendType(array.ElementType);
                    break;

                case PackExpansionTypeSymbol pack:
                    Append("Dp").AppendType(pack.Pattern);
                    break;

                case DependentTypeSymbol dependent when dependent.Qualifier is TypeSymbol qualifier:
                    Append("N").AppendType(new QualifiedType(qualifier));
                    AppendVendorName(dependent.Name);
                    Append("E");
                    break;

                case DependentTypeSymbol:
                    AppendVendorName(type.Type.Name);
                    break;

                case PlaceholderTypeSymbol:
                    Append(ReferenceEquals(type.Type, PlaceholderTypeSymbol.DecltypeAuto) ? "Dc" : "Da");
                    return this;

                default:
                    AppendName(type.Type);
                    break;
            }

            AddSubstitution(type.Type);
            return this;
        }

        private bool TrySubstitute(object component)
        {
            if (!_substitutions.TryGetValue(component, out int index))
                return false;

            Append("S");
            if (index > 0)
                Append(ToBase36(index - 1));
            Append("_");
            return true;
        }

        private void AddSubstitution(object component) => _substitutions.TryAdd(component, _substitutions.Count);

        private static string ToBase36(int value)
        {
            const string Digits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
            string text = string.Empty;
            do
            {
                text = Digits[value % 36] + text;
                value /= 36;
            }
            while (value != 0);
            return text;
        }
    }

    private readonly Dictionary<Symbol, int> _discriminators = [];
    private readonly Dictionary<(FunctionSymbol Function, string Name), int> _localNames = [];
    private readonly Dictionary<Symbol, int> _unnamed = [];
    private readonly Dictionary<Symbol, int> _unnamedCounts = [];

    public string GetName(FunctionSymbol function, string? variant = null)
        => function.Linkage == LanguageLinkage.C && !function.IsMember || IsMain(function)
            ? function.Name
            : new Writer(this).Append("_Z").AppendEncoding(function, variant).ToString();

    public string GetName(VariableSymbol variable)
        => variable.ContainingSymbol is null or NamespaceSymbol
            && !variable.HasInternalLinkage
            && variable.TemplateArguments.IsEmpty
            && (variable.Linkage == LanguageLinkage.C || variable.ContainingSymbol is null || (variable.ContainingSymbol is NamespaceSymbol @namespace && @namespace.IsGlobal))
            ? variable.Name
            : new Writer(this).Append("_Z").AppendName(variable).ToString();

    /// <summary>Names something that belongs to a variable, such as its guard</summary>
    public string GetName(string prefix, VariableSymbol variable) => new Writer(this).Append("_Z").Append(prefix).AppendName(variable).ToString();

    public string GetTableName(ClassSymbol @class) => new Writer(this).Append("_ZTV").AppendType(new QualifiedType(@class)).ToString();

    /// <summary>Names the list of tables the constructors of the base classes use, or a table made for one of them</summary>
    public string GetTableListName(ClassSymbol @class) => new Writer(this).Append("_ZTT").AppendType(new QualifiedType(@class)).ToString();

    public string GetConstructionTableName(ClassSymbol @class, Subobject part)
    {
        Writer writer = new Writer(this).Append("_ZTC").AppendType(new QualifiedType(@class));
        writer.Append(string.Create(CultureInfo.InvariantCulture, $"{part.Offset}_"));
        return writer.AppendType(new QualifiedType(part.Class)).ToString();
    }

    public string GetTypeInfoName(TypeSymbol type) => new Writer(this).Append("_ZTI").AppendType(new QualifiedType(type)).ToString();

    /// <summary>Names the function that moves 'this', and the result if it has to, for a table of a base class</summary>
    public string GetThunkName(FunctionSymbol function, string? variant, CallOffset thisOffset, CallOffset resultOffset)
    {
        var writer = new Writer(this);
        writer.Append("_ZT");
        if (!resultOffset.IsZero)
            writer.Append("c");
        writer.Append(FormatOffset(thisOffset));
        if (!resultOffset.IsZero)
            writer.Append(FormatOffset(resultOffset));
        return writer.AppendEncoding(function, variant).ToString();
    }

    public static bool IsMain(FunctionSymbol function) => function.Name == "main" && function.ContainingSymbol is NamespaceSymbol @namespace && @namespace.IsGlobal;

    private static string FormatOffset(CallOffset offset)
    {
        return offset.Entry == 0 ? $"h{Format(offset.Fixed)}_" : $"v{Format(offset.Fixed)}_{Format(offset.Entry)}_";

        static string Format(long value) => string.Create(CultureInfo.InvariantCulture, $"{(value < 0 ? "n" : string.Empty)}{Math.Abs(value)}");
    }

    private static bool IsStd(Symbol symbol) => symbol is NamespaceSymbol @namespace && @namespace.IsStd;

    private static FunctionSymbol? GetContainingFunction(Symbol symbol)
    {
        for (Symbol? current = symbol.ContainingSymbol; current is not null; current = current.ContainingSymbol)
        {
            if (current is FunctionSymbol function)
                return function;
        }

        return null;
    }

    // Blocks of one function can declare the same name more than once
    private string GetDiscriminator(Symbol symbol, FunctionSymbol function)
    {
        Symbol local = symbol;
        while (!ReferenceEquals(local.ContainingSymbol, function))
            local = local.ContainingSymbol!;
        if (local is ClassSymbol @class && @class.IsClosure)
            return string.Empty;

        if (!_discriminators.TryGetValue(local, out int ordinal))
        {
            _localNames.TryGetValue((function, local.Name), out ordinal);
            _localNames[(function, local.Name)] = ordinal + 1;
            _discriminators.Add(local, ordinal);
        }

        return ordinal switch
        {
            0 => string.Empty,
            <= 10 => string.Create(CultureInfo.InvariantCulture, $"_{ordinal - 1}"),
            _ => string.Create(CultureInfo.InvariantCulture, $"__{ordinal - 1}_"),
        };
    }

    private int GetUnnamedOrdinal(Symbol symbol)
    {
        if (_unnamed.TryGetValue(symbol, out int ordinal))
            return ordinal;

        Symbol container = symbol.ContainingSymbol!;
        _unnamedCounts.TryGetValue(container, out ordinal);
        _unnamedCounts[container] = ordinal + 1;
        _unnamed.Add(symbol, ordinal);
        return ordinal;
    }

    private static string GetOperatorCode(FunctionSymbol function)
    {
        bool isArray = function.Name.EndsWith("[]", StringComparison.Ordinal);
        bool isUnary = function.Parameters.Length + (function.HasThis ? 1 : 0) == 1;
        return function.OperatorKind switch
        {
            SyntaxKind.NewKeyword => isArray ? "na" : "nw",
            SyntaxKind.DeleteKeyword => isArray ? "da" : "dl",
            SyntaxKind.TildeToken => "co",
            SyntaxKind.PlusToken => isUnary ? "ps" : "pl",
            SyntaxKind.MinusToken => isUnary ? "ng" : "mi",
            SyntaxKind.StarToken => isUnary ? "de" : "ml",
            SyntaxKind.AmpersandToken => isUnary ? "ad" : "an",
            SyntaxKind.SlashToken => "dv",
            SyntaxKind.PercentToken => "rm",
            SyntaxKind.PipeToken => "or",
            SyntaxKind.HatToken => "eo",
            SyntaxKind.EqualsToken => "aS",
            SyntaxKind.PlusEqualsToken => "pL",
            SyntaxKind.MinusEqualsToken => "mI",
            SyntaxKind.StarEqualsToken => "mL",
            SyntaxKind.SlashEqualsToken => "dV",
            SyntaxKind.PercentEqualsToken => "rM",
            SyntaxKind.AmpersandEqualsToken => "aN",
            SyntaxKind.PipeEqualsToken => "oR",
            SyntaxKind.HatEqualsToken => "eO",
            SyntaxKind.LessThanLessThanToken => "ls",
            SyntaxKind.GreaterThanGreaterThanToken => "rs",
            SyntaxKind.LessThanLessThanEqualsToken => "lS",
            SyntaxKind.GreaterThanGreaterThanEqualsToken => "rS",
            SyntaxKind.EqualsEqualsToken => "eq",
            SyntaxKind.BangEqualsToken => "ne",
            SyntaxKind.LessThanToken => "lt",
            SyntaxKind.GreaterThanToken => "gt",
            SyntaxKind.LessThanEqualsToken => "le",
            SyntaxKind.LessThanEqualsGreaterThanToken => "ss",
            SyntaxKind.GreaterThanEqualsToken => "ge",
            SyntaxKind.BangToken => "nt",
            SyntaxKind.AmpersandAmpersandToken => "aa",
            SyntaxKind.PipePipeToken => "oo",
            SyntaxKind.PlusPlusToken => "pp",
            SyntaxKind.MinusMinusToken => "mm",
            SyntaxKind.CommaToken => "cm",
            SyntaxKind.ArrowStarToken => "pm",
            SyntaxKind.ArrowToken => "pt",
            SyntaxKind.OpenParenToken => "cl",
            SyntaxKind.OpenBracketToken => "ix",
            _ => throw new ArgumentException($"'{function}' has no mangled name.", nameof(function)),
        };
    }

    private static string GetBuiltinCode(BuiltinTypeKind kind) => kind switch
    {
        BuiltinTypeKind.Void => "v",
        BuiltinTypeKind.NullPointer => "Dn",
        BuiltinTypeKind.Bool => "b",
        BuiltinTypeKind.Char => "c",
        BuiltinTypeKind.SignedChar => "a",
        BuiltinTypeKind.UnsignedChar => "h",
        BuiltinTypeKind.Char8 => "Du",
        BuiltinTypeKind.Char16 => "Ds",
        BuiltinTypeKind.Char32 => "Di",
        BuiltinTypeKind.WideChar => "w",
        BuiltinTypeKind.Short => "s",
        BuiltinTypeKind.UnsignedShort => "t",
        BuiltinTypeKind.Int => "i",
        BuiltinTypeKind.UnsignedInt => "j",
        BuiltinTypeKind.Long => "l",
        BuiltinTypeKind.UnsignedLong => "m",
        BuiltinTypeKind.LongLong => "x",
        BuiltinTypeKind.UnsignedLongLong => "y",
        BuiltinTypeKind.Int128 => "n",
        BuiltinTypeKind.UnsignedInt128 => "o",
        BuiltinTypeKind.Float => "f",
        BuiltinTypeKind.Double => "d",
        BuiltinTypeKind.LongDouble => "e",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}
