using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace Cnidaria.C;

// Preprocessing tokens

internal enum PreprocessingTokenKind : byte
{
    Placemarker,
    EndOfFile,
    EndOfDirective,
    Identifier,
    Number,
    CharacterLiteral,
    StringLiteral,
    HeaderName,
    Punctuator,
    Other,
}

[Flags]
internal enum PreprocessingTokenFlags : byte
{
    None = 0,
    LeadingSpace = 1,
    NoExpand = 2,
    ModuleKeyword = 4,
    StartOfLine = 8,
}

internal enum PreprocessingTriviaKind : byte
{
    Whitespace,
    EndOfLine,
    SingleLineComment,
    MultiLineComment,
    LineContinuation,
    Directive,
    DisabledText,
    Bom,
}

internal readonly record struct PreprocessingTrivia(PreprocessingTriviaKind Kind, int Position, string Text);

/// <summary>A spelling that occurs in the translation unit together with the macro it currently names</summary>
internal sealed class PreprocessingName(string text)
{
    public readonly string Text = text;
    public Macro? Macro;

    /// <summary>Keyword kind cached by the language lexer, negative until it is looked up</summary>
    public int KeywordKind = -1;
}

internal struct PreprocessingToken
{
    public PreprocessingTokenKind Kind;
    public PreprocessingTokenFlags Flags;
    public ushort PunctuatorKind;
    /// <summary>Gets the source range, which for a token of a macro body is the invocation</summary>
    public TextSpan Span;
    public string Text;
    public PreprocessingName? Name;
    public ImmutableArray<PreprocessingTrivia> LeadingTrivia;
    public ImmutableArray<PreprocessingTrivia> TrailingTrivia;

    public readonly bool HasLeadingSpace => (Flags & PreprocessingTokenFlags.LeadingSpace) != 0;

    public readonly bool Is(string punctuator)
        => Kind == PreprocessingTokenKind.Punctuator && Text == punctuator;

    public readonly bool IsHash => Is("#") || Is("%:");
    public readonly bool IsPaste => Is("##") || Is("%:%:");

    public void SetLeadingSpace(bool value)
        => Flags = value ? Flags | PreprocessingTokenFlags.LeadingSpace : Flags & ~PreprocessingTokenFlags.LeadingSpace;
}

internal enum LiteralEncoding : byte
{
    Ordinary,
    Wide,
    Utf8,
    Utf16,
    Utf32,
}

internal readonly struct QuotedLiteral
{
    public readonly LiteralEncoding Encoding;
    public readonly bool IsRaw;
    public readonly int ContentStart;
    public readonly int ContentEnd;
    public readonly int SuffixStart;

    public QuotedLiteral(string text)
    {
        int quoteStart = text.AsSpan().IndexOfAny('"', '\'');
        ReadOnlySpan<char> prefix = text.AsSpan(0, quoteStart);
        IsRaw = prefix.EndsWith("R");
        Encoding = (IsRaw ? prefix[..^1] : prefix) switch
        {
            "L" => LiteralEncoding.Wide,
            "u8" => LiteralEncoding.Utf8,
            "u" => LiteralEncoding.Utf16,
            "U" => LiteralEncoding.Utf32,
            _ => LiteralEncoding.Ordinary,
        };

        int quoteEnd = text.LastIndexOf(text[quoteStart]);
        SuffixStart = quoteEnd + 1;
        ContentStart = quoteStart + 1;
        ContentEnd = quoteEnd;
        if (IsRaw)
        {
            int delimiterLength = text.IndexOf('(', ContentStart) - ContentStart;
            ContentStart += delimiterLength + 1;
            ContentEnd -= delimiterLength + 1;
        }
    }
}

// Macro definitions

internal enum BuiltinMacro : byte
{
    None,
    Line,
    File,
    Counter,
    Date,
    Time,
}

internal enum ReplacementKind : byte
{
    Token,
    Parameter,
    Stringify,
    Paste,
    Optional,
    StringifyOptional,
}

internal readonly record struct ReplacementPart(
    ReplacementKind Kind,
    PreprocessingToken Token,
    int ParameterIndex = -1,
    ReplacementPart[]? Content = null);

internal sealed class Macro
{
    public required ReplacementPart[] Replacement { get; init; }
    public PreprocessingName[] Parameters { get; init; } = [];
    public bool IsFunctionLike { get; init; }
    public bool IsVariadic { get; init; }
    public BuiltinMacro Builtin { get; init; }

    public bool IsDisabled;

    public bool IsSameDefinition(Macro other)
        => Builtin == other.Builtin && IsFunctionLike == other.IsFunctionLike && IsVariadic == other.IsVariadic &&
           Parameters.AsSpan().SequenceEqual(other.Parameters) && IsSameReplacement(Replacement, other.Replacement);

    private static bool IsSameReplacement(ReplacementPart[] left, ReplacementPart[] right)
    {
        if (left.Length != right.Length)
            return false;

        for (int i = 0; i < left.Length; i++)
        {
            if (left[i].Kind != right[i].Kind || left[i].Token.Text != right[i].Token.Text ||
                left[i].Token.HasLeadingSpace != right[i].Token.HasLeadingSpace ||
                left[i].ParameterIndex != right[i].ParameterIndex ||
                !IsSameReplacement(left[i].Content ?? [], right[i].Content ?? []))
                return false;
        }

        return true;
    }
}

/// <summary>Lexical rules in which the languages sharing the preprocessor differ</summary>
internal sealed class PreprocessorDialect
{
    private readonly Dictionary<string, ushort>.AlternateLookup<ReadOnlySpan<char>> _punctuators;
    private readonly Dictionary<string, ushort> _alternativeTokens;

    public bool IsCpp { get; }
    public IReadOnlyDictionary<string, int> StandardAttributes { get; }

    public PreprocessorDialect(
        bool isCpp,
        IEnumerable<KeyValuePair<string, ushort>> punctuators,
        IEnumerable<KeyValuePair<string, ushort>> alternativeTokens,
        IReadOnlyDictionary<string, int> standardAttributes)
    {
        IsCpp = isCpp;
        StandardAttributes = standardAttributes;
        _alternativeTokens = new Dictionary<string, ushort>(alternativeTokens, StringComparer.Ordinal);
        _punctuators = new Dictionary<string, ushort>(punctuators, StringComparer.Ordinal).GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public bool TryGetPunctuator(ReadOnlySpan<char> spelling, out string text, out ushort kind)
        => _punctuators.TryGetValue(spelling, out text!, out kind);

    public bool TryGetAlternativeToken(string text, out ushort kind)
        => _alternativeTokens.TryGetValue(text, out kind);
}

///<summary>Runs translation phases 1 to 6 up to the point where preprocessing tokens become tokens of a language</summary>
internal sealed class Preprocessor
{
    private const int MaxPunctuatorLength = 4;
    private const int MaxRawDelimiterLength = 16;

    private struct ConditionalFrame
    {
        public bool ParentActive;
        public bool IsActive;
        public bool AnyBranchTaken;
        public bool ElseSeen;
    }

    private readonly record struct InputFrame(
        string Text,
        string? FilePath,
        string? PresumedPath,
        int LineDelta,
        int Position,
        int ConditionalBaseDepth);

    // A frame without a macro isolates a token list, reading past its end gives the end of the file
    private sealed class ExpansionFrame(List<PreprocessingToken> tokens, Macro? macro)
    {
        public readonly List<PreprocessingToken> Tokens = tokens;
        public readonly Macro? Macro = macro;
        public int Index;
    }

    private sealed class MacroArgument(List<PreprocessingToken> tokens)
    {
        public readonly List<PreprocessingToken> Tokens = tokens;
        public List<PreprocessingToken>? Expanded;
    }

    private readonly PreprocessorDialect _dialect;
    private readonly PreprocessorOptions _options;
    private readonly List<SyntaxDiagnostic> _diagnostics = [];
    private readonly Dictionary<string, PreprocessingName> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PreprocessingName>.AlternateLookup<ReadOnlySpan<char>> _nameLookup;
    private readonly Stack<ConditionalFrame> _conditionals = new();
    private readonly Stack<InputFrame> _inputs = new();
    private readonly Stack<ExpansionFrame> _expansions = new();
    private readonly HashSet<string> _onceFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<PreprocessingName, Stack<Macro?>> _savedMacros = [];
    private readonly ImmutableArray<PreprocessingTrivia>.Builder _trivia = ImmutableArray.CreateBuilder<PreprocessingTrivia>();
    private readonly PreprocessingName _pragmaOperator;
    private readonly PreprocessingName _variadicArguments;
    private readonly PreprocessingName _variadicOptional;
    private readonly bool _keepTrivia;
    private readonly bool _isCharUnsigned;

    private string _text;
    private string? _filePath;
    private string? _presumedPath;
    private int _lineDelta;
    private int _position;
    private bool _atStartOfLine = true;
    private bool _spaceConsumed;
    private bool _needsCleaning;
    private int _conditionalBaseDepth;

    // The invocation being expanded or the directive being processed, which is where __LINE__ is read
    private TextSpan _invocation;
    // Inputs at or below this depth are not popped, since macro arguments end with the file they start in
    private int _inputFloor;
    private bool _inCondition;
    private bool _afterExportKeyword;
    private bool _afterImportKeyword;
    private bool _wasImport;
    private int _isolatedExpansionDepth;
    private int _expandedTokenCount;
    private int _counter;

    public Preprocessor(string text, PreprocessorOptions options, PreprocessorDialect dialect)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _options = options;
        _dialect = dialect;
        _filePath = _presumedPath = options.FilePath;
        _keepTrivia = options.PreserveTrivia;
        _isCharUnsigned = options.PredefinedMacros.ContainsKey("__CHAR_UNSIGNED__");
        _nameLookup = _names.GetAlternateLookup<ReadOnlySpan<char>>();

        if (text.Length > options.MaxInputLength)
            throw new ArgumentException($"Input length {text.Length} exceeds the configured lexer limit {options.MaxInputLength}.", nameof(text));

        _pragmaOperator = GetName("_Pragma");
        _variadicArguments = GetName("__VA_ARGS__");
        _variadicOptional = GetName("__VA_OPT__");

        GetName("__LINE__").Macro = new Macro { Replacement = [], Builtin = BuiltinMacro.Line };
        GetName("__FILE__").Macro = new Macro { Replacement = [], Builtin = BuiltinMacro.File };
        GetName("__COUNTER__").Macro = new Macro { Replacement = [], Builtin = BuiltinMacro.Counter };
        GetName("__DATE__").Macro = new Macro { Replacement = [], Builtin = BuiltinMacro.Date };
        GetName("__TIME__").Macro = new Macro { Replacement = [], Builtin = BuiltinMacro.Time };

        foreach (KeyValuePair<string, string> pair in options.PredefinedMacros)
            DefineObjectMacro(pair.Key, pair.Value);
    }

    public IReadOnlyList<SyntaxDiagnostic> Diagnostics => _diagnostics;

    public PreprocessorOptions Options => _options;

    public string? CurrentFilePath => _filePath;

    /// <summary>Gets whether a pragma asked for the RISC-V vector intrinsics to be declared on first use</summary>
    public bool DeclaresRiscVVectorIntrinsics { get; private set; }

    ///<summary>Defines or replaces an object-like macro</summary>
    public void DefineObjectMacro(string name, string replacementText = "1")
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Macro name cannot be empty.", nameof(name));

        if (IdentifierWidth(name) != name.Length)
            throw new ArgumentException("Macro name must be a valid identifier.", nameof(name));

        replacementText ??= string.Empty;
        if (replacementText.Length > _options.MaxInputLength)
            throw new ArgumentException($"Macro replacement text exceeds the configured lexer limit {_options.MaxInputLength}.", nameof(replacementText));

        List<PreprocessingToken> body = LexText(replacementText);
        ReplacementPart[] replacement = ParseReplacement(CollectionsMarshal.AsSpan(body), isFunctionLike: false, [], isVariadic: false, out string? error)
            ?? throw new ArgumentException(error, nameof(replacementText));
        GetName(name).Macro = new Macro { Replacement = replacement };
    }

    ///<summary>Removes a macro definition</summary>
    public bool UndefineMacro(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || !_names.TryGetValue(name, out PreprocessingName? entry) || entry.Macro is null)
            return false;

        entry.Macro = null;
        return true;
    }

    ///<summary>Tests whether a macro is currently defined</summary>
    public bool IsMacroDefined(string name)
        => name is not null && _names.TryGetValue(name, out PreprocessingName? entry) && entry.Macro is not null;

    ///<summary>Returns the next token after macro expansion</summary>
    public PreprocessingToken Next()
    {
        while (true)
        {
            PreprocessingToken token = ReadExpandedToken();
            if (_wasImport)
                TryMakeHeaderName(ref token);

            _wasImport = (token.Flags & PreprocessingTokenFlags.ModuleKeyword) != 0 && token.Text == "import";
            if (token.Kind == PreprocessingTokenKind.EndOfFile)
                CloseConditionals();
            else if (ReferenceEquals(token.Name, _pragmaOperator))
            {
                ProcessPragmaOperator(token.Span);
                continue;
            }
            else if (token.Text.Length > _options.MaxTokenLength)
                Error(token.Span, $"Token length exceeds the configured limit {_options.MaxTokenLength}.");

            return token;
        }
    }

    private PreprocessingName GetName(ReadOnlySpan<char> text)
    {
        if (_nameLookup.TryGetValue(text, out PreprocessingName? name))
            return name;

        name = new PreprocessingName(text.ToString());
        _names.Add(name.Text, name);
        return name;
    }

    // Token sources

    private PreprocessingToken ReadToken()
    {
        while (_expansions.TryPeek(out ExpansionFrame? frame))
        {
            if (frame.Index < frame.Tokens.Count)
                return frame.Tokens[frame.Index++];

            if (frame.Macro is null)
                return new PreprocessingToken { Kind = PreprocessingTokenKind.EndOfFile, Span = _invocation, Text = string.Empty };

            frame.Macro.IsDisabled = false;
            _expansions.Pop();
        }

        return ReadSourceToken();
    }

    private PreprocessingToken ReadSourceToken()
    {
        _trivia.Clear();
        bool space = _spaceConsumed;
        _spaceConsumed = false;

        while (true)
        {
            space |= ReadLeadingTrivia();
            if (_position < _text.Length)
                break;

            if (_inputs.Count <= _inputFloor)
            {
                return new PreprocessingToken
                {
                    Kind = PreprocessingTokenKind.EndOfFile,
                    Span = new TextSpan(_position, 0),
                    Text = string.Empty,
                    LeadingTrivia = _trivia.ToImmutable(),
                };
            }

            PopInput();
            space = true;
        }

        PreprocessingToken token = _dialect.IsCpp ? LexModuleDirectiveToken(space) : LexToken(space);
        if (_atStartOfLine)
            token.Flags |= PreprocessingTokenFlags.StartOfLine;
        _atStartOfLine = false;

        if (_keepTrivia)
        {
            token.LeadingTrivia = _trivia.ToImmutable();
            _trivia.Clear();
            _spaceConsumed = ReadTrailingTrivia();
            token.TrailingTrivia = _trivia.ToImmutable();
        }

        return token;
    }

    private void PushInput(IncludeFile file)
    {
        _options.CancellationToken.ThrowIfCancellationRequested();
        if (_inputs.Count >= _options.MaxIncludeDepth)
        {
            Error(new TextSpan(_position, 0), $"Maximum include depth {_options.MaxIncludeDepth} exceeded while including '{file.Path}'.");
            return;
        }

        if (file.Text.Length > _options.MaxInputLength)
        {
            Error(new TextSpan(_position, 0), $"Included input length {file.Text.Length} exceeds the configured lexer limit {_options.MaxInputLength}.");
            return;
        }

        _inputs.Push(new InputFrame(_text, _filePath, _presumedPath, _lineDelta, _position, _conditionalBaseDepth));
        _text = file.Text;
        _filePath = _presumedPath = file.Path;
        _lineDelta = 0;
        _position = 0;
        _atStartOfLine = true;
        _conditionalBaseDepth = _conditionals.Count;
    }

    private void PopInput()
    {
        CloseConditionals();

        InputFrame frame = _inputs.Pop();
        _text = frame.Text;
        _filePath = frame.FilePath;
        _presumedPath = frame.PresumedPath;
        _lineDelta = frame.LineDelta;
        _position = frame.Position;
        _conditionalBaseDepth = frame.ConditionalBaseDepth;
    }

    private void CloseConditionals()
    {
        if (_conditionals.Count <= _conditionalBaseDepth)
            return;

        Error(new TextSpan(_position, 0), $"Unterminated preprocessor conditional block in '{_filePath ?? "<input>"}'.");
        while (_conditionals.Count > _conditionalBaseDepth)
            _conditionals.Pop();
    }

    private List<PreprocessingToken> LexText(string text)
    {
        string savedText = _text;
        int savedPosition = _position;
        _text = text;
        _position = 0;
        List<PreprocessingToken> tokens = ReadDirectiveTokens();
        _text = savedText;
        _position = savedPosition;
        return tokens;
    }

    private bool TryLexSingleToken(string text, out PreprocessingToken token)
    {
        string savedText = _text;
        int savedPosition = _position;
        _text = text;
        _position = 0;
        token = LexToken(leadingSpace: false);
        bool isSingle = _position == text.Length && token.Kind != PreprocessingTokenKind.Other;
        _text = savedText;
        _position = savedPosition;
        return isSingle;
    }

    // Macro expansion

    private PreprocessingToken ReadExpandedToken()
    {
        ImmutableArray<PreprocessingTrivia> carried = [];

        while (true)
        {
            PreprocessingToken token = ReadToken();
            if (!carried.IsEmpty)
            {
                token.LeadingTrivia = Concat(carried, token.LeadingTrivia);
                carried = [];
            }

            if (token.Name is null || (token.Flags & PreprocessingTokenFlags.NoExpand) != 0)
                return token;

            if (token.Name.Macro is not Macro macro)
                return _inCondition ? EvaluateConditionOperator(token) : token;

            if (macro.IsDisabled)
            {
                token.Flags |= PreprocessingTokenFlags.NoExpand;
                return token;
            }

            if (macro.IsFunctionLike && !IsOpenParenNext())
                return token;

            if (_expansions.Count == 0)
            {
                _invocation = token.Span;
                _expandedTokenCount = 0;
            }

            if (macro.Builtin != BuiltinMacro.None)
                return ExpandBuiltin(token, macro.Builtin);

            carried = Expand(token, macro);
        }
    }

    // Returns the trivia the invocation leaves to the token that follows it in the output
    private ImmutableArray<PreprocessingTrivia> Expand(in PreprocessingToken token, Macro macro)
    {
        _options.CancellationToken.ThrowIfCancellationRequested();
        MacroArgument[] arguments = [];
        ImmutableArray<PreprocessingTrivia> trailing = token.TrailingTrivia;
        if (macro.IsFunctionLike && !TryReadArguments(token, macro, out arguments, out trailing))
            return Concat(token.LeadingTrivia, trailing);

        var output = new List<PreprocessingToken>(macro.Replacement.Length);
        Substitute(macro.Replacement, arguments, token.Span, output);
        RemovePlacemarkers(output);

        int previousCount = _expandedTokenCount;
        _expandedTokenCount = (int)Math.Min((long)previousCount + output.Count, int.MaxValue);
        if (_expandedTokenCount > _options.MaxMacroExpansionTokens)
        {
            if (previousCount <= _options.MaxMacroExpansionTokens)
                Error(_invocation, "Macro expansion token limit exceeded.");
            output.Clear();
        }

        if (output.Count == 0)
            return Concat(token.LeadingTrivia, trailing);

        Span<PreprocessingToken> tokens = CollectionsMarshal.AsSpan(output);
        tokens[0].SetLeadingSpace(token.HasLeadingSpace);
        tokens[0].Flags = (tokens[0].Flags & ~PreprocessingTokenFlags.StartOfLine) | (token.Flags & PreprocessingTokenFlags.StartOfLine);
        tokens[^1].TrailingTrivia = Concat(tokens[^1].TrailingTrivia, trailing);

        macro.IsDisabled = true;
        _expansions.Push(new ExpansionFrame(output, macro));
        return token.LeadingTrivia.IsDefault ? [] : token.LeadingTrivia;
    }

    private static ImmutableArray<PreprocessingTrivia> Concat(
        ImmutableArray<PreprocessingTrivia> left, ImmutableArray<PreprocessingTrivia> right)
    {
        if (left.IsDefaultOrEmpty)
            return right.IsDefault ? [] : right;

        return right.IsDefaultOrEmpty ? left : left.AddRange(right);
    }

    private bool IsOpenParenNext()
    {
        foreach (ExpansionFrame frame in _expansions)
        {
            if (frame.Index < frame.Tokens.Count)
                return frame.Tokens[frame.Index].Is("(");

            if (frame.Macro is null)
                return false;
        }

        int savedPosition = _position;
        while (SkipHorizontalTrivia() || TryReadLineBreak())
        {
        }

        bool isOpenParen = Current == '(';
        _position = savedPosition;
        return isOpenParen;
    }

    private bool TryReadArguments(
        in PreprocessingToken nameToken,
        Macro macro,
        out MacroArgument[] arguments,
        out ImmutableArray<PreprocessingTrivia> trailingTrivia)
    {
        arguments = [];
        trailingTrivia = [];

        int savedFloor = _inputFloor;
        _inputFloor = _inputs.Count;
        ReadToken();

        int parameterCount = macro.Parameters.Length;
        var collected = new List<MacroArgument> { new([]) };
        int depth = 0;
        while (true)
        {
            PreprocessingToken token = ReadToken();
            if (token.Kind == PreprocessingTokenKind.EndOfFile)
            {
                _inputFloor = savedFloor;
                Error(nameToken.Span, $"Unterminated invocation of macro '{nameToken.Text}'.");
                return false;
            }

            if (token.Is("("))
                depth++;
            else if (token.Is(")") && depth-- == 0)
            {
                trailingTrivia = token.TrailingTrivia;
                break;
            }
            else if (depth == 0 && token.Is(",") && (!macro.IsVariadic || collected.Count < parameterCount))
            {
                collected.Add(new MacroArgument([]));
                continue;
            }
            else if (token.Name?.Macro is Macro nested && nested.IsDisabled)
            {
                // Reading on can end the replacement of that macro, but the name was met inside it
                token.Flags |= PreprocessingTokenFlags.NoExpand;
            }

            collected[^1].Tokens.Add(token);
        }

        _inputFloor = savedFloor;

        int provided = parameterCount == 0 && collected.Count == 1 && collected[0].Tokens.Count == 0 ? 0 : collected.Count;
        int required = macro.IsVariadic ? parameterCount - 1 : parameterCount;
        if (provided < required || (!macro.IsVariadic && provided > required))
        {
            Error(nameToken.Span, $"Macro '{nameToken.Text}' expects {(macro.IsVariadic ? "at least " : string.Empty)}{required} argument(s), got {provided}.");
            return false;
        }

        if (provided < parameterCount)
            collected.Add(new MacroArgument([]));

        arguments = parameterCount == 0 ? [] : collected.ToArray();
        return true;
    }

    private void Substitute(
        ReplacementPart[] parts,
        MacroArgument[] arguments,
        TextSpan invocation,
        List<PreprocessingToken> output)
    {
        bool isPasted = false;

        for (int i = 0; i < parts.Length; i++)
        {
            ReplacementPart part = parts[i];
            if (part.Kind == ReplacementKind.Paste)
            {
                isPasted = true;
                continue;
            }

            bool isPasteLeft = i + 1 < parts.Length && parts[i + 1].Kind == ReplacementKind.Paste;
            int start = output.Count;
            switch (part.Kind)
            {
                case ReplacementKind.Token:
                    PreprocessingToken token = part.Token;
                    token.Span = invocation;
                    output.Add(token);
                    break;

                case ReplacementKind.Parameter:
                    MacroArgument argument = arguments[part.ParameterIndex];

                    // A comma pasted to the variable arguments is not joined to them, it disappears when there are none
                    if (isPasted && ReferenceEquals(part.Token.Name, _variadicArguments) &&
                        parts[i - 2].Kind == ReplacementKind.Token && parts[i - 2].Token.Is(","))
                    {
                        isPasted = false;
                        if (argument.Tokens.Count == 0)
                            output.RemoveAt(--start);
                    }

                    output.AddRange(isPasted || isPasteLeft ? argument.Tokens : ExpandArgument(argument));
                    break;

                case ReplacementKind.Stringify:
                    output.Add(Stringify(arguments[part.ParameterIndex].Tokens, invocation));
                    break;

                default:
                    var optional = new List<PreprocessingToken>();
                    if (ExpandArgument(arguments[^1]).Count != 0)
                        Substitute(part.Content!, arguments, invocation, optional);
                    if (part.Kind == ReplacementKind.StringifyOptional)
                    {
                        RemovePlacemarkers(optional);
                        output.Add(Stringify(optional, invocation));
                    }
                    else
                        output.AddRange(optional);
                    break;
            }

            if (output.Count > start)
                CollectionsMarshal.AsSpan(output)[start].SetLeadingSpace(part.Token.HasLeadingSpace);
            else if (isPasted || isPasteLeft)
                output.Add(new PreprocessingToken { Kind = PreprocessingTokenKind.Placemarker, Span = invocation, Text = string.Empty });

            if (isPasted)
            {
                Paste(output, start);
                isPasted = false;
            }
        }
    }

    private static void RemovePlacemarkers(List<PreprocessingToken> tokens)
        => tokens.RemoveAll(static token => token.Kind == PreprocessingTokenKind.Placemarker);

    private void Paste(List<PreprocessingToken> output, int rightIndex)
    {
        PreprocessingToken left = output[rightIndex - 1];
        PreprocessingToken right = output[rightIndex];

        if (right.Kind == PreprocessingTokenKind.Placemarker)
        {
            output.RemoveAt(rightIndex);
            return;
        }

        if (left.Kind == PreprocessingTokenKind.Placemarker)
        {
            output.RemoveAt(rightIndex - 1);
            return;
        }

        if (!TryLexSingleToken(left.Text + right.Text, out PreprocessingToken pasted))
        {
            Error(_invocation, $"Pasting '{left.Text}' and '{right.Text}' does not give a valid preprocessing token.");
            return;
        }

        pasted.Span = left.Span;
        pasted.SetLeadingSpace(left.HasLeadingSpace);
        pasted.LeadingTrivia = left.LeadingTrivia;
        pasted.TrailingTrivia = right.TrailingTrivia;
        output[rightIndex - 1] = pasted;
        output.RemoveAt(rightIndex);
    }

    private List<PreprocessingToken> ExpandArgument(MacroArgument argument)
    {
        if (argument.Expanded is null)
        {
            bool canExpand = false;
            foreach (ref readonly PreprocessingToken token in CollectionsMarshal.AsSpan(argument.Tokens))
                canExpand |= token.Name is not null && (_inCondition || token.Name.Macro is not null);

            argument.Expanded = canExpand ? ExpandIsolated(argument.Tokens) : argument.Tokens;
        }

        return argument.Expanded;
    }

    private List<PreprocessingToken> ExpandIsolated(List<PreprocessingToken> tokens)
    {
        if (_isolatedExpansionDepth >= _options.MaxMacroExpansionDepth)
        {
            Error(_invocation, "Macro expansion depth limit exceeded.");
            return tokens;
        }

        _isolatedExpansionDepth++;
        _expansions.Push(new ExpansionFrame(tokens, macro: null));

        var expanded = new List<PreprocessingToken>(tokens.Count);
        while (true)
        {
            PreprocessingToken token = ReadExpandedToken();
            if (token.Kind == PreprocessingTokenKind.EndOfFile)
                break;
            expanded.Add(token);
        }

        _expansions.Pop();
        _isolatedExpansionDepth--;
        return expanded;
    }

    private PreprocessingToken Stringify(List<PreprocessingToken> tokens, TextSpan invocation)
    {
        var builder = new StringBuilder("\"");
        for (int i = 0; i < tokens.Count; i++)
        {
            PreprocessingToken token = tokens[i];
            if (i != 0 && token.HasLeadingSpace)
                builder.Append(' ');

            if (token.Kind is not (PreprocessingTokenKind.StringLiteral or PreprocessingTokenKind.CharacterLiteral or PreprocessingTokenKind.Other))
            {
                builder.Append(token.Text);
                continue;
            }

            if (token.Text == "\\")
            {
                // Alone it escapes what follows, and the closing quote must stay one
                if (i == tokens.Count - 1)
                    Warning(invocation, "Stringified argument ends with a backslash, which is dropped.");
                else
                    builder.Append('\\');
                continue;
            }

            foreach (char ch in token.Text)
            {
                if (ch is '\\' or '"')
                    builder.Append('\\').Append(ch);
                else if (ch == '\n')
                    builder.Append("\\n");
                else if (ch != '\r')
                    builder.Append(ch);
            }
        }

        return new PreprocessingToken
        {
            Kind = PreprocessingTokenKind.StringLiteral,
            Span = invocation,
            Text = builder.Append('"').ToString(),
        };
    }

    private PreprocessingToken ExpandBuiltin(PreprocessingToken token, BuiltinMacro builtin)
    {
        token.Kind = builtin is BuiltinMacro.Line or BuiltinMacro.Counter
            ? PreprocessingTokenKind.Number
            : PreprocessingTokenKind.StringLiteral;
        token.Name = null;
        token.Text = builtin switch
        {
            BuiltinMacro.Line => (PhysicalLineAt(_invocation.Start) + _lineDelta).ToString(CultureInfo.InvariantCulture),
            BuiltinMacro.Counter => (_counter++).ToString(CultureInfo.InvariantCulture),
            BuiltinMacro.File => $"\"{(_presumedPath ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"")}\"",
            BuiltinMacro.Date => FormatDate(DateTime.Now),
            BuiltinMacro.Time => DateTime.Now.ToString("\\\"HH:mm:ss\\\"", CultureInfo.InvariantCulture),
            _ => throw new ArgumentOutOfRangeException(nameof(builtin)),
        };
        return token;
    }

    private static string FormatDate(DateTime date)
        => string.Create(CultureInfo.InvariantCulture, $"\"{date:MMM} {date.Day,2} {date:yyyy}\"");

    private int PhysicalLineAt(int position)
        => 1 + _text.AsSpan(0, Math.Min(position, _text.Length)).Count('\n');

    // Trivia

    private bool ReadLeadingTrivia()
    {
        bool any = false;
        while (true)
        {
            int start = _position;
            if (TryReadLineBreak())
            {
                _atStartOfLine = true;
                AddTrivia(PreprocessingTriviaKind.EndOfLine, start);
            }
            else if (_atStartOfLine && IsDirectiveIntroducer())
            {
                ReadDirective();
                if (!IsActive)
                    SkipDisabledText();
            }
            else if (start == 0 && Current == '\uFEFF')
            {
                _position++;
                AddTrivia(PreprocessingTriviaKind.Bom, start);
                continue;
            }
            else if (!TryReadHorizontalTrivia(out bool isSpace))
                return any;
            else
            {
                any |= isSpace;
                continue;
            }

            any = true;
        }
    }

    private bool ReadTrailingTrivia()
    {
        bool any = false;
        while (true)
        {
            int start = _position;
            if (TryReadHorizontalTrivia(out bool isSpace))
            {
                any |= isSpace;
                continue;
            }

            if (!TryReadLineBreak())
                return any;

            _atStartOfLine = true;
            AddTrivia(PreprocessingTriviaKind.EndOfLine, start);
            return true;
        }
    }

    private bool TryReadHorizontalTrivia(out bool isSpace)
    {
        int start = _position;
        isSpace = true;
        switch (Current)
        {
            case ' ' or '\t' or '\v' or '\f':
                do
                    _position++;
                while (Current is ' ' or '\t' or '\v' or '\f');
                AddTrivia(PreprocessingTriviaKind.Whitespace, start);
                return true;

            case '/' when TryReadComment(out PreprocessingTriviaKind kind):
                AddTrivia(kind, start);
                return true;

            case '\\' when IsLineContinuation(start):
                _position = SkipLineContinuations(start);
                AddTrivia(PreprocessingTriviaKind.LineContinuation, start);
                isSpace = false;
                return true;

            default:
                return false;
        }
    }

    private void AddTrivia(PreprocessingTriviaKind kind, int start)
    {
        if (_keepTrivia)
            _trivia.Add(new PreprocessingTrivia(kind, start, _text[start.._position]));
    }

    private bool SkipHorizontalTrivia()
    {
        int recorded = _trivia.Count;
        bool any = false;
        while (TryReadHorizontalTrivia(out bool isSpace))
            any |= isSpace;
        _trivia.Count = recorded;
        return any;
    }

    private bool TryReadLineBreak()
    {
        if (!IsLineBreak(Current))
            return false;

        _position += LineBreakLength(_position);
        return true;
    }

    private bool TryReadComment(out PreprocessingTriviaKind kind)
    {
        int start = _position;
        int next = SkipLineContinuations(start + 1);
        kind = PreprocessingTriviaKind.SingleLineComment;

        if (CharAt(next) == '/')
        {
            _position = next + 1;
            while (true)
            {
                int length = _text.AsSpan(_position).IndexOfAny('\r', '\n');
                if (length < 0)
                {
                    _position = _text.Length;
                    return true;
                }

                _position += length;
                if (_text[_position - 1] != '\\')
                    return true;
                _position += LineBreakLength(_position);
            }
        }

        if (CharAt(next) != '*')
            return false;

        kind = PreprocessingTriviaKind.MultiLineComment;
        _position = next + 1;
        while (true)
        {
            int star = _text.IndexOf('*', _position);
            if (star < 0)
            {
                _position = _text.Length;
                Error(new TextSpan(start, _position - start), "Unterminated block comment.");
                return true;
            }

            int end = SkipLineContinuations(star + 1);
            if (CharAt(end) == '/')
            {
                _position = end + 1;
                return true;
            }

            _position = star + 1;
        }
    }

    private void SkipDisabledText()
    {
        int start = _position;
        while (_position < _text.Length)
        {
            SkipHorizontalTrivia();
            if (TryReadLineBreak())
            {
                _atStartOfLine = true;
                continue;
            }

            if (_position >= _text.Length || (_atStartOfLine && IsDirectiveIntroducer()))
                break;

            ScanToken(out _, out _);
            _atStartOfLine = false;
        }

        if (_position != start)
            AddTrivia(PreprocessingTriviaKind.DisabledText, start);
    }

    // Directives

    private bool IsActive => _conditionals.Count == 0 || _conditionals.Peek().IsActive;

    private bool IsDirectiveIntroducer()
        => Current == '#' ? CharAt(SkipLineContinuations(_position + 1)) != '#'
            : Current == '%' && CharAt(_position + 1) == ':' && !(CharAt(_position + 2) == '%' && CharAt(_position + 3) == ':');

    private void ReadDirective()
    {
        int start = _position;
        TextSpan savedInvocation = _invocation;
        _invocation = new TextSpan(start, 0);
        if (_expansions.Count == 0)
            _expandedTokenCount = 0;

        LexToken(leadingSpace: false);
        PreprocessingToken name = ReadDirectiveToken();
        IncludeFile include = default;
        if (!TryProcessConditional(name.Text, start) && IsActive)
            include = ProcessDirective(name, start);

        while (ReadDirectiveToken().Kind != PreprocessingTokenKind.EndOfDirective)
        {
        }

        _invocation = savedInvocation;
        _atStartOfLine = false;
        AddTrivia(PreprocessingTriviaKind.Directive, start);

        if (include.Exists)
            PushInput(include);
    }

    private PreprocessingToken ReadDirectiveToken()
    {
        bool space = SkipHorizontalTrivia();
        if (_position >= _text.Length || IsLineBreak(Current))
            return new PreprocessingToken { Kind = PreprocessingTokenKind.EndOfDirective, Span = new TextSpan(_position, 0), Text = string.Empty };

        return LexToken(space);
    }

    private List<PreprocessingToken> ReadDirectiveTokens()
    {
        var tokens = new List<PreprocessingToken>();
        while (true)
        {
            if (tokens.Count >= 2 && tokens[^1].Is("(") && tokens[^2].Text is "__has_include" or "__has_include_next" && TryLexHeaderName(out PreprocessingToken header))
                tokens.Add(header);

            PreprocessingToken token = ReadDirectiveToken();
            if (token.Kind == PreprocessingTokenKind.EndOfDirective)
                return tokens;
            tokens.Add(token);
        }
    }

    private void DirectiveError(int start, string message)
        => Error(new TextSpan(start, _position - start), message);

    private bool TryProcessConditional(string directive, int start)
    {
        switch (directive)
        {
            case "if" or "ifdef" or "ifndef":
                bool parentActive = IsActive;
                bool isActive = parentActive && EvaluateConditional(directive, start);
                _conditionals.Push(new ConditionalFrame { ParentActive = parentActive, IsActive = isActive, AnyBranchTaken = isActive });
                return true;

            case "elif" or "elifdef" or "elifndef" or "else" or "endif":
                if (_conditionals.Count <= _conditionalBaseDepth)
                {
                    DirectiveError(start, $"#{directive} without matching #if.");
                    return true;
                }

                ConditionalFrame frame = _conditionals.Pop();
                if (directive == "endif")
                    return true;

                if (frame.ElseSeen)
                    DirectiveError(start, directive == "else" ? "Duplicate #else." : $"#{directive} after #else.");

                frame.IsActive = frame.ParentActive && !frame.AnyBranchTaken && !frame.ElseSeen &&
                    (directive == "else" || EvaluateConditional(directive, start));
                frame.AnyBranchTaken |= frame.IsActive;
                frame.ElseSeen |= directive == "else";
                _conditionals.Push(frame);
                return true;

            default:
                return false;
        }
    }

    private bool EvaluateConditional(string directive, int start)
    {
        if (directive is "if" or "elif")
        {
            List<PreprocessingToken> tokens = ReadDirectiveTokens();
            _inCondition = true;
            tokens = ExpandIsolated(tokens);
            _inCondition = false;
            return new ConditionParser(this, tokens, new TextSpan(start, _position - start)).Evaluate();
        }

        PreprocessingToken name = ReadDirectiveToken();
        if (name.Name is null)
        {
            DirectiveError(start, $"Expected a macro name after #{directive}.");
            return false;
        }

        return IsDefined(name.Name) == (directive is "ifdef" or "elifdef");
    }

    private IncludeFile ProcessDirective(in PreprocessingToken name, int start)
    {
        switch (name.Text)
        {
            case "define":
                ProcessDefineDirective(start);
                break;

            case "undef":
                if (ReadDirectiveToken().Name is PreprocessingName macroName)
                    macroName.Macro = null;
                else
                    DirectiveError(start, "Expected a macro name after #undef.");
                break;

            case "include" or "include_next" or "import":
                return ProcessIncludeDirective(name.Text, start);

            case "error":
                string error = ReadDirectiveMessage();
                DirectiveError(start, $"#error: {error}");
                break;

            case "warning":
                string warning = ReadDirectiveMessage();
                Warning(new TextSpan(start, _position - start), $"#warning: {warning}");
                break;

            case "line":
                ProcessLineDirective(ExpandIsolated(ReadDirectiveTokens()), start);
                break;

            case "pragma":
                ProcessPragma(ReadDirectiveTokens());
                break;

            case "embed":
                DirectiveError(start, "#embed is not implemented.");
                break;

            case "ident" or "sccs":
                break;

            default:
                if (name.Kind == PreprocessingTokenKind.Number)
                {
                    List<PreprocessingToken> marker = ReadDirectiveTokens();
                    marker.Insert(0, name);
                    ProcessLineDirective(marker, start);
                }
                else if (name.Kind != PreprocessingTokenKind.EndOfDirective)
                    DirectiveError(start, $"Invalid preprocessing directive '#{name.Text}'.");
                break;
        }

        return default;
    }

    private string ReadDirectiveMessage()
    {
        int start = _position;
        while (ReadDirectiveToken().Kind != PreprocessingTokenKind.EndOfDirective)
        {
        }

        return _text[start.._position].Trim();
    }

    private void ProcessLineDirective(List<PreprocessingToken> tokens, int start)
    {
        if (tokens.Count == 0 || !int.TryParse(tokens[0].Text.Replace("'", string.Empty), NumberStyles.None, CultureInfo.InvariantCulture, out int line) ||
            (tokens.Count > 1 && tokens[1].Kind != PreprocessingTokenKind.StringLiteral))
        {
            DirectiveError(start, "Malformed #line directive.");
            return;
        }

        _lineDelta = line - PhysicalLineAt(_position) - 1;
        if (tokens.Count > 1)
            _presumedPath = DecodeQuotedLiteral(tokens[1].Text, new QuotedLiteral(tokens[1].Text), tokens[1].Span);
    }

    private void ProcessPragma(List<PreprocessingToken> tokens)
    {
        if (tokens.Count == 1 && tokens[0].Text == "once")
        {
            if (_filePath is not null)
                _onceFiles.Add(_filePath);
        }
        else if (tokens.Count != 0 && tokens[0].Text is "push_macro" or "pop_macro")
            ProcessMacroStackPragma(tokens);
        else if (string.Join(' ', tokens.Select(static token => token.Text)) == "cnidaria riscv intrinsic vector")
            DeclaresRiscVVectorIntrinsics = true;
    }

    private void ProcessMacroStackPragma(List<PreprocessingToken> tokens)
    {
        string operation = tokens[0].Text;
        if (tokens.Count != 4 || !tokens[1].Is("(") || tokens[2].Kind != PreprocessingTokenKind.StringLiteral || !tokens[3].Is(")") ||
            tokens[2].Text[0] != '"' || IdentifierWidth(tokens[2].Text.AsSpan(1)) != tokens[2].Text.Length - 2)
        {
            Warning(tokens[0].Span, $"#pragma {operation} takes a macro name as a parenthesized string literal.");
            return;
        }

        PreprocessingName name = GetName(tokens[2].Text.AsSpan()[1..^1]);
        if (operation == "push_macro")
        {
            if (!_savedMacros.TryGetValue(name, out Stack<Macro?>? saved))
                _savedMacros.Add(name, saved = new Stack<Macro?>());
            saved.Push(name.Macro);
        }
        else if (_savedMacros.TryGetValue(name, out Stack<Macro?>? saved) && saved.TryPop(out Macro? macro))
            name.Macro = macro;
    }

    private void ProcessPragmaOperator(TextSpan span)
    {
        PreprocessingToken open = ReadExpandedToken();
        PreprocessingToken text = open.Is("(") ? ReadExpandedToken() : open;
        if (text.Kind != PreprocessingTokenKind.StringLiteral || !ReadExpandedToken().Is(")"))
        {
            Error(span, "_Pragma takes a parenthesized string literal.");
            return;
        }

        var literal = new QuotedLiteral(text.Text);
        string content = text.Text[literal.ContentStart..literal.ContentEnd];
        ProcessPragma(LexText(literal.IsRaw ? content : content.Replace("\\\"", "\"").Replace("\\\\", "\\")));
    }

    private IncludeFile ProcessIncludeDirective(string directiveName, int start)
    {
        string name;
        bool isAngled;
        if (TryLexHeaderName(out PreprocessingToken header))
        {
            name = header.Text[1..^1];
            isAngled = header.Text[0] == '<';
        }
        else if (!TryGetHeaderName(ExpandIsolated(ReadDirectiveTokens()), out name, out isAngled))
        {
            DirectiveError(start, $"Unsupported or malformed #{directiveName} directive.");
            return default;
        }

        bool isNext = directiveName == "include_next";
        if (!TryResolveInclude(name, isAngled, isNext, out IncludeFile file))
        {
            DirectiveError(start, $"Cannot resolve include '{name}'.");
            return default;
        }

        if (isNext && file.Path == _filePath)
        {
            DirectiveError(start, $"#include_next '{name}' finds the including file again.");
            return default;
        }

        if (_onceFiles.Contains(file.Path))
            return default;

        if (directiveName == "import")
            _onceFiles.Add(file.Path);

        if (file.Text.Length > _options.MaxIncludeBytes)
        {
            DirectiveError(start, $"Include '{name}' exceeds the configured include size limit {_options.MaxIncludeBytes}.");
            return default;
        }

        return file;
    }

    private bool TryResolveInclude(string name, bool isAngled, bool isNext, out IncludeFile file)
        => _options.IncludeResolver.TryResolveInclude(new IncludeDirective(name, isAngled, _filePath, _options.IncludeSearchPaths, isNext), out file);

    private bool TryLexHeaderName(out PreprocessingToken header)
    {
        header = default;
        SkipHorizontalTrivia();
        if (Current is not ('<' or '"'))
            return false;

        ReadOnlySpan<char> rest = _text.AsSpan(_position + 1);
        int length = rest.IndexOfAny(Current == '<' ? '>' : '"', '\r', '\n');
        if (length <= 0 || IsLineBreak(rest[length]))
            return false;

        header = new PreprocessingToken
        {
            Kind = PreprocessingTokenKind.HeaderName,
            Span = new TextSpan(_position, length + 2),
            Text = _text.Substring(_position, length + 2),
        };
        _position += length + 2;
        return true;
    }

    private static bool TryGetHeaderName(List<PreprocessingToken> tokens, out string name, out bool isAngled)
    {
        name = string.Empty;
        isAngled = false;
        if (tokens.Count == 0)
            return false;

        PreprocessingToken first = tokens[0];
        if (first.Kind == PreprocessingTokenKind.HeaderName || (first.Kind == PreprocessingTokenKind.StringLiteral && first.Text[0] == '"' && first.Text[^1] == '"'))
        {
            name = first.Text[1..^1];
            isAngled = first.Text[0] == '<';
            return name.Length != 0;
        }

        int end = tokens.FindIndex(static token => token.Is(">"));
        if (!first.Is("<") || end < 0)
            return false;

        var builder = new StringBuilder();
        for (int i = 1; i < end; i++)
        {
            if (i != 1 && tokens[i].HasLeadingSpace)
                builder.Append(' ');
            builder.Append(tokens[i].Text);
        }

        name = builder.ToString();
        isAngled = true;
        return name.Length != 0;
    }

    private void ProcessDefineDirective(int start)
    {
        PreprocessingToken nameToken = ReadDirectiveToken();
        if (nameToken.Name is not PreprocessingName name || name.Text == "defined")
        {
            DirectiveError(start, "Malformed #define directive.");
            return;
        }

        List<PreprocessingToken> tokens = ReadDirectiveTokens();
        var parameters = new List<PreprocessingName>();
        bool isVariadic = false;
        bool isFunctionLike = tokens.Count != 0 && tokens[0].Is("(") && !tokens[0].HasLeadingSpace;
        int bodyStart = 0;
        if (isFunctionLike)
        {
            bodyStart = ParseParameters(tokens, parameters, out isVariadic, out string? parameterError);
            if (parameterError is not null)
            {
                DirectiveError(start, $"{parameterError} in the definition of macro '{name.Text}'.");
                return;
            }
        }

        Span<PreprocessingToken> body = CollectionsMarshal.AsSpan(tokens)[bodyStart..];
        if (!body.IsEmpty)
            body[0].SetLeadingSpace(false);

        ReplacementPart[]? replacement = ParseReplacement(body, isFunctionLike, parameters, isVariadic, out string? error);
        if (replacement is null)
        {
            DirectiveError(start, $"{error} in the definition of macro '{name.Text}'.");
            return;
        }

        var macro = new Macro
        {
            Replacement = replacement,
            Parameters = parameters.ToArray(),
            IsFunctionLike = isFunctionLike,
            IsVariadic = isVariadic,
        };
        if (name.Macro is not null && !name.Macro.IsSameDefinition(macro))
            Warning(nameToken.Span, $"Macro '{name.Text}' redefined.");
        name.Macro = macro;
    }

    private int ParseParameters(List<PreprocessingToken> tokens, List<PreprocessingName> parameters, out bool isVariadic, out string? error)
    {
        isVariadic = false;
        error = null;
        int index = 1;
        if (index < tokens.Count && tokens[index].Is(")"))
            return index + 1;

        while (index < tokens.Count)
        {
            PreprocessingToken token = tokens[index++];
            if (token.Is("..."))
            {
                isVariadic = true;
                parameters.Add(_variadicArguments);
            }
            else if (token.Name is not PreprocessingName name)
            {
                error = "Invalid macro parameter";
                return index;
            }
            else if (parameters.Contains(name))
            {
                error = $"Duplicate macro parameter '{name.Text}'";
                return index;
            }
            else
            {
                parameters.Add(name);
                if (index < tokens.Count && tokens[index].Is("..."))
                {
                    isVariadic = true;
                    index++;
                }
            }

            if (index >= tokens.Count)
                break;

            token = tokens[index++];
            if (token.Is(")"))
                return index;

            if (isVariadic || !token.Is(","))
            {
                error = isVariadic ? "Variadic marker must be the last parameter" : "Expected ',' or ')' in the parameter list";
                return index;
            }
        }

        error = "Unterminated macro parameter list";
        return index;
    }

    private ReplacementPart[]? ParseReplacement(
        ReadOnlySpan<PreprocessingToken> body,
        bool isFunctionLike,
        List<PreprocessingName> parameters,
        bool isVariadic,
        out string? error)
    {
        error = null;
        var parts = new List<ReplacementPart>(body.Length);
        for (int i = 0; i < body.Length; i++)
        {
            PreprocessingToken token = body[i];
            if (token.IsPaste)
            {
                if (parts.Count == 0 || i == body.Length - 1)
                {
                    error = "'##' cannot appear at either end of a replacement list";
                    return null;
                }

                if (parts[^1].Kind != ReplacementKind.Paste)
                    parts.Add(new ReplacementPart(ReplacementKind.Paste, token));
                continue;
            }

            if (!isFunctionLike)
            {
                parts.Add(new ReplacementPart(ReplacementKind.Token, token));
                continue;
            }

            bool isStringified = token.IsHash;
            if (isStringified && i + 1 < body.Length)
                i++;

            PreprocessingName? name = body[i].Name;
            int parameterIndex = name is null ? -1 : parameters.IndexOf(name);
            if (parameterIndex >= 0)
            {
                // The variadic parameter is known by its standard name, whichever name the definition gave it
                if (isVariadic && parameterIndex == parameters.Count - 1)
                    token.Name = _variadicArguments;
                parts.Add(new ReplacementPart(isStringified ? ReplacementKind.Stringify : ReplacementKind.Parameter, token, parameterIndex));
            }
            else if (isVariadic && ReferenceEquals(name, _variadicOptional))
            {
                int length = MatchParentheses(body[(i + 1)..]);
                if (length == 0)
                {
                    error = "Unterminated __VA_OPT__";
                    return null;
                }

                ReplacementPart[]? content = ParseReplacement(body.Slice(i + 2, length - 2), isFunctionLike, parameters, isVariadic, out error);
                if (content is null)
                    return null;

                parts.Add(new ReplacementPart(isStringified ? ReplacementKind.StringifyOptional : ReplacementKind.Optional, token, Content: content));
                i += length;
            }
            else if (isStringified)
            {
                error = "'#' is not followed by a macro parameter";
                return null;
            }
            else
                parts.Add(new ReplacementPart(ReplacementKind.Token, token));
        }

        return parts.ToArray();
    }

    private static int MatchParentheses(ReadOnlySpan<PreprocessingToken> tokens)
    {
        int depth = 0;
        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Is("("))
                depth++;
            else if (tokens[i].Is(")"))
                depth--;

            if (depth <= 0)
                return depth == 0 && i != 0 ? i + 1 : 0;
        }

        return 0;
    }

    // Conditions

    private bool IsDefined(PreprocessingName name)
        => name.Macro is not null || name.Text is "__has_include" or "__has_include_next" || (_dialect.IsCpp && name.Text == "__has_cpp_attribute");

    private PreprocessingToken EvaluateConditionOperator(PreprocessingToken token)
    {
        long value;
        switch (token.Text)
        {
            case "defined":
                PreprocessingToken operand = ReadToken();
                bool isParenthesized = operand.Is("(");
                if (isParenthesized)
                    operand = ReadToken();

                if (operand.Name is null || (isParenthesized && !ReadToken().Is(")")))
                    Error(_invocation, "Operator 'defined' takes a macro name.");
                value = operand.Name is not null && IsDefined(operand.Name) ? 1 : 0;
                break;

            case "__has_include" or "__has_include_next":
                List<PreprocessingToken> header = ReadOperatorArgument(token.Text);
                if (!TryGetHeaderName(header, out string name, out bool isAngled))
                    Error(_invocation, $"Operator '{token.Text}' takes a header name.");
                value = name.Length != 0 && TryResolveInclude(name, isAngled, token.Text == "__has_include_next", out _) ? 1 : 0;
                break;

            case "__has_cpp_attribute" when _dialect.IsCpp:
                string attribute = string.Concat(ReadOperatorArgument(token.Text).Select(static part => part.Text));
                bool isReserved = attribute.Length > 4 && attribute.StartsWith("__") && attribute.EndsWith("__");
                value = _dialect.StandardAttributes.GetValueOrDefault(isReserved ? attribute[2..^2] : attribute);
                break;

            default:
                return token;
        }

        token.Kind = PreprocessingTokenKind.Number;
        token.Name = null;
        token.Text = value.ToString(CultureInfo.InvariantCulture);
        return token;
    }

    private List<PreprocessingToken> ReadOperatorArgument(string name)
    {
        var tokens = new List<PreprocessingToken>();
        bool isTerminated = false;
        if (ReadToken().Is("("))
        {
            PreprocessingToken token;
            while ((token = ReadExpandedToken()).Kind != PreprocessingTokenKind.EndOfFile && !(isTerminated = token.Is(")")))
                tokens.Add(token);
        }

        if (!isTerminated)
            Error(_invocation, $"Operator '{name}' takes a parenthesized argument.");
        return tokens;
    }

    private readonly record struct ConditionValue(long Bits, bool IsUnsigned)
    {
        public static ConditionValue FromBoolean(bool value) => new(value ? 1 : 0, false);
    }

    private sealed class ConditionParser(Preprocessor preprocessor, List<PreprocessingToken> tokens, TextSpan span)
    {
        private int _index;
        private bool _failed;

        public bool Evaluate()
        {
            ConditionValue value = ParseConditional(evaluate: true);
            if (_index < tokens.Count)
                Fail($"Unexpected '{tokens[_index].Text}' in a preprocessor condition.");
            return !_failed && value.Bits != 0;
        }

        private void Fail(string message)
        {
            if (!_failed)
                preprocessor.Error(span, message);
            _failed = true;
        }

        private string CurrentOperator
            => _index >= tokens.Count || tokens[_index].Kind != PreprocessingTokenKind.Punctuator ? string.Empty : tokens[_index].Text switch
            {
                "and" => "&&",
                "or" => "||",
                "not" => "!",
                "bitand" => "&",
                "bitor" => "|",
                "xor" => "^",
                "compl" => "~",
                "not_eq" => "!=",
                string text => text,
            };

        private bool TryMatch(string text)
        {
            if (CurrentOperator != text)
                return false;

            _index++;
            return true;
        }

        private static int GetPrecedence(string text)
            => text switch
            {
                "||" => 1,
                "&&" => 2,
                "|" => 3,
                "^" => 4,
                "&" => 5,
                "==" or "!=" => 6,
                "<" or ">" or "<=" or ">=" => 7,
                "<<" or ">>" => 8,
                "+" or "-" => 9,
                "*" or "/" or "%" => 10,
                _ => 0,
            };

        private ConditionValue ParseConditional(bool evaluate)
        {
            ConditionValue condition = ParseBinary(1, evaluate);
            if (!TryMatch("?"))
                return condition;

            bool isTrue = condition.Bits != 0;
            ConditionValue whenTrue = ParseConditional(evaluate && isTrue);
            if (!TryMatch(":"))
                Fail("Expected ':' in a preprocessor condition.");
            ConditionValue whenFalse = ParseConditional(evaluate && !isTrue);
            return new ConditionValue((isTrue ? whenTrue : whenFalse).Bits, whenTrue.IsUnsigned || whenFalse.IsUnsigned);
        }

        private ConditionValue ParseBinary(int minimumPrecedence, bool evaluate)
        {
            ConditionValue left = ParseUnary(evaluate);
            while (true)
            {
                string text = CurrentOperator;
                int precedence = GetPrecedence(text);
                if (precedence < minimumPrecedence)
                    return left;

                _index++;
                bool evaluateRight = evaluate && text switch
                {
                    "&&" => left.Bits != 0,
                    "||" => left.Bits == 0,
                    _ => true,
                };
                left = Apply(text, left, ParseBinary(precedence + 1, evaluateRight), evaluateRight);
            }
        }

        private ConditionValue Apply(string text, ConditionValue left, ConditionValue right, bool evaluate)
        {
            long a = left.Bits;
            long b = right.Bits;
            bool isUnsigned = left.IsUnsigned || right.IsUnsigned;

            switch (text)
            {
                case "||": return ConditionValue.FromBoolean(a != 0 || b != 0);
                case "&&": return ConditionValue.FromBoolean(a != 0 && b != 0);
                case "|": return new ConditionValue(a | b, isUnsigned);
                case "^": return new ConditionValue(a ^ b, isUnsigned);
                case "&": return new ConditionValue(a & b, isUnsigned);
                case "==": return ConditionValue.FromBoolean(a == b);
                case "!=": return ConditionValue.FromBoolean(a != b);
                case "<": return ConditionValue.FromBoolean(isUnsigned ? (ulong)a < (ulong)b : a < b);
                case ">": return ConditionValue.FromBoolean(isUnsigned ? (ulong)a > (ulong)b : a > b);
                case "<=": return ConditionValue.FromBoolean(isUnsigned ? (ulong)a <= (ulong)b : a <= b);
                case ">=": return ConditionValue.FromBoolean(isUnsigned ? (ulong)a >= (ulong)b : a >= b);
                case "<<": return new ConditionValue(a << (int)b, left.IsUnsigned);
                case ">>": return new ConditionValue(left.IsUnsigned ? (long)((ulong)a >> (int)b) : a >> (int)b, left.IsUnsigned);
                case "+": return new ConditionValue(unchecked(a + b), isUnsigned);
                case "-": return new ConditionValue(unchecked(a - b), isUnsigned);
                case "*": return new ConditionValue(unchecked(a * b), isUnsigned);
            }

            if (b == 0)
            {
                if (evaluate)
                    Fail("Division by zero in a preprocessor condition.");
                return new ConditionValue(0, isUnsigned);
            }

            if (isUnsigned)
                return new ConditionValue((long)(text == "/" ? (ulong)a / (ulong)b : (ulong)a % (ulong)b), true);

            // The quotient of the smallest value and -1 does not fit
            if (b == -1)
                return new ConditionValue(text == "/" ? unchecked(-a) : 0, false);

            return new ConditionValue(text == "/" ? a / b : a % b, false);
        }

        private ConditionValue ParseUnary(bool evaluate)
        {
            if (TryMatch("!"))
                return ConditionValue.FromBoolean(ParseUnary(evaluate).Bits == 0);

            if (TryMatch("+"))
                return ParseUnary(evaluate);

            if (TryMatch("-"))
            {
                ConditionValue operand = ParseUnary(evaluate);
                return operand with { Bits = unchecked(-operand.Bits) };
            }

            if (TryMatch("~"))
            {
                ConditionValue operand = ParseUnary(evaluate);
                return operand with { Bits = ~operand.Bits };
            }

            if (TryMatch("("))
            {
                ConditionValue value = ParseConditional(evaluate);
                if (!TryMatch(")"))
                    Fail("Expected ')' in a preprocessor condition.");
                return value;
            }

            return ParsePrimary();
        }

        private ConditionValue ParsePrimary()
        {
            if (_index >= tokens.Count)
            {
                Fail("Expected an expression in a preprocessor condition.");
                return default;
            }

            PreprocessingToken token = tokens[_index++];
            switch (token.Kind)
            {
                case PreprocessingTokenKind.Identifier:
                    return ConditionValue.FromBoolean(token.Text == "true");

                case PreprocessingTokenKind.CharacterLiteral:
                    return new ConditionValue(preprocessor.DecodeCharacterLiteral(token.Text, new QuotedLiteral(token.Text), token.Span, out _), false);

                case PreprocessingTokenKind.Number when TryParseInteger(token.Text, out ulong value, out int suffixStart, out bool overflows) &&
                    IsIntegerSuffix(token.Text.AsSpan(suffixStart)):
                    if (overflows)
                        Fail($"Integer constant '{token.Text}' is too large.");
                    return new ConditionValue((long)value, value > long.MaxValue || token.Text.AsSpan(suffixStart).IndexOfAny('u', 'U') >= 0);

                default:
                    Fail($"Unexpected '{token.Text}' in a preprocessor condition.");
                    return default;
            }
        }
    }

    // Module directives

    private PreprocessingToken LexModuleDirectiveToken(bool leadingSpace)
    {
        bool canStart = _atStartOfLine || _afterExportKeyword;
        bool canBeHeader = _afterImportKeyword && !_atStartOfLine;
        _afterExportKeyword = _afterImportKeyword = false;

        if (canBeHeader && TryLexHeaderName(out PreprocessingToken token))
        {
            token.SetLeadingSpace(leadingSpace);
            return token;
        }

        token = LexToken(leadingSpace);
        if (canStart && token.Name is not null && IsModuleKeyword(token.Text))
        {
            token.Flags |= PreprocessingTokenFlags.ModuleKeyword | PreprocessingTokenFlags.NoExpand;
            _afterExportKeyword = token.Text == "export";
            _afterImportKeyword = token.Text == "import";
        }

        return token;
    }

    // A macro after 'import' can expand to the name of a header
    private void TryMakeHeaderName(ref PreprocessingToken token)
    {
        if (!_expansions.TryPeek(out ExpansionFrame? frame))
            return;

        int end = token.Is("<") ? frame.Tokens.FindIndex(frame.Index, static token => token.Is(">")) + 1 : frame.Index;
        if (end == 0 || !TryGetHeaderName([token, .. ExpandIsolated(frame.Tokens.GetRange(frame.Index, end - frame.Index))], out string name, out bool isAngled))
            return;

        frame.Index = end;
        token.Kind = PreprocessingTokenKind.HeaderName;
        token.Text = isAngled ? $"<{name}>" : $"\"{name}\"";
    }

    // These words begin a directive only when what follows them on the line fits one
    private bool IsModuleKeyword(string text)
    {
        if (text is not ("import" or "module" or "export"))
            return false;

        int savedPosition = _position;
        SkipHorizontalTrivia();
        bool isName = IdentifierPartWidth(_position, isStart: true) != 0;
        bool isKeyword = text switch
        {
            "export" => isName && LexToken(leadingSpace: false).Text is ("import" or "module") and string next && IsModuleKeyword(next),
            "import" => isName || Current is '<' or '"' || (Current == ':' && CharAt(_position + 1) != ':'),
            _ => isName || Current == ';' || (Current == ':' && CharAt(_position + 1) != ':'),
        };
        _position = savedPosition;
        return isKeyword;
    }

    // Token scanning

    private PreprocessingToken LexToken(bool leadingSpace)
    {
        int start = _position;
        PreprocessingTokenKind kind = ScanToken(out string? text, out ushort punctuatorKind);
        ReadOnlySpan<char> spelling = _text.AsSpan(start, _position - start);
        PreprocessingName? name = null;

        if (kind == PreprocessingTokenKind.Identifier)
        {
            name = _needsCleaning ? GetName(CleanSpelling(spelling, decodeNames: true)) : GetName(spelling);
            text = name.Text;
            if (_dialect.TryGetAlternativeToken(text, out punctuatorKind))
            {
                kind = PreprocessingTokenKind.Punctuator;
                name = null;
            }
        }
        else
            text ??= _needsCleaning ? CleanSpelling(spelling, decodeNames: false) : spelling.ToString();

        return new PreprocessingToken
        {
            Kind = kind,
            Flags = leadingSpace ? PreprocessingTokenFlags.LeadingSpace : PreprocessingTokenFlags.None,
            PunctuatorKind = punctuatorKind,
            Span = new TextSpan(start, _position - start),
            Text = text,
            Name = name,
        };
    }

    private PreprocessingTokenKind ScanToken(out string? text, out ushort punctuatorKind)
    {
        text = null;
        punctuatorKind = 0;
        _needsCleaning = false;

        char ch = Current;
        if (IdentifierPartWidth(_position, isStart: true) != 0)
        {
            int start = _position;
            ScanIdentifier();
            return Current is '"' or '\'' && TryScanPrefixedLiteral(start, out PreprocessingTokenKind kind) ? kind : PreprocessingTokenKind.Identifier;
        }

        if (char.IsAsciiDigit(ch) || (ch == '.' && char.IsAsciiDigit(CharAt(SkipLineContinuations(_position + 1)))))
        {
            ScanNumber();
            return PreprocessingTokenKind.Number;
        }

        if (ch is '"' or '\'')
            return ScanQuotedLiteral(ch);

        if (TryScanPunctuator(out text, out punctuatorKind))
            return PreprocessingTokenKind.Punctuator;

        _position += char.IsHighSurrogate(ch) && char.IsLowSurrogate(CharAt(_position + 1)) ? 2 : 1;
        return PreprocessingTokenKind.Other;
    }

    private bool TryScanPunctuator(out string? text, out ushort kind)
    {
        Span<char> buffer = stackalloc char[MaxPunctuatorLength];
        Span<int> ends = stackalloc int[MaxPunctuatorLength];
        int count = 0;
        for (int index = _position; count < MaxPunctuatorLength; count++)
        {
            index = SkipLineContinuations(index);
            if (!IsPunctuatorCharacter(CharAt(index)))
                break;
            buffer[count] = CharAt(index++);
            ends[count] = index;
        }

        // Splitting <:: keeps a scope qualifier usable as the first template argument
        if (_dialect.IsCpp && count >= 3 && buffer[..3].SequenceEqual("<::") && (count == 3 || buffer[3] is not (':' or '>')))
            count = 1;

        for (; count > 0; count--)
        {
            if (_dialect.TryGetPunctuator(buffer[..count], out text, out kind))
            {
                _position = ends[count - 1];
                return true;
            }
        }

        text = null;
        kind = 0;
        return false;
    }

    private static bool IsPunctuatorCharacter(char ch)
        => ch is '(' or ')' or '{' or '}' or '[' or ']' or ';' or ':' or ',' or '.' or '?' or '#' or
            '+' or '-' or '*' or '/' or '%' or '&' or '|' or '^' or '~' or '!' or '=' or '<' or '>';

    private void ScanIdentifier()
    {
        while (true)
        {
            while (_position < _text.Length && IsAsciiIdentifierPart(_text[_position]))
                _position++;

            int next = SkipLineContinuations(_position);
            int width = IdentifierPartWidth(next, isStart: false);
            if (width == 0)
                return;

            _needsCleaning |= next != _position || CharAt(next) == '\\';
            _position = next + width;
        }
    }

    private void ScanNumber()
    {
        char previous = '\0';
        while (true)
        {
            int next = SkipLineContinuations(_position);
            char ch = CharAt(next);
            int width;
            if (ch == '.' || (ch is '+' or '-' && previous is 'e' or 'E' or 'p' or 'P'))
                width = 1;
            else if (ch == '\'' && IsAsciiIdentifierPart(CharAt(next + 1)))
                width = 2;
            else
                width = IdentifierPartWidth(next, isStart: false);

            if (width == 0)
                return;

            _needsCleaning |= next != _position;
            previous = CharAt(next + width - 1);
            _position = next + width;
        }
    }

    private bool TryScanPrefixedLiteral(int start, out PreprocessingTokenKind kind)
    {
        kind = default;
        ReadOnlySpan<char> prefix = _text.AsSpan(start, _position - start);
        bool isRaw = _dialect.IsCpp && Current == '"' && prefix[^1] == 'R';
        if (isRaw)
            prefix = prefix[..^1];

        if (prefix is not ("L" or "u8" or "u" or "U") && !(isRaw && prefix.IsEmpty))
            return false;

        kind = isRaw ? ScanRawString() : ScanQuotedLiteral(Current);
        return true;
    }

    private PreprocessingTokenKind ScanQuotedLiteral(char quote)
    {
        _position++;
        while (true)
        {
            int length = _text.AsSpan(_position).IndexOfAny([quote, '\\', '\r', '\n']);
            if (length < 0)
            {
                _position = _text.Length;
                return PreprocessingTokenKind.Other;
            }

            _position += length;
            if (IsLineBreak(Current))
                return PreprocessingTokenKind.Other;

            if (Current == quote)
            {
                _position++;
                ScanLiteralSuffix();
                return quote == '"' ? PreprocessingTokenKind.StringLiteral : PreprocessingTokenKind.CharacterLiteral;
            }

            if (IsLineContinuation(_position))
            {
                _position = SkipLineContinuations(_position);
                _needsCleaning = true;
                continue;
            }

            int escaped = SkipLineContinuations(_position + 1);
            _needsCleaning |= escaped != _position + 1;
            _position = IsLineBreak(CharAt(escaped)) ? escaped : Math.Min(escaped + 1, _text.Length);
        }
    }

    private PreprocessingTokenKind ScanRawString()
    {
        int delimiterStart = _position + 1;
        int open = delimiterStart;
        while (CharAt(open) is not ('\0' or '(' or ')' or '\\' or '"' or ' ' or '\t' or '\v' or '\f' or '\r' or '\n'))
            open++;

        if (CharAt(open) != '(' || open - delimiterStart > MaxRawDelimiterLength)
        {
            ScanQuotedLiteral('"');
            return PreprocessingTokenKind.Other;
        }

        string terminator = $"){_text.AsSpan(delimiterStart, open - delimiterStart)}\"";
        int end = _text.IndexOf(terminator, open + 1, StringComparison.Ordinal);
        if (end < 0)
        {
            _position = _text.Length;
            return PreprocessingTokenKind.Other;
        }

        _position = end + terminator.Length;
        ScanLiteralSuffix();
        _needsCleaning = false;
        return PreprocessingTokenKind.StringLiteral;
    }

    private void ScanLiteralSuffix()
    {
        if (!_dialect.IsCpp || IdentifierPartWidth(_position, isStart: true) == 0)
            return;

        int start = _position;
        bool neededCleaning = _needsCleaning;
        ScanIdentifier();

        // A macro written right after a literal, as in "%"PRId64, is meant to expand
        if (_text[start] != '_' && _nameLookup.TryGetValue(_text.AsSpan(start, _position - start), out PreprocessingName? name) && name.Macro is not null)
        {
            _position = start;
            _needsCleaning = neededCleaning;
        }
    }

    private string CleanSpelling(ReadOnlySpan<char> spelling, bool decodeNames)
    {
        var builder = new StringBuilder(spelling.Length);
        for (int i = 0; i < spelling.Length;)
        {
            if (spelling[i] == '\\' && i + 1 < spelling.Length && IsLineBreak(spelling[i + 1]))
            {
                i += spelling[i + 1] == '\r' && i + 2 < spelling.Length && spelling[i + 2] == '\n' ? 3 : 2;
                continue;
            }

            if (decodeNames && spelling[i] == '\\')
            {
                i += UniversalCharacterNameWidth(spelling[i..], out int scalar);
                builder.Append(char.ConvertFromUtf32(scalar));
                continue;
            }

            builder.Append(spelling[i++]);
        }

        return builder.ToString();
    }

    // Characters

    private char Current => CharAt(_position);

    private char CharAt(int index)
        => (uint)index < (uint)_text.Length ? _text[index] : '\0';

    private bool IsLineContinuation(int index)
        => CharAt(index) == '\\' && IsLineBreak(CharAt(index + 1));

    private int SkipLineContinuations(int index)
    {
        while (IsLineContinuation(index))
            index += 1 + LineBreakLength(index + 1);
        return index;
    }

    private int LineBreakLength(int index)
        => CharAt(index) == '\r' && CharAt(index + 1) == '\n' ? 2 : 1;

    private static bool IsLineBreak(char ch)
        => ch is '\r' or '\n';

    private static bool IsAsciiIdentifierPart(char ch)
        => char.IsAsciiLetterOrDigit(ch) || ch == '_';

    private static bool IsIdentifierPart(Rune rune, bool isStart)
        => rune.Value == '_' || Rune.GetUnicodeCategory(rune) switch
        {
            UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter or
            UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.LetterNumber => true,
            UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.DecimalDigitNumber or
            UnicodeCategory.ConnectorPunctuation => !isStart,
            _ => false,
        };

    private int IdentifierPartWidth(int index, bool isStart)
        => IdentifierPartWidth(_text.AsSpan(Math.Min(index, _text.Length)), isStart);

    private int IdentifierPartWidth(ReadOnlySpan<char> text, bool isStart)
    {
        if (text.IsEmpty)
            return 0;

        char ch = text[0];
        if (ch == '\\')
        {
            int width = UniversalCharacterNameWidth(text, out int scalar);
            return width != 0 && IsIdentifierPart(new Rune(scalar), isStart) ? width : 0;
        }

        if (char.IsAscii(ch))
            return ch == '_' || char.IsAsciiLetter(ch) || (!isStart && char.IsAsciiDigit(ch)) ? 1 : 0;

        return Rune.DecodeFromUtf16(text, out Rune rune, out int consumed) == System.Buffers.OperationStatus.Done && IsIdentifierPart(rune, isStart) ? consumed : 0;
    }

    private int IdentifierWidth(ReadOnlySpan<char> text)
    {
        int length = 0;
        int width;
        while ((width = IdentifierPartWidth(text[length..], isStart: length == 0)) != 0)
            length += width;
        return length;
    }

    private int UniversalCharacterNameWidth(ReadOnlySpan<char> text, out int scalar)
    {
        scalar = 0;
        if (text.Length < 2 || text[0] != '\\' || text[1] is not ('u' or 'U'))
            return 0;

        ReadOnlySpan<char> digits = text[2..];
        int width;
        if (_dialect.IsCpp && text[1] == 'u' && digits.StartsWith("{"))
        {
            int close = digits.IndexOf('}');
            if (close < 0)
                return 0;
            digits = digits[1..close];
            width = close + 3;
        }
        else
        {
            int count = text[1] == 'u' ? 4 : 8;
            if (digits.Length < count)
                return 0;
            digits = digits[..count];
            width = count + 2;
        }

        return int.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out scalar) && Rune.IsValid(scalar) ? width : 0;
    }

    // Literal values

    public static bool TryParseInteger(ReadOnlySpan<char> text, out ulong value, out int suffixStart, out bool overflows)
    {
        value = 0;
        overflows = false;
        uint radix = 10;
        int index = 0;
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            radix = 16;
            index = 2;
        }
        else if (text.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
        {
            radix = 2;
            index = 2;
        }
        else if (text.StartsWith("0"))
            radix = 8;

        int digitsStart = index;
        for (; index < text.Length; index++)
        {
            char ch = text[index];
            if (ch == '\'' && index > digitsStart)
                continue;

            if (!char.IsAsciiHexDigit(ch) || HexValue(ch) >= radix)
                break;

            UInt128 next = (UInt128)value * radix + HexValue(ch);
            overflows |= next > ulong.MaxValue;
            value = (ulong)next;
        }

        suffixStart = index;
        return index != digitsStart;
    }

    public static bool IsIntegerSuffix(ReadOnlySpan<char> suffix)
    {
        if (suffix.StartsWith("u", StringComparison.OrdinalIgnoreCase))
            suffix = suffix[1..];
        else if (suffix.EndsWith("u", StringComparison.OrdinalIgnoreCase))
            suffix = suffix[..^1];

        return suffix is "" or "l" or "L" or "ll" or "LL" or "z" or "Z";
    }

    private static uint HexValue(char ch)
        => (uint)(char.IsAsciiDigit(ch) ? ch - '0' : (ch | 0x20) - 'a' + 10);

    /// <summary>Decodes the contents of a literal to UTF-16, with the bytes of a narrow one kept as <see cref="NarrowStringEncoding"/> does</summary>
    public string DecodeQuotedLiteral(string text, in QuotedLiteral literal, TextSpan span)
    {
        int contentStart = literal.ContentStart;
        ReadOnlySpan<char> content = text.AsSpan(contentStart, literal.ContentEnd - contentStart);
        if (literal.IsRaw)
            return content.ToString().Replace("\r\n", "\n").Replace('\r', '\n');

        if (!content.Contains('\\'))
            return content.ToString();

        var builder = new StringBuilder(content.Length);
        for (int index = 0; index < content.Length;)
        {
            if (content[index] != '\\')
            {
                builder.Append(content[index++]);
                continue;
            }

            int start = index++;
            char escape = index < content.Length ? content[index++] : '\0';
            switch (escape)
            {
                case '\\' or '\'' or '"' or '?': builder.Append(escape); continue;
                case 'a': builder.Append('\a'); continue;
                case 'b': builder.Append('\b'); continue;
                case 'e' or 'E': builder.Append('\e'); continue;
                case 'f': builder.Append('\f'); continue;
                case 'n': builder.Append('\n'); continue;
                case 'r': builder.Append('\r'); continue;
                case 't': builder.Append('\t'); continue;
                case 'v': builder.Append('\v'); continue;

                case 'u' or 'U':
                    int width = UniversalCharacterNameWidth(content[start..], out int scalar);
                    if (width == 0)
                        Error(EscapeSpan(start, index), "Invalid universal character name.");
                    else
                        builder.Append(char.ConvertFromUtf32(scalar));
                    index = start + Math.Max(width, 2);
                    continue;

                case 'N' when _dialect.IsCpp:
                    index += content[index..].StartsWith("{") ? content[index..].IndexOf('}') + 1 : 0;
                    Error(EscapeSpan(start, index), "Named character escapes are not supported.");
                    continue;

                case 'x' or (>= '0' and <= '7'):
                case 'o' when _dialect.IsCpp:
                    break;

                default:
                    Warning(EscapeSpan(start, index), "Unknown escape sequence.");
                    builder.Append(escape);
                    continue;
            }

            uint radix = escape == 'x' ? 16u : 8u;
            bool isDelimited = _dialect.IsCpp && escape is 'x' or 'o' && index < content.Length && content[index] == '{';
            if (isDelimited)
                index++;
            else if (escape == 'o')
            {
                Error(EscapeSpan(start, index), "Expected '{' after \\o escape.");
                continue;
            }
            else if (escape != 'x')
                index--;

            int digitsStart = index;
            int digitsEnd = isDelimited || escape == 'x' ? content.Length : Math.Min(index + 3, content.Length);
            uint value = 0;
            bool overflows = false;
            for (; index < digitsEnd && char.IsAsciiHexDigit(content[index]) && HexValue(content[index]) < radix; index++)
            {
                overflows |= value > uint.MaxValue / radix;
                value = unchecked(value * radix + HexValue(content[index]));
            }

            if (index == digitsStart || (isDelimited && (index >= content.Length || content[index++] != '}')))
            {
                Error(EscapeSpan(start, index), $"Expected {(radix == 16 ? "hexadecimal" : "octal")} digits after \\{escape} escape.");
                continue;
            }

            AppendCodeUnit(builder, literal.Encoding, value, overflows, EscapeSpan(start, index));
        }

        return builder.ToString();

        // The spelling lines up with the source only when nothing was removed from it
        TextSpan EscapeSpan(int start, int end)
            => span.Length == text.Length ? new TextSpan(span.Start + contentStart + start, end - start) : span;
    }

    private void AppendCodeUnit(StringBuilder builder, LiteralEncoding encoding, uint value, bool overflows, TextSpan span)
    {
        uint limit = encoding switch
        {
            LiteralEncoding.Ordinary or LiteralEncoding.Utf8 => 0xFF,
            LiteralEncoding.Utf16 => 0xFFFF,
            _ => 0x10FFFF,
        };
        if (overflows || value > limit)
            Error(span, "Escape sequence is out of range for the character type.");
        else if (limit == 0xFF)
            builder.Append(NarrowStringEncoding.EncodeByte((int)value));
        else if (value > 0xFFFF)
            builder.Append(char.ConvertFromUtf32((int)value));
        else
            builder.Append((char)value);
    }

    /// <summary>Gets the code unit a character literal stands for, or the combined value of a multicharacter one</summary>
    public int DecodeCharacterLiteral(string text, in QuotedLiteral literal, TextSpan span, out bool isMulticharacter)
    {
        isMulticharacter = false;
        string content = DecodeQuotedLiteral(text, literal, span);
        if (content.Length == 0)
        {
            if (literal.ContentStart == literal.ContentEnd)
                Error(span, "Empty character literal.");
            return 0;
        }

        if (literal.Encoding == LiteralEncoding.Ordinary)
        {
            byte[] bytes = NarrowStringEncoding.GetBytes(content);
            isMulticharacter = bytes.Length > 1;
            if (!isMulticharacter)
                return _isCharUnsigned ? bytes[0] : (sbyte)bytes[0];
            if (bytes.Length > 4)
                Warning(span, "Character literal is too long for its type.");

            int value = 0;
            foreach (byte unit in bytes)
                value = unchecked((value << 8) | unit);
            return value;
        }

        bool isSingle = literal.Encoding switch
        {
            LiteralEncoding.Utf8 => NarrowStringEncoding.GetByteCount(content) == 1,
            LiteralEncoding.Utf16 => content.Length == 1,
            _ => content.Length == 1 || (content.Length == 2 && char.IsSurrogatePair(content, 0)),
        };
        if (!isSingle)
        {
            Error(span, "Character literal does not fit in one code unit.");
            return 0;
        }

        return literal.Encoding == LiteralEncoding.Utf8 ? NarrowStringEncoding.GetBytes(content)[0]
            : content.Length == 2 ? char.ConvertToUtf32(content, 0)
            : content[0];
    }

    public static string DescribeInvalidToken(string text)
        => text.Contains('"') ? (text.Contains("R\"") ? "Malformed or unterminated raw string literal." : "Unterminated string literal.")
            : text.Contains('\'') ? "Unterminated character literal."
            : $"Unexpected character '{text}'.";

    // Diagnostics

    public void Error(TextSpan span, string message)
        => _diagnostics.Add(SyntaxDiagnostic.Error(message, span));

    public void Warning(TextSpan span, string message)
        => _diagnostics.Add(SyntaxDiagnostic.Warning(message, span));
}
