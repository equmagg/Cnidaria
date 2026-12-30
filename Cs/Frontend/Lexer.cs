using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;

namespace Cnidaria.Cs
{
    // Diagnostics and lexical primitives

    public enum TriviaKind
    {
        WhitespaceTrivia,
        EndOfLineTrivia,
        SingleLineCommentTrivia,
        MultiLineCommentTrivia,
        SingleLineDocCommentTrivia,
        MultiLineDocCommentTrivia,
        PreprocessorDirectiveTrivia,
        DisabledTextTrivia,

        SkippedTokensTrivia
    }

    /// <summary>An active #pragma warning directive; no ids means every warning</summary>
    public readonly struct PragmaWarningDirective
    {
        public readonly int Position;
        public readonly bool IsDisable;
        public readonly ImmutableArray<string> Ids;

        public PragmaWarningDirective(int position, bool isDisable, ImmutableArray<string> ids)
        {
            Position = position;
            IsDisable = isDisable;
            Ids = ids;
        }
    }

    ///<summary>Stores a lexer or parser diagnostic at a source position</summary>
    public readonly struct SyntaxDiagnostic : IDiagnostic
    {
        public readonly int Index;
        public readonly string Message { get; }
        public DiagnosticSeverity Severity => DiagnosticSeverity.Error;
        public TextSpan Position => new TextSpan(Index, 1);

        public SyntaxDiagnostic(int position, string message)
        {
            Index = position;
            Message = message;
        }
        public override string ToString() => $"{Index}: {Message}";
        public string ToString(string source) => $"{GetLineNumber(source, Index)}: {Message}";
        public string GetMessage() => $"Parser error: {this.ToString()}";
        public string GetMessage(string source) => $"Parser error: {this.ToString(source)}";
        public static int GetLineNumber(string text, int index)
        {
            if (text == null)
                throw new ArgumentNullException(nameof(text));

            if ((uint)index > (uint)text.Length)
                throw new ArgumentOutOfRangeException(nameof(index));

            int line = 1;

            for (int i = 0; i < index; i++)
            {
                char c = text[i];

                if (c == '\n')
                {
                    line++;
                }
                else if (c == '\r')
                {
                    line++;

                    if (i + 1 < index && text[i + 1] == '\n')
                        i++;
                }
            }

            return line;
        }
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
        public readonly string? ValueText; // Decoded identifier text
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
            LeadingTrivia = leadingTrivia ?? Array.Empty<SyntaxTrivia>();
            TrailingTrivia = trailingTrivia ?? Array.Empty<SyntaxTrivia>();
        }

        public string GetText(string source) => source.Substring(Span.Start, Span.Length);
        public override string ToString() => $"{Kind} {Span}";
    }
    ///<summary>Controls trivia retention and conditional compilation symbols</summary>
    public sealed class LexerOptions
    {
        public bool IncludeTrivia { get; set; } = true;

        ///<summary>Target pointer size used for architecture symbols</summary>
        public int TargetPointerSize { get; set; } = IntPtr.Size;

        ///<summary>Initial conditional compilation symbols</summary>
        public HashSet<string> PreprocessorSymbols { get; } = new HashSet<string>(StringComparer.Ordinal);

        ///<summary>Accepts verbatim identifiers that start with '&lt;&gt;', which user code cannot spell</summary>
        internal bool AllowGeneratedNames { get; init; }
    }
    // Keyword, operator and precedence tables

    internal static partial class SyntaxFacts
    {
        public static int GetUnaryOperatorPrecedence(SyntaxKind kind) => kind switch
        {
            SyntaxKind.PlusPlusToken => 12,
            SyntaxKind.MinusMinusToken => 12,

            SyntaxKind.PlusToken => 12,
            SyntaxKind.MinusToken => 12,
            SyntaxKind.ExclamationToken => 12,
            SyntaxKind.TildeToken => 12,

            SyntaxKind.CaretToken => 12,

            SyntaxKind.AmpersandToken => 12,
            SyntaxKind.AsteriskToken => 12,

            SyntaxKind.RefKeyword => 12,

            _ => 0
        };

        public static int GetBinaryOperatorPrecedence(SyntaxKind kind) => kind switch
        {
            // Multiplicative operators
            SyntaxKind.AsteriskToken => 10,
            SyntaxKind.SlashToken => 10,
            SyntaxKind.PercentToken => 10,

            // Additive operators
            SyntaxKind.PlusToken => 9,
            SyntaxKind.MinusToken => 9,

            // Shift operators
            SyntaxKind.LessThanLessThanToken => 8,
            SyntaxKind.GreaterThanGreaterThanToken => 8,
            SyntaxKind.GreaterThanGreaterThanGreaterThanToken => 8,

            // Relational and type testing operators
            SyntaxKind.LessThanToken => 7,
            SyntaxKind.LessThanEqualsToken => 7,
            SyntaxKind.GreaterThanToken => 7,
            SyntaxKind.GreaterThanEqualsToken => 7,
            SyntaxKind.IsKeyword => 7,
            SyntaxKind.AsKeyword => 7,

            // Equality operators
            SyntaxKind.EqualsEqualsToken => 6,
            SyntaxKind.ExclamationEqualsToken => 6,

            // Bitwise operators
            SyntaxKind.AmpersandToken => 5,
            SyntaxKind.CaretToken => 4,
            SyntaxKind.BarToken => 3,

            // Logical operators
            SyntaxKind.AmpersandAmpersandToken => 2,
            SyntaxKind.BarBarToken => 1,

            _ => 0
        };

    }
    internal static partial class SyntaxFacts
    {
        public static readonly Dictionary<string, SyntaxKind> ReservedKeywords = new(StringComparer.Ordinal)
        {
            // Reserved keywords
            ["abstract"] = SyntaxKind.AbstractKeyword,
            ["as"] = SyntaxKind.AsKeyword,
            ["base"] = SyntaxKind.BaseKeyword,
            ["bool"] = SyntaxKind.BoolKeyword,
            ["break"] = SyntaxKind.BreakKeyword,
            ["byte"] = SyntaxKind.ByteKeyword,
            ["case"] = SyntaxKind.CaseKeyword,
            ["catch"] = SyntaxKind.CatchKeyword,
            ["char"] = SyntaxKind.CharKeyword,
            ["checked"] = SyntaxKind.CheckedKeyword,
            ["class"] = SyntaxKind.ClassKeyword,
            ["const"] = SyntaxKind.ConstKeyword,
            ["continue"] = SyntaxKind.ContinueKeyword,
            ["decimal"] = SyntaxKind.DecimalKeyword,
            ["default"] = SyntaxKind.DefaultKeyword,
            ["delegate"] = SyntaxKind.DelegateKeyword,
            ["do"] = SyntaxKind.DoKeyword,
            ["double"] = SyntaxKind.DoubleKeyword,
            ["else"] = SyntaxKind.ElseKeyword,
            ["enum"] = SyntaxKind.EnumKeyword,
            ["event"] = SyntaxKind.EventKeyword,
            ["explicit"] = SyntaxKind.ExplicitKeyword,
            ["extern"] = SyntaxKind.ExternKeyword,
            ["false"] = SyntaxKind.FalseKeyword,
            ["finally"] = SyntaxKind.FinallyKeyword,
            ["fixed"] = SyntaxKind.FixedKeyword,
            ["float"] = SyntaxKind.FloatKeyword,
            ["for"] = SyntaxKind.ForKeyword,
            ["foreach"] = SyntaxKind.ForEachKeyword,
            ["goto"] = SyntaxKind.GotoKeyword,
            ["if"] = SyntaxKind.IfKeyword,
            ["implicit"] = SyntaxKind.ImplicitKeyword,
            ["in"] = SyntaxKind.InKeyword,
            ["int"] = SyntaxKind.IntKeyword,
            ["interface"] = SyntaxKind.InterfaceKeyword,
            ["internal"] = SyntaxKind.InternalKeyword,
            ["is"] = SyntaxKind.IsKeyword,
            ["lock"] = SyntaxKind.LockKeyword,
            ["long"] = SyntaxKind.LongKeyword,
            ["namespace"] = SyntaxKind.NamespaceKeyword,
            ["new"] = SyntaxKind.NewKeyword,
            ["null"] = SyntaxKind.NullKeyword,
            ["object"] = SyntaxKind.ObjectKeyword,
            ["operator"] = SyntaxKind.OperatorKeyword,
            ["out"] = SyntaxKind.OutKeyword,
            ["override"] = SyntaxKind.OverrideKeyword,
            ["params"] = SyntaxKind.ParamsKeyword,
            ["private"] = SyntaxKind.PrivateKeyword,
            ["protected"] = SyntaxKind.ProtectedKeyword,
            ["public"] = SyntaxKind.PublicKeyword,
            ["readonly"] = SyntaxKind.ReadOnlyKeyword,
            ["ref"] = SyntaxKind.RefKeyword,
            ["return"] = SyntaxKind.ReturnKeyword,
            ["sbyte"] = SyntaxKind.SByteKeyword,
            ["sealed"] = SyntaxKind.SealedKeyword,
            ["short"] = SyntaxKind.ShortKeyword,
            ["sizeof"] = SyntaxKind.SizeOfKeyword,
            ["stackalloc"] = SyntaxKind.StackAllocKeyword,
            ["static"] = SyntaxKind.StaticKeyword,
            ["string"] = SyntaxKind.StringKeyword,
            ["struct"] = SyntaxKind.StructKeyword,
            ["switch"] = SyntaxKind.SwitchKeyword,
            ["this"] = SyntaxKind.ThisKeyword,
            ["throw"] = SyntaxKind.ThrowKeyword,
            ["true"] = SyntaxKind.TrueKeyword,
            ["try"] = SyntaxKind.TryKeyword,
            ["typeof"] = SyntaxKind.TypeOfKeyword,
            ["uint"] = SyntaxKind.UIntKeyword,
            ["ulong"] = SyntaxKind.ULongKeyword,
            ["unchecked"] = SyntaxKind.UncheckedKeyword,
            ["unsafe"] = SyntaxKind.UnsafeKeyword,
            ["ushort"] = SyntaxKind.UShortKeyword,
            ["using"] = SyntaxKind.UsingKeyword,
            ["virtual"] = SyntaxKind.VirtualKeyword,
            ["void"] = SyntaxKind.VoidKeyword,
            ["volatile"] = SyntaxKind.VolatileKeyword,
            ["while"] = SyntaxKind.WhileKeyword,
        };

        public static readonly Dictionary<string, SyntaxKind> ContextualKeywords = new(StringComparer.Ordinal)
        {
            // Contextual keywords
            ["add"] = SyntaxKind.AddKeyword,
            ["allows"] = SyntaxKind.AllowsKeyword,
            ["alias"] = SyntaxKind.AliasKeyword,
            ["and"] = SyntaxKind.AndKeyword,
            ["ascending"] = SyntaxKind.AscendingKeyword,
            ["async"] = SyntaxKind.AsyncKeyword,
            ["await"] = SyntaxKind.AwaitKeyword,
            ["assembly"] = SyntaxKind.AssemblyKeyword,
            ["by"] = SyntaxKind.ByKeyword,
            ["descending"] = SyntaxKind.DescendingKeyword,
            ["equals"] = SyntaxKind.EqualsKeyword,
            ["extension"] = SyntaxKind.ExtensionKeyword,
            ["field"] = SyntaxKind.FieldKeyword,
            ["file"] = SyntaxKind.FileKeyword,
            ["from"] = SyntaxKind.FromKeyword,
            ["get"] = SyntaxKind.GetKeyword,
            ["global"] = SyntaxKind.GlobalKeyword,
            ["group"] = SyntaxKind.GroupKeyword,
            ["init"] = SyntaxKind.InitKeyword,
            ["into"] = SyntaxKind.IntoKeyword,
            ["join"] = SyntaxKind.JoinKeyword,
            ["type"] = SyntaxKind.TypeKeyword,
            ["let"] = SyntaxKind.LetKeyword,
            ["managed"] = SyntaxKind.ManagedKeyword,
            ["method"] = SyntaxKind.MethodKeyword,
            ["module"] = SyntaxKind.ModuleKeyword,
            ["nameof"] = SyntaxKind.NameOfKeyword,
            ["not"] = SyntaxKind.NotKeyword,
            ["on"] = SyntaxKind.OnKeyword,
            ["or"] = SyntaxKind.OrKeyword,
            ["orderby"] = SyntaxKind.OrderByKeyword,
            ["param"] = SyntaxKind.ParamKeyword,
            ["partial"] = SyntaxKind.PartialKeyword,
            ["property"] = SyntaxKind.PropertyKeyword,
            ["record"] = SyntaxKind.RecordKeyword,
            ["remove"] = SyntaxKind.RemoveKeyword,
            ["required"] = SyntaxKind.RequiredKeyword,
            ["scoped"] = SyntaxKind.ScopedKeyword,
            ["select"] = SyntaxKind.SelectKeyword,
            ["set"] = SyntaxKind.SetKeyword,
            ["unmanaged"] = SyntaxKind.UnmanagedKeyword,
            ["var"] = SyntaxKind.VarKeyword,
            ["when"] = SyntaxKind.WhenKeyword,
            ["where"] = SyntaxKind.WhereKeyword,
            ["with"] = SyntaxKind.WithKeyword,
            ["yield"] = SyntaxKind.YieldKeyword,
        };
        public static readonly Dictionary<string, SyntaxKind> PreprocessorKeywords = new(StringComparer.Ordinal)
        {
            ["if"] = SyntaxKind.IfKeyword,
            ["elif"] = SyntaxKind.ElifKeyword,
            ["else"] = SyntaxKind.ElseKeyword,
            ["endif"] = SyntaxKind.EndIfKeyword,
            ["define"] = SyntaxKind.DefineKeyword,
            ["undef"] = SyntaxKind.UndefKeyword,
            ["warning"] = SyntaxKind.WarningKeyword,
            ["error"] = SyntaxKind.ErrorKeyword,
            ["region"] = SyntaxKind.RegionKeyword,
            ["endregion"] = SyntaxKind.EndRegionKeyword,
            ["line"] = SyntaxKind.LineKeyword,
            ["pragma"] = SyntaxKind.PragmaKeyword,
            ["nullable"] = SyntaxKind.NullableKeyword,
            ["load"] = SyntaxKind.LoadKeyword,
            ["r"] = SyntaxKind.ReferenceKeyword,
            ["reference"] = SyntaxKind.ReferenceKeyword,
            ["hidden"] = SyntaxKind.HiddenKeyword,
            ["checksum"] = SyntaxKind.ChecksumKeyword,
            ["disable"] = SyntaxKind.DisableKeyword,
            ["restore"] = SyntaxKind.RestoreKeyword,
            ["enable"] = SyntaxKind.EnableKeyword,
            ["warnings"] = SyntaxKind.WarningsKeyword,
            ["annotations"] = SyntaxKind.AnnotationsKeyword,
        };

        // Operators are ordered by longest match
        public static readonly (string Text, SyntaxKind Kind)[] Operators =
        {

            (">>>=", SyntaxKind.GreaterThanGreaterThanGreaterThanEqualsToken),
            ("??=",  SyntaxKind.QuestionQuestionEqualsToken),


            (">>>",  SyntaxKind.GreaterThanGreaterThanGreaterThanToken),
            ("<<=",  SyntaxKind.LessThanLessThanEqualsToken),
            (">>=",  SyntaxKind.GreaterThanGreaterThanEqualsToken),
            ("=>",   SyntaxKind.EqualsGreaterThanToken),
            ("->",   SyntaxKind.MinusGreaterThanToken),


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

            ("??", SyntaxKind.QuestionQuestionToken),
            ("..", SyntaxKind.DotDotToken),
            ("::", SyntaxKind.ColonColonToken),


            ("(", SyntaxKind.OpenParenToken),
            (")", SyntaxKind.CloseParenToken),
            ("[", SyntaxKind.OpenBracketToken),
            ("]", SyntaxKind.CloseBracketToken),
            ("{", SyntaxKind.OpenBraceToken),
            ("}", SyntaxKind.CloseBraceToken),

            (".", SyntaxKind.DotToken),
            (",", SyntaxKind.CommaToken),
            (":", SyntaxKind.ColonToken),
            (";", SyntaxKind.SemicolonToken),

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
        => kind >= SyntaxKind.BoolKeyword && kind <= SyntaxKind.ImplicitKeyword;

        public static bool IsContextualKeyword(SyntaxKind kind)
            => kind >= SyntaxKind.YieldKeyword && kind <= SyntaxKind.ExtensionKeyword;

        public static bool IsKeyword(SyntaxKind kind)
            => IsReservedKeyword(kind) || IsContextualKeyword(kind);

        public static bool TryGetPreprocessorKeyword(string identifierValueText, out SyntaxKind kind)
            => PreprocessorKeywords.TryGetValue(identifierValueText, out kind);

        public static bool IsPreprocessorKeyword(SyntaxKind kind)
            => kind == SyntaxKind.IfKeyword ||
               kind == SyntaxKind.ElseKeyword ||
               kind == SyntaxKind.ElifKeyword ||
               kind == SyntaxKind.EndIfKeyword ||
               kind == SyntaxKind.RegionKeyword ||
               kind == SyntaxKind.EndRegionKeyword ||
               kind == SyntaxKind.DefineKeyword ||
               kind == SyntaxKind.UndefKeyword ||
               kind == SyntaxKind.WarningKeyword ||
               kind == SyntaxKind.ErrorKeyword ||
               kind == SyntaxKind.LineKeyword ||
               kind == SyntaxKind.PragmaKeyword ||
               kind == SyntaxKind.HiddenKeyword ||
               kind == SyntaxKind.ChecksumKeyword ||
               kind == SyntaxKind.DisableKeyword ||
               kind == SyntaxKind.RestoreKeyword ||
               kind == SyntaxKind.ReferenceKeyword ||
               kind == SyntaxKind.LoadKeyword ||
               kind == SyntaxKind.NullableKeyword ||
               kind == SyntaxKind.EnableKeyword ||
               kind == SyntaxKind.WarningsKeyword ||
               kind == SyntaxKind.AnnotationsKeyword;
    }
    // Token classification helpers

    public static class CSharpExtensions
    {
        public static SyntaxKind Kind(this SyntaxToken token) => token.Kind;
        public static SyntaxKind ContextualKind(this SyntaxToken token) => token.ContextualKind;

        public static bool IsContextualKeyword(this SyntaxToken token)
            => token.Kind == SyntaxKind.IdentifierToken && SyntaxFacts.IsContextualKeyword(token.ContextualKind);

        public static bool IsReservedKeyword(this SyntaxToken token)
            => SyntaxFacts.IsReservedKeyword(token.Kind);

        public static bool IsKeyword(this SyntaxToken token)
            => token.IsReservedKeyword() || token.IsContextualKeyword();

        public static bool IsPreprocessorKeyword(this SyntaxToken token)
            => SyntaxFacts.IsPreprocessorKeyword(token.Kind);

        public static bool IsNone(this SyntaxToken t) => t.Kind == SyntaxKind.None;
    }
    ///<summary>Produces syntax tokens from the source</summary>
    public sealed class Lexer
    {
        internal enum LexMode
        {
            Normal,
            InterpolatedText,
            InterpolationExpression,
            InterpolationFormat
        }
        private struct InterpolatedState
        {
            public bool IsVerbatim;
            public bool IsRaw;
            public bool IsRawMultiLine;
            public int Dollars;
            public int QuoteCount;
        }
        private readonly struct ModeFrame
        {
            public readonly LexMode Mode;
            public readonly InterpolatedState State;
            public readonly int BraceDepth;

            public ModeFrame(LexMode mode, InterpolatedState state, int braceDepth)
            {
                Mode = mode;
                State = state;
                BraceDepth = braceDepth;
            }
        }

        private readonly Stack<ModeFrame> _modeStack = new();
        private readonly string _text;
        private readonly LexerOptions _options;

        private struct ConditionalFrame
        {
            public bool ParentActive;
            public bool BranchActive;
            public bool AnyBranchTaken;
            public bool ElseSeen;
            public int DirectiveStart;
        }

        private int _pos;
        private bool _atStartOfLine = true;
        private LexMode _mode = LexMode.Normal;
        private InterpolatedState _is;
        private int _interpBraceDepth;
        private bool _seenNonDirectiveToken;
        private bool _reportedUnterminatedPreprocessor;
        private readonly HashSet<string> _preprocessorSymbols;
        private readonly List<ConditionalFrame> _conditionalStack = new();
        public List<SyntaxDiagnostic> Diagnostics { get; } = new List<SyntaxDiagnostic>();
        public List<PragmaWarningDirective> PragmaWarnings { get; } = new List<PragmaWarningDirective>();

        public Lexer(string text, LexerOptions? options = null)
        {
            _text = text ?? string.Empty;
            _options = options ?? new LexerOptions();
            _preprocessorSymbols = new HashSet<string>(_options.PreprocessorSymbols, StringComparer.Ordinal);
            _preprocessorSymbols.Add("FEATURE_MULTITHREADING");

            if (_options.TargetPointerSize == 8)
                _preprocessorSymbols.Add("TARGET_64BIT");
            else if (_options.TargetPointerSize == 4)
                _preprocessorSymbols.Add("TARGET_32BIT");
            else
                Diagnostics.Add(new SyntaxDiagnostic(0, "LexerOptions.TargetPointerSize must be 4 or 8."));
        }
        private void PushFrame()
        {
            _modeStack.Push(new ModeFrame(_mode, _is, _interpBraceDepth));
        }
        private void PopFrameOrNormal()
        {
            if (_modeStack.Count == 0)
            {
                _mode = LexMode.Normal;
                _is = default;
                _interpBraceDepth = 0;
                return;
            }

            var f = _modeStack.Pop();
            _mode = f.Mode;
            _is = f.State;
            _interpBraceDepth = f.BraceDepth;
        }
        public IEnumerable<SyntaxToken> LexAll()
        {
            while (true)
            {
                var t = NextToken();
                yield return t;
                if (t.Kind == SyntaxKind.EndOfFileToken)
                    yield break;
            }
        }

        ///<summary>Returns the next token in the current lexical mode</summary>
        public SyntaxToken NextToken()
        {
            if (_mode == LexMode.InterpolatedText)
                return LexInterpolatedTextToken();

            if (_mode == LexMode.InterpolationExpression)
                return LexInterpolationExpressionToken();

            if (_mode == LexMode.InterpolationFormat)
                return LexInterpolationFormatToken();

            // Directives are evaluated here so the parser only sees active regions
            SyntaxTrivia[] leading = ReadLeadingTriviaAndSkippedText();
            SyntaxTrivia[] trailing = Array.Empty<SyntaxTrivia>();

            // Interpolated strings switch the lexer into a stateful token stream
            if (TryStartInterpolatedString(leading, out var startTok))
            {
                _seenNonDirectiveToken = true;
                return startTok;
            }

            var token = ReadTokenCore(leading);

            if (token.Kind != SyntaxKind.EndOfFileToken)
                _seenNonDirectiveToken = true;
            else
                ReportUnterminatedPreprocessorDirectivesIfNeeded();

            var rawTrailing = ReadTrivia(isLeading: false);
            if (_options.IncludeTrivia)
                trailing = rawTrailing;

            return new SyntaxToken(
                token.Kind,
                token.ContextualKind,
                token.Span,
                token.ValueText,
                token.Value,
                token.LeadingTrivia,
                trailing);
        }
        internal void EnterInterpolationFormat()
        {
            if (_mode == LexMode.InterpolationExpression)
                _mode = LexMode.InterpolationFormat;
        }
        private SyntaxToken LexInterpolationFormatToken()
        {
            int start = _pos;

            if (IsAtEnd())
            {
                Diagnostics.Add(new SyntaxDiagnostic(_pos, "Unterminated interpolation format."));
                _mode = LexMode.Normal;
                return new SyntaxToken(SyntaxKind.InterpolatedStringTextToken, new TextSpan(start, 0), null, null,
                    Array.Empty<SyntaxTrivia>(), Array.Empty<SyntaxTrivia>());
            }

            if (_is.IsRaw)
            {
                // Raw format text ends on a brace run matching the dollar count
                while (!IsAtEnd())
                {
                    char c = Current();

                    if (c == '}')
                    {
                        int run = CountWhileFrom(_pos, '}');
                        if (run >= _is.Dollars)
                        {
                            break;
                        }

                        Diagnostics.Add(new SyntaxDiagnostic(_pos, "Curly braces are not allowed in interpolation format specifier."));
                        _pos++;
                        continue;
                    }

                    if (c == '{')
                    {
                        Diagnostics.Add(new SyntaxDiagnostic(_pos, "Curly braces are not allowed in interpolation format specifier."));
                        _pos++;
                        continue;
                    }

                    if (IsNewLineChar(c))
                    {
                        ConsumeNewLine();
                        continue;
                    }

                    _pos++;
                }
            }
            else
            {
                while (!IsAtEnd())
                {
                    char c = Current();

                    if (c == '}')
                    {
                        // The first unmatched closing brace ends the interpolation
                        break;
                    }

                    if (c == '{')
                    {
                        Diagnostics.Add(new SyntaxDiagnostic(_pos, "Curly braces are not allowed in interpolation format specifier."));
                        _pos++;
                        continue;
                    }

                    if (!_is.IsVerbatim && IsNewLineChar(c))
                    {
                        Diagnostics.Add(new SyntaxDiagnostic(_pos, "Newline in interpolated string format (non-verbatim)."));
                        break;
                    }

                    if (IsNewLineChar(c))
                    {
                        ConsumeNewLine();
                        continue;
                    }

                    _pos++;
                }
            }
            _mode = LexMode.InterpolationExpression;

            var span = new TextSpan(start, _pos - start);
            var raw = _text.AsSpan(span.Start, span.Length);
            string decoded;

            if (_is.IsRaw)
                decoded = raw.ToString();
            else if (_is.IsVerbatim)
                decoded = DecodeInterpolatedVerbatimText(raw);
            else
                decoded = DecodeInterpolatedRegularText(raw);

            return new SyntaxToken(
                SyntaxKind.InterpolatedStringTextToken,
                span,
                decoded,
                decoded,
                Array.Empty<SyntaxTrivia>(), Array.Empty<SyntaxTrivia>());
        }
        private bool TryStartInterpolatedString(SyntaxTrivia[] leadingTrivia, out SyntaxToken token)
        {
            token = default;

            int start = _pos;
            if (IsAtEnd())
                return false;

            if (Current() == '$')
            {
                int dollars = CountWhile('$');

                // Raw interpolated string
                if (Peek(dollars) == '"' && Peek(dollars + 1) == '"' && Peek(dollars + 2) == '"')
                {
                    int quoteCount = CountWhileFrom(_pos + dollars, '"'); // >= 3
                    PushFrame();

                    _is = new InterpolatedState
                    {
                        IsRaw = true,
                        IsVerbatim = false,
                        Dollars = dollars,
                        QuoteCount = quoteCount,
                        IsRawMultiLine = false
                    };

                    int afterOpen = _pos + dollars + quoteCount;

                    // A newline after the opening delimiter selects multiline form
                    int p = afterOpen;
                    while (p < _text.Length && IsWhitespaceButNotNewLine(_text[p]))
                        p++;

                    bool isMulti = (p < _text.Length) && IsNewLineChar(_text[p]);

                    if (isMulti)
                    {
                        _is.IsRawMultiLine = true;

                        _pos = p;
                        ConsumeNewLine();
                    }
                    else
                    {
                        _pos = afterOpen;
                    }

                    _mode = LexMode.InterpolatedText;
                    _interpBraceDepth = 0;

                    token = new SyntaxToken(
                        isMulti ? SyntaxKind.InterpolatedMultiLineRawStringStartToken
                                : SyntaxKind.InterpolatedSingleLineRawStringStartToken,
                        new TextSpan(start, _pos - start),
                        null, null,
                        leadingTrivia,
                        Array.Empty<SyntaxTrivia>());

                    return true;
                }

                // Regular interpolated string
                if (dollars == 1 && Peek(1) == '"')
                {
                    PushFrame();

                    _is = new InterpolatedState
                    {
                        IsRaw = false,
                        IsVerbatim = false,
                        Dollars = 1,
                        QuoteCount = 1
                    };

                    _pos += 2;
                    _mode = LexMode.InterpolatedText;
                    _interpBraceDepth = 0;

                    token = new SyntaxToken(
                        SyntaxKind.InterpolatedStringStartToken,
                        new TextSpan(start, 2),
                        null, null,
                        leadingTrivia,
                        Array.Empty<SyntaxTrivia>());

                    return true;
                }

                // Verbatim interpolated string
                if (dollars == 1 && Peek(1) == '@' && Peek(2) == '"')
                {
                    PushFrame();

                    _is = new InterpolatedState
                    {
                        IsRaw = false,
                        IsVerbatim = true,
                        Dollars = 1,
                        QuoteCount = 1
                    };

                    _pos += 3; // $@"
                    _mode = LexMode.InterpolatedText;
                    _interpBraceDepth = 0;

                    token = new SyntaxToken(
                        SyntaxKind.InterpolatedVerbatimStringStartToken,
                        new TextSpan(start, 3),
                        null, null,
                        leadingTrivia,
                        Array.Empty<SyntaxTrivia>());

                    return true;
                }

                return false;
            }
            // Alternate verbatim interpolation prefix
            if (Current() == '@' && Peek(1) == '$' && Peek(2) == '"')
            {
                PushFrame();

                _is = new InterpolatedState
                {
                    IsRaw = false,
                    IsVerbatim = true,
                    Dollars = 1,
                    QuoteCount = 1
                };

                _pos += 3; // @$"
                _mode = LexMode.InterpolatedText;
                _interpBraceDepth = 0;

                token = new SyntaxToken(
                    SyntaxKind.InterpolatedVerbatimStringStartToken,
                    new TextSpan(start, 3),
                    null, null,
                    leadingTrivia,
                    Array.Empty<SyntaxTrivia>());

                return true;
            }

            return false;
        }
        private SyntaxToken LexInterpolationExpressionToken()
        {
            SyntaxTrivia[] leading = ReadTrivia(isLeading: true);
            if (!_options.IncludeTrivia)
                leading = Array.Empty<SyntaxTrivia>();
            if (_interpBraceDepth == 0 && IsAtInterpolationEndDelimiter())
            {
                int start = _pos;
                int len = _is.IsRaw ? _is.Dollars : 1;
                _pos += len;

                _mode = LexMode.InterpolatedText;
                return new SyntaxToken(SyntaxKind.CloseBraceToken, new TextSpan(start, len), null, null, leading, Array.Empty<SyntaxTrivia>());
            }
            if (TryStartInterpolatedString(leading, out var startTok))
                return startTok;

            var core = ReadTokenCore(leading);

            SyntaxTrivia[] trailing = ReadTrivia(isLeading: false);
            if (!_options.IncludeTrivia)
                trailing = Array.Empty<SyntaxTrivia>();

            var tok = new SyntaxToken(
                core.Kind,
                core.ContextualKind,
                core.Span,
                core.ValueText,
                core.Value,
                core.LeadingTrivia,
                trailing);


            if (tok.Kind == SyntaxKind.OpenBraceToken)
                _interpBraceDepth++;
            else if (tok.Kind == SyntaxKind.CloseBraceToken)
            {
                if (_interpBraceDepth > 0)
                    _interpBraceDepth--;
                else
                {
                    // An unmatched brace is handled by the interpolation boundary check
                }
            }

            return tok;
        }
        private bool IsAtInterpolationEndDelimiter()
        {
            if (IsAtEnd())
                return false;

            if (_is.IsRaw)
            {
                for (int i = 0; i < _is.Dollars; i++)
                {
                    if (Peek(i) != '}')
                        return false;
                }
                return true;
            }

            return Current() == '}';
        }
        private SyntaxToken LexInterpolatedTextToken()
        {
            if (IsAtEnd())
            {
                Diagnostics.Add(new SyntaxDiagnostic(_pos, "Unterminated interpolated string literal."));
                _mode = LexMode.Normal;
                return new SyntaxToken(SyntaxKind.BadToken, new TextSpan(_pos, 0), null, null, Array.Empty<SyntaxTrivia>(), Array.Empty<SyntaxTrivia>());
            }

            if (_is.IsRaw)
                return LexInterpolatedRawTextToken();

            return _is.IsVerbatim ? LexInterpolatedVerbatimTextToken() : LexInterpolatedRegularTextToken();
        }
        private SyntaxToken LexInterpolatedRegularTextToken()
        {
            int start = _pos;

            // Start interpolation expression
            if (Current() == '{' && Peek(1) != '{')
            {
                _pos++;
                _mode = LexMode.InterpolationExpression;
                _interpBraceDepth = 0;

                return new SyntaxToken(SyntaxKind.OpenBraceToken, new TextSpan(start, 1), null, null,
                    Array.Empty<SyntaxTrivia>(), Array.Empty<SyntaxTrivia>());
            }

            // End interpolated string
            if (Current() == '"')
            {
                _pos++; // closing "
                PopFrameOrNormal();

                return new SyntaxToken(SyntaxKind.InterpolatedStringEndToken, new TextSpan(start, _pos - start), null, null,
                    Array.Empty<SyntaxTrivia>(), Array.Empty<SyntaxTrivia>());
            }

            // Scan text until a delimiter or interpolation boundary
            while (!IsAtEnd())
            {
                char c = Current();

                if (c == '"')
                    break;

                if (c == '{')
                {
                    if (Peek(1) == '{')
                    {
                        _pos += 2; // Escaped opening brace
                        continue;
                    }
                    break;
                }

                if (c == '}')
                {
                    if (Peek(1) == '}')
                    {
                        _pos += 2; // Escaped closing brace
                        continue;
                    }

                    // An unmatched closing brace remains recoverable text
                    Diagnostics.Add(new SyntaxDiagnostic(_pos, "Unescaped '}' in interpolated string text."));
                    _pos++;
                    continue;
                }

                // Newlines are consumed only to keep recovery moving
                if (IsNewLineChar(c))
                {
                    Diagnostics.Add(new SyntaxDiagnostic(_pos, "Newline in interpolated string (non-verbatim)."));
                    ConsumeNewLine();
                    continue;
                }

                if (c == '\\')
                {
                    // Preserve regular string escape boundaries
                    _pos++;
                    if (!IsAtEnd())
                    {
                        if (Current() == 'u') { _pos++; ConsumeHexDigits(4); }
                        else if (Current() == 'U') { _pos++; ConsumeHexDigits(8); }
                        else _pos++;
                    }
                    continue;
                }

                _pos++;
            }

            int len = _pos - start;
            if (len == 0)
            {
                // Consume invalid input to prevent a stalled token stream
                _pos++;
                return new SyntaxToken(SyntaxKind.BadToken, new TextSpan(start, 1), null, null, Array.Empty<SyntaxTrivia>(), Array.Empty<SyntaxTrivia>());
            }

            var span = new TextSpan(start, len);
            var raw = _text.AsSpan(span.Start, span.Length);
            var decoded = DecodeInterpolatedRegularText(raw);

            return new SyntaxToken(
                SyntaxKind.InterpolatedStringTextToken,
                span,
                decoded,
                decoded,
                Array.Empty<SyntaxTrivia>(), Array.Empty<SyntaxTrivia>());
        }
        private SyntaxToken LexInterpolatedVerbatimTextToken()
        {
            int start = _pos;

            // Start interpolation expression
            if (Current() == '{' && Peek(1) != '{')
            {
                _pos++;
                _mode = LexMode.InterpolationExpression;
                _interpBraceDepth = 0;

                return new SyntaxToken(SyntaxKind.OpenBraceToken, new TextSpan(start, 1), null, null,
                    Array.Empty<SyntaxTrivia>(), Array.Empty<SyntaxTrivia>());
            }

            // End interpolated string
            if (Current() == '"' && Peek(1) != '"')
            {
                _pos++;
                PopFrameOrNormal();

                return new SyntaxToken(SyntaxKind.InterpolatedStringEndToken, new TextSpan(start, _pos - start), null, null,
                    Array.Empty<SyntaxTrivia>(), Array.Empty<SyntaxTrivia>());
            }

            // Scan interpolated text
            while (!IsAtEnd())
            {
                char c = Current();

                if (c == '"')
                {
                    if (Peek(1) == '"')
                    {
                        _pos += 2; // escaped quote ""
                        continue;
                    }
                    break;
                }

                if (c == '{')
                {
                    if (Peek(1) == '{') { _pos += 2; continue; }
                    break;
                }

                if (c == '}')
                {
                    if (Peek(1) == '}') { _pos += 2; continue; }
                    Diagnostics.Add(new SyntaxDiagnostic(_pos, "Unescaped '}' in interpolated string text."));
                    _pos++;
                    continue;
                }

                if (IsNewLineChar(c))
                {
                    ConsumeNewLine();
                    continue;
                }

                _pos++;
            }
            int len = _pos - start;
            if (len == 0)
            {
                _pos++;
                return new SyntaxToken(SyntaxKind.BadToken, new TextSpan(start, 1), null, null, Array.Empty<SyntaxTrivia>(), Array.Empty<SyntaxTrivia>());
            }

            var span = new TextSpan(start, len);
            var raw = _text.AsSpan(span.Start, span.Length);
            var decoded = DecodeInterpolatedVerbatimText(raw);

            return new SyntaxToken(
                SyntaxKind.InterpolatedStringTextToken,
                span,
                decoded,
                decoded,
                Array.Empty<SyntaxTrivia>(), Array.Empty<SyntaxTrivia>());
        }
        private SyntaxToken LexInterpolatedRawTextToken()
        {
            int start = _pos;

            if (TryGetRawMultiLineEndLength(_pos, out int endLen))
            {
                _pos += endLen;
                PopFrameOrNormal();

                return new SyntaxToken(
                    SyntaxKind.InterpolatedRawStringEndToken,
                    new TextSpan(start, endLen),
                    null, null,
                    Array.Empty<SyntaxTrivia>(), Array.Empty<SyntaxTrivia>());
            }

            if (!_is.IsRawMultiLine && Current() == '"')
            {
                int run = CountWhileFrom(_pos, '"');
                if (run >= _is.QuoteCount)
                {
                    _pos += _is.QuoteCount;
                    PopFrameOrNormal();

                    return new SyntaxToken(
                        SyntaxKind.InterpolatedRawStringEndToken,
                        new TextSpan(start, _pos - start),
                        null, null,
                        Array.Empty<SyntaxTrivia>(), Array.Empty<SyntaxTrivia>());
                }
            }

            // Raw interpolation uses a brace run matching the dollar count
            if (Current() == '{')
            {
                int run = CountWhileFrom(_pos, '{');
                if (run >= _is.Dollars)
                {
                    int extra = run - _is.Dollars;
                    if (extra > 0)
                    {
                        _pos += extra;
                        var span = new TextSpan(start, extra);
                        var raw = _text.AsSpan(span.Start, span.Length);
                        var decoded = raw.ToString();

                        return new SyntaxToken(
                            SyntaxKind.InterpolatedStringTextToken,
                            span,
                            decoded,
                            decoded,
                            Array.Empty<SyntaxTrivia>(), Array.Empty<SyntaxTrivia>());
                    }

                    _pos += _is.Dollars;
                    _mode = LexMode.InterpolationExpression;
                    _interpBraceDepth = 0;

                    return new SyntaxToken(
                        SyntaxKind.OpenBraceToken,
                        new TextSpan(start, _is.Dollars),
                        null, null,
                        Array.Empty<SyntaxTrivia>(), Array.Empty<SyntaxTrivia>());
                }
            }

            // Scan interpolated text
            while (!IsAtEnd())
            {
                if (TryGetRawMultiLineEndLength(_pos, out _))
                    break;

                char c = Current();

                if (!_is.IsRawMultiLine && c == '"')
                {
                    int run = CountWhileFrom(_pos, '"');
                    if (run >= _is.QuoteCount)
                        break;
                    _pos++;
                    continue;
                }

                if (c == '{')
                {
                    int run = CountWhileFrom(_pos, '{');
                    if (run >= _is.Dollars)
                        break;
                    _pos++;
                    continue;
                }

                if (IsNewLineChar(c))
                {
                    ConsumeNewLine();
                    continue;
                }

                _pos++;
            }
            {
                int len = _pos - start;
                if (len == 0)
                {
                    _pos++;
                    return new SyntaxToken(SyntaxKind.BadToken, new TextSpan(start, 1), null, null,
                        Array.Empty<SyntaxTrivia>(), Array.Empty<SyntaxTrivia>());
                }

                var span = new TextSpan(start, len);
                var raw = _text.AsSpan(span.Start, span.Length);
                var decoded = raw.ToString();

                return new SyntaxToken(
                    SyntaxKind.InterpolatedStringTextToken,
                    span,
                    decoded,
                    decoded,
                    Array.Empty<SyntaxTrivia>(), Array.Empty<SyntaxTrivia>());
            }
        }
        private static string DecodeInterpolatedRegularText(ReadOnlySpan<char> raw)
        {
            if (raw.Length == 0)
                return string.Empty;

            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];

                // Doubled braces remain text
                if (c == '{' && i + 1 < raw.Length && raw[i + 1] == '{') { sb.Append('{'); i++; continue; }
                if (c == '}' && i + 1 < raw.Length && raw[i + 1] == '}') { sb.Append('}'); i++; continue; }

                // Regular strings decode escape sequences
                if (c == '\\')
                {
                    int j = i + 1;
                    if (!TryDecodeEscape(raw, ref j, allowSurrogatePairInString: true, out var decoded))
                    {
                        // Preserve invalid text for recovery
                        sb.Append('\\');
                    }
                    else
                    {
                        sb.Append(decoded);
                        i = j - 1;
                    }
                    continue;
                }

                sb.Append(c);
            }

            return sb.ToString();
        }
        private static string DecodeInterpolatedVerbatimText(ReadOnlySpan<char> raw)
        {
            if (raw.Length == 0)
                return string.Empty;

            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];

                // Doubled braces remain text
                if (c == '{' && i + 1 < raw.Length && raw[i + 1] == '{') { sb.Append('{'); i++; continue; }
                if (c == '}' && i + 1 < raw.Length && raw[i + 1] == '}') { sb.Append('}'); i++; continue; }

                // Doubled quotes remain text
                if (c == '"' && i + 1 < raw.Length && raw[i + 1] == '"') { sb.Append('"'); i++; continue; }

                sb.Append(c);
            }

            return sb.ToString();
        }
        private bool TryGetRawMultiLineEndLength(int pos, out int length)
        {
            length = 0;

            if (!_is.IsRaw || !_is.IsRawMultiLine)
                return false;

            if (pos >= _text.Length)
                return false;

            char c = _text[pos];
            if (!IsNewLineChar(c))
                return false;

            int p = pos;

            // Measure the opening newline
            if (c == '\r' && (p + 1) < _text.Length && _text[p + 1] == '\n')
                p += 2;
            else
                p += 1;

            // Capture indentation used to trim multiline content
            while (p < _text.Length && IsWhitespaceButNotNewLine(_text[p]))
                p++;

            // Skip the closing quote run
            int run = 0;
            while ((p + run) < _text.Length && _text[p + run] == '"')
                run++;

            if (run < _is.QuoteCount)
                return false;

            p += _is.QuoteCount;

            length = p - pos;
            return true;
        }
        private SyntaxToken ReadTokenCore(SyntaxTrivia[] leadingTrivia)
        {
            int start = _pos;

            if (IsAtEnd())
                return new SyntaxToken(SyntaxKind.EndOfFileToken, new TextSpan(_pos, 0), null, null, leadingTrivia, Array.Empty<SyntaxTrivia>());

            char c = Current();

            _atStartOfLine = false;

            // String, character and interpolated literals
            if (c == '\'')
                return ReadCharLiteral(start, leadingTrivia);

            if (c == '"' || c == '@' || c == '$')
            {
                var s = TryReadStringLike(start, leadingTrivia);
                if (s.Kind != SyntaxKind.BadToken || s.Span.Length > 0)
                    return s;
                // Otherwise continue with operator scanning
            }

            // Identifier or keyword
            if (c == '@' || c == '_' || c == '\\' || IsIdentifierStartChar(c))
                return ReadIdentifierOrKeyword(start, leadingTrivia);

            // Numeric literal
            if (char.IsAsciiDigit(c) || (c == '.' && char.IsAsciiDigit(Peek(1))))
                return ReadNumberLiteral(start, leadingTrivia);

            // Operator or punctuation
            var op = ReadOperatorOrPunctuator(start, leadingTrivia);
            if (op.Kind != SyntaxKind.BadToken)
                return op;

            // Invalid character
            Diagnostics.Add(new SyntaxDiagnostic(_pos, $"Unexpected character '{c}' (U+{((int)c):X4})."));
            _pos++;
            return new SyntaxToken(SyntaxKind.BadToken, new TextSpan(start, 1), null, null, leadingTrivia, Array.Empty<SyntaxTrivia>());
        }
        private SyntaxToken ReadOperatorOrPunctuator(int start, SyntaxTrivia[] leadingTrivia)
        {
            foreach (var (text, kind) in SyntaxFacts.Operators)
            {
                if (Match(text))
                {
                    _pos += text.Length;
                    return new SyntaxToken(kind, new TextSpan(start, text.Length), text, null, leadingTrivia, Array.Empty<SyntaxTrivia>());
                }
            }
            return new SyntaxToken(SyntaxKind.BadToken, new TextSpan(start, 0), null, null, leadingTrivia, Array.Empty<SyntaxTrivia>());
        }
        private SyntaxToken ReadIdentifierOrKeyword(int start, SyntaxTrivia[] leadingTrivia)
        {
            bool isVerbatim = false;

            if (Current() == '@')
            {
                // Verbatim identifier
                if (Peek(1) == '"')
                {
                    // Verbatim strings are handled by literal scanning
                }
                else
                {
                    isVerbatim = true;
                    _pos++;
                }
            }

            StringBuilder? sb = null;
            int valueStart = _pos;
            if (isVerbatim && _options.AllowGeneratedNames && Match("<>"))
                _pos += 2;

            // Decode the first identifier character
            if (!TryConsumeIdentifierPart(ref sb, valueStart, first: true))
            {
                // An invalid verbatim prefix is returned for recovery
                int len = Math.Max(1, _pos - start);
                Diagnostics.Add(new SyntaxDiagnostic(start, "Invalid identifier start."));
                return new SyntaxToken(SyntaxKind.BadToken, new TextSpan(start, len), null, null, leadingTrivia, Array.Empty<SyntaxTrivia>());
            }

            // Decode the remaining identifier characters
            while (TryConsumeIdentifierPart(ref sb, valueStart, first: false))
            {
            }

            int end = _pos;
            var span = new TextSpan(start, end - start);

            bool hadUnicodeEscapes = sb != null;

            string valueText = hadUnicodeEscapes
                ? sb!.ToString()
                : _text.Substring(valueStart, end - valueStart);

            // Unicode escapes are permitted in identifiers, but not in keywords
            if (!isVerbatim && !hadUnicodeEscapes)
            {
                if (SyntaxFacts.TryGetReservedKeyword(valueText, out var reserved))
                {
                    object? kwValue = reserved switch
                    {
                        SyntaxKind.TrueKeyword => true,
                        SyntaxKind.FalseKeyword => false,
                        SyntaxKind.NullKeyword => null,
                        _ => null
                    };

                    return new SyntaxToken(reserved, span, valueText, kwValue, leadingTrivia, Array.Empty<SyntaxTrivia>());
                }

                if (SyntaxFacts.TryGetContextualKeyword(valueText, out var contextual))
                {
                    return new SyntaxToken(
                        SyntaxKind.IdentifierToken,
                        contextual,
                        span,
                        valueText,
                        null,
                        leadingTrivia,
                        Array.Empty<SyntaxTrivia>());
                }
            }

            // Identifier values expose decoded Unicode text
            return new SyntaxToken(SyntaxKind.IdentifierToken, span, valueText, valueText, leadingTrivia, Array.Empty<SyntaxTrivia>());
        }
        private bool TryConsumeIdentifierPart(ref StringBuilder? sb, int valueStart, bool first)
        {
            if (IsAtEnd())
                return false;

            if (Current() == '\\' && (Peek(1) == 'u' || Peek(1) == 'U'))
            {
                if (TryReadUnicodeEscape(out var escaped, out var consumed))
                {
                    if (first)
                    {
                        if (!IsIdentifierStartText(escaped))
                            return false;
                    }
                    else
                    {
                        if (!IsIdentifierPartText(escaped))
                            return false;
                    }

                    EnsureSb(ref sb, valueStart);
                    sb!.Append(escaped);
                    _pos += consumed;
                    return true;
                }

                return false;
            }

            char c = Current();
            if (first)
            {
                if (!(c == '_' || IsIdentifierStartChar(c)))
                    return false;
            }
            else
            {
                if (!(c == '_' || IsIdentifierPartChar(c)))
                    return false;
            }

            if (sb != null)
                sb.Append(c);

            _pos++;
            return true;
        }

        private void EnsureSb(ref StringBuilder? sb, int valueStart)
        {
            if (sb != null)
                return;

            sb = new StringBuilder(capacity: 32);

            int prefixLen = _pos - valueStart;
            if (prefixLen > 0)
                sb.Append(_text, valueStart, prefixLen);
        }
        private SyntaxToken ReadNumberLiteral(int start, SyntaxTrivia[] leadingTrivia)
        {
            bool isReal = false;

            if (Current() == '.')
            {
                isReal = true;
                _pos++;
                ReadDigitsWithSeparators(baseKind: 10, requireAtLeastOneDigit: true);
                ReadExponentPartIfAny();
                ReadRealSuffixIfAny();
                goto ComputeTokenValue;
            }

            // Numeric base prefix
            if (Current() == '0' && (Peek(1) == 'x' || Peek(1) == 'X'))
            {
                _pos += 2;
                ReadDigitsWithSeparators(baseKind: 16, requireAtLeastOneDigit: true, allowLeadingSeparator: true);
                ReadIntegerSuffixIfAny();
                goto ComputeTokenValue;
            }

            if (Current() == '0' && (Peek(1) == 'b' || Peek(1) == 'B'))
            {
                _pos += 2;
                ReadDigitsWithSeparators(baseKind: 2, requireAtLeastOneDigit: true, allowLeadingSeparator: true);
                ReadIntegerSuffixIfAny();
                goto ComputeTokenValue;
            }

            // Decimal or real literal
            ReadDigitsWithSeparators(baseKind: 10, requireAtLeastOneDigit: true);

            if (Current() == '.' && char.IsAsciiDigit(Peek(1)))
            {
                isReal = true;
                _pos++;
                ReadDigitsWithSeparators(baseKind: 10, requireAtLeastOneDigit: true);
            }

            if (ReadExponentPartIfAny())
                isReal = true;

            if (!isReal && !IsAtEnd())
            {
                char s = Current();
                if (s == 'f' || s == 'F' || s == 'd' || s == 'D' || s == 'm' || s == 'M')
                    isReal = true;
            }

            if (isReal)
                ReadRealSuffixIfAny();
            else
                ReadIntegerSuffixIfAny();

        ComputeTokenValue:

            var span = new TextSpan(start, _pos - start);
            var text = _text.AsSpan(span.Start, span.Length);
            if (!TryComputeNumericValue(text, out var val, out var vt, out var err))
            {
                if (err != null)
                    Diagnostics.Add(new SyntaxDiagnostic(start, err));

                return new SyntaxToken(SyntaxKind.NumericLiteralToken, span, null, null, leadingTrivia, Array.Empty<SyntaxTrivia>());
            }

            return new SyntaxToken(SyntaxKind.NumericLiteralToken, span, vt, val, leadingTrivia, Array.Empty<SyntaxTrivia>());
        }
        private void ReadDigitsWithSeparators(int baseKind, bool requireAtLeastOneDigit, bool allowLeadingSeparator = false)
        {
            int digits = 0;

            while (!IsAtEnd())
            {
                char c = Current();
                if (IsDigitForBase(c, baseKind))
                {
                    digits++;
                    _pos++;
                    continue;
                }

                if (c != '_')
                    break;

                int separatorStart = _pos;

                while (Current() == '_')
                    _pos++;

                bool canStartWithSeparator = digits != 0 || allowLeadingSeparator;
                if (!canStartWithSeparator || !IsDigitForBase(Current(), baseKind))
                {
                    _pos = separatorStart;
                    Diagnostics.Add(new SyntaxDiagnostic(separatorStart, "Trailing '_' in numeric literal."));
                    break;
                }
            }

            if (requireAtLeastOneDigit && digits == 0)
                Diagnostics.Add(new SyntaxDiagnostic(_pos, "Expected digits in numeric literal."));

            static bool IsDigitForBase(char c, int baseKind) => baseKind switch
            {
                10 => char.IsAsciiDigit(c),
                16 => IsHexDigit(c),
                2 => (c == '0' || c == '1'),
                _ => false
            };

        }
        private bool ReadExponentPartIfAny()
        {
            int save = _pos;
            if (IsAtEnd())
                return false;

            char c = Current();
            if (c != 'e' && c != 'E')
                return false;

            _pos++;

            if (Current() == '+' || Current() == '-')
                _pos++;

            int beforeDigits = _pos;
            ReadDigitsWithSeparators(baseKind: 10, requireAtLeastOneDigit: true);
            if (_pos == beforeDigits)
            {
                _pos = save;
                return false;
            }
            return true;
        }
        private void ReadRealSuffixIfAny()
        {
            if (IsAtEnd())
                return;

            char c = Current();
            if (c == 'f' || c == 'F' || c == 'd' || c == 'D' || c == 'm' || c == 'M')
            {
                _pos++;
            }
        }
        private void ReadIntegerSuffixIfAny()
        {
            int save = _pos;
            if (IsAtEnd())
                return;

            char c1 = Current();
            char c2 = Peek(1);

            bool isU1 = (c1 == 'u' || c1 == 'U');
            bool isL1 = (c1 == 'l' || c1 == 'L');

            if (isU1 && (c2 == 'l' || c2 == 'L'))
            {
                _pos += 2;
                return;
            }
            if (isL1 && (c2 == 'u' || c2 == 'U'))
            {
                _pos += 2;
                return;
            }
            if (isU1 || isL1)
            {
                _pos += 1;
                return;
            }

            _pos = save;
        }
        private SyntaxToken TryReadStringLike(int start, SyntaxTrivia[] leadingTrivia)
        {
            int p = _pos;

            // Raw interpolated string
            if (Current() == '$')
            {
                int dollars = CountWhile('$');
                if (Peek(dollars) == '"' && Peek(dollars + 1) == '"' && Peek(dollars + 2) == '"')
                {
                    _pos += dollars;
                    return ReadRawStringLiteral(start, leadingTrivia);
                }

                // Regular interpolated string
                if (dollars == 1)
                {
                    if (Peek(1) == '"')
                        return ReadRegularStringLiteral(start, leadingTrivia, isInterpolated: true, isVerbatim: false);

                    if (Peek(1) == '@' && Peek(2) == '"')
                    {
                        _pos += 2;
                        return ReadVerbatimStringLiteral(start, leadingTrivia, isInterpolated: true);
                    }
                }

                // The prefix does not form a string
                _pos = p;
                return new SyntaxToken(SyntaxKind.BadToken, new TextSpan(start, 0), null, null, leadingTrivia, Array.Empty<SyntaxTrivia>());
            }

            // Verbatim interpolated string
            if (Current() == '@' && Peek(1) == '$' && Peek(2) == '"')
            {
                _pos += 3;
                return ReadVerbatimStringLiteral(start, leadingTrivia, isInterpolated: true);
            }

            // Verbatim string
            if (Current() == '@' && Peek(1) == '"')
            {
                _pos += 2;
                return ReadVerbatimStringLiteral(start, leadingTrivia, isInterpolated: false);
            }

            // Raw string
            if (Current() == '"' && Peek(1) == '"' && Peek(2) == '"')
            {
                return ReadRawStringLiteral(start, leadingTrivia);
            }

            // Regular string
            if (Current() == '"')
                return ReadRegularStringLiteral(start, leadingTrivia, isInterpolated: false, isVerbatim: false);

            _pos = p;
            return new SyntaxToken(SyntaxKind.BadToken, new TextSpan(start, 0), null, null, leadingTrivia, Array.Empty<SyntaxTrivia>());
        }
        private SyntaxToken ReadRegularStringLiteral(int start, SyntaxTrivia[] leadingTrivia, bool isInterpolated, bool isVerbatim)
        {
            if (Current() != '"')
                return new SyntaxToken(SyntaxKind.BadToken, new TextSpan(start, 0), null, null, leadingTrivia, Array.Empty<SyntaxTrivia>());

            _pos++;
            while (!IsAtEnd())
            {
                char c = Current();
                if (c == '"')
                {
                    _pos++;
                    // Consume the optional UTF-8 suffix
                    bool isU8 = TryConsumeU8Suffix();
                    var kind = isU8 ? SyntaxKind.Utf8StringLiteralToken
                                    : (SyntaxKind.StringLiteralToken);
                    var span = new TextSpan(start, _pos - start);
                    var text = _text.AsSpan(span.Start, span.Length);
                    string? vt = null;
                    object? val = null;

                    if (TryComputeStringValue(text, out var s) || TryComputeRawStringValue(text, out s))
                    {
                        vt = s;
                        val = s;
                    }
                    else
                    {
                        Diagnostics.Add(new SyntaxDiagnostic(start, "String literal value could not be computed."));
                    }

                    return new SyntaxToken(kind, span, vt, val, leadingTrivia, Array.Empty<SyntaxTrivia>());
                }
                if (IsNewLineChar(c))
                {
                    Diagnostics.Add(new SyntaxDiagnostic(_pos, "Newline in regular string literal."));
                    break;
                }

                if (c == '\\')
                {
                    // Escape sequence
                    _pos++;
                    if (!IsAtEnd())
                    {
                        if (Current() == 'u')
                        {
                            _pos++;
                            ConsumeHexDigits(4);
                        }
                        else if (Current() == 'U')
                        {
                            _pos++;
                            ConsumeHexDigits(8);
                        }
                        else if (Current() == 'x')
                        {
                            _pos++;
                            ConsumeHexDigitsVariable(minCount: 1, maxCount: 4);
                        }
                        else
                        {
                            _pos++;
                        }
                    }
                    continue;
                }

                _pos++;
            }
            Diagnostics.Add(new SyntaxDiagnostic(start, "Unterminated string literal."));
            return new SyntaxToken(SyntaxKind.BadToken, new TextSpan(start, _pos - start), null, null, leadingTrivia, Array.Empty<SyntaxTrivia>());
        }
        private SyntaxToken ReadVerbatimStringLiteral(int start, SyntaxTrivia[] leadingTrivia, bool isInterpolated)
        {
            while (!IsAtEnd())
            {
                char c = Current();
                if (c == '"')
                {
                    if (Peek(1) == '"')
                    {
                        // Doubled quote inside a verbatim string
                        _pos += 2;
                        continue;
                    }

                    _pos++;
                    bool isU8 = TryConsumeU8Suffix();
                    var kind = isU8 ? SyntaxKind.Utf8StringLiteralToken
                                    : SyntaxKind.StringLiteralToken;

                    // Decode after the closing delimiter is known
                    var span = new TextSpan(start, _pos - start);
                    var text = _text.AsSpan(span.Start, span.Length);

                    string? vt = null;
                    object? val = null;
                    if (TryComputeStringValue(text, out var s) || TryComputeRawStringValue(text, out s))
                    {
                        vt = s;
                        val = s;
                    }
                    else
                    {
                        Diagnostics.Add(new SyntaxDiagnostic(start, "Verbatim string literal value could not be computed."));
                    }

                    return new SyntaxToken(kind, span, vt, val, leadingTrivia, Array.Empty<SyntaxTrivia>());
                }

                _pos++;
            }

            Diagnostics.Add(new SyntaxDiagnostic(start, "Unterminated verbatim string literal."));
            return new SyntaxToken(SyntaxKind.BadToken, new TextSpan(start, _pos - start), null, null, leadingTrivia, Array.Empty<SyntaxTrivia>());
        }
        private SyntaxToken ReadRawStringLiteral(int start, SyntaxTrivia[] leadingTrivia)
        {
            int quoteCount = CountWhileFrom(_pos, '"');
            if (quoteCount < 3)
                return new SyntaxToken(SyntaxKind.BadToken, new TextSpan(start, 0), null, null, leadingTrivia, Array.Empty<SyntaxTrivia>());

            _pos += quoteCount;
            bool isMultiLine = false;
            {
                int p = _pos;
                while (p < _text.Length && IsWhitespaceButNotNewLine(_text[p]))
                    p++;
                if (p < _text.Length && IsNewLineChar(_text[p]))
                    isMultiLine = true;
            }

            while (!IsAtEnd())
            {
                if (Current() == '"')
                {
                    int run = CountWhileFrom(_pos, '"');
                    if (run >= quoteCount)
                    {
                        _pos += quoteCount;
                        bool isU8 = TryConsumeU8Suffix();
                        SyntaxKind kind;
                        if (isU8)
                            kind = isMultiLine ? SyntaxKind.Utf8MultiLineRawStringLiteralToken
                                : SyntaxKind.Utf8SingleLineRawStringLiteralToken;
                        else
                            kind = isMultiLine ? SyntaxKind.MultiLineRawStringLiteralToken
                                : SyntaxKind.SingleLineRawStringLiteralToken;

                        var span = new TextSpan(start, _pos - start);
                        var text = _text.AsSpan(span.Start, span.Length);

                        string? vt = null;
                        object? val = null;

                        if (TryComputeRawStringValue(text, out var s))
                        {
                            vt = s;
                            val = s;
                        }
                        else
                        {
                            Diagnostics.Add(new SyntaxDiagnostic(start, "Raw string literal value could not be computed."));
                        }

                        return new SyntaxToken(kind, span, vt, val, leadingTrivia, Array.Empty<SyntaxTrivia>());
                    }
                }
                _pos++;
            }

            Diagnostics.Add(new SyntaxDiagnostic(start, "Unterminated raw string literal."));
            return new SyntaxToken(SyntaxKind.BadToken, new TextSpan(start, _pos - start), null, null, leadingTrivia, Array.Empty<SyntaxTrivia>());
        }
        private bool TryConsumeU8Suffix()
        {
            if (IsAtEnd())
                return false;

            if ((Current() == 'u' || Current() == 'U') && Peek(1) == '8')
            {
                _pos += 2;
                return true;
            }
            return false;
        }
        private SyntaxToken ReadCharLiteral(int start, SyntaxTrivia[] leadingTrivia)
        {
            _pos++;
            if (IsAtEnd() || IsNewLineChar(Current()))
            {
                Diagnostics.Add(new SyntaxDiagnostic(start, "Unterminated character literal."));
                return new SyntaxToken(SyntaxKind.BadToken, new TextSpan(start, _pos - start), null, null, leadingTrivia, Array.Empty<SyntaxTrivia>());
            }

            if (Current() == '\'')
            {
                _pos++;
                Diagnostics.Add(new SyntaxDiagnostic(start, "Empty character literal."));
                return new SyntaxToken(SyntaxKind.BadToken, new TextSpan(start, _pos - start), null, null, leadingTrivia, Array.Empty<SyntaxTrivia>());
            }

            if (Current() == '\\')
            {
                _pos++;
                if (!IsAtEnd())
                {
                    if (Current() == 'u')
                    {
                        _pos++;
                        ConsumeHexDigits(4);
                    }
                    else if (Current() == 'U')
                    {
                        _pos++;
                        ConsumeHexDigits(8);
                    }
                    else if (Current() == 'x')
                    {
                        _pos++;
                        ConsumeHexDigitsVariable(minCount: 1, maxCount: 4);
                    }
                    else
                    {
                        _pos++;
                    }
                }
            }
            else
            {
                _pos++;
            }

            if (Current() == '\'')
            {
                _pos++;
                var span = new TextSpan(start, _pos - start);
                var text = _text.AsSpan(span.Start, span.Length);

                if (TryComputeCharValue(text, out var ch))
                    return new SyntaxToken(SyntaxKind.CharacterLiteralToken, span, ch.ToString(), ch, leadingTrivia, Array.Empty<SyntaxTrivia>());

                Diagnostics.Add(new SyntaxDiagnostic(start, "Invalid character literal."));
                return new SyntaxToken(SyntaxKind.CharacterLiteralToken, span, null, null, leadingTrivia, Array.Empty<SyntaxTrivia>());
            }

            Diagnostics.Add(new SyntaxDiagnostic(start, "Invalid or unterminated character literal."));
            while (!IsAtEnd() && !IsNewLineChar(Current()) && Current() != '\'')
                _pos++;
            if (Current() == '\'')
                _pos++;
            return new SyntaxToken(SyntaxKind.BadToken, new TextSpan(start, _pos - start), null, null, leadingTrivia, Array.Empty<SyntaxTrivia>());
        }
        private SyntaxTrivia[] ReadLeadingTriviaAndSkippedText()
        {
            List<SyntaxTrivia>? merged = null;

            while (true)
            {
                var trivia = ReadTrivia(isLeading: true);
                AppendTrivia(ref merged, trivia);

                if (IsPreprocessorActive())
                    return FinishTrivia(merged, trivia);

                SkipDisabledText(ref merged);

                if (IsAtEnd())
                    return FinishTrivia(merged, Array.Empty<SyntaxTrivia>());
            }
        }

        private SyntaxTrivia[] FinishTrivia(List<SyntaxTrivia>? merged, SyntaxTrivia[] last)
        {
            if (!_options.IncludeTrivia)
                return Array.Empty<SyntaxTrivia>();

            return merged == null ? last : merged.ToArray();
        }

        private static void AppendTrivia(ref List<SyntaxTrivia>? target, SyntaxTrivia[] trivia)
        {
            if (trivia == null || trivia.Length == 0)
                return;

            target ??= new List<SyntaxTrivia>(trivia.Length + 4);
            target.AddRange(trivia);
        }

        private static void AppendTrivia(ref List<SyntaxTrivia>? target, SyntaxTrivia trivia)
        {
            target ??= new List<SyntaxTrivia>(8);
            target.Add(trivia);
        }

        private bool IsPreprocessorActive()
        {
            return _conditionalStack.Count == 0 || _conditionalStack[_conditionalStack.Count - 1].BranchActive;
        }

        private void SkipDisabledText(ref List<SyntaxTrivia>? trivia)
        {
            while (!IsAtEnd() && !IsPreprocessorActive())
            {
                if (TryPeekDirectiveStartOnCurrentLine(out int hashPos))
                {
                    if (hashPos > _pos)
                    {
                        AppendTrivia(ref trivia, new SyntaxTrivia(
                            TriviaKind.DisabledTextTrivia,
                            new TextSpan(_pos, hashPos - _pos)));
                        _pos = hashPos;
                    }

                    AppendTrivia(ref trivia, ReadPreprocessorDirectiveTrivia());
                    continue;
                }

                int start = _pos;
                while (!IsAtEnd())
                {
                    if (TryPeekDirectiveStartOnCurrentLine(out _))
                        break;

                    char c = Current();
                    if (IsNewLineChar(c))
                    {
                        ConsumeNewLine();
                        _atStartOfLine = true;
                        continue;
                    }

                    if (!IsWhitespaceButNotNewLine(c))
                        _atStartOfLine = false;

                    _pos++;
                }

                if (_pos > start)
                {
                    AppendTrivia(ref trivia, new SyntaxTrivia(
                        TriviaKind.DisabledTextTrivia,
                        new TextSpan(start, _pos - start)));
                }
            }
        }

        private bool TryPeekDirectiveStartOnCurrentLine(out int hashPos)
        {
            hashPos = -1;
            if (!_atStartOfLine)
                return false;

            int p = _pos;
            while (p < _text.Length && IsWhitespaceButNotNewLine(_text[p]))
                p++;

            if (p < _text.Length && _text[p] == '#')
            {
                hashPos = p;
                return true;
            }

            return false;
        }

        private SyntaxTrivia ReadPreprocessorDirectiveTrivia()
        {
            int directiveStart = _pos;
            _pos++;

            while (!IsAtEnd() && IsWhitespaceButNotNewLine(Current()))
                _pos++;

            int keywordStart = _pos;
            while (!IsAtEnd() && (Current() == '_' || IsIdentifierPartChar(Current())))
                _pos++;

            string keyword = keywordStart == _pos
                ? string.Empty
                : _text.Substring(keywordStart, _pos - keywordStart);

            int argsStart = _pos;
            while (!IsAtEnd() && !IsNewLineChar(Current()))
                _pos++;

            int directiveEnd = _pos;
            ReportDelimitedCommentInPreprocessorDirective(keyword, argsStart, directiveEnd);
            ProcessPreprocessorDirective(keyword, argsStart, directiveEnd, directiveStart);

            _atStartOfLine = false;
            return new SyntaxTrivia(
                TriviaKind.PreprocessorDirectiveTrivia,
                new TextSpan(directiveStart, directiveEnd - directiveStart));
        }

        private void ReportDelimitedCommentInPreprocessorDirective(string keyword, int start, int end)
        {
            bool hasQuotedArguments = keyword is "line" or "pragma" or "r" or "reference" or "load";

            for (int p = start; p + 1 < end; p++)
            {
                if (hasQuotedArguments && _text[p] == '"')
                {
                    p++;
                    while (p < end)
                    {
                        if (_text[p] == '\\' && p + 1 < end)
                        {
                            p += 2;
                            continue;
                        }

                        if (_text[p] == '"')
                            break;

                        p++;
                    }

                    continue;
                }

                if (_text[p] != '/')
                    continue;

                if (_text[p + 1] == '/')
                    return;

                if (_text[p + 1] == '*')
                {
                    Diagnostics.Add(new SyntaxDiagnostic(
                        p,
                        "Delimited comments are not permitted in preprocessor directives."));
                    return;
                }
            }
        }

        private void ProcessPreprocessorDirective(string keyword, int argsStart, int argsEnd, int directiveStart)
        {
            bool activeBeforeDirective = IsPreprocessorActive();

            switch (keyword)
            {
                case "if":
                    ProcessIfDirective(argsStart, argsEnd, directiveStart);
                    return;

                case "elif":
                    ProcessElifDirective(argsStart, argsEnd, directiveStart);
                    return;

                case "else":
                    ProcessElseDirective(argsStart, argsEnd, directiveStart);
                    return;

                case "endif":
                    ProcessEndIfDirective(argsStart, argsEnd, directiveStart);
                    return;

                case "define":
                    if (activeBeforeDirective)
                        ProcessDefineOrUndefDirective(argsStart, argsEnd, directiveStart, define: true);
                    return;

                case "undef":
                    if (activeBeforeDirective)
                        ProcessDefineOrUndefDirective(argsStart, argsEnd, directiveStart, define: false);
                    return;

                case "error":
                    if (activeBeforeDirective)
                    {
                        string message = GetDirectiveMessage(argsStart, argsEnd);
                        Diagnostics.Add(new SyntaxDiagnostic(directiveStart, message.Length == 0
                            ? "#error directive."
                            : "#error: " + message));
                    }
                    return;

                case "warning":
                    // Warning directives are preserved without adding an error diagnostic
                    return;

                case "pragma":
                    if (activeBeforeDirective)
                        ProcessPragmaDirective(argsStart, argsEnd, directiveStart);
                    return;

                case "region":
                case "endregion":
                case "line":
                case "nullable":
                case "r":
                case "reference":
                case "load":
                    // Accepted directives that do not affect tokenization are ignored
                    return;

                case "":
                    if (activeBeforeDirective)
                        Diagnostics.Add(new SyntaxDiagnostic(directiveStart, "Expected preprocessor directive keyword."));
                    return;

                default:
                    if (activeBeforeDirective)
                        Diagnostics.Add(new SyntaxDiagnostic(directiveStart, "Unknown preprocessor directive '#" + keyword + "'."));
                    return;
            }
        }

        // #pragma warning disable|restore [id[, id...]]; a bare number stands for its CS id
        private void ProcessPragmaDirective(int argsStart, int argsEnd, int directiveStart)
        {
            string args = _text.Substring(argsStart, argsEnd - argsStart);
            int comment = args.IndexOf("//", StringComparison.Ordinal);
            if (comment >= 0)
                args = args.Substring(0, comment);

            string[] words = args.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length < 2 || words[0] != "warning" || words[1] is not ("disable" or "restore"))
                return;

            var ids = ImmutableArray.CreateBuilder<string>();
            if (words.Length == 3)
            {
                foreach (string item in words[2].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    ids.Add(int.TryParse(item, out int number) ? "CS" + number.ToString("D4") : item);
            }

            // Parser speculation can lex the same directive again
            if (PragmaWarnings.Count == 0 || PragmaWarnings[PragmaWarnings.Count - 1].Position < directiveStart)
                PragmaWarnings.Add(new PragmaWarningDirective(directiveStart, words[1] == "disable", ids.ToImmutable()));
        }

        private void ProcessIfDirective(int argsStart, int argsEnd, int directiveStart)
        {
            bool parentActive = IsPreprocessorActive();
            bool condition = EvaluatePreprocessorExpression(argsStart, argsEnd, directiveStart);
            bool branchActive = parentActive && condition;

            _conditionalStack.Add(new ConditionalFrame
            {
                ParentActive = parentActive,
                BranchActive = branchActive,
                AnyBranchTaken = branchActive,
                ElseSeen = false,
                DirectiveStart = directiveStart
            });
        }

        private void ProcessElifDirective(int argsStart, int argsEnd, int directiveStart)
        {
            if (_conditionalStack.Count == 0)
            {
                Diagnostics.Add(new SyntaxDiagnostic(directiveStart, "#elif without matching #if."));
                return;
            }

            int index = _conditionalStack.Count - 1;
            var frame = _conditionalStack[index];

            if (frame.ElseSeen)
            {
                Diagnostics.Add(new SyntaxDiagnostic(directiveStart, "#elif after #else."));
                frame.BranchActive = false;
                _conditionalStack[index] = frame;
                return;
            }

            bool condition = EvaluatePreprocessorExpression(argsStart, argsEnd, directiveStart);
            bool branchActive = frame.ParentActive && !frame.AnyBranchTaken && condition;

            frame.BranchActive = branchActive;
            frame.AnyBranchTaken |= branchActive;
            _conditionalStack[index] = frame;
        }

        private void ProcessElseDirective(int argsStart, int argsEnd, int directiveStart)
        {
            if (_conditionalStack.Count == 0)
            {
                Diagnostics.Add(new SyntaxDiagnostic(directiveStart, "#else without matching #if."));
                return;
            }

            if (HasNonCommentText(argsStart, argsEnd))
                Diagnostics.Add(new SyntaxDiagnostic(argsStart, "Unexpected text after #else."));

            int index = _conditionalStack.Count - 1;
            var frame = _conditionalStack[index];

            if (frame.ElseSeen)
            {
                Diagnostics.Add(new SyntaxDiagnostic(directiveStart, "Duplicate #else directive."));
                frame.BranchActive = false;
                _conditionalStack[index] = frame;
                return;
            }

            bool branchActive = frame.ParentActive && !frame.AnyBranchTaken;
            frame.BranchActive = branchActive;
            frame.AnyBranchTaken |= branchActive;
            frame.ElseSeen = true;
            _conditionalStack[index] = frame;
        }

        private void ProcessEndIfDirective(int argsStart, int argsEnd, int directiveStart)
        {
            if (_conditionalStack.Count == 0)
            {
                Diagnostics.Add(new SyntaxDiagnostic(directiveStart, "#endif without matching #if."));
                return;
            }

            if (HasNonCommentText(argsStart, argsEnd))
                Diagnostics.Add(new SyntaxDiagnostic(argsStart, "Unexpected text after #endif."));

            _conditionalStack.RemoveAt(_conditionalStack.Count - 1);
        }

        private void ProcessDefineOrUndefDirective(int argsStart, int argsEnd, int directiveStart, bool define)
        {
            if (_seenNonDirectiveToken)
            {
                Diagnostics.Add(new SyntaxDiagnostic(directiveStart,
                    define ? "#define must appear before the first token in the file." : "#undef must appear before the first token in the file."));
                return;
            }

            int p = argsStart;
            SkipDirectiveWhitespace(ref p, argsEnd);
            int symbolStart = p;

            if (!TryReadPreprocessorSymbolName(ref p, argsEnd, out string symbol))
            {
                Diagnostics.Add(new SyntaxDiagnostic(symbolStart,
                    define ? "Expected conditional compilation symbol after #define." : "Expected conditional compilation symbol after #undef."));
                return;
            }

            if (symbol == "true" || symbol == "false")
            {
                Diagnostics.Add(new SyntaxDiagnostic(symbolStart, "Preprocessor symbol cannot be 'true' or 'false'."));
                return;
            }

            if (HasNonCommentText(p, argsEnd))
                Diagnostics.Add(new SyntaxDiagnostic(p, "Unexpected text after preprocessor symbol."));

            if (define)
                _preprocessorSymbols.Add(symbol);
            else
                _preprocessorSymbols.Remove(symbol);
        }

        private bool EvaluatePreprocessorExpression(int argsStart, int argsEnd, int directiveStart)
        {
            string expression = _text.Substring(argsStart, argsEnd - argsStart);
            var parser = new PreprocessorExpressionParser(this, expression, argsStart);
            return parser.ParseExpressionForDirective(directiveStart);
        }

        private string GetDirectiveMessage(int argsStart, int argsEnd)
        {
            int start = argsStart;
            while (start < argsEnd && IsWhitespaceButNotNewLine(_text[start]))
                start++;

            int end = argsEnd;
            while (end > start && IsWhitespaceButNotNewLine(_text[end - 1]))
                end--;

            return start >= end ? string.Empty : _text.Substring(start, end - start);
        }

        private bool HasNonCommentText(int start, int end)
        {
            int p = start;
            while (p < end)
            {
                char c = _text[p];
                if (IsWhitespaceButNotNewLine(c))
                {
                    p++;
                    continue;
                }

                if (c == '/' && p + 1 < end && _text[p + 1] == '/')
                    return false;

                if (c == '/' && p + 1 < end && _text[p + 1] == '*')
                {
                    p += 2;
                    while (p + 1 < end && !(_text[p] == '*' && _text[p + 1] == '/'))
                        p++;
                    p = Math.Min(end, p + 2);
                    continue;
                }

                return true;
            }

            return false;
        }

        private void SkipDirectiveWhitespace(ref int p, int end)
        {
            while (p < end && IsWhitespaceButNotNewLine(_text[p]))
                p++;
        }

        private bool TryReadPreprocessorSymbolName(ref int p, int end, out string symbol)
        {
            symbol = string.Empty;
            if (p >= end)
                return false;

            char first = _text[p];
            if (!(first == '_' || IsIdentifierStartChar(first)))
                return false;

            int start = p++;
            while (p < end)
            {
                char c = _text[p];
                if (!(c == '_' || IsIdentifierPartChar(c)))
                    break;
                p++;
            }

            symbol = _text.Substring(start, p - start);
            return true;
        }

        private void ReportUnterminatedPreprocessorDirectivesIfNeeded()
        {
            if (_reportedUnterminatedPreprocessor || _conditionalStack.Count == 0)
                return;

            _reportedUnterminatedPreprocessor = true;
            var frame = _conditionalStack[_conditionalStack.Count - 1];
            Diagnostics.Add(new SyntaxDiagnostic(frame.DirectiveStart, "Missing #endif for preprocessor #if directive."));
        }

        private sealed class PreprocessorExpressionParser
        {
            private readonly Lexer _lexer;
            private readonly string _text;
            private readonly int _absoluteStart;
            private int _pos;
            private bool _reportedError;

            public PreprocessorExpressionParser(Lexer lexer, string text, int absoluteStart)
            {
                _lexer = lexer;
                _text = text ?? string.Empty;
                _absoluteStart = absoluteStart;
            }

            public bool ParseExpressionForDirective(int directiveStart)
            {
                SkipTrivia();
                if (_pos >= _text.Length)
                {
                    Error(directiveStart, "Expected preprocessor expression.");
                    return false;
                }

                bool value = ParseOrExpression();
                SkipTrivia();

                if (_pos < _text.Length)
                    Error(CurrentAbsolutePosition(), "Unexpected token in preprocessor expression.");

                return !_reportedError && value;
            }

            private bool ParseOrExpression()
            {
                bool left = ParseAndExpression();
                while (true)
                {
                    SkipTrivia();
                    if (!TryConsume("||"))
                        return left;
                    bool right = ParseAndExpression();
                    left = left || right;
                }
            }

            private bool ParseAndExpression()
            {
                bool left = ParseEqualityExpression();
                while (true)
                {
                    SkipTrivia();
                    if (!TryConsume("&&"))
                        return left;
                    bool right = ParseEqualityExpression();
                    left = left && right;
                }
            }

            private bool ParseEqualityExpression()
            {
                bool left = ParseUnaryExpression();
                while (true)
                {
                    SkipTrivia();
                    if (TryConsume("=="))
                    {
                        bool right = ParseUnaryExpression();
                        left = left == right;
                        continue;
                    }
                    if (TryConsume("!="))
                    {
                        bool right = ParseUnaryExpression();
                        left = left != right;
                        continue;
                    }
                    return left;
                }
            }

            private bool ParseUnaryExpression()
            {
                SkipTrivia();
                if (TryConsume("!"))
                    return !ParseUnaryExpression();
                return ParsePrimaryExpression();
            }

            private bool ParsePrimaryExpression()
            {
                SkipTrivia();
                if (_pos >= _text.Length)
                {
                    Error(CurrentAbsolutePosition(), "Expected preprocessor expression operand.");
                    return false;
                }

                if (TryConsume("("))
                {
                    bool value = ParseOrExpression();
                    SkipTrivia();
                    if (!TryConsume(")"))
                        Error(CurrentAbsolutePosition(), "Expected ')' in preprocessor expression.");
                    return value;
                }

                if (TryReadIdentifier(out string id))
                {
                    if (id == "true")
                        return true;
                    if (id == "false")
                        return false;
                    return _lexer._preprocessorSymbols.Contains(id);
                }

                Error(CurrentAbsolutePosition(), "Expected preprocessor expression operand.");
                _pos++;
                return false;
            }

            private bool TryReadIdentifier(out string id)
            {
                id = string.Empty;
                if (_pos >= _text.Length)
                    return false;

                char first = _text[_pos];
                if (!(first == '_' || IsIdentifierStartChar(first)))
                    return false;

                int start = _pos++;
                while (_pos < _text.Length)
                {
                    char c = _text[_pos];
                    if (!(c == '_' || IsIdentifierPartChar(c)))
                        break;
                    _pos++;
                }

                id = _text.Substring(start, _pos - start);
                return true;
            }

            private bool TryConsume(string text)
            {
                if (_pos + text.Length > _text.Length)
                    return false;

                for (int i = 0; i < text.Length; i++)
                {
                    if (_text[_pos + i] != text[i])
                        return false;
                }

                _pos += text.Length;
                return true;
            }

            private void SkipTrivia()
            {
                while (_pos < _text.Length)
                {
                    char c = _text[_pos];
                    if (IsWhitespaceButNotNewLine(c))
                    {
                        _pos++;
                        continue;
                    }

                    if (c == '/' && _pos + 1 < _text.Length && _text[_pos + 1] == '/')
                    {
                        _pos = _text.Length;
                        return;
                    }

                    if (c == '/' && _pos + 1 < _text.Length && _text[_pos + 1] == '*')
                    {
                        _pos += 2;
                        while (_pos + 1 < _text.Length && !(_text[_pos] == '*' && _text[_pos + 1] == '/'))
                            _pos++;
                        if (_pos + 1 < _text.Length)
                            _pos += 2;
                        else
                            _pos = _text.Length;
                        continue;
                    }

                    return;
                }
            }

            private int CurrentAbsolutePosition() => _absoluteStart + Math.Min(_pos, _text.Length);

            private void Error(int absolutePosition, string message)
            {
                if (_reportedError)
                    return;

                _reportedError = true;
                _lexer.Diagnostics.Add(new SyntaxDiagnostic(absolutePosition, message));
            }
        }

        private SyntaxTrivia[] ReadTrivia(bool isLeading)
        {
            var list = new List<SyntaxTrivia>(capacity: 8);

            while (!IsAtEnd())
            {
                int start = _pos;
                char c = Current();

                // End of line
                if (IsNewLineChar(c))
                {
                    int len = ConsumeNewLine();
                    list.Add(new SyntaxTrivia(TriviaKind.EndOfLineTrivia, new TextSpan(start, len)));
                    _atStartOfLine = true;

                    if (!isLeading)
                        break;

                    continue;
                }
                // Preprocessor directive
                if (_atStartOfLine && IsWhitespaceButNotNewLine(c))
                {
                    // Include indentation in directive trivia
                    int wsStart = _pos;
                    while (!IsAtEnd() && IsWhitespaceButNotNewLine(Current()))
                        _pos++;
                    list.Add(new SyntaxTrivia(TriviaKind.WhitespaceTrivia, new TextSpan(wsStart, _pos - wsStart)));
                    continue;
                }

                if (_atStartOfLine && Current() == '#')
                {
                    list.Add(ReadPreprocessorDirectiveTrivia());
                    continue;
                }
                // Horizontal whitespace
                if (IsWhitespaceButNotNewLine(c))
                {
                    int wsStart = _pos;
                    while (!IsAtEnd() && IsWhitespaceButNotNewLine(Current()))
                        _pos++;
                    list.Add(new SyntaxTrivia(TriviaKind.WhitespaceTrivia, new TextSpan(wsStart, _pos - wsStart)));
                    continue;
                }
                // Comments
                if (c == '/' && Peek(1) == '/')
                {
                    TriviaKind kind = (Peek(2) == '/') ? TriviaKind.SingleLineDocCommentTrivia : TriviaKind.SingleLineCommentTrivia;
                    _pos += 2;
                    while (!IsAtEnd() && !IsNewLineChar(Current()))
                        _pos++;
                    list.Add(new SyntaxTrivia(kind, new TextSpan(start, _pos - start)));
                    _atStartOfLine = false;

                    continue;
                }
                if (c == '/' && Peek(1) == '*')
                {
                    TriviaKind kind = (Peek(2) == '*' && Peek(3) != '/') ? TriviaKind.MultiLineDocCommentTrivia : TriviaKind.MultiLineCommentTrivia;
                    int end = _text.IndexOf("*/", start + 2, StringComparison.Ordinal);
                    if (end < 0)
                        Diagnostics.Add(new SyntaxDiagnostic(start, "Unterminated comment."));

                    _pos = end < 0 ? _text.Length : end + 2;
                    list.Add(new SyntaxTrivia(kind, new TextSpan(start, _pos - start)));
                    _atStartOfLine = false;
                    continue;
                }

                // The next character starts a token
                break;
            }
            return list.Count == 0 ? Array.Empty<SyntaxTrivia>() : list.ToArray();
        }
        private bool TryComputeNumericValue(ReadOnlySpan<char> tokenText, out object? value, out string? valueText, out string? error)
        {
            value = null;
            valueText = null;
            error = null;

            if (tokenText.IsEmpty)
            {
                error = "Empty numeric literal.";
                return false;
            }
            ReadOnlySpan<char> core = tokenText;
            ReadOnlySpan<char> suffix = default;

            bool startsWith0 = tokenText.Length >= 2 && tokenText[0] == '0';
            bool isHexLiteral = startsWith0 && (tokenText[1] == 'x' || tokenText[1] == 'X');
            bool isBinaryLiteral = startsWith0 && (tokenText[1] == 'b' || tokenText[1] == 'B');
            bool isNonDecimalIntegerLiteral = isHexLiteral || isBinaryLiteral;

            // Separate the suffix from the digit sequence
            if (tokenText.Length >= 2)
            {
                char a = ToLowerAscii(tokenText[^2]);
                char b = ToLowerAscii(tokenText[^1]);

                if ((a == 'u' && b == 'l') || (a == 'l' && b == 'u'))
                {
                    suffix = tokenText.Slice(tokenText.Length - 2, 2);
                    core = tokenText.Slice(0, tokenText.Length - 2);
                }
                else if (a == 'u' && b == 'n')
                {
                    error = "Native integer suffix 'un' is not supported.";
                    return false;
                }
            }
            if (suffix.IsEmpty && tokenText.Length >= 1)
            {
                char b = ToLowerAscii(tokenText[^1]);
                if (b is 'u' or 'l')
                {
                    suffix = tokenText.Slice(tokenText.Length - 1, 1);
                    core = tokenText.Slice(0, tokenText.Length - 1);
                }
                else if (!isNonDecimalIntegerLiteral && b is 'f' or 'd' or 'm')
                {
                    suffix = tokenText.Slice(tokenText.Length - 1, 1);
                    core = tokenText.Slice(0, tokenText.Length - 1);
                }
                else if (b == 'n')
                {
                    error = "Native integer suffix 'n' is not supported.";
                    return false;
                }
            }

            bool hasDot = false;
            bool hasExp = false;

            for (int i = 0; i < core.Length; i++)
            {
                char c = core[i];
                if (c == '.')
                {
                    hasDot = true;
                }
                else if (!isNonDecimalIntegerLiteral && (c == 'e' || c == 'E'))
                {
                    hasExp = true;
                }
            }

            bool isRealSuffix =
                !isNonDecimalIntegerLiteral &&
                suffix.Length == 1 &&
                (ToLowerAscii(suffix[0]) is 'f' or 'd' or 'm');

            bool isReal =
                !isNonDecimalIntegerLiteral &&
                (hasDot || hasExp || isRealSuffix);

            if (isReal)
                return TryComputeReal(core, suffix, out value, out valueText, out error);

            return TryComputeInteger(core, suffix, out value, out valueText, out error);

            static char ToLowerAscii(char c) => (c >= 'A' && c <= 'Z') ? (char)(c + 32) : c;
            static bool TryComputeReal(ReadOnlySpan<char> core, ReadOnlySpan<char> suffix, out object? value, out string? valueText, out string? error)
            {
                value = null;
                valueText = null;
                error = null;

                string cleaned = RemoveUnderscores(core);

                char sfx = suffix.Length == 1 ? ToLowerAscii(suffix[0]) : '\0';

                if (sfx == 'm')
                {
                    if (!decimal.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var dec))
                    {
                        error = "Invalid decimal literal.";
                        return false;
                    }
                    value = dec;
                    valueText = dec.ToString(CultureInfo.InvariantCulture);
                    return true;
                }

                if (sfx == 'f')
                {
                    if (!float.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var f))
                    {
                        error = "Invalid float literal.";
                        return false;
                    }
                    if (float.IsInfinity(f))
                    {
                        error = "Floating-point literal is too large.";
                        return false;
                    }
                    value = f;
                    valueText = f.ToString("R", CultureInfo.InvariantCulture);
                    return true;
                }

                // No suffix selects double
                if (!double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                {
                    error = "Invalid double literal.";
                    return false;
                }
                if (double.IsInfinity(d))
                {
                    error = "Floating-point literal is too large.";
                    return false;
                }
                value = d;
                valueText = d.ToString("R", CultureInfo.InvariantCulture);
                return true;
            }
            static bool TryComputeInteger(ReadOnlySpan<char> core, ReadOnlySpan<char> suffix, out object? value, out string? valueText, out string? error)
            {
                value = null;
                valueText = null;
                error = null;

                int numberBase = 10;
                ReadOnlySpan<char> digits = core;

                if (digits.Length >= 2 && digits[0] == '0' && (digits[1] == 'x' || digits[1] == 'X'))
                {
                    numberBase = 16;
                    digits = digits.Slice(2);
                }
                else if (digits.Length >= 2 && digits[0] == '0' && (digits[1] == 'b' || digits[1] == 'B'))
                {
                    numberBase = 2;
                    digits = digits.Slice(2);
                }

                string cleanedDigits = RemoveUnderscores(digits);
                if (cleanedDigits.Length == 0)
                {
                    error = "Expected digits in numeric literal.";
                    return false;
                }

                if (!TryParseUnsignedBigInteger(cleanedDigits.AsSpan(), numberBase, out var bi))
                {
                    error = "Invalid digits for numeric base.";
                    return false;
                }

                // Decode according to the literal suffix
                if (suffix.Length == 1)
                {
                    char sfx = ToLowerAscii(suffix[0]);
                    if (sfx == 'u')
                    {
                        if (bi <= uint.MaxValue)
                            value = (uint)bi;
                        else if (bi <= ulong.MaxValue)
                            value = (ulong)bi;
                        else { error = "Integer literal is too large (unsigned)."; return false; }
                    }
                    else if (sfx == 'l')
                    {
                        if (bi <= long.MaxValue)
                            value = (long)bi;
                        else if (bi <= ulong.MaxValue)
                            value = (ulong)bi;
                        else
                        {
                            error = "Integer literal is too large (long/ulong).";
                            return false;
                        }
                    }
                    else
                    {
                        error = "Unsupported integer suffix.";
                        return false;
                    }
                }
                else if (suffix.Length == 2)
                {
                    char a = ToLowerAscii(suffix[0]);
                    char b = ToLowerAscii(suffix[1]);
                    if ((a == 'u' && b == 'l') || (a == 'l' && b == 'u'))
                    {
                        if (bi <= ulong.MaxValue)
                            value = (ulong)bi;
                        else { error = "Integer literal is too large (ulong)."; return false; }
                    }
                    else
                    {
                        error = "Unsupported integer suffix.";
                        return false;
                    }
                }
                else
                {
                    if (bi <= int.MaxValue)
                        value = (int)bi;
                    else if (bi <= uint.MaxValue)
                        value = (uint)bi;
                    else if (bi <= long.MaxValue)
                        value = (long)bi;
                    else if (bi <= ulong.MaxValue)
                        value = (ulong)bi;
                    else { error = "Integer literal is too large."; return false; }
                }

                valueText = ((IFormattable)value!).ToString(null, CultureInfo.InvariantCulture);
                return true;
            }
            static bool TryParseUnsignedBigInteger(ReadOnlySpan<char> s, int numberBase, out BigInteger value)
            {
                value = BigInteger.Zero;

                for (int i = 0; i < s.Length; i++)
                {
                    int d = DigitValue(s[i]);
                    if (d < 0 || d >= numberBase)
                        return false;

                    value = value * numberBase + d;
                }

                return true;

                static int DigitValue(char c)
                {
                    if (c >= '0' && c <= '9') return c - '0';
                    if (c >= 'a' && c <= 'f') return 10 + (c - 'a');
                    if (c >= 'A' && c <= 'F') return 10 + (c - 'A');
                    return -1;
                }
            }
            static string RemoveUnderscores(ReadOnlySpan<char> s)
            {
                int idx = s.IndexOf('_');
                if (idx < 0)
                    return s.ToString();

                char[] tmp = new char[s.Length];
                int n = 0;
                for (int i = 0; i < s.Length; i++)
                {
                    char c = s[i];
                    if (c != '_')
                        tmp[n++] = c;
                }
                return new string(tmp, 0, n);
            }
        }
        private static bool TryComputeRawStringValue(ReadOnlySpan<char> tokenText, out string value)
        {
            value = string.Empty;

            // Remove the optional UTF-8 suffix
            if (tokenText.Length >= 2 && (tokenText[^2] == 'u' || tokenText[^2] == 'U') && tokenText[^1] == '8')
                tokenText = tokenText.Slice(0, tokenText.Length - 2);

            if (tokenText.Length < 6)
                return false;

            int quoteCount = 0;
            while (quoteCount < tokenText.Length && tokenText[quoteCount] == '"')
                quoteCount++;

            if (quoteCount < 3)
                return false;

            for (int i = 0; i < quoteCount; i++)
            {
                if (tokenText[tokenText.Length - 1 - i] != '"')
                    return false;
            }

            var inner = tokenText.Slice(quoteCount, tokenText.Length - 2 * quoteCount);

            bool hasNewLine = false;
            for (int i = 0; i < inner.Length; i++)
            {
                if (IsNewLineChar(inner[i])) { hasNewLine = true; break; }
            }
            if (!hasNewLine)
            {
                value = inner.ToString();
                return true;
            }

            int i0 = 0;

            while (i0 < inner.Length && IsWhitespaceButNotNewLine(inner[i0]))
                i0++;

            if (i0 < inner.Length && IsNewLineChar(inner[i0]))
                i0 += ConsumeNewLineSpan(inner, i0);

            int lastNl = -1;
            for (int i = inner.Length - 1; i >= i0; i--)
            {
                if (IsNewLineChar(inner[i]))
                {
                    lastNl = inner[i] == '\n' && i > i0 && inner[i - 1] == '\r'
                        ? i - 1
                        : i;
                    break;
                }
            }
            if (lastNl < 0)
                return false;

            int lastNlLen = ConsumeNewLineSpan(inner, lastNl);
            int indentStart = lastNl + lastNlLen;

            var indent = inner.Slice(indentStart);
            for (int i = 0; i < indent.Length; i++)
            {
                if (!IsWhitespaceButNotNewLine(indent[i]))
                    return false;
            }

            var contentPart = inner.Slice(i0, lastNl - i0);

            var sb = new StringBuilder(contentPart.Length);

            int p = 0;
            bool atLineStart = true;

            while (p < contentPart.Length)
            {
                if (atLineStart && indent.Length > 0)
                {
                    if (contentPart.Slice(p).StartsWith(indent, StringComparison.Ordinal))
                    {
                        p += indent.Length;
                    }
                    else
                    {
                        if (!IsNewLineChar(contentPart[p]))
                            return false;
                    }

                    if (p >= contentPart.Length)
                        break;
                }

                char c = contentPart[p];

                if (IsNewLineChar(c))
                {
                    int newLineLength = ConsumeNewLineSpan(contentPart, p);
                    sb.Append(contentPart.Slice(p, newLineLength));
                    p += newLineLength;
                    atLineStart = true;
                    continue;
                }

                sb.Append(c);
                atLineStart = false;
                p++;
            }

            value = sb.ToString();
            return true;

            static int ConsumeNewLineSpan(ReadOnlySpan<char> s, int pos)
            {
                if (pos < s.Length && s[pos] == '\r' && pos + 1 < s.Length && s[pos + 1] == '\n')
                    return 2;
                return 1;
            }
        }

        private static bool TryComputeCharValue(ReadOnlySpan<char> tokenText, out char value)
        {
            value = default;

            if (tokenText.Length < 3 || tokenText[0] != '\'' || tokenText[^1] != '\'')
                return false;

            var inner = tokenText.Slice(1, tokenText.Length - 2);

            if (inner.Length == 1)
            {
                value = inner[0];
                return true;
            }

            if (inner.Length >= 2 && inner[0] == '\\')
            {
                int i = 1;
                if (!TryDecodeEscape(inner, ref i, allowSurrogatePairInString: false, out var decoded))
                    return false;

                if (decoded.Length != 1)
                    return false;

                value = decoded[0];
                return i == inner.Length;
            }

            return false;
        }

        private static bool TryComputeStringValue(ReadOnlySpan<char> tokenText, out string value)
        {
            value = string.Empty;

            // Remove the optional UTF-8 suffix
            if (tokenText.Length >= 2 && (tokenText[^2] == 'u' || tokenText[^2] == 'U') && tokenText[^1] == '8')
                tokenText = tokenText.Slice(0, tokenText.Length - 2);

            // Remove interpolation prefixes
            while (tokenText.Length > 0 && tokenText[0] == '$')
                tokenText = tokenText.Slice(1);

            bool verbatim = false;

            // Verbatim string
            if (tokenText.Length >= 2 && tokenText[0] == '@' && tokenText[1] == '"')
            {
                verbatim = true;
                tokenText = tokenText.Slice(1);
            }

            // Raw string
            if (tokenText.Length >= 3 && tokenText[0] == '"' && tokenText[1] == '"' && tokenText[2] == '"')
                return false;

            if (tokenText.Length < 2 || tokenText[0] != '"' || tokenText[^1] != '"')
                return false;

            var inner = tokenText.Slice(1, tokenText.Length - 2);

            if (verbatim)
            {
                // Decode doubled quotes
                var sb = new StringBuilder(inner.Length);
                for (int i = 0; i < inner.Length; i++)
                {
                    char c = inner[i];
                    if (c == '"' && i + 1 < inner.Length && inner[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                value = sb.ToString();
                return true;
            }
            else
            {
                var sb = new StringBuilder(inner.Length);
                for (int i = 0; i < inner.Length; i++)
                {
                    char c = inner[i];
                    if (c == '\\')
                    {
                        i++;
                        if (!TryDecodeEscape(inner, ref i, allowSurrogatePairInString: true, out var decoded))
                            return false;

                        sb.Append(decoded);
                        i--;
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                value = sb.ToString();
                return true;
            }
        }
        private void ConsumeHexDigitsVariable(int minCount, int maxCount)
        {
            int firstDigitPos = _pos;
            int count = 0;

            while (count < maxCount && IsHexDigit(Current()))
            {
                _pos++;
                count++;
            }

            if (count < minCount)
                Diagnostics.Add(new SyntaxDiagnostic(firstDigitPos, "Invalid hex digit in escape sequence."));
        }
        private static bool TryDecodeEscape(ReadOnlySpan<char> s, ref int i, bool allowSurrogatePairInString, out string decoded)
        {
            decoded = string.Empty;
            if ((uint)i >= (uint)s.Length) return false;

            char c = s[i++];
            switch (c)
            {
                case '\'': decoded = "'"; return true;
                case '"': decoded = "\""; return true;
                case '\\': decoded = "\\"; return true;
                case '0': decoded = "\0"; return true;
                case 'a': decoded = "\a"; return true;
                case 'b': decoded = "\b"; return true;
                case 'e': decoded = "\u001B"; return true;
                case 'f': decoded = "\f"; return true;
                case 'n': decoded = "\n"; return true;
                case 'r': decoded = "\r"; return true;
                case 't': decoded = "\t"; return true;
                case 'v': decoded = "\v"; return true;

                case 'x':
                    {
                        // Variable length hexadecimal escape
                        int val = 0, digits = 0;
                        while (digits < 4 && (uint)i < (uint)s.Length)
                        {
                            int h = Hex(s[i]);
                            if (h < 0) break;
                            val = (val << 4) | h;
                            i++; digits++;
                        }
                        if (digits == 0) return false;
                        decoded = ((char)val).ToString();
                        return true;
                    }

                case 'u':
                    {
                        if (i + 4 > s.Length) return false;
                        int val = 0;
                        for (int k = 0; k < 4; k++)
                        {
                            int h = Hex(s[i++]);
                            if (h < 0) return false;
                            val = (val << 4) | h;
                        }
                        decoded = ((char)val).ToString();
                        return true;
                    }

                case 'U':
                    {
                        if (i + 8 > s.Length) return false;
                        int code = 0;
                        for (int k = 0; k < 8; k++)
                        {
                            int h = Hex(s[i++]);
                            if (h < 0) return false;
                            code = (code << 4) | h;
                        }

                        if (code <= 0xFFFF)
                        {
                            decoded = ((char)code).ToString();
                            return true;
                        }

                        if (!allowSurrogatePairInString || code > 0x10FFFF)
                            return false;

                        code -= 0x10000;
                        char hi = (char)(0xD800 + (code >> 10));
                        char lo = (char)(0xDC00 + (code & 0x3FF));
                        decoded = new string(new[] { hi, lo });
                        return true;
                    }

                default:
                    return false;
            }

            static int Hex(char ch)
            {
                if (ch >= '0' && ch <= '9') return ch - '0';
                if (ch >= 'a' && ch <= 'f') return 10 + (ch - 'a');
                if (ch >= 'A' && ch <= 'F') return 10 + (ch - 'A');
                return -1;
            }
        }

        #region Helpers
        private bool IsAtEnd() => _pos >= _text.Length;
        private char Current() => _pos < _text.Length ? _text[_pos] : '\0';
        private char Peek(int offset) => (_pos + offset) < _text.Length ? _text[_pos + offset] : '\0';

        private bool Match(string s)
        {
            if (_pos + s.Length > _text.Length)
                return false;
            for (int i = 0; i < s.Length; i++)
            {
                if (_text[_pos + i] != s[i])
                    return false;
            }
            return true;
        }

        private int CountWhile(char ch)
        {
            int i = 0;
            while ((_pos + i) < _text.Length && _text[_pos + i] == ch)
                i++;
            return i;
        }

        private int CountWhileFrom(int pos, char ch)
        {
            int i = 0;
            while ((pos + i) < _text.Length && _text[pos + i] == ch)
                i++;
            return i;
        }

        private static bool IsWhitespaceButNotNewLine(char c)
            => char.IsWhiteSpace(c) && !IsNewLineChar(c);

        private static bool IsNewLineChar(char c)
            => c == '\r' || c == '\n' || c == '\u0085' || c == '\u2028' || c == '\u2029';

        private int ConsumeNewLine()
        {
            char c = Current();
            if (c == '\r' && Peek(1) == '\n')
            {
                _pos += 2;
                return 2;
            }
            _pos++;
            return 1;
        }

        private static bool IsHexDigit(char c)
            => (c >= '0' && c <= '9') ||
               (c >= 'a' && c <= 'f') ||
               (c >= 'A' && c <= 'F');

        private void ConsumeHexDigits(int count)
        {
            for (int i = 0; i < count; i++)
            {
                if (!IsHexDigit(Current()))
                {
                    Diagnostics.Add(new SyntaxDiagnostic(_pos, "Invalid hex digit in escape sequence."));
                    return;
                }
                _pos++;
            }
        }
        private bool TryReadUnicodeEscape(out string text, out int consumed)
        {
            text = string.Empty;
            consumed = 0;

            if (Current() != '\\')
                return false;

            char kind = Peek(1);
            if (kind != 'u' && kind != 'U')
                return false;

            int digits = kind == 'u' ? 4 : 8;
            uint value = 0;

            for (int i = 0; i < digits; i++)
            {
                char digit = Peek(2 + i);
                int hex;
                if (digit >= '0' && digit <= '9') hex = digit - '0';
                else if (digit >= 'a' && digit <= 'f') hex = 10 + digit - 'a';
                else if (digit >= 'A' && digit <= 'F') hex = 10 + digit - 'A';
                else return false;

                value = (value << 4) | (uint)hex;
            }

            if (value > 0x10FFFF)
                return false;

            text = value <= char.MaxValue
                ? ((char)value).ToString()
                : char.ConvertFromUtf32((int)value);
            consumed = 2 + digits;
            return true;
        }
        private static bool IsIdentifierStartText(string text)
        {
            if (text.Length == 0)
                return false;

            if (text.Length == 1 && text[0] == '_')
                return true;

            return IsIdentifierStartCategory(CharUnicodeInfo.GetUnicodeCategory(text, 0));
        }
        private static bool IsIdentifierPartText(string text)
        {
            if (text.Length == 0)
                return false;

            if (text.Length == 1 && text[0] == '_')
                return true;

            var category = CharUnicodeInfo.GetUnicodeCategory(text, 0);
            return IsIdentifierStartCategory(category) || IsIdentifierPartCategory(category);
        }
        private static bool IsIdentifierStartChar(char c)
            => c == '_' || IsIdentifierStartCategory(CharUnicodeInfo.GetUnicodeCategory(c));
        private static bool IsIdentifierPartChar(char c)
        {
            if (IsIdentifierStartChar(c))
                return true;

            return IsIdentifierPartCategory(CharUnicodeInfo.GetUnicodeCategory(c));
        }
        private static bool IsIdentifierStartCategory(UnicodeCategory category)
            => category == UnicodeCategory.UppercaseLetter ||
               category == UnicodeCategory.LowercaseLetter ||
               category == UnicodeCategory.TitlecaseLetter ||
               category == UnicodeCategory.ModifierLetter ||
               category == UnicodeCategory.OtherLetter ||
               category == UnicodeCategory.LetterNumber;

        private static bool IsIdentifierPartCategory(UnicodeCategory category)
            => category == UnicodeCategory.DecimalDigitNumber ||
               category == UnicodeCategory.ConnectorPunctuation ||
               category == UnicodeCategory.NonSpacingMark ||
               category == UnicodeCategory.SpacingCombiningMark ||
               category == UnicodeCategory.Format;
        #endregion

        internal readonly struct Snapshot
        {
            public readonly int Pos;
            public readonly bool AtStartOfLine;

            public readonly LexMode Mode;

            // Current interpolated string state
            public readonly bool IsVerbatim;
            public readonly bool IsRaw;
            public readonly bool IsRawMultiLine;
            public readonly int Dollars;
            public readonly int QuoteCount;

            public readonly int InterpBraceDepth;

            // Mode frames are flattened for deterministic restore
            public readonly FrameSnapshot[] Frames;
            public readonly ConditionalFrameSnapshot[] ConditionalFrames;
            public readonly string[] PreprocessorSymbols;
            public readonly bool SeenNonDirectiveToken;
            public readonly bool ReportedUnterminatedPreprocessor;

            public readonly int DiagnosticCount;

            public Snapshot(
                int pos,
                bool atStartOfLine,
                LexMode mode,
                bool isVerbatim,
                bool isRaw,
                bool isRawMultiLine,
                int dollars,
                int quoteCount,
                int interpBraceDepth,
                FrameSnapshot[] frames,
                ConditionalFrameSnapshot[] conditionalFrames,
                string[] preprocessorSymbols,
                bool seenNonDirectiveToken,
                bool reportedUnterminatedPreprocessor,
                int diagnosticCount)
            {
                Pos = pos;
                AtStartOfLine = atStartOfLine;
                Mode = mode;
                IsVerbatim = isVerbatim;
                IsRaw = isRaw;
                IsRawMultiLine = isRawMultiLine;
                Dollars = dollars;
                QuoteCount = quoteCount;
                InterpBraceDepth = interpBraceDepth;
                Frames = frames ?? Array.Empty<FrameSnapshot>();
                ConditionalFrames = conditionalFrames ?? Array.Empty<ConditionalFrameSnapshot>();
                PreprocessorSymbols = preprocessorSymbols ?? Array.Empty<string>();
                SeenNonDirectiveToken = seenNonDirectiveToken;
                ReportedUnterminatedPreprocessor = reportedUnterminatedPreprocessor;
                DiagnosticCount = diagnosticCount;
            }
        }
        internal readonly struct FrameSnapshot
        {
            public readonly LexMode Mode;
            public readonly bool IsVerbatim;
            public readonly bool IsRaw;
            public readonly bool IsRawMultiLine;
            public readonly int Dollars;
            public readonly int QuoteCount;
            public readonly int BraceDepth;

            public FrameSnapshot(LexMode mode, bool isVerbatim, bool isRaw, bool isRawMultiLine, int dollars, int quoteCount, int braceDepth)
            {
                Mode = mode;
                IsVerbatim = isVerbatim;
                IsRaw = isRaw;
                IsRawMultiLine = isRawMultiLine;
                Dollars = dollars;
                QuoteCount = quoteCount;
                BraceDepth = braceDepth;
            }
        }
        internal readonly struct ConditionalFrameSnapshot
        {
            public readonly bool ParentActive;
            public readonly bool BranchActive;
            public readonly bool AnyBranchTaken;
            public readonly bool ElseSeen;
            public readonly int DirectiveStart;

            public ConditionalFrameSnapshot(bool parentActive, bool branchActive, bool anyBranchTaken, bool elseSeen, int directiveStart)
            {
                ParentActive = parentActive;
                BranchActive = branchActive;
                AnyBranchTaken = anyBranchTaken;
                ElseSeen = elseSeen;
                DirectiveStart = directiveStart;
            }
        }

        // Snapshots restore lexer state when buffered tokens are discarded
        internal Snapshot CaptureSnapshot()
        {
            var frames = _modeStack.ToArray();
            var snap = new FrameSnapshot[frames.Length];

            for (int i = 0; i < frames.Length; i++)
            {
                var f = frames[i];
                snap[i] = new FrameSnapshot(
                    f.Mode,
                    f.State.IsVerbatim,
                    f.State.IsRaw,
                    f.State.IsRawMultiLine,
                    f.State.Dollars,
                    f.State.QuoteCount,
                    f.BraceDepth);
            }

            var conditionalSnap = new ConditionalFrameSnapshot[_conditionalStack.Count];
            for (int i = 0; i < _conditionalStack.Count; i++)
            {
                var f = _conditionalStack[i];
                conditionalSnap[i] = new ConditionalFrameSnapshot(
                    f.ParentActive,
                    f.BranchActive,
                    f.AnyBranchTaken,
                    f.ElseSeen,
                    f.DirectiveStart);
            }

            return new Snapshot(
                _pos,
                _atStartOfLine,
                _mode,
                _is.IsVerbatim,
                _is.IsRaw,
                _is.IsRawMultiLine,
                _is.Dollars,
                _is.QuoteCount,
                _interpBraceDepth,
                snap,
                conditionalSnap,
                _preprocessorSymbols.ToArray(),
                _seenNonDirectiveToken,
                _reportedUnterminatedPreprocessor,
                Diagnostics.Count);
        }
        internal void RestoreSnapshot(Snapshot s)
        {
            _pos = s.Pos;
            _atStartOfLine = s.AtStartOfLine;
            _mode = (LexMode)s.Mode;

            _is = new InterpolatedState
            {
                IsVerbatim = s.IsVerbatim,
                IsRaw = s.IsRaw,
                IsRawMultiLine = s.IsRawMultiLine,
                Dollars = s.Dollars,
                QuoteCount = s.QuoteCount
            };

            _interpBraceDepth = s.InterpBraceDepth;
            _seenNonDirectiveToken = s.SeenNonDirectiveToken;
            _reportedUnterminatedPreprocessor = s.ReportedUnterminatedPreprocessor;

            _modeStack.Clear();

            for (int i = s.Frames.Length - 1; i >= 0; i--)
            {
                var f = s.Frames[i];
                var st = new InterpolatedState
                {
                    IsVerbatim = f.IsVerbatim,
                    IsRaw = f.IsRaw,
                    IsRawMultiLine = f.IsRawMultiLine,
                    Dollars = f.Dollars,
                    QuoteCount = f.QuoteCount
                };
                _modeStack.Push(new ModeFrame((LexMode)f.Mode, st, f.BraceDepth));
            }

            _conditionalStack.Clear();
            for (int i = 0; i < s.ConditionalFrames.Length; i++)
            {
                var f = s.ConditionalFrames[i];
                _conditionalStack.Add(new ConditionalFrame
                {
                    ParentActive = f.ParentActive,
                    BranchActive = f.BranchActive,
                    AnyBranchTaken = f.AnyBranchTaken,
                    ElseSeen = f.ElseSeen,
                    DirectiveStart = f.DirectiveStart
                });
            }

            _preprocessorSymbols.Clear();
            for (int i = 0; i < s.PreprocessorSymbols.Length; i++)
                _preprocessorSymbols.Add(s.PreprocessorSymbols[i]);

            // Diagnostics produced after the snapshot are speculative
            if (Diagnostics.Count > s.DiagnosticCount)
                Diagnostics.RemoveRange(s.DiagnosticCount, Diagnostics.Count - s.DiagnosticCount);
        }
    }

    // Buffered token stream with reset and synthetic token injection
    internal sealed class SlidingTokenWindow
    {
        public readonly struct TokenWindowMark
        {
            public readonly int Index;
            public readonly int InjectedIndex;
            public readonly SyntaxToken[] Injected;
            public readonly int LogicalPosition;

            public TokenWindowMark(int index, int injectedIndex, SyntaxToken[] injected, int logicalPosition)
            {
                Index = index;
                InjectedIndex = injectedIndex;
                Injected = injected ?? Array.Empty<SyntaxToken>();
                LogicalPosition = logicalPosition;
            }
        }
        private readonly Lexer _lexer;

        private readonly List<SyntaxToken> _tokens = new();
        private readonly List<Lexer.Snapshot> _snapshots = new();

        private int _index;
        private readonly List<SyntaxToken> _injected = new();
        private int _injectedIndex;

        private int _logicalPosition;
        public IReadOnlyList<PragmaWarningDirective> PragmaWarnings => _lexer.PragmaWarnings;
        public int Position => _index;
        public SyntaxToken Current => Peek(0);
        public SyntaxKind CurrentKind => Current.Kind;
        public IReadOnlyList<SyntaxDiagnostic> LexerDiagnostics => _lexer.Diagnostics;
        public int Mark() => _index;
        public SlidingTokenWindow(Lexer lexer)
        {
            _lexer = lexer ?? throw new ArgumentNullException(nameof(lexer));
        }


        public SyntaxToken Peek(int offset)
        {
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));

            int injectedRemaining = _injected.Count - _injectedIndex;
            if (offset < injectedRemaining)
                return _injected[_injectedIndex + offset];

            offset -= injectedRemaining;
            Ensure(_index + offset);
            return _tokens[_index + offset];
        }

        public SyntaxToken EatToken()
        {
            _logicalPosition++;

            int injectedRemaining = _injected.Count - _injectedIndex;
            if (injectedRemaining > 0)
            {
                var t = _injected[_injectedIndex++];
                if (_injectedIndex == _injected.Count)
                {
                    _injected.Clear();
                    _injectedIndex = 0;
                }
                return t;
            }

            var tok = CurrentFromBuffer();
            _index++;
            return tok;
        }
        public TokenWindowMark MarkState()
        => new TokenWindowMark(_index, _injectedIndex, _injected.ToArray(), _logicalPosition);

        public void Reset(TokenWindowMark mark)
        {
            _index = mark.Index;
            _injected.Clear();
            _injected.AddRange(mark.Injected);
            _injectedIndex = mark.InjectedIndex;
            _logicalPosition = mark.LogicalPosition;
        }

        public void Reset(int mark)
        {
            _index = mark;
            _injected.Clear();
            _injectedIndex = 0;
            _logicalPosition = mark;
        }
        private SyntaxToken CurrentFromBuffer()
        {
            Ensure(_index);
            return _tokens[_index];
        }

        public void PrependInjected(params SyntaxToken[] tokens)
        {
            if (tokens == null || tokens.Length == 0) return;

            if (_injected.Count == 0)
            {
                _injected.AddRange(tokens);
                _injectedIndex = 0;
                return;
            }
            // New split tokens must precede previously injected tokens
            var remaining = _injected.GetRange(_injectedIndex, _injected.Count - _injectedIndex);
            _injected.Clear();
            _injectedIndex = 0;
            _injected.AddRange(tokens);
            _injected.AddRange(remaining);
        }
        public void TruncateTo(int index)
        {
            if (index < 0 || index > _tokens.Count) throw new ArgumentOutOfRangeException(nameof(index));
            if (index == _tokens.Count) return;

            _lexer.RestoreSnapshot(_snapshots[index]);

            _tokens.RemoveRange(index, _tokens.Count - index);
            _snapshots.RemoveRange(index, _snapshots.Count - index);

            if (_index > index) _index = index;

            _injected.Clear();
            _injectedIndex = 0;
            _logicalPosition = Math.Min(_logicalPosition, index);
        }

        private void Ensure(int i)
        {
            while (_tokens.Count <= i)
            {
                _snapshots.Add(_lexer.CaptureSnapshot());
                _tokens.Add(_lexer.NextToken());
            }
        }
        public void EnterInterpolationFormat()
        {
            TruncateTo(_index);
            _lexer.EnterInterpolationFormat();
        }

    }
}
