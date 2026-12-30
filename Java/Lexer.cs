using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Cnidaria.Java;

// Diagnostics and lexical primitives

public enum TriviaKind
{
    WhitespaceTrivia,
    EndOfLineTrivia,
    SingleLineCommentTrivia,
    MultiLineCommentTrivia,
    SingleLineDocCommentTrivia,
    MultiLineDocCommentTrivia
}

///<summary>Stores a lexer or parser diagnostic at a source position</summary>
public readonly struct SyntaxDiagnostic : IDiagnostic
{
    public readonly int Index;
    public string Message { get; }
    public DiagnosticSeverity Severity => DiagnosticSeverity.Error;
    public TextSpan Position => new TextSpan(Index, 1);

    public SyntaxDiagnostic(int position, string message)
    {
        Index = position;
        Message = message;
    }

    public override string ToString() => $"{Index}: {Message}";
    public string ToString(string source) => $"{TextSpan.GetLineAndColumn(source, Index).line}: {Message}";
    public string GetMessage() => $"Parser error: {ToString()}";
    public string GetMessage(string source) => $"Parser error: {ToString(source)}";
}

///<summary>References trivia by kind and source span</summary>
public readonly struct SyntaxTrivia
{
    public readonly TriviaKind Kind;
    public readonly TextSpan Span;

    public SyntaxTrivia(TriviaKind kind, TextSpan span)
    {
        Kind = kind;
        Span = span;
    }

    public string GetText(string source) => source.Substring(Span.Start, Span.Length);
    public override string ToString() => $"{Kind} {Span}";
}

///<summary>Stores token identity, decoded value and trivia</summary>
public readonly struct SyntaxToken
{
    public readonly SyntaxKind Kind;
    public readonly SyntaxKind ContextualKind;
    public readonly TextSpan Span;
    public readonly string? ValueText; // Decoded token text
    public readonly object? Value; // Decoded literal value
    public readonly SyntaxTrivia[] LeadingTrivia;
    public readonly SyntaxTrivia[] TrailingTrivia;

    public SyntaxToken(
        SyntaxKind kind,
        TextSpan span,
        string? valueText,
        object? value,
        SyntaxTrivia[] leadingTrivia,
        SyntaxTrivia[] trailingTrivia)
        : this(kind, kind, span, valueText, value, leadingTrivia, trailingTrivia)
    {
    }

    public SyntaxToken(
        SyntaxKind kind,
        SyntaxKind contextualKind,
        TextSpan span,
        string? valueText,
        object? value,
        SyntaxTrivia[] leadingTrivia,
        SyntaxTrivia[] trailingTrivia)
    {
        Kind = kind;
        ContextualKind = contextualKind;
        Span = span;
        ValueText = valueText;
        Value = value;
        LeadingTrivia = leadingTrivia;
        TrailingTrivia = trailingTrivia;
    }

    public string GetText(string source) => source.Substring(Span.Start, Span.Length);
    public override string ToString() => $"{Kind} {Span}";
}

///<summary>Controls trivia retention</summary>
public sealed class LexerOptions
{
    public bool IncludeTrivia { get; set; } = true;
}

// Keyword and operator tables

internal static class SyntaxFacts
{
    public static readonly Dictionary<string, SyntaxKind> ReservedKeywords = new(StringComparer.Ordinal)
    {
        ["abstract"] = SyntaxKind.AbstractKeyword,
        ["assert"] = SyntaxKind.AssertKeyword,
        ["boolean"] = SyntaxKind.BooleanKeyword,
        ["break"] = SyntaxKind.BreakKeyword,
        ["byte"] = SyntaxKind.ByteKeyword,
        ["case"] = SyntaxKind.CaseKeyword,
        ["catch"] = SyntaxKind.CatchKeyword,
        ["char"] = SyntaxKind.CharKeyword,
        ["class"] = SyntaxKind.ClassKeyword,
        ["const"] = SyntaxKind.ConstKeyword,
        ["continue"] = SyntaxKind.ContinueKeyword,
        ["default"] = SyntaxKind.DefaultKeyword,
        ["do"] = SyntaxKind.DoKeyword,
        ["double"] = SyntaxKind.DoubleKeyword,
        ["else"] = SyntaxKind.ElseKeyword,
        ["enum"] = SyntaxKind.EnumKeyword,
        ["extends"] = SyntaxKind.ExtendsKeyword,
        ["false"] = SyntaxKind.FalseKeyword,
        ["final"] = SyntaxKind.FinalKeyword,
        ["finally"] = SyntaxKind.FinallyKeyword,
        ["float"] = SyntaxKind.FloatKeyword,
        ["for"] = SyntaxKind.ForKeyword,
        ["goto"] = SyntaxKind.GotoKeyword,
        ["if"] = SyntaxKind.IfKeyword,
        ["implements"] = SyntaxKind.ImplementsKeyword,
        ["import"] = SyntaxKind.ImportKeyword,
        ["instanceof"] = SyntaxKind.InstanceOfKeyword,
        ["int"] = SyntaxKind.IntKeyword,
        ["interface"] = SyntaxKind.InterfaceKeyword,
        ["long"] = SyntaxKind.LongKeyword,
        ["native"] = SyntaxKind.NativeKeyword,
        ["new"] = SyntaxKind.NewKeyword,
        ["null"] = SyntaxKind.NullKeyword,
        ["package"] = SyntaxKind.PackageKeyword,
        ["private"] = SyntaxKind.PrivateKeyword,
        ["protected"] = SyntaxKind.ProtectedKeyword,
        ["public"] = SyntaxKind.PublicKeyword,
        ["return"] = SyntaxKind.ReturnKeyword,
        ["short"] = SyntaxKind.ShortKeyword,
        ["static"] = SyntaxKind.StaticKeyword,
        ["strictfp"] = SyntaxKind.StrictFpKeyword,
        ["super"] = SyntaxKind.SuperKeyword,
        ["switch"] = SyntaxKind.SwitchKeyword,
        ["synchronized"] = SyntaxKind.SynchronizedKeyword,
        ["this"] = SyntaxKind.ThisKeyword,
        ["throw"] = SyntaxKind.ThrowKeyword,
        ["throws"] = SyntaxKind.ThrowsKeyword,
        ["transient"] = SyntaxKind.TransientKeyword,
        ["true"] = SyntaxKind.TrueKeyword,
        ["try"] = SyntaxKind.TryKeyword,
        ["_"] = SyntaxKind.UnderscoreKeyword,
        ["void"] = SyntaxKind.VoidKeyword,
        ["volatile"] = SyntaxKind.VolatileKeyword,
        ["while"] = SyntaxKind.WhileKeyword,
    };

    public static readonly Dictionary<string, SyntaxKind> ContextualKeywords = new(StringComparer.Ordinal)
    {
        ["exports"] = SyntaxKind.ExportsKeyword,
        ["module"] = SyntaxKind.ModuleKeyword,
        ["open"] = SyntaxKind.OpenKeyword,
        ["opens"] = SyntaxKind.OpensKeyword,
        ["permits"] = SyntaxKind.PermitsKeyword,
        ["provides"] = SyntaxKind.ProvidesKeyword,
        ["record"] = SyntaxKind.RecordKeyword,
        ["requires"] = SyntaxKind.RequiresKeyword,
        ["sealed"] = SyntaxKind.SealedKeyword,
        ["to"] = SyntaxKind.ToKeyword,
        ["transitive"] = SyntaxKind.TransitiveKeyword,
        ["unsigned"] = SyntaxKind.UnsignedKeyword,
        ["uses"] = SyntaxKind.UsesKeyword,
        ["value"] = SyntaxKind.ValueKeyword,
        ["var"] = SyntaxKind.VarKeyword,
        ["when"] = SyntaxKind.WhenKeyword,
        ["with"] = SyntaxKind.WithKeyword,
        ["yield"] = SyntaxKind.YieldKeyword,
    };

    // Operators are ordered by longest match
    public static readonly (string Text, SyntaxKind Kind)[] Operators =
    {
        (">>>=", SyntaxKind.GreaterThanGreaterThanGreaterThanEqualsToken),

        (">>>", SyntaxKind.GreaterThanGreaterThanGreaterThanToken),
        ("<<=", SyntaxKind.LessThanLessThanEqualsToken),
        (">>=", SyntaxKind.GreaterThanGreaterThanEqualsToken),
        ("...", SyntaxKind.DotDotDotToken),

        ("->", SyntaxKind.MinusGreaterThanToken),
        ("::", SyntaxKind.ColonColonToken),

        ("++", SyntaxKind.PlusPlusToken),
        ("--", SyntaxKind.MinusMinusToken),

        ("+=", SyntaxKind.PlusEqualsToken),
        ("-=", SyntaxKind.MinusEqualsToken),
        ("*=", SyntaxKind.AsteriskEqualsToken),
        ("/=", SyntaxKind.SlashEqualsToken),
        ("%=", SyntaxKind.PercentEqualsToken),

        ("&=", SyntaxKind.AmpersandEqualsToken),
        ("|=", SyntaxKind.BarEqualsToken),
        ("^=", SyntaxKind.CaretEqualsToken),

        ("==", SyntaxKind.EqualsEqualsToken),
        ("!=", SyntaxKind.ExclamationEqualsToken),
        ("<=", SyntaxKind.LessThanEqualsToken),
        (">=", SyntaxKind.GreaterThanEqualsToken),

        ("&&", SyntaxKind.AmpersandAmpersandToken),
        ("||", SyntaxKind.BarBarToken),

        ("<<", SyntaxKind.LessThanLessThanToken),
        (">>", SyntaxKind.GreaterThanGreaterThanToken),

        ("(", SyntaxKind.OpenParenToken),
        (")", SyntaxKind.CloseParenToken),
        ("[", SyntaxKind.OpenBracketToken),
        ("]", SyntaxKind.CloseBracketToken),
        ("{", SyntaxKind.OpenBraceToken),
        ("}", SyntaxKind.CloseBraceToken),

        (".", SyntaxKind.DotToken),
        (",", SyntaxKind.CommaToken),
        (";", SyntaxKind.SemicolonToken),
        (":", SyntaxKind.ColonToken),
        ("@", SyntaxKind.AtToken),

        ("+", SyntaxKind.PlusToken),
        ("-", SyntaxKind.MinusToken),
        ("*", SyntaxKind.AsteriskToken),
        ("/", SyntaxKind.SlashToken),
        ("%", SyntaxKind.PercentToken),

        ("&", SyntaxKind.AmpersandToken),
        ("|", SyntaxKind.BarToken),
        ("^", SyntaxKind.CaretToken),
        ("~", SyntaxKind.TildeToken),
        ("!", SyntaxKind.ExclamationToken),

        ("=", SyntaxKind.EqualsToken),
        ("<", SyntaxKind.LessThanToken),
        (">", SyntaxKind.GreaterThanToken),
        ("?", SyntaxKind.QuestionToken),
    };

    public static bool TryGetReservedKeyword(string identifierValueText, out SyntaxKind kind)
        => ReservedKeywords.TryGetValue(identifierValueText, out kind);

    public static bool TryGetContextualKeyword(string identifierValueText, out SyntaxKind kind)
        => ContextualKeywords.TryGetValue(identifierValueText, out kind);

    public static bool IsReservedKeyword(SyntaxKind kind)
        => kind is >= SyntaxKind.AbstractKeyword and <= SyntaxKind.WhileKeyword;

    public static bool IsContextualKeyword(SyntaxKind kind)
        => kind is >= SyntaxKind.ExportsKeyword and <= SyntaxKind.YieldKeyword;

    public static bool IsKeyword(SyntaxKind kind)
        => IsReservedKeyword(kind) || IsContextualKeyword(kind);

    public static bool IsPrimitiveTypeKeyword(SyntaxKind kind)
        => kind is SyntaxKind.BooleanKeyword or SyntaxKind.CharKeyword or SyntaxKind.FloatKeyword or SyntaxKind.DoubleKeyword ||
           IsIntegerTypeKeyword(kind);

    public static bool IsIntegerTypeKeyword(SyntaxKind kind)
        => kind is SyntaxKind.ByteKeyword or SyntaxKind.ShortKeyword or SyntaxKind.IntKeyword or SyntaxKind.LongKeyword;

    public static int GetBinaryOperatorPrecedence(SyntaxKind kind) => kind switch
    {
        SyntaxKind.AsteriskToken or SyntaxKind.SlashToken or SyntaxKind.PercentToken => 10,
        SyntaxKind.PlusToken or SyntaxKind.MinusToken => 9,
        SyntaxKind.LessThanLessThanToken or
        SyntaxKind.GreaterThanGreaterThanToken or
        SyntaxKind.GreaterThanGreaterThanGreaterThanToken => 8,
        SyntaxKind.LessThanToken or
        SyntaxKind.LessThanEqualsToken or
        SyntaxKind.GreaterThanToken or
        SyntaxKind.GreaterThanEqualsToken or
        SyntaxKind.InstanceOfKeyword => 7,
        SyntaxKind.EqualsEqualsToken or SyntaxKind.ExclamationEqualsToken => 6,
        SyntaxKind.AmpersandToken => 5,
        SyntaxKind.CaretToken => 4,
        SyntaxKind.BarToken => 3,
        SyntaxKind.AmpersandAmpersandToken => 2,
        SyntaxKind.BarBarToken => 1,
        _ => 0
    };
}

///<summary>Produces syntax tokens from the source</summary>
public sealed class Lexer
{
    private readonly string _text; // Source with Unicode escapes translated
    private readonly int[]? _sourcePositions; // Null when _text is the source itself
    private readonly LexerOptions _options;
    private readonly List<SyntaxTrivia> _trivia = new();
    private int _pos;

    public List<SyntaxDiagnostic> Diagnostics { get; } = new List<SyntaxDiagnostic>();

    public Lexer(string text, LexerOptions? options = null)
    {
        _text = TranslateUnicodeEscapes(text ?? string.Empty, out _sourcePositions);
        _options = options ?? new LexerOptions();
    }

    public IEnumerable<SyntaxToken> LexAll()
    {
        while (true)
        {
            SyntaxToken token = NextToken();
            yield return token;
            if (token.Kind == SyntaxKind.EndOfFileToken)
                yield break;
        }
    }

    ///<summary>Returns the next token</summary>
    public SyntaxToken NextToken()
    {
        SyntaxTrivia[] leading = ReadTrivia(isLeading: true);
        SyntaxToken token = ReadTokenCore(leading);
        SyntaxTrivia[] trailing = ReadTrivia(isLeading: false);

        return new SyntaxToken(
            token.Kind,
            token.ContextualKind,
            token.Span,
            token.ValueText,
            token.Value,
            token.LeadingTrivia,
            trailing);
    }

    private string TranslateUnicodeEscapes(string source, out int[]? sourcePositions)
    {
        sourcePositions = null;
        if (!source.Contains("\\u", StringComparison.Ordinal))
            return source;

        var translated = new StringBuilder(source.Length);
        var positions = new List<int>(source.Length + 1);

        // A backslash after an odd run of backslashes is escaped itself, the run includes translated ones
        int backslashes = 0;
        bool isAfterEscape = false;

        int i = 0;
        while (i < source.Length)
        {
            int start = i;
            char c = source[i++];
            bool isEscape = c == '\\' && i < source.Length && source[i] == 'u' && (isAfterEscape || backslashes % 2 == 0);
            if (isEscape)
            {
                while (i < source.Length && source[i] == 'u')
                    i++;

                int digitsStart = i;
                while (i < source.Length && i < digitsStart + 4 && char.IsAsciiHexDigit(source[i]))
                    i++;

                if (i < digitsStart + 4)
                {
                    Diagnostics.Add(new SyntaxDiagnostic(start, "Invalid Unicode escape, expected four hexadecimal digits."));
                    continue;
                }

                c = (char)ushort.Parse(source.AsSpan(digitsStart, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            }

            translated.Append(c);
            positions.Add(start);
            backslashes = c == '\\' ? backslashes + 1 : 0;
            isAfterEscape = isEscape;
        }

        positions.Add(source.Length);
        sourcePositions = positions.ToArray();
        return translated.ToString();
    }

    private SyntaxTrivia[] ReadTrivia(bool isLeading)
    {
        _trivia.Clear();

        while (!IsAtEnd())
        {
            int start = _pos;
            char c = Current();

            if (IsNewLineChar(c))
            {
                ConsumeNewLine();
                AddTrivia(TriviaKind.EndOfLineTrivia, start);

                if (!isLeading)
                    break;

                continue;
            }

            if (IsWhitespaceButNotNewLine(c))
            {
                SkipWhitespace();
                AddTrivia(TriviaKind.WhitespaceTrivia, start);
                continue;
            }

            if (c == '/' && Peek(1) == '/')
            {
                TriviaKind kind = Peek(2) == '/' ? TriviaKind.SingleLineDocCommentTrivia : TriviaKind.SingleLineCommentTrivia;
                while (!IsAtEnd() && !IsNewLineChar(Current()))
                    _pos++;
                AddTrivia(kind, start);
                continue;
            }

            if (c == '/' && Peek(1) == '*')
            {
                // An empty /**/ is not a documentation comment
                TriviaKind kind = Peek(2) == '*' && Peek(3) != '/' ? TriviaKind.MultiLineDocCommentTrivia : TriviaKind.MultiLineCommentTrivia;

                int end = _text.IndexOf("*/", start + 2, StringComparison.Ordinal);
                if (end < 0)
                    AddDiagnostic(start, "Unterminated comment.");

                _pos = end < 0 ? _text.Length : end + 2;
                AddTrivia(kind, start);
                continue;
            }

            // A Control-Z that ends the file is ignored
            if (c == '\u001A' && _pos == _text.Length - 1)
            {
                _pos++;
                AddTrivia(TriviaKind.WhitespaceTrivia, start);
                continue;
            }

            break;
        }

        return _trivia.Count == 0 ? [] : _trivia.ToArray();
    }

    private void AddTrivia(TriviaKind kind, int start)
    {
        if (_options.IncludeTrivia)
            _trivia.Add(new SyntaxTrivia(kind, SpanFrom(start)));
    }

    private SyntaxToken ReadTokenCore(SyntaxTrivia[] leadingTrivia)
    {
        int start = _pos;

        if (IsAtEnd())
            return new SyntaxToken(SyntaxKind.EndOfFileToken, SpanFrom(start), null, null, leadingTrivia, []);

        char c = Current();

        if (c == '\'')
            return ReadCharLiteral(start, leadingTrivia);

        if (c == '"')
        {
            return Peek(1) == '"' && Peek(2) == '"'
                ? ReadTextBlockLiteral(start, leadingTrivia)
                : ReadStringLiteral(start, leadingTrivia);
        }

        int codePoint = CodePointAt(_pos, out int length);
        if (IsIdentifierStart(codePoint))
            return ReadIdentifierOrKeyword(start, leadingTrivia);

        if (char.IsAsciiDigit(c) || (c == '.' && char.IsAsciiDigit(Peek(1))))
            return ReadNumberLiteral(start, leadingTrivia);

        foreach ((string text, SyntaxKind kind) in SyntaxFacts.Operators)
        {
            if (Match(text))
            {
                _pos += text.Length;
                return new SyntaxToken(kind, SpanFrom(start), text, null, leadingTrivia, []);
            }
        }

        AddDiagnostic(start, $"Unexpected character U+{codePoint:X4}.");
        _pos += length;
        return new SyntaxToken(SyntaxKind.BadToken, SpanFrom(start), null, null, leadingTrivia, []);
    }

    private SyntaxToken ReadIdentifierOrKeyword(int start, SyntaxTrivia[] leadingTrivia)
    {
        StringBuilder? sb = null;
        int runStart = start;

        while (!IsAtEnd())
        {
            int codePoint = CodePointAt(_pos, out int length);
            if (IsIdentifierIgnorable(codePoint))
            {
                sb ??= new StringBuilder(capacity: 32);
                sb.Append(_text, runStart, _pos - runStart);
                runStart = _pos + length;
            }
            else if (!IsIdentifierPart(codePoint))
            {
                break;
            }

            _pos += length;
        }

        string valueText = sb is null
            ? _text.Substring(start, _pos - start)
            : sb.Append(_text, runStart, _pos - runStart).ToString();

        TextSpan span = SpanFrom(start);

        if (SyntaxFacts.TryGetReservedKeyword(valueText, out SyntaxKind reserved))
        {
            object? value = reserved switch
            {
                SyntaxKind.TrueKeyword => true,
                SyntaxKind.FalseKeyword => false,
                _ => null
            };

            return new SyntaxToken(reserved, span, valueText, value, leadingTrivia, []);
        }

        SyntaxKind contextual = SyntaxKind.IdentifierToken;
        if (SyntaxFacts.TryGetContextualKeyword(valueText, out SyntaxKind keyword))
            contextual = keyword;
        else if (valueText == "non" && IsFollowedBySealed())
            contextual = SyntaxKind.NonSealedKeyword;

        return new SyntaxToken(SyntaxKind.IdentifierToken, contextual, span, valueText, null, leadingTrivia, []);
    }

    // Only the parser can tell the non-sealed modifier from a subtraction, so it is left as three tokens
    private bool IsFollowedBySealed()
    {
        const string Rest = "-sealed";
        if (!Match(Rest))
            return false;

        int end = _pos + Rest.Length;
        if (end == _text.Length)
            return true;

        int codePoint = CodePointAt(end, out _);
        return !IsIdentifierPart(codePoint) && !IsIdentifierIgnorable(codePoint);
    }

    private SyntaxToken ReadNumberLiteral(int start, SyntaxTrivia[] leadingTrivia)
    {
        int radix = 10;
        if (Current() == '0')
        {
            radix = Peek(1) switch
            {
                'x' or 'X' => 16,
                'b' or 'B' => 2,
                _ => 10
            };
        }

        if (radix != 10)
            _pos += 2;

        int digitsStart = _pos;
        int digitCount = ReadDigits(radix);
        bool isReal = false;

        if (radix != 2 && Current() == '.')
        {
            isReal = true;
            _pos++;
            digitCount += ReadDigits(radix);
        }

        string? error = digitCount == 0 ? "Expected digits in numeric literal." : null;
        int significandEnd = _pos;

        if ((radix == 10 && Current() is 'e' or 'E') || (radix == 16 && Current() is 'p' or 'P'))
        {
            isReal = true;
            _pos++;
            if (Current() is '+' or '-')
                _pos++;

            if (ReadDigits(radix: 10) == 0)
                error ??= "Expected digits in the exponent of a numeric literal.";
        }
        else if (radix == 16 && isReal)
        {
            error ??= "Hexadecimal floating-point literal requires a binary exponent.";
        }

        int literalEnd = _pos;
        bool isFloat = false;
        bool isUnsigned = false;
        bool isLong = false;
        if (Current() is 'f' or 'F' or 'd' or 'D' && (isReal || radix == 10))
        {
            isReal = true;
            isFloat = Current() is 'f' or 'F';
            _pos++;
        }
        else if (!isReal)
        {
            isUnsigned = Current() is 'u' or 'U';
            if (isUnsigned)
                _pos++;

            isLong = Current() is 'l' or 'L';
            if (isLong)
                _pos++;
        }

        object? value = null;
        string? valueText = null;
        if (error is null)
        {
            value = isReal
                ? ComputeRealValue(start, significandEnd, literalEnd, isFloat, out error)
                : ComputeIntegerValue(digitsStart, literalEnd, radix, isUnsigned, isLong, out valueText, out error);
        }

        if (error is not null)
            AddDiagnostic(start, error);

        valueText ??= (value as IFormattable)?.ToString(null, CultureInfo.InvariantCulture);
        return new SyntaxToken(SyntaxKind.NumericLiteralToken, SpanFrom(start), valueText, value, leadingTrivia, []);
    }

    // Decimal digits are consumed in binary literals too, ComputeIntegerValue reports them
    private int ReadDigits(int radix)
    {
        int start = _pos;
        int count = 0;

        while (!IsAtEnd())
        {
            char c = Current();
            if (radix == 16 ? char.IsAsciiHexDigit(c) : char.IsAsciiDigit(c))
                count++;
            else if (c != '_')
                break;

            _pos++;
        }

        if (_pos > start)
        {
            if (_text[start] == '_')
                AddDiagnostic(start, "Underscores in a numeric literal must be between digits.");
            else if (_text[_pos - 1] == '_')
                AddDiagnostic(_pos - 1, "Underscores in a numeric literal must be between digits.");
        }

        return count;
    }

    private object? ComputeRealValue(int start, int significandEnd, int end, bool isFloat, out string? error)
    {
        string digits = _text.Substring(start, end - start).Replace("_", string.Empty);
        FloatingLiteral.TryParse(digits, isFloat, out double value);

        error = null;
        if (double.IsInfinity(value))
            error = "Floating-point literal is too large.";
        else if (value == 0 && _text.AsSpan(start, significandEnd - start).ContainsAnyExcept("0._xX"))
            error = "Floating-point literal is too small.";

        if (error is not null)
            return null;

        return isFloat ? (float)value : (object)value;
    }

    private object? ComputeIntegerValue(
        int digitsStart, int end, int radix, bool isUnsigned, bool isLong, out string? valueText, out string? error)
    {
        valueText = null;
        ReadOnlySpan<char> digits = _text.AsSpan(digitsStart, end - digitsStart);
        bool isDecimal = radix == 10 && (digits[0] != '0' || digits.Length == 1);
        if (radix == 10 && !isDecimal)
            radix = 8;

        ulong bits = 0;
        bool overflows = false;
        foreach (char c in digits)
        {
            if (c == '_')
                continue;

            uint digit = char.IsAsciiDigit(c) ? (uint)(c - '0') : (uint)(char.ToLowerInvariant(c) - 'a' + 10);
            if (digit >= radix)
            {
                error = $"Invalid digit '{c}' in {(radix == 8 ? "an octal" : "a binary")} literal.";
                return null;
            }

            overflows |= bits > (ulong.MaxValue - digit) / (uint)radix;
            bits = unchecked(bits * (uint)radix + digit);
        }

        ulong limit = (isLong, isDecimal && !isUnsigned) switch
        {
            (true, true) => 1UL << 63,
            (true, false) => ulong.MaxValue,
            (false, true) => 1UL << 31,
            (false, false) => uint.MaxValue
        };

        if (overflows || bits > limit)
        {
            error = "Integer literal is too large.";
            return null;
        }

        error = null;

        if (isUnsigned)
            return isLong ? bits : (object)(uint)bits;

        // Only valid under a unary minus, a positive text over a negative value lets the parser check that
        if (isDecimal && bits == limit)
            valueText = bits.ToString(CultureInfo.InvariantCulture);

        return isLong ? unchecked((long)bits) : (object)unchecked((int)bits);
    }

    private SyntaxToken ReadCharLiteral(int start, SyntaxTrivia[] leadingTrivia)
    {
        _pos++;
        if (Current() == '\'')
        {
            _pos++;
            AddDiagnostic(start, "Empty character literal.");
            return new SyntaxToken(SyntaxKind.BadToken, SpanFrom(start), null, null, leadingTrivia, []);
        }

        int contentStart = _pos;
        while (!IsAtEnd() && Current() != '\'' && !IsNewLineChar(Current()))
            ReadLiteralCharacter(isTextBlock: false);

        if (Current() != '\'')
        {
            AddDiagnostic(start, "Unterminated character literal.");
            return new SyntaxToken(SyntaxKind.BadToken, SpanFrom(start), null, null, leadingTrivia, []);
        }

        string content = DecodeEscapes(_text.AsSpan(contentStart, _pos - contentStart), isTextBlock: false);
        _pos++;

        if (content.Length != 1)
        {
            AddDiagnostic(start, "Character literal must contain exactly one UTF-16 code unit.");
            return new SyntaxToken(SyntaxKind.BadToken, SpanFrom(start), null, null, leadingTrivia, []);
        }

        return new SyntaxToken(SyntaxKind.CharacterLiteralToken, SpanFrom(start), content, content[0], leadingTrivia, []);
    }

    private SyntaxToken ReadStringLiteral(int start, SyntaxTrivia[] leadingTrivia)
    {
        _pos++;
        while (!IsAtEnd() && Current() != '"' && !IsNewLineChar(Current()))
            ReadLiteralCharacter(isTextBlock: false);

        if (Current() != '"')
        {
            AddDiagnostic(start, "Unterminated string literal.");
            return new SyntaxToken(SyntaxKind.BadToken, SpanFrom(start), null, null, leadingTrivia, []);
        }

        string value = DecodeEscapes(_text.AsSpan(start + 1, _pos - start - 1), isTextBlock: false);
        _pos++;
        return new SyntaxToken(SyntaxKind.StringLiteralToken, SpanFrom(start), value, value, leadingTrivia, []);
    }

    private SyntaxToken ReadTextBlockLiteral(int start, SyntaxTrivia[] leadingTrivia)
    {
        const string Delimiter = "\"\"\"";

        _pos += Delimiter.Length;
        SkipWhitespace();
        if (IsNewLineChar(Current()))
            ConsumeNewLine();
        else
            AddDiagnostic(start, "Text block opening delimiter must be followed by a line terminator.");

        int contentStart = _pos;
        while (!IsAtEnd() && !Match(Delimiter))
            ReadLiteralCharacter(isTextBlock: true);

        if (IsAtEnd())
        {
            AddDiagnostic(start, "Unterminated text block.");
            return new SyntaxToken(SyntaxKind.BadToken, SpanFrom(start), null, null, leadingTrivia, []);
        }

        string content = _text.Substring(contentStart, _pos - contentStart).Replace("\r\n", "\n").Replace('\r', '\n');
        string value = DecodeEscapes(StripIndent(content), isTextBlock: true);
        _pos += Delimiter.Length;
        return new SyntaxToken(SyntaxKind.TextBlockLiteralToken, SpanFrom(start), value, value, leadingTrivia, []);
    }

    private void ReadLiteralCharacter(bool isTextBlock)
    {
        if (Current() != '\\')
        {
            _pos++;
            return;
        }

        if (TryReadEscape(_text.AsSpan(_pos), isTextBlock, out int length, out _))
        {
            _pos += length;
            return;
        }

        _pos++;

        // A line terminator here also ends the literal, which is reported by the caller
        if (IsAtEnd() || IsNewLineChar(Current()))
            return;

        AddDiagnostic(_pos - 1, "Invalid escape sequence.");
        _pos++;
    }

    private static string StripIndent(string content)
    {
        ReadOnlySpan<char> text = content;

        int indent = int.MaxValue;
        foreach (Range range in text.Split('\n'))
        {
            ReadOnlySpan<char> line = text[range];
            int leading = 0;
            while (leading < line.Length && IsIncidentalWhitespace(line[leading]))
                leading++;

            // The line with the closing delimiter counts even when it is blank
            bool isLast = range.End.Value == text.Length;
            if (leading < line.Length || isLast)
                indent = Math.Min(indent, leading);
        }

        var sb = new StringBuilder(content.Length);
        foreach (Range range in text.Split('\n'))
        {
            if (range.Start.Value > 0)
                sb.Append('\n');

            ReadOnlySpan<char> line = text[range];
            int length = line.Length;
            while (length > 0 && IsIncidentalWhitespace(line[length - 1]))
                length--;

            if (length > indent)
                sb.Append(line[indent..length]);
        }

        return sb.ToString();
    }

    private static string DecodeEscapes(ReadOnlySpan<char> text, bool isTextBlock)
    {
        int backslash = text.IndexOf('\\');
        if (backslash < 0)
            return text.ToString();

        var sb = new StringBuilder(text.Length);
        while (backslash >= 0)
        {
            sb.Append(text[..backslash]);
            text = text[backslash..];

            if (TryReadEscape(text, isTextBlock, out int length, out char? value))
            {
                if (value is char c)
                    sb.Append(c);
            }
            else
            {
                // Already reported, the character is kept without its backslash
                length = Math.Min(2, text.Length);
                sb.Append(text[1..length]);
            }

            text = text[length..];
            backslash = text.IndexOf('\\');
        }

        return sb.Append(text).ToString();
    }

    ///<summary>Reads the escape at the start of the text, a null value is a line continuation</summary>
    private static bool TryReadEscape(ReadOnlySpan<char> text, bool isTextBlock, out int length, out char? value)
    {
        length = 2;
        value = null;
        if (text.Length < 2)
            return false;

        char c = text[1];
        if (c is >= '0' and <= '7')
        {
            int maxLength = Math.Min(text.Length, c <= '3' ? 4 : 3);
            int code = c - '0';
            while (length < maxLength && text[length] is >= '0' and <= '7')
                code = code * 8 + (text[length++] - '0');

            value = (char)code;
            return true;
        }

        if (isTextBlock && IsNewLineChar(c))
        {
            if (c == '\r' && text.Length > 2 && text[2] == '\n')
                length = 3;
            return true;
        }

        value = c switch
        {
            'b' => '\b',
            's' => ' ',
            't' => '\t',
            'n' => '\n',
            'f' => '\f',
            'r' => '\r',
            '"' or '\'' or '\\' => c,
            _ => null
        };
        return value is not null;
    }

    #region Helpers
    private bool IsAtEnd() => _pos >= _text.Length;
    private char Current() => Peek(0);
    private char Peek(int offset) => (_pos + offset) < _text.Length ? _text[_pos + offset] : '\0';
    private bool Match(string s) => _text.AsSpan(_pos).StartsWith(s, StringComparison.Ordinal);

    private int CodePointAt(int position, out int length)
    {
        char c = _text[position];
        if (char.IsHighSurrogate(c) && position + 1 < _text.Length && char.IsLowSurrogate(_text[position + 1]))
        {
            length = 2;
            return char.ConvertToUtf32(c, _text[position + 1]);
        }

        length = 1;
        return c;
    }

    private int SourcePosition(int position) => _sourcePositions is null ? position : _sourcePositions[position];

    private TextSpan SpanFrom(int start)
    {
        int sourceStart = SourcePosition(start);
        return new TextSpan(sourceStart, SourcePosition(_pos) - sourceStart);
    }

    private void AddDiagnostic(int position, string message)
        => Diagnostics.Add(new SyntaxDiagnostic(SourcePosition(position), message));

    private void SkipWhitespace()
    {
        while (IsWhitespaceButNotNewLine(Current()))
            _pos++;
    }

    private void ConsumeNewLine()
        => _pos += Current() == '\r' && Peek(1) == '\n' ? 2 : 1;

    private static bool IsNewLineChar(char c) => c is '\r' or '\n';

    private static bool IsWhitespaceButNotNewLine(char c) => c is ' ' or '\t' or '\f';

    // Character.isWhitespace, which defines the indentation of text blocks
    private static bool IsIncidentalWhitespace(char c)
        => c is (>= '\t' and <= '\r') or (>= '\u001C' and <= ' ') ||
           (char.IsSeparator(c) && c is not ('\u00A0' or '\u2007' or '\u202F'));

    // Character.isJavaIdentifierStart
    private static bool IsIdentifierStart(int codePoint)
    {
        if (codePoint < 0x80)
            return char.IsAsciiLetter((char)codePoint) || codePoint is '_' or '$';

        return CharUnicodeInfo.GetUnicodeCategory(codePoint) is
            UnicodeCategory.UppercaseLetter or
            UnicodeCategory.LowercaseLetter or
            UnicodeCategory.TitlecaseLetter or
            UnicodeCategory.ModifierLetter or
            UnicodeCategory.OtherLetter or
            UnicodeCategory.LetterNumber or
            UnicodeCategory.CurrencySymbol or
            UnicodeCategory.ConnectorPunctuation;
    }

    // Character.isJavaIdentifierPart without the ignorable characters
    private static bool IsIdentifierPart(int codePoint)
    {
        if (IsIdentifierStart(codePoint))
            return true;

        if (codePoint < 0x80)
            return char.IsAsciiDigit((char)codePoint);

        return CharUnicodeInfo.GetUnicodeCategory(codePoint) is
            UnicodeCategory.DecimalDigitNumber or
            UnicodeCategory.NonSpacingMark or
            UnicodeCategory.SpacingCombiningMark;
    }

    private static bool IsIdentifierIgnorable(int codePoint)
        => codePoint is <= 0x08 or (>= 0x0E and <= 0x1B) or (>= 0x7F and <= 0x9F) ||
           (codePoint >= 0x80 && CharUnicodeInfo.GetUnicodeCategory(codePoint) == UnicodeCategory.Format);
    #endregion
}
