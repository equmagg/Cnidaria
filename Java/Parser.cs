using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Cnidaria.Java;

///<summary>Buffers the tokens the parser looks ahead at</summary>
internal sealed class SlidingTokenWindow
{
    private readonly Lexer _lexer;
    private SyntaxToken[] _buffer = new SyntaxToken[32];
    private int _start;
    private int _count;

    public SlidingTokenWindow(Lexer lexer) => _lexer = lexer;

    ///<summary>Counts the consumed tokens</summary>
    public int Position { get; private set; }

    ///<summary>The last consumed token</summary>
    public SyntaxToken Previous { get; private set; }

    public SyntaxToken Current => Peek(0);
    public SyntaxKind CurrentKind => Peek(0).Kind;
    public IReadOnlyList<SyntaxDiagnostic> LexerDiagnostics => _lexer.Diagnostics;

    ///<summary>Returns a token without consuming it, past the end it is the end-of-file token</summary>
    public SyntaxToken Peek(int offset)
    {
        while (offset >= _count)
        {
            if (_count > 0 && _buffer[_start + _count - 1].Kind == SyntaxKind.EndOfFileToken)
                return _buffer[_start + _count - 1];

            if (_start + _count == _buffer.Length)
                MakeRoom();

            _buffer[_start + _count] = _lexer.NextToken();
            _count++;
        }

        return _buffer[_start + offset];
    }

    ///<summary>Consumes the current token unless it is the end-of-file token</summary>
    public SyntaxToken EatToken()
    {
        SyntaxToken token = Peek(0);
        if (token.Kind == SyntaxKind.EndOfFileToken)
            return token;

        _start++;
        _count--;
        Position++;
        Previous = token;
        return token;
    }

    ///<summary>Tells whether a line ends between the token and the one before it</summary>
    public bool IsFirstOnLine(int offset)
    {
        SyntaxToken previous = offset == 0 ? Previous : Peek(offset - 1);
        return HasEndOfLine(previous.TrailingTrivia) || HasEndOfLine(Peek(offset).LeadingTrivia);
    }

    private static bool HasEndOfLine(IReadOnlyList<SyntaxTrivia>? trivia)
    {
        if (trivia is null)
            return false;

        foreach (SyntaxTrivia item in trivia)
        {
            if (item.Kind == TriviaKind.EndOfLineTrivia)
                return true;
        }

        return false;
    }

    ///<summary>Consumes a part of the current token and leaves the rest</summary>
    public void ReplaceCurrent(SyntaxToken token)
    {
        _buffer[_start] = token;
        Position++;
    }

    ///<summary>Makes the rest of the source read as empty</summary>
    public void Truncate()
    {
        SyntaxToken current = Peek(0);
        _buffer[_start] = new SyntaxToken(
            SyntaxKind.EndOfFileToken, new TextSpan(current.Span.Start, 0), null, null, [], []);
        _count = 1;
    }

    private void MakeRoom()
    {
        SyntaxToken[] target = _count > _buffer.Length / 2 ? new SyntaxToken[_buffer.Length * 2] : _buffer;
        Array.Copy(_buffer, _start, target, 0, _count);
        _buffer = target;
        _start = 0;
    }
}

///<summary>Builds a syntax tree from a token stream</summary>
public sealed class Parser
{
    private readonly SlidingTokenWindow _tokens;
    private readonly List<SyntaxDiagnostic> _diagnostics = new();
    private bool _isTooDeep;

    // The '->' after a case constant or guard ends the label, so it cannot start a lambda body
    private bool _isCaseLabel;

    public IReadOnlyList<SyntaxDiagnostic> Diagnostics => _diagnostics;
    public IReadOnlyList<SyntaxDiagnostic> LexerDiagnostics => _tokens.LexerDiagnostics;

    public Parser(string text, LexerOptions? lexerOptions = null)
        => _tokens = new SlidingTokenWindow(new Lexer(text, lexerOptions));

    ///<summary>Parses the complete source text</summary>
    public CompilationUnitSyntax Parse() => ParseCompilationUnit();

    // Token matching and recovery

    private SyntaxKind CurrentKind => _tokens.CurrentKind;

    private SyntaxKind PeekKind(int offset) => _tokens.Peek(offset).Kind;

    private bool IsContextual(int offset, SyntaxKind contextualKind)
    {
        SyntaxToken token = _tokens.Peek(offset);
        return token.Kind == SyntaxKind.IdentifierToken && token.ContextualKind == contextualKind;
    }

    // One mistake often fails several checks at the same token, only the first one is reported
    private void AddDiagnostic(int position, string message)
    {
        if (_isTooDeep || (_diagnostics.Count > 0 && _diagnostics[_diagnostics.Count - 1].Index == position))
            return;

        // The lexer has already reported a bad token
        SyntaxToken current = _tokens.Current;
        if (current.Kind != SyntaxKind.BadToken || current.Span.Start != position)
            _diagnostics.Add(new SyntaxDiagnostic(position, message));
    }

    private SyntaxToken MatchToken(SyntaxKind kind)
    {
        SyntaxToken token = _tokens.Current;
        if (token.Kind == kind)
            return _tokens.EatToken();

        AddDiagnostic(token.Span.Start, $"Expected token '{kind}', found '{token.Kind}'.");
        return CreateMissingToken(kind, token.Span.Start);
    }

    ///<summary>Matches the token that ends a construct, skipping unexpected tokens on the same line in front of it</summary>
    private SyntaxToken MatchEndToken(SyntaxKind kind)
    {
        if (CurrentKind == kind)
            return _tokens.EatToken();

        // A longer run of tokens is code of its own
        const int MaxSkippedTokens = 64;

        SyntaxToken missing = MatchToken(kind);
        int depth = 0;
        for (int offset = 0; offset < MaxSkippedTokens; offset++)
        {
            SyntaxKind current = PeekKind(offset);
            if (current == kind && depth <= 0)
            {
                while (offset-- > 0)
                    _tokens.EatToken();

                return _tokens.EatToken();
            }

            // The header of a type can take several lines
            if (current is SyntaxKind.SemicolonToken or SyntaxKind.OpenBraceToken or SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken ||
                (kind != SyntaxKind.OpenBraceToken && _tokens.IsFirstOnLine(offset)))
            {
                return missing;
            }

            if (current == SyntaxKind.OpenParenToken)
                depth++;
            else if (current == SyntaxKind.CloseParenToken)
                depth--;
        }

        return missing;
    }

    private SyntaxToken MatchContextualKeyword(SyntaxKind contextualKind)
    {
        if (IsContextual(0, contextualKind))
            return _tokens.EatToken();

        int position = _tokens.Current.Span.Start;
        AddDiagnostic(position, $"Expected contextual keyword '{contextualKind}'.");
        return CreateMissingToken(SyntaxKind.IdentifierToken, position);
    }

    private SyntaxToken EatOptionalToken(SyntaxKind kind) => CurrentKind == kind ? _tokens.EatToken() : default;

    private SyntaxToken EatOptionalContextualKeyword(SyntaxKind contextualKind)
        => IsContextual(0, contextualKind) ? _tokens.EatToken() : default;

    private static SyntaxToken CreateMissingToken(SyntaxKind kind, int position)
        => new SyntaxToken(kind, new TextSpan(position, 0), null, null, [], []);

    private IdentifierNameSyntax CreateMissingName(int position)
        => new IdentifierNameSyntax(CreateMissingToken(SyntaxKind.IdentifierToken, position));

    private SyntaxToken MatchVariableName(bool allowUnnamed)
    {
        if (CurrentKind != SyntaxKind.UnderscoreKeyword)
            return MatchToken(SyntaxKind.IdentifierToken);

        if (!allowUnnamed)
            AddDiagnostic(_tokens.Current.Span.Start, "'_' cannot be used as a name here.");

        return _tokens.EatToken();
    }

    private SyntaxToken MatchTypeName()
    {
        SyntaxToken token = _tokens.Current;
        if (token.Kind == SyntaxKind.IdentifierToken && token.ContextualKind is
            SyntaxKind.PermitsKeyword or
            SyntaxKind.RecordKeyword or
            SyntaxKind.SealedKeyword or
            SyntaxKind.VarKeyword or
            SyntaxKind.YieldKeyword)
        {
            AddDiagnostic(token.Span.Start, $"'{token.ValueText}' cannot be used as the name of a type.");
        }

        return MatchToken(SyntaxKind.IdentifierToken);
    }

    private void SkipTokens(Func<bool> isEnd)
    {
        SyntaxToken token = _tokens.Current;
        AddDiagnostic(token.Span.Start, $"Unexpected token '{token.Kind}'.");
        do
        {
            _tokens.EatToken();
        }
        while (CurrentKind != SyntaxKind.EndOfFileToken && !isEnd());
    }

    // Past this depth the rest of the file reads as empty, so that every caller returns
    private void EnsureStack()
    {
        if (_isTooDeep || RuntimeHelpers.TryEnsureSufficientExecutionStack())
            return;

        AddDiagnostic(_tokens.Current.Span.Start, "The program is nested too deeply to be parsed.");
        _isTooDeep = true;
        _tokens.Truncate();
    }

    private SeparatedSyntaxList<T> ParseSeparatedList<T>(Func<T> parseElement, SyntaxKind separatorKind = SyntaxKind.CommaToken)
        where T : SyntaxNode
    {
        T first = parseElement();
        if (CurrentKind != separatorKind)
            return new SeparatedSyntaxList<T>([first], []);

        var nodes = new List<T> { first };
        var separators = new List<SyntaxToken>();
        while (CurrentKind == separatorKind)
        {
            separators.Add(_tokens.EatToken());
            nodes.Add(parseElement());
        }

        return new SeparatedSyntaxList<T>(nodes.ToArray(), separators.ToArray());
    }

    private SeparatedSyntaxList<T> ParseTerminatedList<T>(Func<T> parseElement, Func<bool> canStartElement) where T : SyntaxNode
    {
        var nodes = new List<T>();
        var separators = new List<SyntaxToken>();
        if (CurrentKind == SyntaxKind.CommaToken && PeekKind(1) is SyntaxKind.CloseBraceToken or SyntaxKind.SemicolonToken)
        {
            separators.Add(_tokens.EatToken());
            return new SeparatedSyntaxList<T>([], separators.ToArray());
        }

        while (CurrentKind is not (SyntaxKind.CloseBraceToken or SyntaxKind.SemicolonToken or SyntaxKind.EndOfFileToken))
        {
            if (canStartElement())
            {
                nodes.Add(parseElement());
                if (CurrentKind == SyntaxKind.CommaToken)
                    separators.Add(_tokens.EatToken());
                else if (canStartElement())
                    separators.Add(MatchToken(SyntaxKind.CommaToken));
            }
            else if (CurrentKind == SyntaxKind.CommaToken || !_tokens.IsFirstOnLine(0))
            {
                SkipTokens(() => CurrentKind is SyntaxKind.CloseBraceToken or SyntaxKind.SemicolonToken || canStartElement());
            }
            else
            {
                break;
            }
        }

        return new SeparatedSyntaxList<T>(nodes.ToArray(), separators.ToArray());
    }

    // Compilation units

    private CompilationUnitSyntax ParseCompilationUnit()
    {
        PackageDeclarationSyntax? package = PeekKind(SkipAnnotations(0)) == SyntaxKind.PackageKeyword
            ? ParsePackageDeclaration()
            : null;

        var imports = new List<ImportDeclarationSyntax>();
        var members = new List<MemberDeclarationSyntax>();
        ModuleDeclarationSyntax? module = null;
        bool isImportReported = false;

        while (CurrentKind != SyntaxKind.EndOfFileToken)
        {
            int start = _tokens.Current.Span.Start;
            if (CurrentKind == SyntaxKind.ImportKeyword)
            {
                if (!isImportReported && (members.Count > 0 || module is not null))
                {
                    AddDiagnostic(start, "Import declarations must precede all other declarations.");
                    isImportReported = true;
                }

                imports.Add(ParseImportDeclaration());
            }
            else if (module is null && IsModuleDeclarationStart())
            {
                if (package is not null || members.Count > 0)
                    AddDiagnostic(start, "A module declaration cannot share its file with packages or types.");

                module = ParseModuleDeclaration();
            }
            else if (CanStartMember())
            {
                MemberDeclarationSyntax member = ParseMemberDeclaration(typeName: null, isRecord: false);
                if (member.Kind == SyntaxKind.InitializerDeclaration)
                    AddDiagnostic(start, "An initializer must be a member of a class.");
                else if (module is not null)
                    AddDiagnostic(start, "A module declaration cannot share its file with packages or types.");

                members.Add(member);
            }
            else
            {
                SkipTokens(() => CurrentKind == SyntaxKind.ImportKeyword || CanStartMember());
            }
        }

        return new CompilationUnitSyntax(
            package,
            new SyntaxList<ImportDeclarationSyntax>(imports.ToArray()),
            module,
            new SyntaxList<MemberDeclarationSyntax>(members.ToArray()),
            _tokens.EatToken());
    }

    private PackageDeclarationSyntax ParsePackageDeclaration()
    {
        SyntaxList<AnnotationSyntax> annotations = ParseAnnotations();
        SyntaxToken packageKeyword = MatchToken(SyntaxKind.PackageKeyword);
        NameSyntax name = ParseQualifiedName();
        SyntaxToken semicolon = MatchEndToken(SyntaxKind.SemicolonToken);
        return new PackageDeclarationSyntax(annotations, packageKeyword, name, semicolon);
    }

    private ImportDeclarationSyntax ParseImportDeclaration()
    {
        SyntaxToken importKeyword = MatchToken(SyntaxKind.ImportKeyword);

        SyntaxToken modifier = default;
        if (CurrentKind == SyntaxKind.StaticKeyword ||
            (IsContextual(0, SyntaxKind.ModuleKeyword) && PeekKind(1) == SyntaxKind.IdentifierToken))
        {
            modifier = _tokens.EatToken();
        }

        NameSyntax name = ParseQualifiedName();

        SyntaxToken dot = default;
        SyntaxToken asterisk = default;
        if (modifier.ContextualKind != SyntaxKind.ModuleKeyword &&
            CurrentKind == SyntaxKind.DotToken &&
            PeekKind(1) == SyntaxKind.AsteriskToken)
        {
            dot = _tokens.EatToken();
            asterisk = _tokens.EatToken();
        }

        SyntaxToken semicolon = MatchEndToken(SyntaxKind.SemicolonToken);
        return new ImportDeclarationSyntax(importKeyword, modifier, name, dot, asterisk, semicolon);
    }

    private bool IsModuleDeclarationStart()
    {
        int offset = SkipAnnotations(0);
        if (IsContextual(offset, SyntaxKind.OpenKeyword))
            offset++;

        if (!IsContextual(offset, SyntaxKind.ModuleKeyword) || PeekKind(offset + 1) != SyntaxKind.IdentifierToken)
            return false;

        // A type named module is followed by the name of a field or method
        offset += 2;
        while (PeekKind(offset) == SyntaxKind.DotToken && PeekKind(offset + 1) == SyntaxKind.IdentifierToken)
            offset += 2;

        return PeekKind(offset) is not (
            SyntaxKind.SemicolonToken or
            SyntaxKind.EqualsToken or
            SyntaxKind.CommaToken or
            SyntaxKind.OpenParenToken or
            SyntaxKind.OpenBracketToken);
    }

    private ModuleDeclarationSyntax ParseModuleDeclaration()
    {
        SyntaxList<AnnotationSyntax> annotations = ParseAnnotations();
        SyntaxToken openKeyword = EatOptionalContextualKeyword(SyntaxKind.OpenKeyword);
        SyntaxToken moduleKeyword = MatchContextualKeyword(SyntaxKind.ModuleKeyword);
        NameSyntax name = ParseQualifiedName();
        SyntaxToken openBrace = MatchEndToken(SyntaxKind.OpenBraceToken);

        var directives = new List<ModuleDirectiveSyntax>();
        while (CurrentKind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken))
        {
            if (IsModuleDirectiveStart())
                directives.Add(ParseModuleDirective());
            else
                SkipTokens(() => CurrentKind == SyntaxKind.CloseBraceToken || IsModuleDirectiveStart());
        }

        SyntaxToken closeBrace = MatchToken(SyntaxKind.CloseBraceToken);
        return new ModuleDeclarationSyntax(
            annotations,
            openKeyword,
            moduleKeyword,
            name,
            openBrace,
            new SyntaxList<ModuleDirectiveSyntax>(directives.ToArray()),
            closeBrace);
    }

    private bool IsModuleDirectiveStart()
        => CurrentKind == SyntaxKind.IdentifierToken && _tokens.Current.ContextualKind is
            SyntaxKind.RequiresKeyword or
            SyntaxKind.ExportsKeyword or
            SyntaxKind.OpensKeyword or
            SyntaxKind.UsesKeyword or
            SyntaxKind.ProvidesKeyword;

    private ModuleDirectiveSyntax ParseModuleDirective()
    {
        SyntaxToken keyword = _tokens.EatToken();
        switch (keyword.ContextualKind)
        {
            case SyntaxKind.RequiresKeyword:
                SyntaxTokenList modifiers = ParseRequiresModifiers();
                NameSyntax required = ParseQualifiedName();
                return new RequiresDirectiveSyntax(keyword, modifiers, required, MatchEndToken(SyntaxKind.SemicolonToken));

            case SyntaxKind.UsesKeyword:
                NameSyntax used = ParseQualifiedName();
                return new UsesDirectiveSyntax(keyword, used, MatchEndToken(SyntaxKind.SemicolonToken));

            case SyntaxKind.ProvidesKeyword:
                NameSyntax service = ParseQualifiedName();
                SyntaxToken withKeyword = MatchContextualKeyword(SyntaxKind.WithKeyword);
                SeparatedSyntaxList<NameSyntax> implementations = ParseSeparatedList(ParseQualifiedName);
                return new ProvidesDirectiveSyntax(
                    keyword, service, withKeyword, implementations, MatchEndToken(SyntaxKind.SemicolonToken));

            default:
                NameSyntax package = ParseQualifiedName();
                SyntaxToken toKeyword = EatOptionalContextualKeyword(SyntaxKind.ToKeyword);
                SeparatedSyntaxList<NameSyntax> modules = toKeyword.Kind != SyntaxKind.None
                    ? ParseSeparatedList(ParseQualifiedName)
                    : default;
                return new PackageAccessDirectiveSyntax(
                    keyword.ContextualKind == SyntaxKind.ExportsKeyword ? SyntaxKind.ExportsDirective : SyntaxKind.OpensDirective,
                    keyword,
                    package,
                    toKeyword,
                    modules,
                    MatchEndToken(SyntaxKind.SemicolonToken));
        }
    }

    private SyntaxTokenList ParseRequiresModifiers()
    {
        var modifiers = new List<SyntaxToken>();

        // A module can itself be named transitive
        while (CurrentKind == SyntaxKind.StaticKeyword ||
            (IsContextual(0, SyntaxKind.TransitiveKeyword) && PeekKind(1) is SyntaxKind.IdentifierToken or SyntaxKind.StaticKeyword))
        {
            modifiers.Add(_tokens.EatToken());
        }

        return new SyntaxTokenList(modifiers.ToArray());
    }

    // Annotations and modifiers

    private bool IsAnnotationStart(int offset)
        => PeekKind(offset) == SyntaxKind.AtToken && PeekKind(offset + 1) != SyntaxKind.InterfaceKeyword;

    private SyntaxList<AnnotationSyntax> ParseAnnotations()
    {
        if (!IsAnnotationStart(0))
            return default;

        var annotations = new List<AnnotationSyntax>();
        while (IsAnnotationStart(0))
            annotations.Add(ParseAnnotation());

        return new SyntaxList<AnnotationSyntax>(annotations.ToArray());
    }

    private AnnotationSyntax ParseAnnotation()
    {
        SyntaxToken at = MatchToken(SyntaxKind.AtToken);
        NameSyntax name = ParseQualifiedName();
        if (CurrentKind != SyntaxKind.OpenParenToken)
            return new AnnotationSyntax(at, name, argumentList: null);

        SyntaxToken openParen = _tokens.EatToken();
        SeparatedSyntaxList<AnnotationArgumentSyntax> arguments = CurrentKind != SyntaxKind.CloseParenToken
            ? ParseSeparatedList(ParseAnnotationArgument)
            : default;
        SyntaxToken closeParen = MatchEndToken(SyntaxKind.CloseParenToken);
        return new AnnotationSyntax(at, name, new AnnotationArgumentListSyntax(openParen, arguments, closeParen));
    }

    private AnnotationArgumentSyntax ParseAnnotationArgument()
    {
        SyntaxToken identifier = default;
        SyntaxToken equals = default;
        if (CurrentKind == SyntaxKind.IdentifierToken && PeekKind(1) == SyntaxKind.EqualsToken)
        {
            identifier = _tokens.EatToken();
            equals = _tokens.EatToken();
        }

        return new AnnotationArgumentSyntax(identifier, equals, ParseElementValue());
    }

    private ExpressionSyntax ParseElementValue()
    {
        EnsureStack();
        return CurrentKind switch
        {
            SyntaxKind.OpenBraceToken => ParseArrayInitializer(ParseElementValue),
            SyntaxKind.AtToken => ParseAnnotation(),
            _ => ParseExpression()
        };
    }

    private (SyntaxList<AnnotationSyntax> Annotations, SyntaxTokenList Modifiers) ParseModifiers()
    {
        List<AnnotationSyntax>? annotations = null;
        List<SyntaxToken>? modifiers = null;
        while (true)
        {
            if (IsAnnotationStart(0))
            {
                (annotations ??= new()).Add(ParseAnnotation());
                continue;
            }

            int length = GetModifierLength(0);
            if (length == 0)
                break;

            (modifiers ??= new()).Add(length == 1 ? _tokens.EatToken() : EatNonSealedKeyword());
        }

        return (
            annotations is null ? default : new SyntaxList<AnnotationSyntax>(annotations.ToArray()),
            modifiers is null ? default : new SyntaxTokenList(modifiers.ToArray()));
    }

    private (SyntaxList<AnnotationSyntax> Annotations, SyntaxTokenList Modifiers) ParseVariableModifiers()
        => CurrentKind is SyntaxKind.AtToken or SyntaxKind.FinalKeyword ? ParseModifiers() : default;

    // The three tokens of non-sealed are merged
    private SyntaxToken EatNonSealedKeyword()
    {
        SyntaxToken first = _tokens.EatToken();
        _tokens.EatToken();
        SyntaxToken last = _tokens.EatToken();
        return new SyntaxToken(
            SyntaxKind.IdentifierToken,
            SyntaxKind.NonSealedKeyword,
            NodeSpan.From(first.Span, last.Span),
            "non-sealed",
            null,
            first.LeadingTrivia,
            last.TrailingTrivia);
    }

    private int GetModifierLength(int offset)
    {
        SyntaxToken token = _tokens.Peek(offset);
        return token.ContextualKind switch
        {
            SyntaxKind.PublicKeyword or
            SyntaxKind.ProtectedKeyword or
            SyntaxKind.PrivateKeyword or
            SyntaxKind.AbstractKeyword or
            SyntaxKind.StaticKeyword or
            SyntaxKind.FinalKeyword or
            SyntaxKind.StrictFpKeyword or
            SyntaxKind.TransientKeyword or
            SyntaxKind.VolatileKeyword or
            SyntaxKind.SynchronizedKeyword or
            SyntaxKind.NativeKeyword or
            SyntaxKind.DefaultKeyword => 1,
            SyntaxKind.SealedKeyword or SyntaxKind.ValueKeyword => IsTypeDeclarationAhead(offset + 1) ? 1 : 0,
            SyntaxKind.NonSealedKeyword => IsTypeDeclarationAhead(offset + 3) ? 3 : 0,
            _ => 0
        };
    }

    private bool IsTypeDeclarationAhead(int offset)
    {
        while (true)
        {
            if (IsTypeDeclarationStart(offset))
                return true;

            if (IsAnnotationStart(offset))
            {
                offset = SkipAnnotations(offset);
                continue;
            }

            SyntaxToken token = _tokens.Peek(offset);
            int length = token.ContextualKind switch
            {
                SyntaxKind.SealedKeyword or SyntaxKind.ValueKeyword => 1,
                SyntaxKind.NonSealedKeyword => 3,
                _ => GetModifierLength(offset)
            };

            if (length == 0)
                return false;

            offset += length;
        }
    }

    private bool IsTypeDeclarationStart(int offset)
        => PeekKind(offset) switch
        {
            SyntaxKind.ClassKeyword or SyntaxKind.InterfaceKeyword or SyntaxKind.EnumKeyword => true,
            SyntaxKind.AtToken => PeekKind(offset + 1) == SyntaxKind.InterfaceKeyword,
            _ => IsContextual(offset, SyntaxKind.RecordKeyword) && PeekKind(offset + 1) == SyntaxKind.IdentifierToken
        };

    // Type declarations

    private TypeDeclarationSyntax ParseTypeDeclaration(SyntaxList<AnnotationSyntax> annotations, SyntaxTokenList modifiers)
        => CurrentKind switch
        {
            SyntaxKind.ClassKeyword => ParseClassDeclaration(annotations, modifiers),
            SyntaxKind.InterfaceKeyword => ParseInterfaceDeclaration(annotations, modifiers),
            SyntaxKind.EnumKeyword => ParseEnumDeclaration(annotations, modifiers),
            SyntaxKind.AtToken => ParseAnnotationTypeDeclaration(annotations, modifiers),
            _ => ParseRecordDeclaration(annotations, modifiers)
        };

    private ClassDeclarationSyntax ParseClassDeclaration(SyntaxList<AnnotationSyntax> annotations, SyntaxTokenList modifiers)
    {
        SyntaxToken classKeyword = MatchToken(SyntaxKind.ClassKeyword);
        SyntaxToken identifier = MatchTypeName();
        TypeParameterListSyntax? typeParameters = ParseOptionalTypeParameterList();
        TypeClauseSyntax? extendsClause = ParseOptionalTypeClause(SyntaxKind.ExtendsKeyword, SyntaxKind.ExtendsClause);
        if (extendsClause is not null && extendsClause.Types.Count > 1)
            AddDiagnostic(extendsClause.Types[1].Span.Start, "A class can extend only one class.");

        TypeClauseSyntax? implementsClause = ParseOptionalTypeClause(SyntaxKind.ImplementsKeyword, SyntaxKind.ImplementsClause);
        TypeClauseSyntax? permitsClause = ParseOptionalTypeClause(SyntaxKind.PermitsKeyword, SyntaxKind.PermitsClause);
        (SyntaxToken openBrace, SyntaxList<MemberDeclarationSyntax> members, SyntaxToken closeBrace) =
            ParseTypeBody(identifier.ValueText, isRecord: false);

        return new ClassDeclarationSyntax(
            annotations,
            modifiers,
            classKeyword,
            identifier,
            typeParameters,
            extendsClause,
            implementsClause,
            permitsClause,
            openBrace,
            members,
            closeBrace);
    }

    private RecordDeclarationSyntax ParseRecordDeclaration(SyntaxList<AnnotationSyntax> annotations, SyntaxTokenList modifiers)
    {
        SyntaxToken recordKeyword = MatchContextualKeyword(SyntaxKind.RecordKeyword);
        SyntaxToken identifier = MatchTypeName();
        TypeParameterListSyntax? typeParameters = ParseOptionalTypeParameterList();
        ParameterListSyntax parameters = ParseParameterList(isLambda: false);
        TypeClauseSyntax? implementsClause = ParseOptionalTypeClause(SyntaxKind.ImplementsKeyword, SyntaxKind.ImplementsClause);
        (SyntaxToken openBrace, SyntaxList<MemberDeclarationSyntax> members, SyntaxToken closeBrace) =
            ParseTypeBody(identifier.ValueText, isRecord: true);

        return new RecordDeclarationSyntax(
            annotations,
            modifiers,
            recordKeyword,
            identifier,
            typeParameters,
            parameters,
            implementsClause,
            openBrace,
            members,
            closeBrace);
    }

    private InterfaceDeclarationSyntax ParseInterfaceDeclaration(
        SyntaxList<AnnotationSyntax> annotations, SyntaxTokenList modifiers)
    {
        SyntaxToken interfaceKeyword = MatchToken(SyntaxKind.InterfaceKeyword);
        SyntaxToken identifier = MatchTypeName();
        TypeParameterListSyntax? typeParameters = ParseOptionalTypeParameterList();
        TypeClauseSyntax? extendsClause = ParseOptionalTypeClause(SyntaxKind.ExtendsKeyword, SyntaxKind.ExtendsClause);
        TypeClauseSyntax? permitsClause = ParseOptionalTypeClause(SyntaxKind.PermitsKeyword, SyntaxKind.PermitsClause);
        (SyntaxToken openBrace, SyntaxList<MemberDeclarationSyntax> members, SyntaxToken closeBrace) =
            ParseTypeBody(typeName: null, isRecord: false);

        return new InterfaceDeclarationSyntax(
            annotations,
            modifiers,
            interfaceKeyword,
            identifier,
            typeParameters,
            extendsClause,
            permitsClause,
            openBrace,
            members,
            closeBrace);
    }

    private AnnotationTypeDeclarationSyntax ParseAnnotationTypeDeclaration(
        SyntaxList<AnnotationSyntax> annotations, SyntaxTokenList modifiers)
    {
        SyntaxToken at = MatchToken(SyntaxKind.AtToken);
        SyntaxToken interfaceKeyword = MatchToken(SyntaxKind.InterfaceKeyword);
        SyntaxToken identifier = MatchTypeName();
        (SyntaxToken openBrace, SyntaxList<MemberDeclarationSyntax> members, SyntaxToken closeBrace) =
            ParseTypeBody(typeName: null, isRecord: false);

        return new AnnotationTypeDeclarationSyntax(
            annotations, modifiers, at, interfaceKeyword, identifier, openBrace, members, closeBrace);
    }

    private EnumDeclarationSyntax ParseEnumDeclaration(SyntaxList<AnnotationSyntax> annotations, SyntaxTokenList modifiers)
    {
        SyntaxToken enumKeyword = MatchToken(SyntaxKind.EnumKeyword);
        SyntaxToken identifier = MatchTypeName();
        TypeClauseSyntax? implementsClause = ParseOptionalTypeClause(SyntaxKind.ImplementsKeyword, SyntaxKind.ImplementsClause);
        SyntaxToken openBrace = MatchEndToken(SyntaxKind.OpenBraceToken);

        SeparatedSyntaxList<EnumConstantDeclarationSyntax> constants = default;
        if (CurrentKind is SyntaxKind.IdentifierToken or SyntaxKind.CommaToken || IsAnnotationStart(0))
            constants = ParseEnumConstants();

        SyntaxToken semicolon = default;
        SyntaxList<MemberDeclarationSyntax> members = default;
        if (CurrentKind != SyntaxKind.CloseBraceToken)
        {
            semicolon = MatchEndToken(SyntaxKind.SemicolonToken);
            members = ParseMembers(identifier.ValueText, isRecord: false);
        }

        SyntaxToken closeBrace = MatchToken(SyntaxKind.CloseBraceToken);
        return new EnumDeclarationSyntax(
            annotations,
            modifiers,
            enumKeyword,
            identifier,
            implementsClause,
            openBrace,
            constants,
            semicolon,
            members,
            closeBrace);
    }

    private SeparatedSyntaxList<EnumConstantDeclarationSyntax> ParseEnumConstants()
        => ParseTerminatedList(
            ParseEnumConstant,
            () => CurrentKind == SyntaxKind.IdentifierToken || IsAnnotationStart(0));

    private EnumConstantDeclarationSyntax ParseEnumConstant()
    {
        SyntaxList<AnnotationSyntax> annotations = ParseAnnotations();
        SyntaxToken identifier = MatchToken(SyntaxKind.IdentifierToken);
        ArgumentListSyntax? arguments = CurrentKind == SyntaxKind.OpenParenToken ? ParseArgumentList() : null;
        ClassBodySyntax? body = CurrentKind == SyntaxKind.OpenBraceToken ? ParseClassBody() : null;
        return new EnumConstantDeclarationSyntax(annotations, identifier, arguments, body);
    }

    private TypeClauseSyntax? ParseOptionalTypeClause(SyntaxKind keywordKind, SyntaxKind clauseKind)
    {
        if (_tokens.Current.ContextualKind != keywordKind)
            return null;

        SyntaxToken keyword = _tokens.EatToken();
        return new TypeClauseSyntax(clauseKind, keyword, ParseSeparatedList(ParseType));
    }

    private ClassBodySyntax ParseClassBody()
    {
        (SyntaxToken openBrace, SyntaxList<MemberDeclarationSyntax> members, SyntaxToken closeBrace) =
            ParseTypeBody(typeName: null, isRecord: false);

        return new ClassBodySyntax(openBrace, members, closeBrace);
    }

    private (SyntaxToken OpenBrace, SyntaxList<MemberDeclarationSyntax> Members, SyntaxToken CloseBrace) ParseTypeBody(
        string? typeName, bool isRecord)
    {
        SyntaxToken openBrace = MatchEndToken(SyntaxKind.OpenBraceToken);
        SyntaxList<MemberDeclarationSyntax> members = ParseMembers(typeName, isRecord);
        return (openBrace, members, MatchToken(SyntaxKind.CloseBraceToken));
    }

    // Members

    private SyntaxList<MemberDeclarationSyntax> ParseMembers(string? typeName, bool isRecord)
    {
        var members = new List<MemberDeclarationSyntax>();
        while (CurrentKind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken))
        {
            if (CanStartMember())
                members.Add(ParseMemberDeclaration(typeName, isRecord));
            else
                SkipTokens(() => CurrentKind == SyntaxKind.CloseBraceToken || CanStartMember());
        }

        return new SyntaxList<MemberDeclarationSyntax>(members.ToArray());
    }

    private bool CanStartMember()
        => CurrentKind is
            SyntaxKind.IdentifierToken or
            SyntaxKind.VoidKeyword or
            SyntaxKind.LessThanToken or
            SyntaxKind.AtToken or
            SyntaxKind.OpenBraceToken or
            SyntaxKind.SemicolonToken ||
            SyntaxFacts.IsPrimitiveTypeKeyword(CurrentKind) ||
            IsTypeDeclarationStart(0) ||
            GetModifierLength(0) > 0;

    private MemberDeclarationSyntax ParseMemberDeclaration(string? typeName, bool isRecord)
    {
        EnsureStack();
        if (CurrentKind == SyntaxKind.SemicolonToken)
            return new EmptyMemberDeclarationSyntax(_tokens.EatToken());

        (SyntaxList<AnnotationSyntax> annotations, SyntaxTokenList modifiers) = ParseModifiers();
        if (IsTypeDeclarationStart(0))
            return ParseTypeDeclaration(annotations, modifiers);

        if (CurrentKind == SyntaxKind.OpenBraceToken)
            return new InitializerDeclarationSyntax(annotations, modifiers, ParseBlock());

        TypeParameterListSyntax? typeParameters = ParseOptionalTypeParameterList();
        if (CurrentKind == SyntaxKind.IdentifierToken &&
            (PeekKind(1) == SyntaxKind.OpenParenToken || (isRecord && PeekKind(1) == SyntaxKind.OpenBraceToken)))
        {
            return ParseConstructorDeclaration(annotations, modifiers, typeParameters, typeName);
        }

        TypeSyntax type = ParseReturnType();
        if (typeParameters is not null || PeekKind(1) == SyntaxKind.OpenParenToken)
            return ParseMethodDeclaration(annotations, modifiers, typeParameters, type);

        SeparatedSyntaxList<VariableDeclaratorSyntax> variables = ParseSeparatedList(() => ParseVariableDeclarator(allowUnnamed: false));
        SyntaxToken semicolon = MatchEndToken(SyntaxKind.SemicolonToken);
        return new FieldDeclarationSyntax(annotations, modifiers, new VariableDeclarationSyntax(type, variables), semicolon);
    }

    private MemberDeclarationSyntax ParseConstructorDeclaration(
        SyntaxList<AnnotationSyntax> annotations,
        SyntaxTokenList modifiers,
        TypeParameterListSyntax? typeParameters,
        string? typeName)
    {
        SyntaxToken identifier = MatchToken(SyntaxKind.IdentifierToken);
        if (identifier.ValueText != typeName)
            AddDiagnostic(identifier.Span.Start, "A method must have a return type.");

        if (CurrentKind == SyntaxKind.OpenBraceToken)
        {
            if (typeParameters is not null)
                AddDiagnostic(typeParameters.Span.Start, "A compact constructor cannot have type parameters.");

            return new CompactConstructorDeclarationSyntax(annotations, modifiers, identifier, ParseBlock());
        }

        ParameterListSyntax parameters = ParseParameterList(isLambda: false);
        TypeClauseSyntax? throwsClause = ParseOptionalTypeClause(SyntaxKind.ThrowsKeyword, SyntaxKind.ThrowsClause);
        return new ConstructorDeclarationSyntax(
            annotations, modifiers, typeParameters, identifier, parameters, throwsClause, ParseBlock());
    }

    private MethodDeclarationSyntax ParseMethodDeclaration(
        SyntaxList<AnnotationSyntax> annotations,
        SyntaxTokenList modifiers,
        TypeParameterListSyntax? typeParameters,
        TypeSyntax returnType)
    {
        SyntaxToken identifier = MatchVariableName(allowUnnamed: false);
        ParameterListSyntax parameters = ParseParameterList(isLambda: false);
        SyntaxList<ArrayRankSpecifierSyntax> ranks = ParseRankSpecifiers();
        TypeClauseSyntax? throwsClause = ParseOptionalTypeClause(SyntaxKind.ThrowsKeyword, SyntaxKind.ThrowsClause);

        DefaultValueClauseSyntax? defaultValue = null;
        if (CurrentKind == SyntaxKind.DefaultKeyword)
        {
            SyntaxToken defaultKeyword = _tokens.EatToken();
            defaultValue = new DefaultValueClauseSyntax(defaultKeyword, ParseElementValue());
        }

        BlockSyntax? body = CurrentKind == SyntaxKind.OpenBraceToken ? ParseBlock() : null;
        SyntaxToken semicolon = body is null ? MatchEndToken(SyntaxKind.SemicolonToken) : default;
        return new MethodDeclarationSyntax(
            annotations,
            modifiers,
            typeParameters,
            returnType,
            identifier,
            parameters,
            ranks,
            throwsClause,
            defaultValue,
            body,
            semicolon);
    }

    private TypeSyntax ParseReturnType()
    {
        if (PeekKind(SkipAnnotations(0)) != SyntaxKind.VoidKeyword)
            return ParseType();

        SyntaxList<AnnotationSyntax> annotations = ParseAnnotations();
        var type = new PredefinedTypeSyntax(unsignedKeyword: default, _tokens.EatToken());
        return annotations.Count > 0 ? new AnnotatedTypeSyntax(annotations, type) : type;
    }

    private ParameterListSyntax ParseParameterList(bool isLambda)
    {
        SyntaxToken openParen = MatchToken(SyntaxKind.OpenParenToken);
        if (openParen.Span.Length == 0)
            return new ParameterListSyntax(openParen, null, default, CreateMissingToken(SyntaxKind.CloseParenToken, openParen.Span.Start));

        ReceiverParameterSyntax? receiver = IsReceiverParameterStart() ? ParseReceiverParameter() : null;
        SeparatedSyntaxList<ParameterSyntax> parameters = default;
        if (receiver is null ? CurrentKind != SyntaxKind.CloseParenToken : receiver.CommaToken.Kind != SyntaxKind.None)
            parameters = ParseSeparatedList(() => ParseParameter(isLambda));

        for (int i = 0; i < parameters.Count - 1; i++)
        {
            if (parameters[i].EllipsisToken.Kind != SyntaxKind.None)
                AddDiagnostic(parameters[i].EllipsisToken.Span.Start, "Only the last parameter can have a variable number of arguments.");
        }

        return new ParameterListSyntax(openParen, receiver, parameters, MatchEndToken(SyntaxKind.CloseParenToken));
    }

    private bool IsReceiverParameterStart()
    {
        int offset = ScanType(0);
        if (offset < 0)
            return false;

        while (PeekKind(offset) == SyntaxKind.IdentifierToken && PeekKind(offset + 1) == SyntaxKind.DotToken)
            offset += 2;

        return PeekKind(offset) == SyntaxKind.ThisKeyword;
    }

    private ReceiverParameterSyntax ParseReceiverParameter()
    {
        SyntaxList<AnnotationSyntax> annotations = ParseAnnotations();
        TypeSyntax type = ParseType();
        NameSyntax? qualifier = CurrentKind == SyntaxKind.IdentifierToken ? ParseQualifiedName() : null;
        SyntaxToken dot = qualifier is not null ? MatchToken(SyntaxKind.DotToken) : default;
        SyntaxToken thisKeyword = MatchToken(SyntaxKind.ThisKeyword);
        return new ReceiverParameterSyntax(
            annotations, type, qualifier, dot, thisKeyword, EatOptionalToken(SyntaxKind.CommaToken));
    }

    private ParameterSyntax ParseParameter(bool isLambda)
    {
        if (isLambda && PeekKind(1) is SyntaxKind.CommaToken or SyntaxKind.CloseParenToken)
            return CreateImplicitParameter(MatchVariableName(allowUnnamed: true));

        (SyntaxList<AnnotationSyntax> annotations, SyntaxTokenList modifiers) = ParseVariableModifiers();
        TypeSyntax type = ParseType();

        // Brackets have already taken their annotations, so these belong to the ellipsis
        SyntaxList<AnnotationSyntax> ellipsisAnnotations = ParseAnnotations();
        SyntaxToken ellipsis = ellipsisAnnotations.Count > 0
            ? MatchToken(SyntaxKind.DotDotDotToken)
            : EatOptionalToken(SyntaxKind.DotDotDotToken);

        SyntaxToken identifier = MatchVariableName(allowUnnamed: isLambda);
        return new ParameterSyntax(
            annotations, modifiers, type, ellipsisAnnotations, ellipsis, identifier, ParseRankSpecifiers());
    }

    private static ParameterSyntax CreateImplicitParameter(SyntaxToken identifier)
        => new ParameterSyntax(default, default, type: null, default, default, identifier, default);

    private VariableDeclaratorSyntax ParseVariableDeclarator(bool allowUnnamed)
    {
        SyntaxToken identifier = MatchVariableName(allowUnnamed);
        SyntaxList<ArrayRankSpecifierSyntax> ranks = ParseRankSpecifiers();
        EqualsValueClauseSyntax? initializer = null;
        if (CurrentKind == SyntaxKind.EqualsToken)
        {
            SyntaxToken equals = _tokens.EatToken();
            initializer = new EqualsValueClauseSyntax(equals, ParseVariableInitializer());
        }

        return new VariableDeclaratorSyntax(identifier, ranks, initializer);
    }

    private ExpressionSyntax ParseVariableInitializer()
        => CurrentKind == SyntaxKind.OpenBraceToken ? ParseArrayInitializer(ParseVariableInitializer) : ParseExpression();

    private ArrayInitializerExpressionSyntax ParseArrayInitializer(Func<ExpressionSyntax> parseElement)
    {
        EnsureStack();
        SyntaxToken openBrace = MatchToken(SyntaxKind.OpenBraceToken);
        SeparatedSyntaxList<ExpressionSyntax> elements =
            ParseTerminatedList(parseElement, CanStartInitializer);
        return new ArrayInitializerExpressionSyntax(openBrace, elements, MatchToken(SyntaxKind.CloseBraceToken));
    }

    private bool CanStartInitializer()
        => CurrentKind == SyntaxKind.OpenBraceToken ||
           IsAnnotationStart(0) ||
           CanStartExpression(CurrentKind) ||
           GetPrefixUnaryExpressionKind(CurrentKind) != SyntaxKind.None;

    // Statements

    private BlockSyntax ParseBlock()
    {
        SyntaxToken openBrace = MatchToken(SyntaxKind.OpenBraceToken);
        if (openBrace.Span.Length == 0)
            return new BlockSyntax(openBrace, default, CreateMissingToken(SyntaxKind.CloseBraceToken, openBrace.Span.Start));

        SyntaxList<StatementSyntax> statements = ParseStatements(isSwitch: false);
        return new BlockSyntax(openBrace, statements, MatchToken(SyntaxKind.CloseBraceToken));
    }

    private SyntaxList<StatementSyntax> ParseStatements(bool isSwitch)
    {
        var statements = new List<StatementSyntax>();
        while (CurrentKind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken))
        {
            if (isSwitch && CurrentKind is SyntaxKind.CaseKeyword or SyntaxKind.DefaultKeyword)
                break;

            // The brace that closes the enclosing method is missing
            if (IsMethodStart())
                break;

            int position = _tokens.Position;
            statements.Add(ParseStatement());

            // The failed statement has already been reported
            if (_tokens.Position == position)
                _tokens.EatToken();
        }

        return new SyntaxList<StatementSyntax>(statements.ToArray());
    }

    private StatementSyntax ParseEmbeddedStatement()
    {
        StatementSyntax statement = ParseStatement();
        if (statement.Kind is SyntaxKind.LocalDeclarationStatement or SyntaxKind.LocalTypeDeclarationStatement)
            AddDiagnostic(statement.Span.Start, "A declaration is not allowed here.");

        return statement;
    }

    private StatementSyntax ParseStatement()
    {
        EnsureStack();
        switch (CurrentKind)
        {
            case SyntaxKind.OpenBraceToken:
                return ParseBlock();
            case SyntaxKind.SemicolonToken:
                return new EmptyStatementSyntax(_tokens.EatToken());
            case SyntaxKind.IfKeyword:
                return ParseIfStatement();
            case SyntaxKind.WhileKeyword:
                return ParseWhileStatement();
            case SyntaxKind.DoKeyword:
                return ParseDoStatement();
            case SyntaxKind.ForKeyword:
                return ParseForStatement();
            case SyntaxKind.SwitchKeyword:
                return ParseSwitchStatement();
            case SyntaxKind.ReturnKeyword:
                return ParseReturnStatement();
            case SyntaxKind.BreakKeyword:
                return ParseBreakStatement();
            case SyntaxKind.ContinueKeyword:
                return ParseContinueStatement();
            case SyntaxKind.ThrowKeyword:
                return ParseThrowStatement();
            case SyntaxKind.TryKeyword:
                return ParseTryStatement();
            case SyntaxKind.SynchronizedKeyword:
                return ParseSynchronizedStatement();
            case SyntaxKind.AssertKeyword:
                return ParseAssertStatement();
            case SyntaxKind.IdentifierToken when PeekKind(1) == SyntaxKind.ColonToken:
                return ParseLabeledStatement();
            case SyntaxKind.IdentifierToken when IsYieldStatementStart():
                return ParseYieldStatement();
        }

        if (IsLocalDeclarationStart())
            return ParseLocalDeclaration();

        ExpressionSyntax expression = ParseStatementExpression();
        return new ExpressionStatementSyntax(expression, MatchEndToken(SyntaxKind.SemicolonToken));
    }

    private ExpressionSyntax ParseStatementExpression()
    {
        int diagnosticCount = _diagnostics.Count;
        ExpressionSyntax expression = ParseExpression();
        bool isStatement = expression is
            AssignmentExpressionSyntax or
            InvocationExpressionSyntax or
            ObjectCreationExpressionSyntax or
            PostfixUnaryExpressionSyntax ||
            expression.Kind is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression;

        // The kind of a malformed expression means nothing
        if (!isStatement && _diagnostics.Count == diagnosticCount)
            AddDiagnostic(expression.Span.Start, "Only assignments, invocations, increments, decrements and object creations can be statements.");

        return expression;
    }

    private bool IsLocalDeclarationStart()
        => IsAnnotationStart(0) ||
           IsTypeDeclarationStart(0) ||
           (CurrentKind != SyntaxKind.DefaultKeyword && GetModifierLength(0) > 0) ||
           IsLocalVariableStart();

    private bool IsMethodStart()
    {
        if (IsTypeDeclarationStart(0) || IsYieldStatementStart())
            return false;

        int offset = 0;
        while (IsAnnotationStart(offset) || GetModifierLength(offset) > 0)
            offset = IsAnnotationStart(offset) ? SkipAnnotations(offset) : offset + GetModifierLength(offset);

        if (IsTypeDeclarationStart(offset))
            return false;

        bool isConstructor = offset > 0 &&
            PeekKind(offset) == SyntaxKind.IdentifierToken &&
            PeekKind(offset + 1) == SyntaxKind.OpenParenToken;
        if (!isConstructor)
        {
            if (offset > 0 && PeekKind(offset) == SyntaxKind.LessThanToken)
                return true;

            offset = PeekKind(offset) == SyntaxKind.VoidKeyword ? offset + 1 : ScanType(offset);
            if (offset < 0 || PeekKind(offset) != SyntaxKind.IdentifierToken || PeekKind(offset + 1) != SyntaxKind.OpenParenToken)
                return false;
        }

        return PeekKind(SkipParentheses(offset + 1, out _) + 1) is SyntaxKind.OpenBraceToken or SyntaxKind.ThrowsKeyword;
    }

    private bool IsLocalVariableStart()
    {
        int offset = ScanType(0);
        if (offset < 0)
            return false;

        if (PeekKind(offset) is SyntaxKind.IdentifierToken or SyntaxKind.UnderscoreKeyword)
            return true;

        // A primitive type starts an expression only in front of '.class' and '::'
        return GetPredefinedTypeLength(0) > 0 && PeekKind(offset) is not (SyntaxKind.DotToken or SyntaxKind.ColonColonToken);
    }

    private StatementSyntax ParseLocalDeclaration()
    {
        (SyntaxList<AnnotationSyntax> annotations, SyntaxTokenList modifiers) = ParseModifiers();
        if (IsTypeDeclarationStart(0))
            return new LocalTypeDeclarationStatementSyntax(ParseTypeDeclaration(annotations, modifiers));

        VariableDeclarationSyntax declaration = ParseVariableDeclaration();
        return new LocalDeclarationStatementSyntax(
            annotations, modifiers, declaration, MatchEndToken(SyntaxKind.SemicolonToken));
    }

    private VariableDeclarationSyntax ParseVariableDeclaration()
    {
        TypeSyntax type = ParseType();
        return new VariableDeclarationSyntax(type, ParseSeparatedList(() => ParseVariableDeclarator(allowUnnamed: true)));
    }

    private LabeledStatementSyntax ParseLabeledStatement()
    {
        SyntaxToken identifier = MatchToken(SyntaxKind.IdentifierToken);
        SyntaxToken colon = MatchToken(SyntaxKind.ColonToken);
        return new LabeledStatementSyntax(identifier, colon, ParseEmbeddedStatement());
    }

    private (SyntaxToken OpenParen, ExpressionSyntax Expression, SyntaxToken CloseParen) ParseParenthesizedCondition()
    {
        SyntaxToken openParen = MatchToken(SyntaxKind.OpenParenToken);
        ExpressionSyntax expression = ParseExpression();
        return (openParen, expression, MatchEndToken(SyntaxKind.CloseParenToken));
    }

    private IfStatementSyntax ParseIfStatement()
    {
        SyntaxToken ifKeyword = MatchToken(SyntaxKind.IfKeyword);
        (SyntaxToken openParen, ExpressionSyntax condition, SyntaxToken closeParen) = ParseParenthesizedCondition();
        StatementSyntax statement = ParseEmbeddedStatement();
        ElseClauseSyntax? elseClause = null;
        if (CurrentKind == SyntaxKind.ElseKeyword)
        {
            SyntaxToken elseKeyword = _tokens.EatToken();
            elseClause = new ElseClauseSyntax(elseKeyword, ParseEmbeddedStatement());
        }

        return new IfStatementSyntax(ifKeyword, openParen, condition, closeParen, statement, elseClause);
    }

    private WhileStatementSyntax ParseWhileStatement()
    {
        SyntaxToken whileKeyword = MatchToken(SyntaxKind.WhileKeyword);
        (SyntaxToken openParen, ExpressionSyntax condition, SyntaxToken closeParen) = ParseParenthesizedCondition();
        return new WhileStatementSyntax(whileKeyword, openParen, condition, closeParen, ParseEmbeddedStatement());
    }

    private DoStatementSyntax ParseDoStatement()
    {
        SyntaxToken doKeyword = MatchToken(SyntaxKind.DoKeyword);
        StatementSyntax statement = ParseEmbeddedStatement();
        SyntaxToken whileKeyword = MatchToken(SyntaxKind.WhileKeyword);
        (SyntaxToken openParen, ExpressionSyntax condition, SyntaxToken closeParen) = ParseParenthesizedCondition();
        SyntaxToken semicolon = MatchEndToken(SyntaxKind.SemicolonToken);
        return new DoStatementSyntax(doKeyword, statement, whileKeyword, openParen, condition, closeParen, semicolon);
    }

    private StatementSyntax ParseForStatement()
    {
        SyntaxToken forKeyword = MatchToken(SyntaxKind.ForKeyword);
        SyntaxToken openParen = MatchToken(SyntaxKind.OpenParenToken);

        SyntaxList<AnnotationSyntax> annotations = default;
        SyntaxTokenList modifiers = default;
        VariableDeclarationSyntax? declaration = null;
        SeparatedSyntaxList<ExpressionSyntax> initializers = default;
        if (IsAnnotationStart(0) || CurrentKind == SyntaxKind.FinalKeyword || IsLocalVariableStart())
        {
            (annotations, modifiers) = ParseVariableModifiers();
            declaration = ParseVariableDeclaration();
            if (CurrentKind == SyntaxKind.ColonToken && declaration.Variables.Count == 1 && declaration.Variables[0].Initializer is null)
            {
                SyntaxToken colon = _tokens.EatToken();
                ExpressionSyntax expression = ParseExpression();
                SyntaxToken closeForEach = MatchEndToken(SyntaxKind.CloseParenToken);
                return new ForEachStatementSyntax(
                    forKeyword,
                    openParen,
                    annotations,
                    modifiers,
                    declaration.Type,
                    declaration.Variables[0],
                    colon,
                    expression,
                    closeForEach,
                    ParseEmbeddedStatement());
            }
        }
        else if (CurrentKind != SyntaxKind.SemicolonToken)
        {
            initializers = ParseSeparatedList(ParseStatementExpression);
        }

        SyntaxToken firstSemicolon = MatchEndToken(SyntaxKind.SemicolonToken);
        ExpressionSyntax? condition = CurrentKind != SyntaxKind.SemicolonToken ? ParseExpression() : null;
        SyntaxToken secondSemicolon = MatchEndToken(SyntaxKind.SemicolonToken);
        SeparatedSyntaxList<ExpressionSyntax> incrementors = CurrentKind != SyntaxKind.CloseParenToken
            ? ParseSeparatedList(ParseStatementExpression)
            : default;
        SyntaxToken closeParen = MatchEndToken(SyntaxKind.CloseParenToken);

        return new ForStatementSyntax(
            forKeyword,
            openParen,
            annotations,
            modifiers,
            declaration,
            initializers,
            firstSemicolon,
            condition,
            secondSemicolon,
            incrementors,
            closeParen,
            ParseEmbeddedStatement());
    }

    private ReturnStatementSyntax ParseReturnStatement()
    {
        SyntaxToken returnKeyword = MatchToken(SyntaxKind.ReturnKeyword);
        ExpressionSyntax? expression = CurrentKind != SyntaxKind.SemicolonToken ? ParseExpression() : null;
        return new ReturnStatementSyntax(returnKeyword, expression, MatchEndToken(SyntaxKind.SemicolonToken));
    }

    private BreakStatementSyntax ParseBreakStatement()
    {
        SyntaxToken breakKeyword = MatchToken(SyntaxKind.BreakKeyword);
        SyntaxToken label = EatOptionalToken(SyntaxKind.IdentifierToken);
        return new BreakStatementSyntax(breakKeyword, label, MatchEndToken(SyntaxKind.SemicolonToken));
    }

    private ContinueStatementSyntax ParseContinueStatement()
    {
        SyntaxToken continueKeyword = MatchToken(SyntaxKind.ContinueKeyword);
        SyntaxToken label = EatOptionalToken(SyntaxKind.IdentifierToken);
        return new ContinueStatementSyntax(continueKeyword, label, MatchEndToken(SyntaxKind.SemicolonToken));
    }

    private ThrowStatementSyntax ParseThrowStatement()
    {
        SyntaxToken throwKeyword = MatchToken(SyntaxKind.ThrowKeyword);
        ExpressionSyntax expression = ParseExpression();
        return new ThrowStatementSyntax(throwKeyword, expression, MatchEndToken(SyntaxKind.SemicolonToken));
    }

    private AssertStatementSyntax ParseAssertStatement()
    {
        SyntaxToken assertKeyword = MatchToken(SyntaxKind.AssertKeyword);
        ExpressionSyntax condition = ParseExpression();
        SyntaxToken colon = EatOptionalToken(SyntaxKind.ColonToken);
        ExpressionSyntax? message = colon.Kind != SyntaxKind.None ? ParseExpression() : null;
        return new AssertStatementSyntax(assertKeyword, condition, colon, message, MatchEndToken(SyntaxKind.SemicolonToken));
    }

    private SynchronizedStatementSyntax ParseSynchronizedStatement()
    {
        SyntaxToken synchronizedKeyword = MatchToken(SyntaxKind.SynchronizedKeyword);
        (SyntaxToken openParen, ExpressionSyntax expression, SyntaxToken closeParen) = ParseParenthesizedCondition();
        return new SynchronizedStatementSyntax(synchronizedKeyword, openParen, expression, closeParen, ParseBlock());
    }

    private TryStatementSyntax ParseTryStatement()
    {
        SyntaxToken tryKeyword = MatchToken(SyntaxKind.TryKeyword);
        ResourceListSyntax? resources = CurrentKind == SyntaxKind.OpenParenToken ? ParseResourceList() : null;
        BlockSyntax block = ParseBlock();

        var catches = new List<CatchClauseSyntax>();
        while (CurrentKind == SyntaxKind.CatchKeyword)
            catches.Add(ParseCatchClause());

        FinallyClauseSyntax? finallyClause = null;
        if (CurrentKind == SyntaxKind.FinallyKeyword)
        {
            SyntaxToken finallyKeyword = _tokens.EatToken();
            finallyClause = new FinallyClauseSyntax(finallyKeyword, ParseBlock());
        }

        if (resources is null && catches.Count == 0 && finallyClause is null)
            AddDiagnostic(tryKeyword.Span.Start, "A try statement must have resources, a catch clause or a finally clause.");

        return new TryStatementSyntax(
            tryKeyword, resources, block, new SyntaxList<CatchClauseSyntax>(catches.ToArray()), finallyClause);
    }

    private ResourceListSyntax ParseResourceList()
    {
        SyntaxToken openParen = MatchToken(SyntaxKind.OpenParenToken);
        var resources = new List<ResourceSyntax> { ParseResource() };
        var separators = new List<SyntaxToken>();
        while (CurrentKind == SyntaxKind.SemicolonToken)
        {
            separators.Add(_tokens.EatToken());
            if (CurrentKind == SyntaxKind.CloseParenToken)
                break;

            resources.Add(ParseResource());
        }

        return new ResourceListSyntax(
            openParen,
            new SeparatedSyntaxList<ResourceSyntax>(resources.ToArray(), separators.ToArray()),
            MatchEndToken(SyntaxKind.CloseParenToken));
    }

    private ResourceSyntax ParseResource()
    {
        if (!IsAnnotationStart(0) && CurrentKind != SyntaxKind.FinalKeyword && !IsLocalVariableStart())
        {
            ExpressionSyntax expression = ParseExpression();
            if (expression.Kind is not (SyntaxKind.IdentifierName or SyntaxKind.MemberAccessExpression or SyntaxKind.ThisExpression))
                AddDiagnostic(expression.Span.Start, "A resource must be a declaration, a variable or a field.");

            return new ExpressionResourceSyntax(expression);
        }

        (SyntaxList<AnnotationSyntax> annotations, SyntaxTokenList modifiers) = ParseVariableModifiers();
        TypeSyntax type = ParseType();
        VariableDeclaratorSyntax variable = ParseVariableDeclarator(allowUnnamed: true);
        if (variable.Initializer is null)
            MatchToken(SyntaxKind.EqualsToken);

        return new DeclarationResourceSyntax(annotations, modifiers, type, variable);
    }

    private CatchClauseSyntax ParseCatchClause()
    {
        SyntaxToken catchKeyword = MatchToken(SyntaxKind.CatchKeyword);
        SyntaxToken openParen = MatchToken(SyntaxKind.OpenParenToken);
        (SyntaxList<AnnotationSyntax> annotations, SyntaxTokenList modifiers) = ParseVariableModifiers();
        TypeSyntax type = ParseType();
        if (CurrentKind == SyntaxKind.BarToken)
            type = new UnionTypeSyntax(ParseTypeListRest(type, SyntaxKind.BarToken));

        SyntaxToken identifier = MatchVariableName(allowUnnamed: true);
        SyntaxToken closeParen = MatchEndToken(SyntaxKind.CloseParenToken);
        var declaration = new CatchDeclarationSyntax(openParen, annotations, modifiers, type, identifier, closeParen);
        return new CatchClauseSyntax(catchKeyword, declaration, ParseBlock());
    }

    private bool IsYieldStatementStart()
    {
        if (!IsContextual(0, SyntaxKind.YieldKeyword))
            return false;

        SyntaxKind next = PeekKind(1);
        switch (next)
        {
            case SyntaxKind.PlusPlusToken:
            case SyntaxKind.MinusMinusToken:
                return PeekKind(2) != SyntaxKind.SemicolonToken;

            case SyntaxKind.OpenParenToken:
                // An empty list or a comma can only be the arguments of an invocation or the parameters of a lambda
                int close = SkipParentheses(1, out bool hasComma);
                return (!hasComma && close > 2) || PeekKind(close + 1) == SyntaxKind.MinusGreaterThanToken;

            case SyntaxKind.PlusToken:
            case SyntaxKind.MinusToken:
            case SyntaxKind.SemicolonToken:
                return true;

            default:
                return CanStartExpression(next);
        }
    }

    private int SkipParentheses(int offset, out bool hasComma)
    {
        int depth = 0;
        hasComma = false;
        while (true)
        {
            switch (PeekKind(offset))
            {
                case SyntaxKind.OpenParenToken:
                    depth++;
                    break;
                case SyntaxKind.CloseParenToken when --depth == 0:
                case SyntaxKind.EndOfFileToken:
                    return offset;
                case SyntaxKind.CommaToken:
                    hasComma |= depth == 1;
                    break;
            }

            offset++;
        }
    }

    private YieldStatementSyntax ParseYieldStatement()
    {
        SyntaxToken yieldKeyword = MatchContextualKeyword(SyntaxKind.YieldKeyword);
        ExpressionSyntax expression = ParseExpression();
        return new YieldStatementSyntax(yieldKeyword, expression, MatchEndToken(SyntaxKind.SemicolonToken));
    }

    // Switch bodies and patterns

    private SwitchStatementSyntax ParseSwitchStatement()
    {
        SyntaxToken switchKeyword = MatchToken(SyntaxKind.SwitchKeyword);
        (SyntaxToken openParen, ExpressionSyntax expression, SyntaxToken closeParen) = ParseParenthesizedCondition();
        SyntaxToken openBrace = MatchEndToken(SyntaxKind.OpenBraceToken);
        SyntaxList<SwitchSectionSyntax> sections = ParseSwitchSections(isExpression: false);
        return new SwitchStatementSyntax(
            switchKeyword, openParen, expression, closeParen, openBrace, sections, MatchToken(SyntaxKind.CloseBraceToken));
    }

    private SwitchExpressionSyntax ParseSwitchExpression()
    {
        SyntaxToken switchKeyword = MatchToken(SyntaxKind.SwitchKeyword);
        (SyntaxToken openParen, ExpressionSyntax expression, SyntaxToken closeParen) = ParseParenthesizedCondition();
        SyntaxToken openBrace = MatchEndToken(SyntaxKind.OpenBraceToken);
        SyntaxList<SwitchSectionSyntax> sections = ParseSwitchSections(isExpression: true);
        return new SwitchExpressionSyntax(
            switchKeyword, openParen, expression, closeParen, openBrace, sections, MatchToken(SyntaxKind.CloseBraceToken));
    }

    private SyntaxList<SwitchSectionSyntax> ParseSwitchSections(bool isExpression)
    {
        var sections = new List<SwitchSectionSyntax>();
        while (CurrentKind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken))
        {
            if (CurrentKind is not (SyntaxKind.CaseKeyword or SyntaxKind.DefaultKeyword))
            {
                SkipTokens(() => CurrentKind is SyntaxKind.CaseKeyword or SyntaxKind.DefaultKeyword or SyntaxKind.CloseBraceToken);
                continue;
            }

            SwitchSectionSyntax section = ParseSwitchSection(isExpression);
            if (sections.Count > 0 && section.IsRule != sections[0].IsRule)
                AddDiagnostic(section.Span.Start, "A switch cannot mix '->' and ':' labels.");

            sections.Add(section);
        }

        return new SyntaxList<SwitchSectionSyntax>(sections.ToArray());
    }

    private SwitchSectionSyntax ParseSwitchSection(bool isExpression)
    {
        var labels = new List<SwitchLabelSyntax>();
        do
        {
            labels.Add(ParseSwitchLabel());
        }
        while (labels[labels.Count - 1].SeparatorToken.Kind != SyntaxKind.MinusGreaterThanToken &&
            CurrentKind is SyntaxKind.CaseKeyword or SyntaxKind.DefaultKeyword);

        SwitchLabelSyntax last = labels[labels.Count - 1];
        bool isRule = last.SeparatorToken.Kind == SyntaxKind.MinusGreaterThanToken;
        if (isRule && labels.Count > 1)
            AddDiagnostic(last.Span.Start, "A switch cannot mix '->' and ':' labels.");

        SyntaxList<StatementSyntax> statements = isRule
            ? new SyntaxList<StatementSyntax>([ParseSwitchRuleBody(isExpression)])
            : ParseStatements(isSwitch: true);
        return new SwitchSectionSyntax(new SyntaxList<SwitchLabelSyntax>(labels.ToArray()), statements);
    }

    private StatementSyntax ParseSwitchRuleBody(bool isExpression)
    {
        if (CurrentKind == SyntaxKind.OpenBraceToken)
            return ParseBlock();

        if (CurrentKind == SyntaxKind.ThrowKeyword)
            return ParseThrowStatement();

        ExpressionSyntax expression = isExpression ? ParseExpression() : ParseStatementExpression();
        return new ExpressionStatementSyntax(expression, MatchEndToken(SyntaxKind.SemicolonToken));
    }

    private SwitchLabelSyntax ParseSwitchLabel()
    {
        if (CurrentKind == SyntaxKind.DefaultKeyword)
        {
            SyntaxToken defaultKeyword = _tokens.EatToken();
            return new DefaultSwitchLabelSyntax(defaultKeyword, MatchLabelSeparator());
        }

        SyntaxToken caseKeyword = MatchToken(SyntaxKind.CaseKeyword);
        SeparatedSyntaxList<PatternSyntax> patterns = ParseSeparatedList(ParseCasePattern);
        for (int i = 0; i < patterns.Count; i++)
        {
            bool isAfterNull = i == 1 && patterns[0] is ConstantPatternSyntax constant &&
                constant.Expression.Kind == SyntaxKind.NullLiteralExpression;
            if (patterns[i].Kind == SyntaxKind.DefaultPattern && !isAfterNull)
                AddDiagnostic(patterns[i].Span.Start, "'default' is only allowed after 'case null'.");
        }

        WhenClauseSyntax? whenClause = null;
        if (IsContextual(0, SyntaxKind.WhenKeyword))
        {
            if (patterns[patterns.Count - 1].Kind is SyntaxKind.ConstantPattern or SyntaxKind.DefaultPattern)
                AddDiagnostic(_tokens.Current.Span.Start, "Only a pattern can have a guard.");

            SyntaxToken whenKeyword = _tokens.EatToken();
            whenClause = new WhenClauseSyntax(whenKeyword, ParseCaseLabelExpression());
        }

        return new CaseSwitchLabelSyntax(caseKeyword, patterns, whenClause, MatchLabelSeparator());
    }

    private SyntaxToken MatchLabelSeparator()
        => CurrentKind == SyntaxKind.MinusGreaterThanToken ? _tokens.EatToken() : MatchToken(SyntaxKind.ColonToken);

    private PatternSyntax ParseCasePattern()
    {
        if (CurrentKind == SyntaxKind.DefaultKeyword)
            return new DefaultPatternSyntax(_tokens.EatToken());

        if (CurrentKind == SyntaxKind.UnderscoreKeyword)
            AddDiagnostic(_tokens.Current.Span.Start, "'_' can only match a component of a record pattern.");

        return IsPatternStart() ? ParsePattern() : new ConstantPatternSyntax(ParseCaseLabelExpression());
    }

    private bool IsPatternStart()
    {
        if (CurrentKind is SyntaxKind.FinalKeyword or SyntaxKind.AtToken or SyntaxKind.UnderscoreKeyword)
            return true;

        // A constant cannot contain an invocation, so a parenthesis after a type starts a record pattern
        int offset = ScanType(0);
        return offset >= 0 && PeekKind(offset) is
            SyntaxKind.IdentifierToken or SyntaxKind.UnderscoreKeyword or SyntaxKind.OpenParenToken;
    }

    private ExpressionSyntax ParseCaseLabelExpression()
    {
        bool wasCaseLabel = _isCaseLabel;
        _isCaseLabel = true;
        ExpressionSyntax expression = ParseConditionalExpression();
        _isCaseLabel = wasCaseLabel;
        return expression;
    }

    private PatternSyntax ParsePattern()
        => CurrentKind == SyntaxKind.UnderscoreKeyword
            ? new UnnamedPatternSyntax(_tokens.EatToken())
            : ParseTypedPattern(allowPlainType: false);

    private PatternSyntax ParseTypedPattern(bool allowPlainType)
    {
        EnsureStack();
        int start = _tokens.Current.Span.Start;
        (SyntaxList<AnnotationSyntax> annotations, SyntaxTokenList modifiers) = ParseVariableModifiers();
        bool hasModifiers = annotations.Count > 0 || modifiers.Count > 0;
        TypeSyntax type = ParseType();

        if (CurrentKind == SyntaxKind.OpenParenToken)
        {
            if (hasModifiers)
                AddDiagnostic(start, "A record pattern cannot have modifiers or annotations.");

            SyntaxToken openParen = _tokens.EatToken();
            SeparatedSyntaxList<PatternSyntax> subpatterns = CurrentKind != SyntaxKind.CloseParenToken
                ? ParseSeparatedList(ParsePattern)
                : default;
            return new RecordPatternSyntax(type, openParen, subpatterns, MatchEndToken(SyntaxKind.CloseParenToken));
        }

        // Annotations without a variable are those of the type
        if (allowPlainType && modifiers.Count == 0 && CurrentKind is not (SyntaxKind.IdentifierToken or SyntaxKind.UnderscoreKeyword))
            return new TypePatternSyntax(hasModifiers ? AnnotateElementType(annotations, type) : type);

        return new DeclarationPatternSyntax(annotations, modifiers, type, MatchVariableName(allowUnnamed: true));
    }

    private static TypeSyntax AnnotateElementType(SyntaxList<AnnotationSyntax> annotations, TypeSyntax type)
        => type is ArrayTypeSyntax array
            ? new ArrayTypeSyntax(new AnnotatedTypeSyntax(annotations, array.ElementType), array.RankSpecifiers)
            : new AnnotatedTypeSyntax(annotations, type);

    // Names and types

    private NameSyntax ParseQualifiedName()
    {
        NameSyntax name = new IdentifierNameSyntax(MatchToken(SyntaxKind.IdentifierToken));
        while (CurrentKind == SyntaxKind.DotToken && PeekKind(1) == SyntaxKind.IdentifierToken)
        {
            SyntaxToken dot = _tokens.EatToken();
            name = new QualifiedNameSyntax(name, dot, default, new IdentifierNameSyntax(_tokens.EatToken()));
        }

        return name;
    }

    private TypeSyntax ParseType()
    {
        EnsureStack();
        TypeSyntax type = ParseElementType(allowDiamond: false);
        SyntaxList<ArrayRankSpecifierSyntax> ranks = ParseRankSpecifiers();
        return ranks.Count > 0 ? new ArrayTypeSyntax(type, ranks) : type;
    }

    private TypeSyntax ParseElementType(bool allowDiamond)
    {
        SyntaxList<AnnotationSyntax> annotations = ParseAnnotations();
        TypeSyntax type = ParseUnannotatedElementType(allowDiamond);
        return annotations.Count > 0 ? new AnnotatedTypeSyntax(annotations, type) : type;
    }

    private TypeSyntax ParseUnannotatedElementType(bool allowDiamond)
    {
        SyntaxToken token = _tokens.Current;
        int length = GetPredefinedTypeLength(0);
        if (length > 0)
        {
            SyntaxToken unsignedKeyword = length == 2 ? _tokens.EatToken() : default;
            if (length == 2 && !SyntaxFacts.IsIntegerTypeKeyword(CurrentKind))
                AddDiagnostic(token.Span.Start, "Only 'byte', 'short', 'int' and 'long' can be unsigned.");

            return new PredefinedTypeSyntax(unsignedKeyword, _tokens.EatToken());
        }

        if (token.Kind == SyntaxKind.VoidKeyword)
        {
            AddDiagnostic(token.Span.Start, "'void' is not a type of values.");
            return new PredefinedTypeSyntax(unsignedKeyword: default, _tokens.EatToken());
        }

        if (token.Kind != SyntaxKind.IdentifierToken)
        {
            AddDiagnostic(token.Span.Start, $"Expected a type, found '{token.Kind}'.");
            return CreateMissingName(token.Span.Start);
        }

        NameSyntax name = ParseSimpleName(allowDiamond);
        while (CurrentKind == SyntaxKind.DotToken && PeekKind(SkipAnnotations(1)) == SyntaxKind.IdentifierToken)
        {
            SyntaxToken dot = _tokens.EatToken();
            SyntaxList<AnnotationSyntax> annotations = ParseAnnotations();
            name = new QualifiedNameSyntax(name, dot, annotations, ParseSimpleName(allowDiamond));
        }

        return name;
    }

    private SimpleNameSyntax ParseSimpleName(bool allowDiamond)
    {
        SyntaxToken identifier = MatchToken(SyntaxKind.IdentifierToken);
        return CurrentKind == SyntaxKind.LessThanToken
            ? new GenericNameSyntax(identifier, ParseTypeArgumentList(allowDiamond))
            : new IdentifierNameSyntax(identifier);
    }

    private TypeArgumentListSyntax ParseTypeArgumentList(bool allowDiamond)
    {
        SyntaxToken lessThan = MatchToken(SyntaxKind.LessThanToken);
        if (CurrentKind == SyntaxKind.GreaterThanToken)
        {
            if (!allowDiamond)
                AddDiagnostic(_tokens.Current.Span.Start, "Type arguments can only be omitted when an object is created.");

            return new TypeArgumentListSyntax(lessThan, default, _tokens.EatToken());
        }

        SeparatedSyntaxList<TypeSyntax> arguments = ParseSeparatedList(ParseTypeArgument);
        return new TypeArgumentListSyntax(lessThan, arguments, EatGreaterThanToken());
    }

    private TypeSyntax ParseTypeArgument()
    {
        if (PeekKind(SkipAnnotations(0)) != SyntaxKind.QuestionToken)
            return ParseType();

        SyntaxList<AnnotationSyntax> annotations = ParseAnnotations();
        SyntaxToken question = MatchToken(SyntaxKind.QuestionToken);
        if (CurrentKind is not (SyntaxKind.ExtendsKeyword or SyntaxKind.SuperKeyword))
            return new WildcardTypeSyntax(annotations, question, boundKeyword: default, bound: null);

        SyntaxToken boundKeyword = _tokens.EatToken();
        return new WildcardTypeSyntax(annotations, question, boundKeyword, ParseType());
    }

    private TypeParameterListSyntax? ParseOptionalTypeParameterList()
    {
        if (CurrentKind != SyntaxKind.LessThanToken)
            return null;

        SyntaxToken lessThan = _tokens.EatToken();
        SeparatedSyntaxList<TypeParameterSyntax> parameters = ParseSeparatedList(ParseTypeParameter);
        return new TypeParameterListSyntax(lessThan, parameters, EatGreaterThanToken());
    }

    private TypeParameterSyntax ParseTypeParameter()
    {
        SyntaxList<AnnotationSyntax> annotations = ParseAnnotations();
        SyntaxToken identifier = MatchTypeName();
        SyntaxToken extendsKeyword = EatOptionalToken(SyntaxKind.ExtendsKeyword);
        SeparatedSyntaxList<TypeSyntax> bounds = extendsKeyword.Kind != SyntaxKind.None
            ? ParseSeparatedList(ParseType, SyntaxKind.AmpersandToken)
            : default;
        return new TypeParameterSyntax(annotations, identifier, extendsKeyword, bounds);
    }

    private SyntaxToken EatGreaterThanToken()
    {
        SyntaxToken token = _tokens.Current;
        SyntaxKind restKind = token.Kind switch
        {
            SyntaxKind.GreaterThanGreaterThanToken => SyntaxKind.GreaterThanToken,
            SyntaxKind.GreaterThanGreaterThanGreaterThanToken => SyntaxKind.GreaterThanGreaterThanToken,
            _ => SyntaxKind.None
        };

        if (restKind == SyntaxKind.None)
            return MatchToken(SyntaxKind.GreaterThanToken);

        TextSpan span = token.Span;
        string rest = restKind == SyntaxKind.GreaterThanToken ? ">" : ">>";
        _tokens.ReplaceCurrent(new SyntaxToken(
            restKind, new TextSpan(span.Start + 1, span.Length - 1), rest, null, [], token.TrailingTrivia));
        return new SyntaxToken(
            SyntaxKind.GreaterThanToken, new TextSpan(span.Start, 1), ">", null, token.LeadingTrivia, []);
    }

    private SyntaxList<ArrayRankSpecifierSyntax> ParseRankSpecifiers()
    {
        if (PeekKind(SkipAnnotations(0)) != SyntaxKind.OpenBracketToken)
            return default;

        var ranks = new List<ArrayRankSpecifierSyntax>();
        while (PeekKind(SkipAnnotations(0)) == SyntaxKind.OpenBracketToken)
        {
            ArrayRankSpecifierSyntax rank = ParseRankSpecifier();
            if (rank.Size is not null)
                AddDiagnostic(rank.Size.Span.Start, "An array size is only allowed when the array is created.");

            ranks.Add(rank);
        }

        return new SyntaxList<ArrayRankSpecifierSyntax>(ranks.ToArray());
    }

    private ArrayRankSpecifierSyntax ParseRankSpecifier()
    {
        SyntaxList<AnnotationSyntax> annotations = ParseAnnotations();
        SyntaxToken openBracket = MatchToken(SyntaxKind.OpenBracketToken);
        ExpressionSyntax? size = CurrentKind != SyntaxKind.CloseBracketToken ? ParseExpression() : null;
        return new ArrayRankSpecifierSyntax(annotations, openBracket, size, MatchEndToken(SyntaxKind.CloseBracketToken));
    }

    private SeparatedSyntaxList<TypeSyntax> ParseTypeListRest(TypeSyntax first, SyntaxKind separatorKind)
    {
        var types = new List<TypeSyntax> { first };
        var separators = new List<SyntaxToken>();
        while (CurrentKind == separatorKind)
        {
            separators.Add(_tokens.EatToken());
            types.Add(ParseType());
        }

        return new SeparatedSyntaxList<TypeSyntax>(types.ToArray(), separators.ToArray());
    }

    // Lookahead scanners, which take the offset of a construct and return the offset after it, or -1

    private int ScanType(int offset)
    {
        int pendingCloses = 0;
        int end = ScanType(offset, ref pendingCloses);
        return pendingCloses == 0 ? end : -1;
    }

    // A shift token closes several type argument lists, pendingCloses counts the ones still to close
    private int ScanType(int offset, ref int pendingCloses)
    {
        offset = SkipAnnotations(offset);
        int predefinedLength = GetPredefinedTypeLength(offset);
        if (predefinedLength > 0)
        {
            offset += predefinedLength;
        }
        else
        {
            while (true)
            {
                if (PeekKind(offset) != SyntaxKind.IdentifierToken)
                    return -1;

                offset++;
                if (PeekKind(offset) == SyntaxKind.LessThanToken)
                {
                    offset = ScanTypeArgumentList(offset, ref pendingCloses);
                    if (offset < 0 || pendingCloses > 0)
                        return offset;
                }

                if (PeekKind(offset) != SyntaxKind.DotToken)
                    break;

                int next = SkipAnnotations(offset + 1);
                if (PeekKind(next) != SyntaxKind.IdentifierToken)
                    break;

                offset = next;
            }
        }

        while (true)
        {
            int bracket = SkipAnnotations(offset);
            if (PeekKind(bracket) != SyntaxKind.OpenBracketToken || PeekKind(bracket + 1) != SyntaxKind.CloseBracketToken)
                return offset;

            offset = bracket + 2;
        }
    }

    private int ScanTypeArgumentList(int offset, ref int pendingCloses)
    {
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
            return -1;

        do
        {
            offset = SkipAnnotations(offset + 1);
            if (PeekKind(offset) == SyntaxKind.QuestionToken)
            {
                offset++;
                if (PeekKind(offset) is SyntaxKind.ExtendsKeyword or SyntaxKind.SuperKeyword)
                    offset = ScanType(offset + 1, ref pendingCloses);
            }
            else
            {
                offset = ScanType(offset, ref pendingCloses);
            }

            if (offset < 0)
                return -1;

            if (pendingCloses > 0)
            {
                pendingCloses--;
                return offset;
            }
        }
        while (PeekKind(offset) == SyntaxKind.CommaToken);

        switch (PeekKind(offset))
        {
            case SyntaxKind.GreaterThanToken:
                return offset + 1;
            case SyntaxKind.GreaterThanGreaterThanToken:
                pendingCloses = 1;
                return offset + 1;
            case SyntaxKind.GreaterThanGreaterThanGreaterThanToken:
                pendingCloses = 2;
                return offset + 1;
            default:
                return -1;
        }
    }

    private int GetPredefinedTypeLength(int offset)
    {
        if (SyntaxFacts.IsPrimitiveTypeKeyword(PeekKind(offset)))
            return 1;

        return IsContextual(offset, SyntaxKind.UnsignedKeyword) && SyntaxFacts.IsPrimitiveTypeKeyword(PeekKind(offset + 1)) ? 2 : 0;
    }

    private int SkipAnnotations(int offset)
    {
        while (IsAnnotationStart(offset))
        {
            offset++;
            if (PeekKind(offset) != SyntaxKind.IdentifierToken)
                return offset;

            offset++;
            while (PeekKind(offset) == SyntaxKind.DotToken && PeekKind(offset + 1) == SyntaxKind.IdentifierToken)
                offset += 2;

            if (PeekKind(offset) == SyntaxKind.OpenParenToken)
                offset = SkipParentheses(offset, out _) + 1;
        }

        return offset;
    }

    private bool IsLambdaStart()
    {
        if (_isCaseLabel)
            return false;

        return CurrentKind switch
        {
            SyntaxKind.IdentifierToken or SyntaxKind.UnderscoreKeyword => PeekKind(1) == SyntaxKind.MinusGreaterThanToken,
            SyntaxKind.OpenParenToken => IsParenthesizedLambdaStart(),
            _ => false
        };
    }

    private bool IsParenthesizedLambdaStart()
    {
        int offset = 1;
        if (PeekKind(offset) != SyntaxKind.CloseParenToken)
        {
            offset = ScanLambdaParameter(offset);
            while (offset >= 0 && PeekKind(offset) == SyntaxKind.CommaToken)
                offset = ScanLambdaParameter(offset + 1);
        }

        return offset >= 0 &&
            PeekKind(offset) == SyntaxKind.CloseParenToken &&
            PeekKind(offset + 1) == SyntaxKind.MinusGreaterThanToken;
    }

    private int ScanLambdaParameter(int offset)
    {
        if (PeekKind(offset) is SyntaxKind.IdentifierToken or SyntaxKind.UnderscoreKeyword &&
            PeekKind(offset + 1) is SyntaxKind.CommaToken or SyntaxKind.CloseParenToken)
        {
            return offset + 1;
        }

        while (PeekKind(offset) == SyntaxKind.FinalKeyword || IsAnnotationStart(offset))
            offset = PeekKind(offset) == SyntaxKind.FinalKeyword ? offset + 1 : SkipAnnotations(offset);

        offset = ScanType(offset);
        if (offset < 0)
            return -1;

        offset = SkipAnnotations(offset);
        if (PeekKind(offset) == SyntaxKind.DotDotDotToken)
            offset++;

        if (PeekKind(offset) is not (SyntaxKind.IdentifierToken or SyntaxKind.UnderscoreKeyword))
            return -1;

        offset++;
        while (PeekKind(offset) == SyntaxKind.OpenBracketToken && PeekKind(offset + 1) == SyntaxKind.CloseBracketToken)
            offset += 2;

        return offset;
    }

    private bool IsCastStart()
    {
        int offset = ScanType(1);
        while (offset >= 0 && PeekKind(offset) == SyntaxKind.AmpersandToken)
            offset = ScanType(offset + 1);

        if (offset < 0 || PeekKind(offset) != SyntaxKind.CloseParenToken)
            return false;

        // Only a type can start with an annotation or end like this
        SyntaxKind last = PeekKind(offset - 1);
        if (PeekKind(1) == SyntaxKind.AtToken ||
            SyntaxFacts.IsPrimitiveTypeKeyword(last) ||
            last is SyntaxKind.CloseBracketToken or
                SyntaxKind.GreaterThanToken or
                SyntaxKind.GreaterThanGreaterThanToken or
                SyntaxKind.GreaterThanGreaterThanGreaterThanToken)
        {
            return true;
        }

        // An operator that can also be binary makes the type an operand
        return CanStartExpression(PeekKind(offset + 1));
    }

    private static bool CanStartExpression(SyntaxKind kind)
        => kind is
            SyntaxKind.IdentifierToken or
            SyntaxKind.UnderscoreKeyword or
            SyntaxKind.NumericLiteralToken or
            SyntaxKind.CharacterLiteralToken or
            SyntaxKind.StringLiteralToken or
            SyntaxKind.TextBlockLiteralToken or
            SyntaxKind.TrueKeyword or
            SyntaxKind.FalseKeyword or
            SyntaxKind.NullKeyword or
            SyntaxKind.ThisKeyword or
            SyntaxKind.SuperKeyword or
            SyntaxKind.NewKeyword or
            SyntaxKind.SwitchKeyword or
            SyntaxKind.VoidKeyword or
            SyntaxKind.OpenParenToken or
            SyntaxKind.ExclamationToken or
            SyntaxKind.TildeToken ||
            SyntaxFacts.IsPrimitiveTypeKeyword(kind);

    // Expressions

    private ExpressionSyntax ParseExpression()
    {
        bool wasCaseLabel = _isCaseLabel;
        _isCaseLabel = false;
        ExpressionSyntax expression = ParseAssignmentExpression();
        _isCaseLabel = wasCaseLabel;
        return expression;
    }

    private ExpressionSyntax ParseAssignmentExpression()
    {
        EnsureStack();
        if (IsLambdaStart())
            return ParseLambdaExpression();

        ExpressionSyntax left = ParseConditionalExpression();
        SyntaxKind kind = GetAssignmentExpressionKind(CurrentKind);
        if (kind == SyntaxKind.None)
            return left;

        SyntaxToken operatorToken = _tokens.EatToken();
        return new AssignmentExpressionSyntax(kind, left, operatorToken, ParseAssignmentExpression());
    }

    private ExpressionSyntax ParseConditionalExpression()
    {
        EnsureStack();
        ExpressionSyntax condition = ParseBinaryExpression(parentPrecedence: 0);
        if (CurrentKind != SyntaxKind.QuestionToken)
            return condition;

        SyntaxToken question = _tokens.EatToken();
        ExpressionSyntax whenTrue = ParseExpression();
        SyntaxToken colon = MatchToken(SyntaxKind.ColonToken);
        ExpressionSyntax whenFalse = IsLambdaStart() ? ParseLambdaExpression() : ParseConditionalExpression();
        return new ConditionalExpressionSyntax(condition, question, whenTrue, colon, whenFalse);
    }

    private ExpressionSyntax ParseBinaryExpression(int parentPrecedence)
    {
        ExpressionSyntax left = ParseUnaryExpression();
        while (true)
        {
            int precedence = SyntaxFacts.GetBinaryOperatorPrecedence(CurrentKind);
            if (precedence <= parentPrecedence)
                return left;

            SyntaxToken operatorToken = _tokens.EatToken();
            left = operatorToken.Kind == SyntaxKind.InstanceOfKeyword
                ? new InstanceOfExpressionSyntax(left, operatorToken, ParseTypedPattern(allowPlainType: true))
                : new BinaryExpressionSyntax(
                    GetBinaryExpressionKind(operatorToken.Kind), left, operatorToken, ParseBinaryExpression(precedence));
        }
    }

    private ExpressionSyntax ParseUnaryExpression()
    {
        EnsureStack();
        SyntaxKind kind = GetPrefixUnaryExpressionKind(CurrentKind);
        if (kind != SyntaxKind.None)
        {
            SyntaxToken operatorToken = _tokens.EatToken();
            ExpressionSyntax operand = kind == SyntaxKind.UnaryMinusExpression && CurrentKind == SyntaxKind.NumericLiteralToken
                ? ParsePostfixExpression(new LiteralExpressionSyntax(SyntaxKind.NumericLiteralExpression, _tokens.EatToken()))
                : ParseUnaryExpression();
            return new PrefixUnaryExpressionSyntax(kind, operatorToken, operand);
        }

        return CurrentKind == SyntaxKind.OpenParenToken && !IsLambdaStart() && IsCastStart()
            ? ParseCastExpression()
            : ParsePostfixExpression(ParsePrimaryExpression());
    }

    private CastExpressionSyntax ParseCastExpression()
    {
        SyntaxToken openParen = MatchToken(SyntaxKind.OpenParenToken);
        TypeSyntax type = ParseType();
        if (CurrentKind == SyntaxKind.AmpersandToken)
            type = new IntersectionTypeSyntax(ParseTypeListRest(type, SyntaxKind.AmpersandToken));

        SyntaxToken closeParen = MatchEndToken(SyntaxKind.CloseParenToken);
        ExpressionSyntax operand = IsLambdaStart() ? ParseLambdaExpression() : ParseUnaryExpression();
        return new CastExpressionSyntax(openParen, type, closeParen, operand);
    }

    private ExpressionSyntax ParsePostfixExpression(ExpressionSyntax primary)
    {
        ExpressionSyntax expression = ParsePrimarySuffixes(primary);
        while (CurrentKind is SyntaxKind.PlusPlusToken or SyntaxKind.MinusMinusToken)
        {
            SyntaxToken operatorToken = _tokens.EatToken();
            SyntaxKind kind = operatorToken.Kind == SyntaxKind.PlusPlusToken
                ? SyntaxKind.PostIncrementExpression
                : SyntaxKind.PostDecrementExpression;
            expression = new PostfixUnaryExpressionSyntax(kind, expression, operatorToken);
        }

        return expression;
    }

    private ExpressionSyntax ParsePrimarySuffixes(ExpressionSyntax expression)
    {
        while (true)
        {
            switch (CurrentKind)
            {
                case SyntaxKind.DotToken:
                    expression = ParseMemberAccess(expression);
                    continue;

                case SyntaxKind.OpenBracketToken:
                    SyntaxToken openBracket = _tokens.EatToken();
                    ExpressionSyntax index = ParseExpression();
                    SyntaxToken closeBracket = MatchEndToken(SyntaxKind.CloseBracketToken);
                    expression = new ElementAccessExpressionSyntax(expression, openBracket, index, closeBracket);
                    continue;

                case SyntaxKind.OpenParenToken when expression.Kind is
                    SyntaxKind.IdentifierName or
                    SyntaxKind.MemberAccessExpression or
                    SyntaxKind.ThisExpression or
                    SyntaxKind.SuperExpression:
                    if (expression is IdentifierNameSyntax name && name.Identifier.ContextualKind == SyntaxKind.YieldKeyword)
                        AddDiagnostic(name.Span.Start, "An invocation of a method named 'yield' must be qualified.");

                    expression = new InvocationExpressionSyntax(expression, ParseArgumentList());
                    continue;

                case SyntaxKind.ColonColonToken:
                    expression = ParseMethodReference(expression);
                    continue;

                default:
                    return expression;
            }
        }
    }

    private ExpressionSyntax ParseMemberAccess(ExpressionSyntax expression)
    {
        SyntaxToken dot = MatchToken(SyntaxKind.DotToken);
        if (CurrentKind == SyntaxKind.NewKeyword)
            return ParseObjectOrArrayCreation(expression, dot);

        TypeArgumentListSyntax? typeArguments = ParseOptionalTypeArguments();
        switch (CurrentKind)
        {
            case SyntaxKind.ThisKeyword when typeArguments is null:
                return new ThisExpressionSyntax(expression, dot, typeArgumentList: null, _tokens.EatToken());

            case SyntaxKind.SuperKeyword:
                return ParseSuperExpression(expression, dot, typeArguments);

            default:
                var name = new IdentifierNameSyntax(MatchToken(SyntaxKind.IdentifierToken));
                if (typeArguments is not null && CurrentKind != SyntaxKind.OpenParenToken)
                    MatchToken(SyntaxKind.OpenParenToken);

                return new MemberAccessExpressionSyntax(expression, dot, typeArguments, name);
        }
    }

    private MethodReferenceExpressionSyntax ParseMethodReference(ExpressionSyntax expression)
    {
        SyntaxToken colonColon = MatchToken(SyntaxKind.ColonColonToken);
        TypeArgumentListSyntax? typeArguments = ParseOptionalTypeArguments();
        SyntaxToken name = CurrentKind == SyntaxKind.NewKeyword
            ? _tokens.EatToken()
            : MatchToken(SyntaxKind.IdentifierToken);
        return new MethodReferenceExpressionSyntax(expression, colonColon, typeArguments, name);
    }

    private TypeArgumentListSyntax? ParseOptionalTypeArguments()
        => CurrentKind == SyntaxKind.LessThanToken ? ParseTypeArgumentList(allowDiamond: false) : null;

    private ArgumentListSyntax ParseArgumentList()
    {
        SyntaxToken openParen = MatchToken(SyntaxKind.OpenParenToken);
        if (openParen.Span.Length == 0)
            return new ArgumentListSyntax(openParen, default, CreateMissingToken(SyntaxKind.CloseParenToken, openParen.Span.Start));

        SeparatedSyntaxList<ExpressionSyntax> arguments = CurrentKind != SyntaxKind.CloseParenToken
            ? ParseSeparatedList(ParseExpression)
            : default;
        return new ArgumentListSyntax(openParen, arguments, MatchEndToken(SyntaxKind.CloseParenToken));
    }

    private ExpressionSyntax ParsePrimaryExpression()
    {
        SyntaxToken token = _tokens.Current;
        switch (token.Kind)
        {
            case SyntaxKind.IdentifierToken:
                return IsTypeInExpression() ? ParseTypeInExpression() : new IdentifierNameSyntax(_tokens.EatToken());

            case SyntaxKind.NumericLiteralToken:
                if (token.Value is int.MinValue or long.MinValue && token.ValueText?[0] != '-')
                    AddDiagnostic(token.Span.Start, "Integer literal is too large.");

                return new LiteralExpressionSyntax(SyntaxKind.NumericLiteralExpression, _tokens.EatToken());

            case SyntaxKind.CharacterLiteralToken:
                return new LiteralExpressionSyntax(SyntaxKind.CharacterLiteralExpression, _tokens.EatToken());

            case SyntaxKind.StringLiteralToken:
            case SyntaxKind.TextBlockLiteralToken:
                return new LiteralExpressionSyntax(SyntaxKind.StringLiteralExpression, _tokens.EatToken());

            case SyntaxKind.TrueKeyword:
                return new LiteralExpressionSyntax(SyntaxKind.TrueLiteralExpression, _tokens.EatToken());

            case SyntaxKind.FalseKeyword:
                return new LiteralExpressionSyntax(SyntaxKind.FalseLiteralExpression, _tokens.EatToken());

            case SyntaxKind.NullKeyword:
                return new LiteralExpressionSyntax(SyntaxKind.NullLiteralExpression, _tokens.EatToken());

            case SyntaxKind.ThisKeyword:
                return new ThisExpressionSyntax(qualifier: null, dotToken: default, typeArgumentList: null, _tokens.EatToken());

            case SyntaxKind.SuperKeyword:
                return ParseSuperExpression(qualifier: null, dot: default, typeArguments: null);

            case SyntaxKind.LessThanToken:
                return ParseGenericConstructorInvocationTarget();

            case SyntaxKind.OpenParenToken:
                SyntaxToken openParen = _tokens.EatToken();
                ExpressionSyntax expression = ParseExpression();
                return new ParenthesizedExpressionSyntax(openParen, expression, MatchEndToken(SyntaxKind.CloseParenToken));

            case SyntaxKind.NewKeyword:
                return ParseObjectOrArrayCreation(qualifier: null, dot: default);

            case SyntaxKind.SwitchKeyword:
                return ParseSwitchExpression();

            case SyntaxKind.UnderscoreKeyword:
                return new IdentifierNameSyntax(MatchVariableName(allowUnnamed: false));

            case SyntaxKind.BadToken:
                _tokens.EatToken();
                return CreateMissingName(token.Span.Start);

            default:
                if (token.Kind is SyntaxKind.VoidKeyword or SyntaxKind.AtToken || SyntaxFacts.IsPrimitiveTypeKeyword(token.Kind))
                    return ParseTypeInExpression();

                AddDiagnostic(token.Span.Start, $"Expected an expression, found '{token.Kind}'.");
                return CreateMissingName(token.Span.Start);
        }
    }

    private SuperExpressionSyntax ParseSuperExpression(
        ExpressionSyntax? qualifier, SyntaxToken dot, TypeArgumentListSyntax? typeArguments)
    {
        SyntaxToken superKeyword = MatchToken(SyntaxKind.SuperKeyword);
        if (CurrentKind is not (SyntaxKind.DotToken or SyntaxKind.OpenParenToken or SyntaxKind.ColonColonToken))
            AddDiagnostic(superKeyword.Span.Start, "'super' is not a value, only its members can be used.");

        return new SuperExpressionSyntax(qualifier, dot, typeArguments, superKeyword);
    }

    private ExpressionSyntax ParseGenericConstructorInvocationTarget()
    {
        TypeArgumentListSyntax typeArguments = ParseTypeArgumentList(allowDiamond: false);
        ExpressionSyntax target = CurrentKind == SyntaxKind.SuperKeyword
            ? ParseSuperExpression(qualifier: null, dot: default, typeArguments)
            : new ThisExpressionSyntax(qualifier: null, dotToken: default, typeArguments, MatchToken(SyntaxKind.ThisKeyword));

        if (CurrentKind != SyntaxKind.OpenParenToken)
            MatchToken(SyntaxKind.OpenParenToken);

        return target;
    }

    private bool IsTypeInExpression()
    {
        if (GetPredefinedTypeLength(0) > 0)
            return true;

        int offset = 1;
        while (true)
        {
            switch (PeekKind(offset))
            {
                case SyntaxKind.DotToken when PeekKind(offset + 1) == SyntaxKind.IdentifierToken:
                    offset += 2;
                    continue;

                case SyntaxKind.DotToken:
                    return PeekKind(offset + 1) == SyntaxKind.ClassKeyword ||
                        (IsAnnotationStart(offset + 1) && IsMethodReferenceType());

                case SyntaxKind.LessThanToken:
                case SyntaxKind.AtToken:
                    return IsMethodReferenceType();

                case SyntaxKind.OpenBracketToken:
                    return PeekKind(offset + 1) == SyntaxKind.CloseBracketToken;

                default:
                    return false;
            }
        }
    }

    private bool IsMethodReferenceType()
    {
        int end = ScanType(0);
        return end >= 0 && PeekKind(end) == SyntaxKind.ColonColonToken;
    }

    private ExpressionSyntax ParseTypeInExpression()
    {
        TypeSyntax type = ParseReturnType();
        if (CurrentKind == SyntaxKind.DotToken && PeekKind(1) == SyntaxKind.ClassKeyword)
        {
            SyntaxToken dot = _tokens.EatToken();
            return new ClassLiteralExpressionSyntax(type, dot, _tokens.EatToken());
        }

        if (CurrentKind != SyntaxKind.ColonColonToken)
            AddDiagnostic(_tokens.Current.Span.Start, "Expected '.class' or '::' after a type.");

        return type;
    }

    private ExpressionSyntax ParseObjectOrArrayCreation(ExpressionSyntax? qualifier, SyntaxToken dot)
    {
        SyntaxToken newKeyword = MatchToken(SyntaxKind.NewKeyword);
        TypeArgumentListSyntax? typeArguments = ParseOptionalTypeArguments();
        bool isPrimitive = GetPredefinedTypeLength(SkipAnnotations(0)) > 0;
        TypeSyntax type = ParseElementType(allowDiamond: true);

        if (qualifier is null && (isPrimitive || PeekKind(SkipAnnotations(0)) == SyntaxKind.OpenBracketToken))
        {
            if (typeArguments is not null)
                AddDiagnostic(typeArguments.Span.Start, "An array creation cannot have type arguments.");

            return ParseArrayCreation(newKeyword, type);
        }

        ArgumentListSyntax arguments = ParseArgumentList();
        ClassBodySyntax? body = CurrentKind == SyntaxKind.OpenBraceToken ? ParseClassBody() : null;
        return new ObjectCreationExpressionSyntax(qualifier, dot, newKeyword, typeArguments, type, arguments, body);
    }

    private ArrayCreationExpressionSyntax ParseArrayCreation(SyntaxToken newKeyword, TypeSyntax elementType)
    {
        var ranks = new List<ArrayRankSpecifierSyntax>();
        do
        {
            ArrayRankSpecifierSyntax rank = ParseRankSpecifier();
            if (rank.Size is not null && ranks.Count > 0 && ranks[ranks.Count - 1].Size is null)
                AddDiagnostic(rank.Size.Span.Start, "An array size cannot follow an omitted one.");

            ranks.Add(rank);
        }
        while (PeekKind(SkipAnnotations(0)) == SyntaxKind.OpenBracketToken);

        ArrayInitializerExpressionSyntax? initializer = null;
        if (CurrentKind == SyntaxKind.OpenBraceToken)
        {
            if (ranks[0].Size is ExpressionSyntax size)
                AddDiagnostic(size.Span.Start, "An array creation cannot have both a size and an initializer.");

            initializer = ParseArrayInitializer(ParseVariableInitializer);
        }
        else if (ranks[0].Size is null)
        {
            AddDiagnostic(ranks[0].CloseBracketToken.Span.Start, "An array creation must have a size or an initializer.");
        }

        var type = new ArrayTypeSyntax(elementType, new SyntaxList<ArrayRankSpecifierSyntax>(ranks.ToArray()));
        return new ArrayCreationExpressionSyntax(newKeyword, type, initializer);
    }

    private LambdaExpressionSyntax ParseLambdaExpression()
    {
        if (CurrentKind != SyntaxKind.OpenParenToken)
        {
            ParameterSyntax parameter = CreateImplicitParameter(_tokens.EatToken());
            SyntaxToken simpleArrow = MatchToken(SyntaxKind.MinusGreaterThanToken);
            return new SimpleLambdaExpressionSyntax(parameter, simpleArrow, ParseLambdaBody());
        }

        ParameterListSyntax parameters = ParseParameterList(isLambda: true);
        foreach (ParameterSyntax parameter in parameters.Parameters)
        {
            if ((parameter.Type is null) != (parameters.Parameters[0].Type is null))
                AddDiagnostic(parameter.Span.Start, "Either all or none of the parameters of a lambda can have types.");
        }

        SyntaxToken arrow = MatchToken(SyntaxKind.MinusGreaterThanToken);
        return new ParenthesizedLambdaExpressionSyntax(parameters, arrow, ParseLambdaBody());
    }

    private SyntaxNode ParseLambdaBody()
        => CurrentKind == SyntaxKind.OpenBraceToken ? ParseBlock() : ParseExpression();

    // Operator tables

    private static SyntaxKind GetAssignmentExpressionKind(SyntaxKind tokenKind) => tokenKind switch
    {
        SyntaxKind.EqualsToken => SyntaxKind.SimpleAssignmentExpression,
        SyntaxKind.AsteriskEqualsToken => SyntaxKind.MultiplyAssignmentExpression,
        SyntaxKind.SlashEqualsToken => SyntaxKind.DivideAssignmentExpression,
        SyntaxKind.PercentEqualsToken => SyntaxKind.ModuloAssignmentExpression,
        SyntaxKind.PlusEqualsToken => SyntaxKind.AddAssignmentExpression,
        SyntaxKind.MinusEqualsToken => SyntaxKind.SubtractAssignmentExpression,
        SyntaxKind.LessThanLessThanEqualsToken => SyntaxKind.LeftShiftAssignmentExpression,
        SyntaxKind.GreaterThanGreaterThanEqualsToken => SyntaxKind.RightShiftAssignmentExpression,
        SyntaxKind.GreaterThanGreaterThanGreaterThanEqualsToken => SyntaxKind.UnsignedRightShiftAssignmentExpression,
        SyntaxKind.AmpersandEqualsToken => SyntaxKind.AndAssignmentExpression,
        SyntaxKind.CaretEqualsToken => SyntaxKind.ExclusiveOrAssignmentExpression,
        SyntaxKind.BarEqualsToken => SyntaxKind.OrAssignmentExpression,
        _ => SyntaxKind.None
    };

    private static SyntaxKind GetBinaryExpressionKind(SyntaxKind tokenKind) => tokenKind switch
    {
        SyntaxKind.AsteriskToken => SyntaxKind.MultiplyExpression,
        SyntaxKind.SlashToken => SyntaxKind.DivideExpression,
        SyntaxKind.PercentToken => SyntaxKind.ModuloExpression,
        SyntaxKind.PlusToken => SyntaxKind.AddExpression,
        SyntaxKind.MinusToken => SyntaxKind.SubtractExpression,
        SyntaxKind.LessThanLessThanToken => SyntaxKind.LeftShiftExpression,
        SyntaxKind.GreaterThanGreaterThanToken => SyntaxKind.RightShiftExpression,
        SyntaxKind.GreaterThanGreaterThanGreaterThanToken => SyntaxKind.UnsignedRightShiftExpression,
        SyntaxKind.LessThanToken => SyntaxKind.LessThanExpression,
        SyntaxKind.LessThanEqualsToken => SyntaxKind.LessThanOrEqualExpression,
        SyntaxKind.GreaterThanToken => SyntaxKind.GreaterThanExpression,
        SyntaxKind.GreaterThanEqualsToken => SyntaxKind.GreaterThanOrEqualExpression,
        SyntaxKind.EqualsEqualsToken => SyntaxKind.EqualsExpression,
        SyntaxKind.ExclamationEqualsToken => SyntaxKind.NotEqualsExpression,
        SyntaxKind.AmpersandToken => SyntaxKind.BitwiseAndExpression,
        SyntaxKind.CaretToken => SyntaxKind.ExclusiveOrExpression,
        SyntaxKind.BarToken => SyntaxKind.BitwiseOrExpression,
        SyntaxKind.AmpersandAmpersandToken => SyntaxKind.LogicalAndExpression,
        SyntaxKind.BarBarToken => SyntaxKind.LogicalOrExpression,
        _ => throw new ArgumentOutOfRangeException(nameof(tokenKind))
    };

    private static SyntaxKind GetPrefixUnaryExpressionKind(SyntaxKind tokenKind) => tokenKind switch
    {
        SyntaxKind.PlusToken => SyntaxKind.UnaryPlusExpression,
        SyntaxKind.MinusToken => SyntaxKind.UnaryMinusExpression,
        SyntaxKind.ExclamationToken => SyntaxKind.LogicalNotExpression,
        SyntaxKind.TildeToken => SyntaxKind.BitwiseNotExpression,
        SyntaxKind.PlusPlusToken => SyntaxKind.PreIncrementExpression,
        SyntaxKind.MinusMinusToken => SyntaxKind.PreDecrementExpression,
        _ => SyntaxKind.None
    };
}
