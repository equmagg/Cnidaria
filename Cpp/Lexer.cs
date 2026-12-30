using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.C;

namespace Cnidaria.Cpp;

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
public readonly struct SyntaxToken
{
    public readonly SyntaxKind Kind;
    /// <summary>Gets the contextual keyword an identifier spells, <see cref="SyntaxKind.None"/> for any other token</summary>
    public readonly SyntaxKind ContextualKind;
    /// <summary>Gets the source range, which for a token of a macro body is the invocation</summary>
    public readonly TextSpan Span;
    public readonly string Text;
    /// <summary>Gets the decoded literal: ulong for integers, int for characters, digits without suffix and separators for floating literals and UTF-16 text for strings</summary>
    public readonly object? Value;
    public readonly int SuffixLength;
    public readonly bool IsUserDefinedLiteral;
    public readonly bool IsAtStartOfLine;
    public readonly ImmutableArray<SyntaxTrivia> LeadingTrivia;
    public readonly ImmutableArray<SyntaxTrivia> TrailingTrivia;
    /// <summary>Gets a number unique among the tokens of one translation unit, since positions restart in every included file</summary>
    public readonly int Ordinal;

    public int Position => Span.Start;

    public ReadOnlySpan<char> Suffix => Text.AsSpan(Text.Length - SuffixLength);

    public SyntaxToken(
        SyntaxKind kind,
        TextSpan span,
        string text,
        object? value,
        ImmutableArray<SyntaxTrivia> leadingTrivia,
        ImmutableArray<SyntaxTrivia> trailingTrivia,
        int ordinal = 0,
        SyntaxKind contextualKind = SyntaxKind.None,
        int suffixLength = 0,
        bool isUserDefinedLiteral = false,
        bool isAtStartOfLine = false)
    {
        Kind = kind;
        ContextualKind = contextualKind;
        Span = span;
        Text = text;
        Value = value;
        SuffixLength = suffixLength;
        IsUserDefinedLiteral = isUserDefinedLiteral;
        IsAtStartOfLine = isAtStartOfLine;
        LeadingTrivia = leadingTrivia;
        TrailingTrivia = trailingTrivia;
        Ordinal = ordinal;
    }

    public override string ToString() => $"{Kind} {Span}";
}

public static class SyntaxFacts
{
    private static readonly FrozenDictionary<string, SyntaxKind> s_punctuatorKinds = new Dictionary<string, SyntaxKind>
    {
        ["("] = SyntaxKind.OpenParenToken,
        [")"] = SyntaxKind.CloseParenToken,
        ["{"] = SyntaxKind.OpenBraceToken,
        ["<%"] = SyntaxKind.OpenBraceToken,
        ["}"] = SyntaxKind.CloseBraceToken,
        ["%>"] = SyntaxKind.CloseBraceToken,
        ["["] = SyntaxKind.OpenBracketToken,
        ["<:"] = SyntaxKind.OpenBracketToken,
        ["]"] = SyntaxKind.CloseBracketToken,
        [":>"] = SyntaxKind.CloseBracketToken,

        [";"] = SyntaxKind.SemicolonToken,
        [":"] = SyntaxKind.ColonToken,
        ["::"] = SyntaxKind.ColonColonToken,
        [","] = SyntaxKind.CommaToken,
        ["."] = SyntaxKind.DotToken,
        [".*"] = SyntaxKind.DotStarToken,
        ["->"] = SyntaxKind.ArrowToken,
        ["->*"] = SyntaxKind.ArrowStarToken,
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
        ["<=>"] = SyntaxKind.LessThanEqualsGreaterThanToken,
        ["<<"] = SyntaxKind.LessThanLessThanToken,
        ["<<="] = SyntaxKind.LessThanLessThanEqualsToken,
        [">"] = SyntaxKind.GreaterThanToken,
        [">="] = SyntaxKind.GreaterThanEqualsToken,
        [">>"] = SyntaxKind.GreaterThanGreaterThanToken,
        [">>="] = SyntaxKind.GreaterThanGreaterThanEqualsToken,

        ["#"] = SyntaxKind.HashToken,
        ["%:"] = SyntaxKind.HashToken,
        ["##"] = SyntaxKind.HashHashToken,
        ["%:%:"] = SyntaxKind.HashHashToken,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // Spelled like identifiers, yet already operators during preprocessing
    private static readonly FrozenDictionary<string, SyntaxKind> s_alternativeTokenKinds = new Dictionary<string, SyntaxKind>
    {
        ["and"] = SyntaxKind.AmpersandAmpersandToken,
        ["and_eq"] = SyntaxKind.AmpersandEqualsToken,
        ["bitand"] = SyntaxKind.AmpersandToken,
        ["bitor"] = SyntaxKind.PipeToken,
        ["compl"] = SyntaxKind.TildeToken,
        ["not"] = SyntaxKind.BangToken,
        ["not_eq"] = SyntaxKind.BangEqualsToken,
        ["or"] = SyntaxKind.PipePipeToken,
        ["or_eq"] = SyntaxKind.PipeEqualsToken,
        ["xor"] = SyntaxKind.HatToken,
        ["xor_eq"] = SyntaxKind.HatEqualsToken,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, SyntaxKind> s_keywordKinds = new Dictionary<string, SyntaxKind>
    {
        ["alignas"] = SyntaxKind.AlignasKeyword,
        ["alignof"] = SyntaxKind.AlignofKeyword,
        ["asm"] = SyntaxKind.AsmKeyword,
        ["auto"] = SyntaxKind.AutoKeyword,
        ["bool"] = SyntaxKind.BoolKeyword,
        ["break"] = SyntaxKind.BreakKeyword,
        ["case"] = SyntaxKind.CaseKeyword,
        ["catch"] = SyntaxKind.CatchKeyword,
        ["char"] = SyntaxKind.CharKeyword,
        ["char8_t"] = SyntaxKind.Char8Keyword,
        ["char16_t"] = SyntaxKind.Char16Keyword,
        ["char32_t"] = SyntaxKind.Char32Keyword,
        ["class"] = SyntaxKind.ClassKeyword,
        ["concept"] = SyntaxKind.ConceptKeyword,
        ["const"] = SyntaxKind.ConstKeyword,
        ["consteval"] = SyntaxKind.ConstevalKeyword,
        ["constexpr"] = SyntaxKind.ConstexprKeyword,
        ["constinit"] = SyntaxKind.ConstinitKeyword,
        ["const_cast"] = SyntaxKind.ConstCastKeyword,
        ["continue"] = SyntaxKind.ContinueKeyword,
        ["co_await"] = SyntaxKind.CoAwaitKeyword,
        ["co_return"] = SyntaxKind.CoReturnKeyword,
        ["co_yield"] = SyntaxKind.CoYieldKeyword,
        ["decltype"] = SyntaxKind.DecltypeKeyword,
        ["default"] = SyntaxKind.DefaultKeyword,
        ["delete"] = SyntaxKind.DeleteKeyword,
        ["do"] = SyntaxKind.DoKeyword,
        ["double"] = SyntaxKind.DoubleKeyword,
        ["dynamic_cast"] = SyntaxKind.DynamicCastKeyword,
        ["else"] = SyntaxKind.ElseKeyword,
        ["enum"] = SyntaxKind.EnumKeyword,
        ["explicit"] = SyntaxKind.ExplicitKeyword,
        ["export"] = SyntaxKind.ExportKeyword,
        ["extern"] = SyntaxKind.ExternKeyword,
        ["false"] = SyntaxKind.FalseKeyword,
        ["float"] = SyntaxKind.FloatKeyword,
        ["for"] = SyntaxKind.ForKeyword,
        ["friend"] = SyntaxKind.FriendKeyword,
        ["goto"] = SyntaxKind.GotoKeyword,
        ["if"] = SyntaxKind.IfKeyword,
        ["inline"] = SyntaxKind.InlineKeyword,
        ["int"] = SyntaxKind.IntKeyword,
        ["long"] = SyntaxKind.LongKeyword,
        ["mutable"] = SyntaxKind.MutableKeyword,
        ["namespace"] = SyntaxKind.NamespaceKeyword,
        ["new"] = SyntaxKind.NewKeyword,
        ["noexcept"] = SyntaxKind.NoexceptKeyword,
        ["nullptr"] = SyntaxKind.NullptrKeyword,
        ["operator"] = SyntaxKind.OperatorKeyword,
        ["private"] = SyntaxKind.PrivateKeyword,
        ["protected"] = SyntaxKind.ProtectedKeyword,
        ["public"] = SyntaxKind.PublicKeyword,
        ["register"] = SyntaxKind.RegisterKeyword,
        ["reinterpret_cast"] = SyntaxKind.ReinterpretCastKeyword,
        ["requires"] = SyntaxKind.RequiresKeyword,
        ["return"] = SyntaxKind.ReturnKeyword,
        ["short"] = SyntaxKind.ShortKeyword,
        ["signed"] = SyntaxKind.SignedKeyword,
        ["sizeof"] = SyntaxKind.SizeofKeyword,
        ["static"] = SyntaxKind.StaticKeyword,
        ["static_assert"] = SyntaxKind.StaticAssertKeyword,
        ["static_cast"] = SyntaxKind.StaticCastKeyword,
        ["struct"] = SyntaxKind.StructKeyword,
        ["switch"] = SyntaxKind.SwitchKeyword,
        ["template"] = SyntaxKind.TemplateKeyword,
        ["this"] = SyntaxKind.ThisKeyword,
        ["thread_local"] = SyntaxKind.ThreadLocalKeyword,
        ["throw"] = SyntaxKind.ThrowKeyword,
        ["true"] = SyntaxKind.TrueKeyword,
        ["try"] = SyntaxKind.TryKeyword,
        ["typedef"] = SyntaxKind.TypedefKeyword,
        ["typeid"] = SyntaxKind.TypeidKeyword,
        ["typename"] = SyntaxKind.TypenameKeyword,
        ["union"] = SyntaxKind.UnionKeyword,
        ["unsigned"] = SyntaxKind.UnsignedKeyword,
        ["using"] = SyntaxKind.UsingKeyword,
        ["virtual"] = SyntaxKind.VirtualKeyword,
        ["void"] = SyntaxKind.VoidKeyword,
        ["volatile"] = SyntaxKind.VolatileKeyword,
        ["wchar_t"] = SyntaxKind.WcharKeyword,
        ["while"] = SyntaxKind.WhileKeyword,

        ["_Complex"] = SyntaxKind.ComplexKeyword,
        ["__alignof"] = SyntaxKind.AlignofKeyword,
        ["__alignof__"] = SyntaxKind.AlignofKeyword,
        ["__asm"] = SyntaxKind.AsmKeyword,
        ["__asm__"] = SyntaxKind.AsmKeyword,
        ["__attribute"] = SyntaxKind.AttributeKeyword,
        ["__attribute__"] = SyntaxKind.AttributeKeyword,
        ["__builtin_offsetof"] = SyntaxKind.BuiltinOffsetofKeyword,
        ["__complex"] = SyntaxKind.ComplexKeyword,
        ["__complex__"] = SyntaxKind.ComplexKeyword,
        ["__const"] = SyntaxKind.ConstKeyword,
        ["__const__"] = SyntaxKind.ConstKeyword,
        ["__declspec"] = SyntaxKind.DeclspecKeyword,
        ["__decltype"] = SyntaxKind.DecltypeKeyword,
        ["__extension__"] = SyntaxKind.ExtensionKeyword,
        ["__imag"] = SyntaxKind.ImagKeyword,
        ["__imag__"] = SyntaxKind.ImagKeyword,
        ["__inline"] = SyntaxKind.InlineKeyword,
        ["__inline__"] = SyntaxKind.InlineKeyword,
        ["__int128"] = SyntaxKind.Int128Keyword,
        ["__null"] = SyntaxKind.NullKeyword,
        ["__real"] = SyntaxKind.RealKeyword,
        ["__real__"] = SyntaxKind.RealKeyword,
        ["__restrict"] = SyntaxKind.RestrictKeyword,
        ["__restrict__"] = SyntaxKind.RestrictKeyword,
        ["restrict"] = SyntaxKind.RestrictKeyword,
        ["__signed"] = SyntaxKind.SignedKeyword,
        ["__signed__"] = SyntaxKind.SignedKeyword,
        ["__thread"] = SyntaxKind.ThreadLocalKeyword,
        ["__typeof"] = SyntaxKind.TypeofKeyword,
        ["__typeof__"] = SyntaxKind.TypeofKeyword,
        ["__volatile"] = SyntaxKind.VolatileKeyword,
        ["__volatile__"] = SyntaxKind.VolatileKeyword,

        ["final"] = SyntaxKind.FinalKeyword,
        ["import"] = SyntaxKind.ImportKeyword,
        ["module"] = SyntaxKind.ModuleKeyword,
        ["override"] = SyntaxKind.OverrideKeyword,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    internal static readonly string[] BuiltinTypeNames =
    [
        "_Decimal32", "_Decimal64", "_Decimal128",
        "_Float16", "_Float32", "_Float64", "_Float128", "_Float32x", "_Float64x",
        "__bf16", "__float80", "__float128", "__int128_t", "__uint128_t",
        "__builtin_va_list",
    ];

    internal static readonly string[] BuiltinTemplateNames = ["__make_integer_seq", "__type_pack_element"];

    private static readonly FrozenSet<string> s_typeTransformationNames = FrozenSet.ToFrozenSet(
        [
            "__add_lvalue_reference", "__add_pointer", "__add_rvalue_reference",
            "__bases", "__decay", "__direct_bases",
            "__remove_all_extents", "__remove_cv", "__remove_cvref", "__remove_extent", "__remove_pointer", "__remove_reference",
            "__underlying_type",
        ],
        StringComparer.Ordinal);

    // The values __has_cpp_attribute gives in C++23
    private static readonly FrozenDictionary<string, int> s_standardAttributes = new Dictionary<string, int>
    {
        ["assume"] = 202207,
        ["carries_dependency"] = 200809,
        ["deprecated"] = 201309,
        ["fallthrough"] = 201603,
        ["likely"] = 201803,
        ["maybe_unused"] = 201603,
        ["no_unique_address"] = 201803,
        ["nodiscard"] = 201907,
        ["noreturn"] = 200809,
        ["unlikely"] = 201803,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    internal static readonly PreprocessorDialect Dialect = new(
        isCpp: true,
        s_punctuatorKinds.Select(static pair => KeyValuePair.Create(pair.Key, (ushort)pair.Value)),
        s_alternativeTokenKinds.Select(static pair => KeyValuePair.Create(pair.Key, (ushort)pair.Value)),
        s_standardAttributes);

    private static readonly FrozenDictionary<SyntaxKind, string> s_punctuatorTexts = s_punctuatorKinds
        .GroupBy(static pair => pair.Value, static pair => pair.Key)
        .ToFrozenDictionary(static group => group.Key, static group => group.MinBy(static text => (text.Length, text[0] is '<' or '%' or ':'))!);

    /// <summary>Gets the usual spelling of a punctuator, or an empty string for any other token</summary>
    public static string GetPunctuatorText(SyntaxKind kind) => s_punctuatorTexts.GetValueOrDefault(kind, string.Empty);

    /// <summary>Gets the reserved or contextual keyword a name spells, or <see cref="SyntaxKind.IdentifierToken"/></summary>
    public static SyntaxKind GetKeywordKind(string text)
        => s_keywordKinds.GetValueOrDefault(text, SyntaxKind.IdentifierToken);

    public static SyntaxKind GetPunctuatorKind(string text)
        => s_punctuatorKinds.TryGetValue(text, out SyntaxKind kind) || s_alternativeTokenKinds.TryGetValue(text, out kind) ? kind : SyntaxKind.None;

    /// <summary>Tests for a built-in that turns the type in parentheses after it into another</summary>
    internal static bool IsTypeTransformation(string name)
        => s_typeTransformationNames.Contains(name);

    public static bool IsContextualKeyword(SyntaxKind kind)
        => kind is SyntaxKind.FinalKeyword or SyntaxKind.ImportKeyword or SyntaxKind.ModuleKeyword or SyntaxKind.OverrideKeyword;

    /// <summary>Tests for the C spelling of '__restrict', which C++ programs are free to use as a name</summary>
    internal static bool IsPlainRestrict(string text) => text == "restrict";
}

///<summary>Turns preprocessed input into C++23 tokens</summary>
public sealed class Lexer
{
    private readonly Preprocessor _preprocessor;
    private int _lastOrdinal;

    public Lexer(string text, PreprocessorOptions? options = null)
    {
        options ??= PreprocessorOptions.CreateDefault();
        _preprocessor = new Preprocessor(text, options, SyntaxFacts.Dialect);

        if (!options.PredefinedMacros.ContainsKey("__cplusplus"))
            DefineObjectMacro("__cplusplus", "202302L");
        if (!options.PredefinedMacros.ContainsKey("__STDC_HOSTED__"))
            DefineObjectMacro("__STDC_HOSTED__", "1");
    }

    public IReadOnlyList<SyntaxDiagnostic> Diagnostics => _preprocessor.Diagnostics;

    public PreprocessorOptions Options => _preprocessor.Options;

    public string? CurrentFilePath => _preprocessor.CurrentFilePath;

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
        switch (token.Kind)
        {
            case PreprocessingTokenKind.EndOfFile:
                return MakeToken(token, SyntaxKind.EndOfFileToken);

            case PreprocessingTokenKind.HeaderName:
                return MakeToken(token, SyntaxKind.HeaderNameToken, token.Text[1..^1]);

            case PreprocessingTokenKind.Identifier:
                PreprocessingName name = token.Name!;
                if (name.KeywordKind < 0)
                    name.KeywordKind = (int)SyntaxFacts.GetKeywordKind(name.Text);

                var kind = (SyntaxKind)name.KeywordKind;
                if ((SyntaxFacts.IsContextualKeyword(kind) || (kind == SyntaxKind.RestrictKeyword && SyntaxFacts.IsPlainRestrict(name.Text))) && (token.Flags & PreprocessingTokenFlags.ModuleKeyword) == 0)
                    return MakeToken(token, SyntaxKind.IdentifierToken, name.Text, contextualKind: kind);
                return MakeToken(token, kind, kind == SyntaxKind.IdentifierToken ? name.Text : null);

            case PreprocessingTokenKind.Number:
                return LexNumber(token);

            case PreprocessingTokenKind.StringLiteral:
                return LexString(token);

            case PreprocessingTokenKind.CharacterLiteral:
                return LexCharacter(token);

            case PreprocessingTokenKind.Punctuator:
                return MakeToken(token, (SyntaxKind)token.PunctuatorKind);

            default:
                Error(token, Preprocessor.DescribeInvalidToken(token.Text));
                return MakeToken(token, SyntaxKind.BadToken);
        }
    }

    private SyntaxToken LexString(in PreprocessingToken token)
    {
        var literal = new QuotedLiteral(token.Text);
        SyntaxKind kind = literal.Encoding switch
        {
            LiteralEncoding.Wide => SyntaxKind.WideStringLiteralToken,
            LiteralEncoding.Utf8 => SyntaxKind.Utf8StringLiteralToken,
            LiteralEncoding.Utf16 => SyntaxKind.Utf16StringLiteralToken,
            LiteralEncoding.Utf32 => SyntaxKind.Utf32StringLiteralToken,
            _ => SyntaxKind.StringLiteralToken,
        };

        int suffixLength = token.Text.Length - literal.SuffixStart;
        string value = _preprocessor.DecodeQuotedLiteral(token.Text, literal, token.Span);
        return MakeToken(token, kind, value, suffixLength, isUserDefinedLiteral: suffixLength != 0);
    }

    private SyntaxToken LexCharacter(in PreprocessingToken token)
    {
        var literal = new QuotedLiteral(token.Text);
        int value = _preprocessor.DecodeCharacterLiteral(token.Text, literal, token.Span, out bool isMulticharacter);
        SyntaxKind kind = literal.Encoding switch
        {
            LiteralEncoding.Wide => SyntaxKind.WideCharacterLiteralToken,
            LiteralEncoding.Utf8 => SyntaxKind.Utf8CharacterLiteralToken,
            LiteralEncoding.Utf16 => SyntaxKind.Utf16CharacterLiteralToken,
            LiteralEncoding.Utf32 => SyntaxKind.Utf32CharacterLiteralToken,
            _ => isMulticharacter ? SyntaxKind.MulticharacterLiteralToken : SyntaxKind.CharacterLiteralToken,
        };

        int suffixLength = token.Text.Length - literal.SuffixStart;
        return MakeToken(token, kind, value, suffixLength, isUserDefinedLiteral: suffixLength != 0);
    }

    private SyntaxToken LexNumber(in PreprocessingToken token)
    {
        string text = token.Text;
        bool isHexadecimal = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        bool isBinary = text.StartsWith("0b", StringComparison.OrdinalIgnoreCase);
        bool isFloating = false;
        bool hasExponent = false;

        int index = SkipDigits(text, isHexadecimal || isBinary ? 2 : 0, isHexadecimal);
        int digitCount = index - (isHexadecimal || isBinary ? 2 : 0);
        if (!isBinary && index < text.Length && text[index] == '.')
        {
            int fractionStart = index + 1;
            index = SkipDigits(text, fractionStart, isHexadecimal);
            digitCount += index - fractionStart;
            isFloating = true;
        }

        if (digitCount == 0)
        {
            Error(token, $"Expected {(isBinary ? "binary" : "hexadecimal")} digits in a numeric literal.");
            return MakeToken(token, SyntaxKind.BadToken);
        }

        if (!isBinary && index < text.Length && (text[index] | 0x20) == (isHexadecimal ? 'p' : 'e'))
        {
            int exponentStart = index + 1;
            if (exponentStart < text.Length && text[exponentStart] is '+' or '-')
                exponentStart++;

            int exponentEnd = SkipDigits(text, exponentStart, isHexadecimal: false);
            if (exponentEnd != exponentStart)
            {
                index = exponentEnd;
                isFloating = hasExponent = true;
            }
            else if (exponentStart == text.Length || exponentStart != index + 1)
            {
                Error(token, "Expected digits in the exponent of a floating literal.");
                return MakeToken(token, SyntaxKind.BadToken);
            }
        }

        if (isHexadecimal && isFloating && !hasExponent)
        {
            Error(token, "Hexadecimal floating literal requires an exponent.");
            return MakeToken(token, SyntaxKind.BadToken);
        }

        ReadOnlySpan<char> suffix = text.AsSpan(index);
        bool isUserDefined = !(isFloating ? IsFloatingSuffix(suffix) : Preprocessor.IsIntegerSuffix(suffix));
        if (isUserDefined && !IsIdentifier(suffix))
        {
            Error(token, $"Invalid suffix '{suffix}' on a numeric literal.");
            return MakeToken(token, SyntaxKind.BadToken);
        }

        if (isFloating)
            return MakeToken(token, SyntaxKind.FloatingLiteralToken, text[..index].Replace("'", string.Empty), suffix.Length, isUserDefined);

        Preprocessor.TryParseInteger(text, out ulong value, out int digitsEnd, out bool overflows);
        if (digitsEnd != index)
        {
            Error(token, $"Invalid digit '{text[digitsEnd]}' in {(isBinary ? "a binary" : "an octal")} literal.");
            return MakeToken(token, SyntaxKind.BadToken);
        }

        // A raw literal operator takes any number of digits, so only the binder can reject a user-defined one
        if (overflows && !isUserDefined)
            Error(token, "Integer literal is too large for any integer type.");
        return MakeToken(token, SyntaxKind.IntegerLiteralToken, overflows ? null : value, suffix.Length, isUserDefined);
    }

    private static int SkipDigits(string text, int index, bool isHexadecimal)
    {
        int start = index;
        while (IsDigitAt(index) || (index != start && index < text.Length && text[index] == '\'' && IsDigitAt(index + 1)))
            index++;
        return index;

        bool IsDigitAt(int position)
            => position < text.Length && (isHexadecimal ? char.IsAsciiHexDigit(text[position]) : char.IsAsciiDigit(text[position]));
    }

    private static bool IsFloatingSuffix(ReadOnlySpan<char> suffix)
        => suffix is "" or "f" or "F" or "l" or "L" or "f16" or "F16" or "f32" or "F32" or "f64" or "F64" or "f128" or "F128" or "bf16" or "BF16";

    private static bool IsIdentifier(ReadOnlySpan<char> text)
    {
        foreach (char ch in text)
        {
            if (ch is '.' or '\'' or '+' or '-' or '\\')
                return false;
        }

        return !text.IsEmpty && !char.IsAsciiDigit(text[0]);
    }

    private SyntaxToken MakeToken(
        in PreprocessingToken token,
        SyntaxKind kind,
        object? value = null,
        int suffixLength = 0,
        bool isUserDefinedLiteral = false,
        SyntaxKind contextualKind = SyntaxKind.None)
        => new(
            kind,
            token.Span,
            token.Text,
            value,
            ConvertTrivia(token.LeadingTrivia),
            ConvertTrivia(token.TrailingTrivia),
            NextOrdinal(kind),
            contextualKind,
            suffixLength,
            isUserDefinedLiteral,
            (token.Flags & PreprocessingTokenFlags.StartOfLine) != 0);

    // The parser splits '>>' where it closes two template argument lists, and each half needs a number
    private int NextOrdinal(SyntaxKind kind)
    {
        int ordinal = ++_lastOrdinal;
        if (kind == SyntaxKind.GreaterThanGreaterThanToken)
            _lastOrdinal++;
        return ordinal;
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

    private void Error(in PreprocessingToken token, string message)
        => _preprocessor.Error(token.Span, message);
}
