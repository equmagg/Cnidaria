using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;

namespace Cnidaria.C;

///<summary>Builds a syntax tree from preprocessed tokens</summary>
public sealed class Parser
{
    private readonly Lexer? _lexer;
    private readonly ImmutableArray<SyntaxToken> _fixedTokens;
    private int _fixedPosition;
    private readonly TypeNameTable _typeNames;
    private readonly List<SyntaxToken> _buffer = new();
    private readonly List<SyntaxDiagnostic> _diagnostics = new();
    private readonly Stack<ImmutableArray<SyntaxToken>.Builder> _tokenLists = new();
    private int _bufferStart;
    private int _position;

    private Parser(Lexer lexer, TypeNameTable typeNames)
    {
        _lexer = lexer ?? throw new ArgumentNullException(nameof(lexer));
        _typeNames = typeNames ?? throw new ArgumentNullException(nameof(typeNames));
    }

    private Parser(ImmutableArray<SyntaxToken> tokens)
    {
        _fixedTokens = tokens;
        _typeNames = new TypeNameTable();
    }

    internal static ExpressionSyntax? ParseExpression(ImmutableArray<SyntaxToken> tokens)
    {
        var parser = new Parser(tokens);
        var expression = parser.ParseExpression();
        return parser.Diagnostics.Count == 0 && parser.Current.Kind == SyntaxKind.EndOfFileToken ? expression : null;
    }

    public IReadOnlyList<SyntaxDiagnostic> Diagnostics => _diagnostics;
    private SyntaxToken Current => Peek(0);
    ///<summary>Parses a translation unit</summary>
    ///<remarks>Combines lexer and parser diagnostics</remarks>
    public static ParseResult Parse(string text, PreprocessorOptions? options = null)
    {
        TypeNameTable typeNames = new TypeNameTable();

        var lexer = new Lexer(
            text,
            typeNames,
            options ?? PreprocessorOptions.CreateDefault());

        var parser = new Parser(lexer, typeNames);
        var root = parser.ParseTranslationUnit();

        var diagnostics = lexer.Diagnostics
            .Concat(parser.Diagnostics)
            .ToImmutableArray();

        return new ParseResult(root, diagnostics, typeNames, lexer.DeclaresRiscVVectorIntrinsics);
    }

    /// <summary>Parses one file-scope declaration against the type names an existing translation unit declared</summary>
    internal static DeclarationSyntax? ParseDeclaration(string text, TypeNameTable typeNames)
    {
        var lexer = new Lexer(text, typeNames, new PreprocessorOptions(includeStandardHeaders: false));
        var parser = new Parser(lexer, typeNames);
        var root = parser.ParseTranslationUnit();
        return lexer.Diagnostics.Count == 0 && parser.Diagnostics.Count == 0 && root.Members is [DeclarationSyntax declaration] ? declaration : null;
    }

    // Translation unit and declarations

    private TranslationUnitSyntax ParseTranslationUnit()
    {
        var members = ImmutableArray.CreateBuilder<SyntaxNode>();

        while (Current.Kind != SyntaxKind.EndOfFileToken)
        {
            var start = _position;

            members.Add(ParseExternalDeclaration());

            // Recovery must consume input even after an incomplete declaration
            if (_position == start)
                members.Add(ParseSkippedExternalDeclaration());
        }

        var eof = MatchToken(SyntaxKind.EndOfFileToken);
        return new TranslationUnitSyntax(members.ToImmutable(), eof);
    }

    private SyntaxNode ParseExternalDeclaration()
    {
        if (IsStaticAssertDeclarationStart(Current.Kind))
            return ParseStaticAssertDeclaration();

        if (!IsDeclarationSpecifierStart(Current.Kind))
        {
            Report(Current, $"Expected external declaration, got '{Current.Kind}'.");
            return ParseSkippedExternalDeclaration();
        }

        return ParseDeclarationOrFunctionDefinition(allowFunctionDefinition: true);
    }

    private StaticAssertDeclarationSyntax ParseStaticAssertDeclaration()
    {
        var keyword = NextToken();
        var openParen = MatchToken(SyntaxKind.OpenParenToken);
        var condition = ParseAssignmentExpression();

        SyntaxToken? comma = null;
        ExpressionSyntax? message = null;
        if (Current.Kind == SyntaxKind.CommaToken)
        {
            comma = NextToken();

            if (Current.Kind != SyntaxKind.CloseParenToken &&
                Current.Kind != SyntaxKind.SemicolonToken &&
                Current.Kind != SyntaxKind.EndOfFileToken)
            {
                message = ParseAssignmentExpression();
            }
            else
            {
                Report(Current, "Expected static assertion message.");
                message = new InvalidExpressionSyntax(MissingTokenAt(Current.Position));
            }
        }

        var closeParen = MatchToken(SyntaxKind.CloseParenToken);
        var semicolon = MatchToken(SyntaxKind.SemicolonToken);

        return new StaticAssertDeclarationSyntax(
            keyword,
            openParen,
            condition,
            comma,
            message,
            closeParen,
            semicolon);
    }

    private SyntaxNode ParseDeclarationOrFunctionDefinition(bool allowFunctionDefinition)
    {
        var specifiers = ParseDeclarationSpecifiers();

        if (Current.Kind == SyntaxKind.SemicolonToken)
        {
            var semicolon = MatchToken(SyntaxKind.SemicolonToken);
            return new DeclarationSyntax(
                specifiers,
                ImmutableArray<InitDeclaratorSyntax>.Empty,
                semicolon);
        }

        var firstDeclarator = ParseDeclarator();
        var isTypedef = specifiers.Any(static token => token.Kind == SyntaxKind.TypedefKeyword);

        if (allowFunctionDefinition && Current.Kind == SyntaxKind.OpenBraceToken)
        {
            DeclareDeclaratorName(firstDeclarator, isTypedefName: false);
            CompoundStatementSyntax body = ParseCompoundStatement(firstDeclarator);
            return new FunctionDefinitionSyntax(specifiers, firstDeclarator, body);
        }

        var declarators = ImmutableArray.CreateBuilder<InitDeclaratorSyntax>();
        declarators.Add(ParseInitDeclaratorContinuation(firstDeclarator, isTypedef));

        while (Current.Kind == SyntaxKind.CommaToken)
        {
            NextToken();
            var declarator = ParseDeclarator();
            declarators.Add(ParseInitDeclaratorContinuation(declarator, isTypedef));
        }

        var semicolonToken = MatchToken(SyntaxKind.SemicolonToken);

        var declaration = new DeclarationSyntax(
            specifiers,
            declarators.ToImmutable(),
            semicolonToken);

        return declaration;
    }

    private DeclarationSyntax ParseBlockDeclaration()
    {
        var node = ParseDeclarationOrFunctionDefinition(allowFunctionDefinition: false);

        if (node is DeclarationSyntax declaration)
            return declaration;

        throw new InvalidOperationException("Block declaration parser produced a non-declaration node.");
    }

    private ImmutableArray<SyntaxToken> ParseDeclarationSpecifiers()
    {
        var specifiers = RentTokenList();
        var sawTypeSpecifier = false;

        while (IsDeclarationSpecifierStart(Current.Kind))
        {
            if (Current.Kind == SyntaxKind.TypedefNameToken && sawTypeSpecifier)
                break;
            sawTypeSpecifier |= DeclarationTypeParser.IsTypeSpecifier(Current.Kind);

            if (Current.Kind is SyntaxKind.StructKeyword or SyntaxKind.UnionKeyword or SyntaxKind.EnumKeyword)
            {
                ParseTagSpecifier(specifiers);
                continue;
            }

            if (IsParenthesizedDeclarationSpecifier(Current.Kind))
            {
                specifiers.Add(NextToken());

                if (Current.Kind == SyntaxKind.OpenParenToken)
                    ReadBalancedTokenSequence(specifiers);

                continue;
            }

            specifiers.Add(NextToken());
        }

        return ToImmutableAndFree(specifiers);
    }

    private void ParseTagSpecifier(ImmutableArray<SyntaxToken>.Builder tokens)
    {
        tokens.Add(NextToken());

        if (Current.Kind is SyntaxKind.IdentifierToken or SyntaxKind.TypedefNameToken)
            tokens.Add(NextToken());

        if (Current.Kind == SyntaxKind.OpenBraceToken)
            ReadBalancedTokenSequence(tokens);
    }

    private InitDeclaratorSyntax ParseInitDeclaratorContinuation(
        DeclaratorSyntax declarator,
        bool isTypedefName)
    {
        DeclareDeclaratorName(declarator, isTypedefName);

        SyntaxToken? asmKeyword = null;
        SyntaxToken? asmOpenParen = null;
        var asmRegisterName = ImmutableArray<SyntaxToken>.Empty;
        SyntaxToken? asmCloseParen = null;
        SyntaxToken? equalsToken = null;
        InitializerSyntax? initializer = null;

        if (IsAsmKeyword(Current.Kind))
        {
            asmKeyword = NextToken();
            asmOpenParen = MatchToken(SyntaxKind.OpenParenToken);
            asmRegisterName = ParseStringLiteralSequence("Expected explicit register name string literal.");
            asmCloseParen = MatchToken(SyntaxKind.CloseParenToken);
        }

        var trailingAttributes = ParseTrailingAttributeSpecifiers();

        if (Current.Kind == SyntaxKind.EqualsToken)
        {
            equalsToken = NextToken();
            initializer = ParseInitializer();
        }

        return new InitDeclaratorSyntax(
            declarator,
            asmKeyword,
            asmOpenParen,
            asmRegisterName,
            asmCloseParen,
            equalsToken,
            initializer,
            trailingAttributes);
    }

    /// <summary>Reads attribute specifiers sitting between a declarator and its initializer</summary>
    private ImmutableArray<SyntaxToken> ParseTrailingAttributeSpecifiers()
    {
        if (Current.Kind is not (SyntaxKind.AttributeKeyword or SyntaxKind.DeclspecKeyword))
            return ImmutableArray<SyntaxToken>.Empty;

        var tokens = RentTokenList();
        while (Current.Kind is SyntaxKind.AttributeKeyword or SyntaxKind.DeclspecKeyword)
        {
            tokens.Add(NextToken());
            if (Current.Kind == SyntaxKind.OpenParenToken)
                ReadBalancedTokenSequence(tokens);
        }

        return ToImmutableAndFree(tokens);
    }

    private DeclaratorSyntax ParseDeclarator()
    {
        var tokens = RentTokenList();
        SyntaxToken? identifier = null;
        ParseDeclarator(tokens, ref identifier);
        return new DeclaratorSyntax(ToImmutableAndFree(tokens), identifier);
    }

    private void ParseDeclarator(ImmutableArray<SyntaxToken>.Builder tokens, ref SyntaxToken? identifier)
    {
        while (Current.Kind == SyntaxKind.StarToken)
        {
            tokens.Add(NextToken());

            while (IsTypeQualifier(Current.Kind))
                tokens.Add(NextToken());
        }

        ParseDirectDeclarator(tokens, ref identifier);

        while (Current.Kind is SyntaxKind.OpenBracketToken or SyntaxKind.OpenParenToken)
            ReadBalancedTokenSequence(tokens);
    }

    private void ParseDirectDeclarator(
        ImmutableArray<SyntaxToken>.Builder tokens,
        ref SyntaxToken? identifier)
    {
        if (Current.Kind is SyntaxKind.IdentifierToken or SyntaxKind.TypedefNameToken)
        {
            var token = NextToken();
            tokens.Add(token);
            identifier = token;
            return;
        }

        if (Current.Kind == SyntaxKind.OpenParenToken)
        {
            tokens.Add(NextToken());

            SyntaxToken? innerIdentifier = null;
            ParseDeclarator(tokens, ref innerIdentifier);
            identifier ??= innerIdentifier;

            tokens.Add(MatchToken(SyntaxKind.CloseParenToken));
            return;
        }

        Report(Current, $"Expected declarator, got '{Current.Kind}'.");

        if (!IsDeclaratorRecoveryPoint(Current.Kind))
            tokens.Add(NextToken());
        else
            tokens.Add(MissingTokenAt(Current.Position));
    }

    private InitializerSyntax ParseInitializer()
    {
        if (Current.Kind == SyntaxKind.OpenBraceToken)
            return ParseInitializerList();

        return new ExpressionInitializerSyntax(ParseAssignmentExpression());
    }

    private InitializerListSyntax ParseInitializerList()
    {
        var openBrace = MatchToken(SyntaxKind.OpenBraceToken);
        var items = ImmutableArray.CreateBuilder<InitializerListItemSyntax>();

        while (Current.Kind != SyntaxKind.CloseBraceToken &&
               Current.Kind != SyntaxKind.EndOfFileToken)
        {
            var start = _position;
            var item = ParseInitializerListItem();
            items.Add(item);

            if (item.CommaToken.HasValue)
                continue;

            if (Current.Kind == SyntaxKind.CloseBraceToken ||
                Current.Kind == SyntaxKind.EndOfFileToken)
                break;

            Report(Current, $"Expected ',' or '}}' in initializer list, got '{Current.Kind}'.");
            SkipInitializerListRecovery();

            if (Current.Kind == SyntaxKind.CommaToken)
            {
                NextToken();
                continue;
            }

            if (_position == start && Current.Kind != SyntaxKind.CloseBraceToken)
                NextToken();
        }

        var closeBrace = MatchToken(SyntaxKind.CloseBraceToken);
        return new InitializerListSyntax(openBrace, items.ToImmutable(), closeBrace);
    }

    private InitializerListItemSyntax ParseInitializerListItem()
    {
        var designators = ImmutableArray.CreateBuilder<DesignatorSyntax>();

        while (IsDesignatorStart(Current.Kind))
            designators.Add(ParseDesignator());

        SyntaxToken? equalsToken = null;
        if (designators.Count != 0)
            equalsToken = MatchToken(SyntaxKind.EqualsToken);

        var initializer = ParseInitializer();

        SyntaxToken? commaToken = null;
        if (Current.Kind == SyntaxKind.CommaToken)
            commaToken = NextToken();

        return new InitializerListItemSyntax(
            designators.ToImmutable(),
            equalsToken,
            initializer,
            commaToken);
    }

    private DesignatorSyntax ParseDesignator()
    {
        if (Current.Kind == SyntaxKind.DotToken)
        {
            var dot = NextToken();
            var name = Current.Kind is SyntaxKind.IdentifierToken or SyntaxKind.TypedefNameToken
                ? NextToken()
                : MatchToken(SyntaxKind.IdentifierToken);

            return new FieldDesignatorSyntax(dot, name);
        }

        if (Current.Kind == SyntaxKind.OpenBracketToken)
        {
            var openBracket = MatchToken(SyntaxKind.OpenBracketToken);

            ExpressionSyntax expression;
            if (Current.Kind != SyntaxKind.CloseBracketToken &&
                Current.Kind != SyntaxKind.EndOfFileToken)
            {
                expression = ParseExpression();
            }
            else
            {
                Report(Current, "Expected array designator expression.");
                expression = new InvalidExpressionSyntax(MissingTokenAt(Current.Position));
            }

            var closeBracket = MatchToken(SyntaxKind.CloseBracketToken);
            return new ArrayDesignatorSyntax(openBracket, expression, closeBracket);
        }

        Report(Current, $"Expected initializer designator, got '{Current.Kind}'.");
        return new FieldDesignatorSyntax(
            MissingTokenAt(Current.Position),
            MissingTokenAt(Current.Position));
    }

    private void SkipInitializerListRecovery()
    {
        while (Current.Kind != SyntaxKind.EndOfFileToken &&
               Current.Kind != SyntaxKind.CloseBraceToken &&
               Current.Kind != SyntaxKind.CommaToken)
        {
            NextToken();
        }
    }

    // Statements

    private CompoundStatementSyntax ParseCompoundStatement(DeclaratorSyntax? function = null)
    {
        _typeNames.BeginScope();
        if (function is not null)
            DeclareParameterNames(function);

        var openBrace = MatchToken(SyntaxKind.OpenBraceToken);
        var members = ImmutableArray.CreateBuilder<SyntaxNode>();

        try
        {
            while (Current.Kind != SyntaxKind.CloseBraceToken &&
                   Current.Kind != SyntaxKind.EndOfFileToken)
            {
                var start = _position;

                if (IsStaticAssertDeclarationStart(Current.Kind))
                    members.Add(ParseStaticAssertDeclaration());
                else if (IsDeclarationSpecifierStart(Current.Kind))
                    members.Add(ParseBlockDeclaration());
                else
                    members.Add(ParseStatement());

                if (_position == start)
                    members.Add(ParseSkippedStatement());
            }

            var closeBrace = MatchToken(SyntaxKind.CloseBraceToken);
            return new CompoundStatementSyntax(openBrace, members.ToImmutable(), closeBrace);
        }
        finally
        {
            _typeNames.EndScope();
        }
    }

    private StatementSyntax ParseStatement()
    {
        return Current.Kind switch
        {
            SyntaxKind.OpenBraceToken => ParseCompoundStatement(),
            SyntaxKind.IfKeyword => ParseIfStatement(),
            SyntaxKind.SwitchKeyword => ParseSwitchStatement(),
            SyntaxKind.WhileKeyword => ParseWhileStatement(),
            SyntaxKind.DoKeyword => ParseDoStatement(),
            SyntaxKind.ForKeyword => ParseForStatement(),
            SyntaxKind.BreakKeyword => ParseBreakStatement(),
            SyntaxKind.ContinueKeyword => ParseContinueStatement(),
            SyntaxKind.GotoKeyword => ParseGotoStatement(),
            SyntaxKind.CaseKeyword => ParseCaseStatement(),
            SyntaxKind.DefaultKeyword => ParseDefaultStatement(),
            SyntaxKind.ReturnKeyword => ParseReturnStatement(),
            var kind when IsAsmKeyword(kind) => ParseAsmStatement(),
            SyntaxKind.IdentifierToken or SyntaxKind.TypedefNameToken when Peek(1).Kind == SyntaxKind.ColonToken => ParseLabelStatement(),
            _ => ParseExpressionStatement(),
        };
    }

    private IfStatementSyntax ParseIfStatement()
    {
        var ifKeyword = MatchToken(SyntaxKind.IfKeyword);
        var openParen = MatchToken(SyntaxKind.OpenParenToken);
        var condition = ParseExpression();
        var closeParen = MatchToken(SyntaxKind.CloseParenToken);
        var thenStatement = ParseStatement();

        SyntaxToken? elseKeyword = null;
        StatementSyntax? elseStatement = null;
        if (Current.Kind == SyntaxKind.ElseKeyword)
        {
            elseKeyword = NextToken();
            elseStatement = ParseStatement();
        }

        return new IfStatementSyntax(
            ifKeyword,
            openParen,
            condition,
            closeParen,
            thenStatement,
            elseKeyword,
            elseStatement);
    }

    private SwitchStatementSyntax ParseSwitchStatement()
    {
        var switchKeyword = MatchToken(SyntaxKind.SwitchKeyword);
        var openParen = MatchToken(SyntaxKind.OpenParenToken);
        var expression = ParseExpression();
        var closeParen = MatchToken(SyntaxKind.CloseParenToken);
        var statement = ParseStatement();

        return new SwitchStatementSyntax(
            switchKeyword,
            openParen,
            expression,
            closeParen,
            statement);
    }

    private WhileStatementSyntax ParseWhileStatement()
    {
        var whileKeyword = MatchToken(SyntaxKind.WhileKeyword);
        var openParen = MatchToken(SyntaxKind.OpenParenToken);
        var condition = ParseExpression();
        var closeParen = MatchToken(SyntaxKind.CloseParenToken);
        var statement = ParseStatement();

        return new WhileStatementSyntax(
            whileKeyword,
            openParen,
            condition,
            closeParen,
            statement);
    }

    private DoStatementSyntax ParseDoStatement()
    {
        var doKeyword = MatchToken(SyntaxKind.DoKeyword);
        var statement = ParseStatement();
        var whileKeyword = MatchToken(SyntaxKind.WhileKeyword);
        var openParen = MatchToken(SyntaxKind.OpenParenToken);
        var condition = ParseExpression();
        var closeParen = MatchToken(SyntaxKind.CloseParenToken);
        var semicolon = MatchToken(SyntaxKind.SemicolonToken);

        return new DoStatementSyntax(
            doKeyword,
            statement,
            whileKeyword,
            openParen,
            condition,
            closeParen,
            semicolon);
    }

    private ForStatementSyntax ParseForStatement()
    {
        _typeNames.BeginScope();

        try
        {
            var forKeyword = MatchToken(SyntaxKind.ForKeyword);
            var openParen = MatchToken(SyntaxKind.OpenParenToken);

            SyntaxNode? initializer = null;
            SyntaxToken firstSemicolon;

            if (IsDeclarationSpecifierStart(Current.Kind))
            {
                var declaration = ParseBlockDeclaration();
                initializer = declaration;
                firstSemicolon = declaration.SemicolonToken;
            }
            else
            {
                if (Current.Kind != SyntaxKind.SemicolonToken &&
                    Current.Kind != SyntaxKind.EndOfFileToken)
                {
                    initializer = ParseExpression();
                }

                firstSemicolon = MatchToken(SyntaxKind.SemicolonToken);
            }

            ExpressionSyntax? condition = null;
            if (Current.Kind != SyntaxKind.SemicolonToken &&
                Current.Kind != SyntaxKind.EndOfFileToken)
            {
                condition = ParseExpression();
            }

            var secondSemicolon = MatchToken(SyntaxKind.SemicolonToken);

            ExpressionSyntax? increment = null;
            if (Current.Kind != SyntaxKind.CloseParenToken &&
                Current.Kind != SyntaxKind.EndOfFileToken)
            {
                increment = ParseExpression();
            }

            var closeParen = MatchToken(SyntaxKind.CloseParenToken);
            var statement = ParseStatement();

            return new ForStatementSyntax(
                forKeyword,
                openParen,
                initializer,
                firstSemicolon,
                condition,
                secondSemicolon,
                increment,
                closeParen,
                statement);
        }
        finally
        {
            _typeNames.EndScope();
        }
    }

    private BreakStatementSyntax ParseBreakStatement()
    {
        var breakKeyword = MatchToken(SyntaxKind.BreakKeyword);
        var semicolon = MatchToken(SyntaxKind.SemicolonToken);
        return new BreakStatementSyntax(breakKeyword, semicolon);
    }

    private ContinueStatementSyntax ParseContinueStatement()
    {
        var continueKeyword = MatchToken(SyntaxKind.ContinueKeyword);
        var semicolon = MatchToken(SyntaxKind.SemicolonToken);
        return new ContinueStatementSyntax(continueKeyword, semicolon);
    }

    private StatementSyntax ParseGotoStatement()
    {
        var gotoKeyword = MatchToken(SyntaxKind.GotoKeyword);
        if (Current.Kind == SyntaxKind.StarToken)
        {
            SyntaxToken star = NextToken();
            ExpressionSyntax target = ParseExpression();
            return new IndirectGotoStatementSyntax(gotoKeyword, star, target, MatchToken(SyntaxKind.SemicolonToken));
        }

        var identifier = Current.Kind is SyntaxKind.IdentifierToken or SyntaxKind.TypedefNameToken
            ? NextToken()
            : MatchToken(SyntaxKind.IdentifierToken);
        var semicolon = MatchToken(SyntaxKind.SemicolonToken);

        return new GotoStatementSyntax(gotoKeyword, identifier, semicolon);
    }

    private LabelStatementSyntax ParseLabelStatement()
    {
        var identifier = NextToken();
        var colon = MatchToken(SyntaxKind.ColonToken);
        var statement = ParseStatement();

        return new LabelStatementSyntax(identifier, colon, statement);
    }

    private CaseStatementSyntax ParseCaseStatement()
    {
        var caseKeyword = MatchToken(SyntaxKind.CaseKeyword);
        var expression = ParseExpression();
        var colon = MatchToken(SyntaxKind.ColonToken);
        var statement = ParseStatement();

        return new CaseStatementSyntax(caseKeyword, expression, colon, statement);
    }

    private DefaultStatementSyntax ParseDefaultStatement()
    {
        var defaultKeyword = MatchToken(SyntaxKind.DefaultKeyword);
        var colon = MatchToken(SyntaxKind.ColonToken);
        var statement = ParseStatement();

        return new DefaultStatementSyntax(defaultKeyword, colon, statement);
    }

    private ReturnStatementSyntax ParseReturnStatement()
    {
        var returnKeyword = MatchToken(SyntaxKind.ReturnKeyword);

        ExpressionSyntax? expression = null;
        if (!IsStatementExpressionTerminator(Current.Kind))
            expression = ParseExpression();

        var semicolon = MatchToken(SyntaxKind.SemicolonToken);
        return new ReturnStatementSyntax(returnKeyword, expression, semicolon);
    }

    private AsmStatementSyntax ParseAsmStatement()
    {
        var asmKeyword = NextToken();
        var qualifiers = ImmutableArray.CreateBuilder<SyntaxToken>();

        while (IsAsmQualifierKeyword(Current))
            qualifiers.Add(NextToken());

        var openParen = MatchToken(SyntaxKind.OpenParenToken);
        var stringLiterals = ParseStringLiteralSequence("Expected inline assembly string literal.");
        var outputs = ImmutableArray<AsmOperandSyntax>.Empty;
        var inputs = ImmutableArray<AsmOperandSyntax>.Empty;
        var clobbers = ImmutableArray<AsmClobberSyntax>.Empty;
        var labels = ImmutableArray<SyntaxToken>.Empty;

        if (Current.Kind == SyntaxKind.ColonToken)
        {
            NextToken();
            outputs = ParseAsmOperandList();

            if (Current.Kind == SyntaxKind.ColonToken)
            {
                NextToken();
                inputs = ParseAsmOperandList();

                if (Current.Kind == SyntaxKind.ColonToken)
                {
                    NextToken();
                    clobbers = ParseAsmClobberList();

                    if (Current.Kind == SyntaxKind.ColonToken)
                    {
                        NextToken();
                        labels = ParseAsmGotoLabelList();
                    }
                }
            }
        }

        var closeParen = MatchToken(SyntaxKind.CloseParenToken);
        var semicolon = MatchToken(SyntaxKind.SemicolonToken);

        return new AsmStatementSyntax(
            asmKeyword,
            qualifiers.ToImmutable(),
            openParen,
            stringLiterals,
            outputs,
            inputs,
            clobbers,
            labels,
            closeParen,
            semicolon);
    }

    // Adjacent string literals are one literal, which takes the encoding prefix any of them has
    private SyntaxToken ParseStringLiteral()
    {
        var first = NextToken();
        if (!IsStringLiteral(Current.Kind))
            return first;

        var kind = first.Kind;
        var parts = new List<SyntaxToken> { first };
        var last = first;
        while (IsStringLiteral(Current.Kind))
        {
            last = NextToken();
            if (last.Kind != SyntaxKind.StringLiteralToken && last.Kind != kind)
            {
                if (kind == SyntaxKind.StringLiteralToken)
                    kind = last.Kind;
                else
                    Report(last, "Adjacent string literals have different encoding prefixes.");
            }
            parts.Add(last);
        }

        var value = new StringBuilder();
        var wide = kind is not (SyntaxKind.StringLiteralToken or SyntaxKind.Utf8StringLiteralToken);
        foreach (var part in parts)
        {
            var text = part.Value as string ?? string.Empty;
            value.Append(wide && part.Kind == SyntaxKind.StringLiteralToken ? NarrowStringEncoding.ToWide(text) : text);
        }

        return new SyntaxToken(kind, first.Position, first.Text, value.ToString(), first.LeadingTrivia, last.TrailingTrivia, first.Ordinal);
    }

    private ImmutableArray<SyntaxToken> ParseStringLiteralSequence(string diagnostic)
    {
        var literals = ImmutableArray.CreateBuilder<SyntaxToken>();
        if (IsStringLiteral(Current.Kind))
        {
            do
            {
                literals.Add(NextToken());
            } while (IsStringLiteral(Current.Kind));
        }
        else
        {
            Report(Current, diagnostic);
        }

        return literals.ToImmutable();
    }

    private ImmutableArray<AsmOperandSyntax> ParseAsmOperandList()
    {
        var operands = ImmutableArray.CreateBuilder<AsmOperandSyntax>();
        while (Current.Kind != SyntaxKind.CloseParenToken &&
               Current.Kind != SyntaxKind.ColonToken &&
               Current.Kind != SyntaxKind.EndOfFileToken)
        {
            operands.Add(ParseAsmOperand());
            if (Current.Kind != SyntaxKind.CommaToken)
                break;

            NextToken();
            if (Current.Kind == SyntaxKind.CloseParenToken || Current.Kind == SyntaxKind.ColonToken)
                break;
        }

        return operands.ToImmutable();
    }

    private AsmOperandSyntax ParseAsmOperand()
    {
        SyntaxToken? openBracket = null;
        SyntaxToken? name = null;
        SyntaxToken? closeBracket = null;

        if (Current.Kind == SyntaxKind.OpenBracketToken)
        {
            openBracket = NextToken();
            name = Current.Kind is SyntaxKind.IdentifierToken or SyntaxKind.TypedefNameToken
                ? NextToken()
                : MatchToken(SyntaxKind.IdentifierToken);
            closeBracket = MatchToken(SyntaxKind.CloseBracketToken);
        }

        var constraint = ParseStringLiteralSequence("Expected inline assembly constraint string literal.");
        var openParen = MatchToken(SyntaxKind.OpenParenToken);
        var expression = Current.Kind == SyntaxKind.CloseParenToken || Current.Kind == SyntaxKind.EndOfFileToken
            ? new InvalidExpressionSyntax(MissingTokenAt(Current.Position))
            : ParseExpression();
        var closeParen = MatchToken(SyntaxKind.CloseParenToken);

        return new AsmOperandSyntax(openBracket, name, closeBracket, constraint, openParen, expression, closeParen);
    }

    private ImmutableArray<AsmClobberSyntax> ParseAsmClobberList()
    {
        var clobbers = ImmutableArray.CreateBuilder<AsmClobberSyntax>();
        while (Current.Kind != SyntaxKind.CloseParenToken &&
               Current.Kind != SyntaxKind.ColonToken &&
               Current.Kind != SyntaxKind.EndOfFileToken)
        {
            clobbers.Add(new AsmClobberSyntax(ParseStringLiteralSequence("Expected inline assembly clobber string literal.")));
            if (Current.Kind != SyntaxKind.CommaToken)
                break;

            NextToken();
            if (Current.Kind == SyntaxKind.CloseParenToken || Current.Kind == SyntaxKind.ColonToken)
                break;
        }

        return clobbers.ToImmutable();
    }

    private ImmutableArray<SyntaxToken> ParseAsmGotoLabelList()
    {
        var labels = ImmutableArray.CreateBuilder<SyntaxToken>();
        while (Current.Kind != SyntaxKind.CloseParenToken && Current.Kind != SyntaxKind.EndOfFileToken)
        {
            labels.Add(Current.Kind is SyntaxKind.IdentifierToken or SyntaxKind.TypedefNameToken
                ? NextToken()
                : MatchToken(SyntaxKind.IdentifierToken));
            if (Current.Kind != SyntaxKind.CommaToken)
                break;

            NextToken();
            if (Current.Kind == SyntaxKind.CloseParenToken)
                break;
        }

        return labels.ToImmutable();
    }

    private ExpressionStatementSyntax ParseExpressionStatement()
    {
        ExpressionSyntax? expression = null;

        if (Current.Kind != SyntaxKind.SemicolonToken &&
            Current.Kind != SyntaxKind.CloseBraceToken &&
            Current.Kind != SyntaxKind.EndOfFileToken)
        {
            expression = ParseExpression();
        }

        var semicolon = MatchToken(SyntaxKind.SemicolonToken);
        return new ExpressionStatementSyntax(expression, semicolon);
    }

    // Expressions

    private ExpressionSyntax ParseExpression()
    {
        var expression = ParseAssignmentExpression();

        while (Current.Kind == SyntaxKind.CommaToken)
        {
            var comma = NextToken();
            var right = ParseAssignmentExpression();
            expression = new BinaryExpressionSyntax(expression, comma, right);
        }

        return expression;
    }

    private ExpressionSyntax ParseAssignmentExpression()
    {
        var left = ParseConditionalExpression();

        if (!IsAssignmentOperator(Current.Kind))
            return left;

        var operatorToken = NextToken();
        var right = ParseAssignmentExpression();
        return new AssignmentExpressionSyntax(left, operatorToken, right);
    }

    private ExpressionSyntax ParseConditionalExpression()
    {
        var condition = ParseBinaryExpression();

        if (Current.Kind != SyntaxKind.QuestionToken)
            return condition;

        var question = NextToken();
        var whenTrue = ParseExpression();
        var colon = MatchToken(SyntaxKind.ColonToken);
        var whenFalse = ParseConditionalExpression();

        return new ConditionalExpressionSyntax(
            condition,
            question,
            whenTrue,
            colon,
            whenFalse);
    }

    private ExpressionSyntax ParseBinaryExpression(int parentPrecedence = 0)
    {
        var left = ParseUnaryExpression();

        while (true)
        {
            var precedence = GetBinaryOperatorPrecedence(Current.Kind);
            if (precedence == 0 || precedence <= parentPrecedence)
                break;

            var operatorToken = NextToken();
            var right = ParseBinaryExpression(precedence);
            left = new BinaryExpressionSyntax(left, operatorToken, right);
        }

        return left;
    }

    private ExpressionSyntax ParseUnaryExpression()
    {
        if (IsCastExpressionStart())
            return ParseCastExpression();

        if (IsSizeofLikeOperator(Current.Kind))
            return ParseSizeofExpression();

        if (Current.Kind == SyntaxKind.AmpersandAmpersandToken && Peek(1).Kind is SyntaxKind.IdentifierToken or SyntaxKind.TypedefNameToken)
            return new LabelAddressExpressionSyntax(NextToken(), NextToken());

        if (GetUnaryOperatorPrecedence(Current.Kind) != 0)
        {
            var operatorToken = NextToken();
            var operand = ParseUnaryExpression();
            return new UnaryExpressionSyntax(operatorToken, operand);
        }

        return ParsePostfixExpression();
    }

    private CompoundLiteralExpressionSyntax ParseCompoundLiteralExpression()
    {
        var openParen = MatchToken(SyntaxKind.OpenParenToken);
        var typeNameTokens = ReadTypeNameTokens();
        var closeParen = MatchToken(SyntaxKind.CloseParenToken);
        var initializerList = ParseInitializerList();

        return new CompoundLiteralExpressionSyntax(
            openParen,
            typeNameTokens,
            closeParen,
            initializerList);
    }

    private CastExpressionSyntax ParseCastExpression()
    {
        var openParen = MatchToken(SyntaxKind.OpenParenToken);
        var typeNameTokens = ReadTypeNameTokens();
        var closeParen = MatchToken(SyntaxKind.CloseParenToken);
        var expression = ParseCastOperandExpression();

        return new CastExpressionSyntax(
            openParen,
            typeNameTokens,
            closeParen,
            expression);
    }

    private ExpressionSyntax ParseCastOperandExpression()
    {
        if (IsCastExpressionStart())
            return ParseCastExpression();

        return ParseUnaryExpression();
    }

    private OffsetofExpressionSyntax ParseOffsetofExpression()
    {
        var keyword = NextToken();
        var openParen = MatchToken(SyntaxKind.OpenParenToken);
        var typeNameTokens = ReadTypeNameTokens(stopAtComma: true);
        var comma = MatchToken(SyntaxKind.CommaToken);
        var memberTokens = ReadTypeNameTokens();
        var closeParen = MatchToken(SyntaxKind.CloseParenToken);

        return new OffsetofExpressionSyntax(keyword, openParen, typeNameTokens, comma, memberTokens, closeParen);
    }

    private SizeofExpressionSyntax ParseSizeofExpression()
    {
        var keyword = NextToken();

        if (Current.Kind == SyntaxKind.OpenParenToken && IsTypeNameStart(Peek(1)))
        {
            var openParen = MatchToken(SyntaxKind.OpenParenToken);
            var typeNameTokens = ReadTypeNameTokens();
            var closeParen = MatchToken(SyntaxKind.CloseParenToken);

            return new SizeofExpressionSyntax(
                keyword,
                openParen,
                typeNameTokens,
                closeParen,
                expression: null);
        }

        var expression = ParseUnaryExpression();
        return new SizeofExpressionSyntax(
            keyword,
            null,
            ImmutableArray<SyntaxToken>.Empty,
            null,
            expression);
    }

    private ExpressionSyntax ParsePostfixExpression()
    {
        var expression = IsCompoundLiteralExpressionStart()
            ? ParseCompoundLiteralExpression()
            : ParsePrimaryExpression();

        while (true)
        {
            switch (Current.Kind)
            {
                case SyntaxKind.OpenParenToken:
                    expression = ParseCallExpression(expression);
                    break;

                case SyntaxKind.OpenBracketToken:
                    expression = ParseElementAccessExpression(expression);
                    break;

                case SyntaxKind.DotToken:
                case SyntaxKind.ArrowToken:
                    expression = ParseMemberAccessExpression(expression);
                    break;

                case SyntaxKind.PlusPlusToken:
                case SyntaxKind.MinusMinusToken:
                    expression = new PostfixUnaryExpressionSyntax(expression, NextToken());
                    break;

                default:
                    return expression;
            }
        }
    }

    private CallExpressionSyntax ParseCallExpression(ExpressionSyntax expression)
    {
        var openParen = MatchToken(SyntaxKind.OpenParenToken);
        var arguments = ImmutableArray.CreateBuilder<ExpressionSyntax>();

        if (Current.Kind != SyntaxKind.CloseParenToken &&
            Current.Kind != SyntaxKind.EndOfFileToken)
        {
            while (true)
            {
                arguments.Add(ParseAssignmentExpression());

                if (Current.Kind != SyntaxKind.CommaToken)
                    break;

                NextToken();
            }
        }

        var closeParen = MatchToken(SyntaxKind.CloseParenToken);

        return new CallExpressionSyntax(
            expression,
            openParen,
            arguments.ToImmutable(),
            closeParen);
    }

    private ElementAccessExpressionSyntax ParseElementAccessExpression(ExpressionSyntax expression)
    {
        var openBracket = MatchToken(SyntaxKind.OpenBracketToken);

        ExpressionSyntax? index = null;
        if (Current.Kind != SyntaxKind.CloseBracketToken &&
            Current.Kind != SyntaxKind.EndOfFileToken)
        {
            index = ParseExpression();
        }

        var closeBracket = MatchToken(SyntaxKind.CloseBracketToken);
        return new ElementAccessExpressionSyntax(expression, openBracket, index, closeBracket);
    }

    private MemberAccessExpressionSyntax ParseMemberAccessExpression(ExpressionSyntax expression)
    {
        var operatorToken = NextToken();
        var name = Current.Kind is SyntaxKind.IdentifierToken or SyntaxKind.TypedefNameToken
            ? NextToken()
            : MatchToken(SyntaxKind.IdentifierToken);

        return new MemberAccessExpressionSyntax(expression, operatorToken, name);
    }

    private ExpressionSyntax ParsePrimaryExpression()
    {
        switch (Current.Kind)
        {
            case SyntaxKind.UnderscoreGenericKeyword:
                return ParseGenericSelectionExpression();

            case SyntaxKind.BuiltinOffsetofKeyword:
                return ParseOffsetofExpression();

            case SyntaxKind.IdentifierToken:
            case SyntaxKind.TypedefNameToken:
                return new NameExpressionSyntax(NextToken());

            case SyntaxKind.StringLiteralToken:
            case SyntaxKind.WideStringLiteralToken:
            case SyntaxKind.Utf8StringLiteralToken:
            case SyntaxKind.Utf16StringLiteralToken:
            case SyntaxKind.Utf32StringLiteralToken:
                return new LiteralExpressionSyntax(ParseStringLiteral());

            case SyntaxKind.IntegerLiteralToken:
            case SyntaxKind.FloatingLiteralToken:
            case SyntaxKind.CharacterLiteralToken:
            case SyntaxKind.WideCharacterLiteralToken:
            case SyntaxKind.Utf8CharacterLiteralToken:
            case SyntaxKind.Utf16CharacterLiteralToken:
            case SyntaxKind.Utf32CharacterLiteralToken:
            case SyntaxKind.TrueKeyword:
            case SyntaxKind.FalseKeyword:
            case SyntaxKind.NullptrKeyword:
                return new LiteralExpressionSyntax(NextToken());

            case SyntaxKind.OpenParenToken:
                {
                    if (Peek(1).Kind == SyntaxKind.OpenBraceToken)
                        return ParseStatementExpression();

                    var openParen = MatchToken(SyntaxKind.OpenParenToken);
                    var expression = ParseExpression();
                    var closeParen = MatchToken(SyntaxKind.CloseParenToken);

                    return new ParenthesizedExpressionSyntax(
                        openParen,
                        expression,
                        closeParen);
                }

            default:
                {
                    Report(Current, $"Expected expression, got '{Current.Kind}'.");

                    if (IsExpressionRecoveryPoint(Current.Kind))
                        return new InvalidExpressionSyntax(MissingTokenAt(Current.Position));

                    return new InvalidExpressionSyntax(NextToken());
                }
        }
    }

    private GenericSelectionExpressionSyntax ParseGenericSelectionExpression()
    {
        var genericKeyword = MatchToken(SyntaxKind.UnderscoreGenericKeyword);
        var openParen = MatchToken(SyntaxKind.OpenParenToken);
        var controlExpression = ParseAssignmentExpression();
        var comma = MatchToken(SyntaxKind.CommaToken);

        var associations = ImmutableArray.CreateBuilder<GenericAssociationSyntax>();
        while (Current.Kind != SyntaxKind.CloseParenToken &&
               Current.Kind != SyntaxKind.EndOfFileToken)
        {
            associations.Add(ParseGenericAssociation());

            if (Current.Kind != SyntaxKind.CommaToken)
                break;

            NextToken();

            if (Current.Kind == SyntaxKind.CloseParenToken)
                break;
        }

        var closeParen = MatchToken(SyntaxKind.CloseParenToken);

        return new GenericSelectionExpressionSyntax(
            genericKeyword,
            openParen,
            controlExpression,
            comma,
            associations.ToImmutable(),
            closeParen);
    }

    private GenericAssociationSyntax ParseGenericAssociation()
    {
        SyntaxToken? defaultKeyword = null;
        var typeNameTokens = ImmutableArray.CreateBuilder<SyntaxToken>();

        if (Current.Kind == SyntaxKind.DefaultKeyword)
            defaultKeyword = NextToken();
        else
            ReadTokensUntilTopLevel(typeNameTokens, SyntaxKind.ColonToken);

        var colon = MatchToken(SyntaxKind.ColonToken);
        var expression = ParseAssignmentExpression();

        return new GenericAssociationSyntax(
            defaultKeyword,
            typeNameTokens.ToImmutable(),
            colon,
            expression);
    }

    private StatementExpressionSyntax ParseStatementExpression()
    {
        var openParen = MatchToken(SyntaxKind.OpenParenToken);
        var statement = ParseCompoundStatement();
        var closeParen = MatchToken(SyntaxKind.CloseParenToken);

        return new StatementExpressionSyntax(openParen, statement, closeParen);
    }

    private ImmutableArray<SyntaxToken> ReadTypeNameTokens(bool stopAtComma = false)
    {
        var tokens = RentTokenList();
        var parenDepth = 0;
        var bracketDepth = 0;
        var braceDepth = 0;

        while (Current.Kind != SyntaxKind.EndOfFileToken)
        {
            if (parenDepth == 0 &&
                bracketDepth == 0 &&
                braceDepth == 0 &&
                (Current.Kind == SyntaxKind.CloseParenToken || stopAtComma && Current.Kind == SyntaxKind.CommaToken))
            {
                break;
            }

            var token = NextToken();
            tokens.Add(token);

            switch (token.Kind)
            {
                case SyntaxKind.OpenParenToken:
                    parenDepth++;
                    break;
                case SyntaxKind.CloseParenToken:
                    if (parenDepth > 0)
                        parenDepth--;
                    break;
                case SyntaxKind.OpenBracketToken:
                    bracketDepth++;
                    break;
                case SyntaxKind.CloseBracketToken:
                    if (bracketDepth > 0)
                        bracketDepth--;
                    break;
                case SyntaxKind.OpenBraceToken:
                    braceDepth++;
                    break;
                case SyntaxKind.CloseBraceToken:
                    if (braceDepth > 0)
                        braceDepth--;
                    break;
            }
        }

        return ToImmutableAndFree(tokens);
    }

    // Recovery and balanced token capture

    private SkippedExternalDeclarationSyntax ParseSkippedExternalDeclaration()
    {
        var tokens = ImmutableArray.CreateBuilder<SyntaxToken>();

        while (Current.Kind != SyntaxKind.EndOfFileToken)
        {
            var token = NextToken();
            tokens.Add(token);

            if (token.Kind == SyntaxKind.SemicolonToken)
                break;

            if (token.Kind == SyntaxKind.CloseBraceToken)
                break;
        }

        return new SkippedExternalDeclarationSyntax(tokens.ToImmutable());
    }

    private SkippedStatementSyntax ParseSkippedStatement()
    {
        var tokens = ImmutableArray.CreateBuilder<SyntaxToken>();

        while (Current.Kind != SyntaxKind.EndOfFileToken &&
               Current.Kind != SyntaxKind.CloseBraceToken)
        {
            var token = NextToken();
            tokens.Add(token);

            if (token.Kind == SyntaxKind.SemicolonToken)
                break;
        }

        return new SkippedStatementSyntax(tokens.ToImmutable());
    }

    private void ReadInitializerListTokens(ImmutableArray<SyntaxToken>.Builder tokens)
    {
        var parenDepth = 0;
        var braceDepth = 0;
        var bracketDepth = 0;

        while (Current.Kind != SyntaxKind.EndOfFileToken)
        {
            if (parenDepth == 0 &&
                braceDepth == 0 &&
                bracketDepth == 0 &&
                Current.Kind == SyntaxKind.CloseBraceToken)
                break;

            var token = NextToken();
            tokens.Add(token);

            switch (token.Kind)
            {
                case SyntaxKind.OpenParenToken:
                    parenDepth++;
                    break;

                case SyntaxKind.CloseParenToken:
                    if (parenDepth > 0)
                        parenDepth--;
                    break;

                case SyntaxKind.OpenBraceToken:
                    braceDepth++;
                    break;

                case SyntaxKind.CloseBraceToken:
                    if (braceDepth > 0)
                        braceDepth--;
                    break;

                case SyntaxKind.OpenBracketToken:
                    bracketDepth++;
                    break;

                case SyntaxKind.CloseBracketToken:
                    if (bracketDepth > 0)
                        bracketDepth--;
                    break;
            }
        }
    }

    private void ReadTokensUntilTopLevel(
        ImmutableArray<SyntaxToken>.Builder tokens,
        SyntaxKind terminator)
    {
        var parenDepth = 0;
        var braceDepth = 0;
        var bracketDepth = 0;

        while (Current.Kind != SyntaxKind.EndOfFileToken)
        {
            if (parenDepth == 0 &&
                braceDepth == 0 &&
                bracketDepth == 0 &&
                Current.Kind == terminator)
                break;

            var token = NextToken();
            tokens.Add(token);

            switch (token.Kind)
            {
                case SyntaxKind.OpenParenToken:
                    parenDepth++;
                    break;

                case SyntaxKind.CloseParenToken:
                    if (parenDepth > 0)
                        parenDepth--;
                    break;

                case SyntaxKind.OpenBraceToken:
                    braceDepth++;
                    break;

                case SyntaxKind.CloseBraceToken:
                    if (braceDepth > 0)
                        braceDepth--;
                    break;

                case SyntaxKind.OpenBracketToken:
                    bracketDepth++;
                    break;

                case SyntaxKind.CloseBracketToken:
                    if (bracketDepth > 0)
                        bracketDepth--;
                    break;
            }
        }
    }

    private void ReadBalancedTokenSequence(ImmutableArray<SyntaxToken>.Builder tokens)
    {
        if (!IsOpenDelimiter(Current.Kind))
            return;

        var depth = 0;

        do
        {
            var token = NextToken();
            tokens.Add(token);

            if (IsOpenDelimiter(token.Kind))
                depth++;
            else if (IsCloseDelimiter(token.Kind))
                depth--;

        } while (depth > 0 && Current.Kind != SyntaxKind.EndOfFileToken);
    }

    // Typedef classification is updated as soon as each declarator is complete
    // A parameter named like a typedef hides it in the function body
    private void DeclareParameterNames(DeclaratorSyntax function)
    {
        ImmutableArray<SyntaxToken> tokens = function.Tokens;
        int open = 0;
        if (function.Identifier is SyntaxToken name)
        {
            while (open < tokens.Length && tokens[open].Position != name.Position)
                open++;
        }
        while (open < tokens.Length && tokens[open].Kind != SyntaxKind.OpenParenToken)
            open++;

        var depth = 0;
        var start = open + 1;
        for (var i = open; i < tokens.Length; i++)
        {
            SyntaxKind kind = tokens[i].Kind;
            if (kind is SyntaxKind.OpenParenToken or SyntaxKind.OpenBracketToken or SyntaxKind.OpenBraceToken)
            {
                depth++;
                continue;
            }
            if (depth == 1 && kind == SyntaxKind.CommaToken || depth == 1 && kind == SyntaxKind.CloseParenToken)
            {
                DeclareParameterName(tokens[start..i]);
                start = i + 1;
            }
            if (kind is SyntaxKind.CloseParenToken or SyntaxKind.CloseBracketToken or SyntaxKind.CloseBraceToken && --depth == 0)
                return;
        }
    }

    private void DeclareParameterName(ImmutableArray<SyntaxToken> parameter)
    {
        StructUnionFieldParser.ReadSpecifierTokens(parameter, out int declaratorStart);
        for (var i = declaratorStart; i < parameter.Length; i++)
        {
            if (parameter[i].Kind is SyntaxKind.IdentifierToken or SyntaxKind.TypedefNameToken)
            {
                _typeNames.DeclareOrdinaryIdentifier(parameter[i].Text);
                return;
            }
        }
    }

    private void DeclareDeclaratorName(DeclaratorSyntax declarator, bool isTypedefName)
    {
        var identifier = declarator.Identifier;
        if (identifier is null)
            return;

        var text = identifier.Value.Text;
        if (string.IsNullOrEmpty(text))
            return;

        if (isTypedefName)
            _typeNames.DeclareTypedef(text);
        else
            _typeNames.DeclareOrdinaryIdentifier(text);
    }

    // Token stream and missing token recovery

    // A token list is gathered in a builder that keeps its capacity, so the list costs only its exact-size array
    private ImmutableArray<SyntaxToken>.Builder RentTokenList()
        => _tokenLists.Count != 0 ? _tokenLists.Pop() : ImmutableArray.CreateBuilder<SyntaxToken>();

    private ImmutableArray<SyntaxToken> ToImmutableAndFree(ImmutableArray<SyntaxToken>.Builder tokens)
    {
        var list = tokens.ToImmutable();
        tokens.Clear();
        _tokenLists.Push(tokens);
        return list;
    }

    private SyntaxToken Peek(int offset)
    {
        var index = _position - _bufferStart + offset;
        if (index >= _buffer.Count)
        {
            // The parser never goes back, so once every buffered token is consumed the buffer starts over
            if (_position - _bufferStart == _buffer.Count)
            {
                _buffer.Clear();
                _bufferStart = _position;
                index = offset;
            }

            while (index >= _buffer.Count)
                _buffer.Add(_lexer is not null ? _lexer.NextToken() : NextFixedToken());
        }

        return _buffer[index];
    }

    private SyntaxToken NextFixedToken()
    {
        if (_fixedPosition < _fixedTokens.Length)
            return _fixedTokens[_fixedPosition++];

        var end = _fixedTokens.IsDefaultOrEmpty ? 0 : _fixedTokens[^1].Span.End;
        return new SyntaxToken(SyntaxKind.EndOfFileToken, end, string.Empty, null, ImmutableArray<SyntaxTrivia>.Empty, ImmutableArray<SyntaxTrivia>.Empty);
    }

    private SyntaxToken NextToken()
    {
        var current = Current;
        _position++;
        return current;
    }

    private SyntaxToken MatchToken(SyntaxKind kind)
    {
        if (Current.Kind == kind)
            return NextToken();

        Report(Current, $"Expected '{kind}', got '{Current.Kind}'.");
        return MissingTokenAt(Current.Position);
    }

    private SyntaxToken MissingTokenAt(int position)
    {
        return new SyntaxToken(
            SyntaxKind.MissingToken,
            position,
            string.Empty,
            null,
            ImmutableArray<SyntaxTrivia>.Empty,
            ImmutableArray<SyntaxTrivia>.Empty);
    }

    private void Report(SyntaxToken token, string message)
    {
        _diagnostics.Add(SyntaxDiagnostic.Error(message, token.Span));
    }

    // Grammar classification and precedence tables

    private static bool IsStaticAssertDeclarationStart(SyntaxKind kind)
    {
        return kind is SyntaxKind.UnderscoreStaticAssertKeyword or
            SyntaxKind.StaticAssertKeyword;
    }

    private static bool IsDeclarationSpecifierStart(SyntaxKind kind)
    {
        return kind switch
        {
            SyntaxKind.TypedefKeyword or
            SyntaxKind.ExternKeyword or
            SyntaxKind.StaticKeyword or
            SyntaxKind.AutoKeyword or
            SyntaxKind.RegisterKeyword or
            SyntaxKind.ThreadLocalKeyword or
            SyntaxKind.UnderscoreThreadLocalKeyword or

            SyntaxKind.VoidKeyword or
            SyntaxKind.CharKeyword or
            SyntaxKind.ShortKeyword or
            SyntaxKind.IntKeyword or
            SyntaxKind.Int128Keyword or
            SyntaxKind.LongKeyword or
            SyntaxKind.FloatKeyword or
            SyntaxKind.DoubleKeyword or
            SyntaxKind.SignedKeyword or
            SyntaxKind.UnsignedKeyword or
            SyntaxKind.BoolKeyword or
            SyntaxKind.UnderscoreBoolKeyword or
            SyntaxKind.UnderscoreComplexKeyword or
            SyntaxKind.UnderscoreImaginaryKeyword or
            SyntaxKind.UnderscoreBitIntKeyword or
            SyntaxKind.UnderscoreDecimal32Keyword or
            SyntaxKind.UnderscoreDecimal64Keyword or
            SyntaxKind.UnderscoreDecimal128Keyword or

            SyntaxKind.StructKeyword or
            SyntaxKind.UnionKeyword or
            SyntaxKind.EnumKeyword or
            SyntaxKind.TypeofKeyword or
            SyntaxKind.TypeofUnqualKeyword or
            SyntaxKind.TypeofExtensionKeyword or

            SyntaxKind.ConstKeyword or
            SyntaxKind.VolatileKeyword or
            SyntaxKind.RestrictKeyword or
            SyntaxKind.InlineKeyword or
            SyntaxKind.UnderscoreNoreturnKeyword or
            SyntaxKind.ConstexprKeyword or

            SyntaxKind.AlignasKeyword or
            SyntaxKind.UnderscoreAlignasKeyword or
            SyntaxKind.AtomicKeyword or
            SyntaxKind.UnderscoreAtomicKeyword or

            SyntaxKind.ConstExtensionKeyword or
            SyntaxKind.VolatileExtensionKeyword or
            SyntaxKind.RestrictExtensionKeyword or
            SyntaxKind.InlineExtensionKeyword or
            SyntaxKind.ExtensionKeyword or
            SyntaxKind.AttributeKeyword or
            SyntaxKind.DeclspecKeyword or

            SyntaxKind.TypedefNameToken => true,

            _ => false,
        };
    }

    private static bool IsParenthesizedDeclarationSpecifier(SyntaxKind kind)
    {
        return kind switch
        {
            SyntaxKind.AlignasKeyword or
            SyntaxKind.UnderscoreAlignasKeyword or
            SyntaxKind.AtomicKeyword or
            SyntaxKind.UnderscoreAtomicKeyword or
            SyntaxKind.TypeofKeyword or
            SyntaxKind.TypeofUnqualKeyword or
            SyntaxKind.TypeofExtensionKeyword or
            SyntaxKind.UnderscoreBitIntKeyword or
            SyntaxKind.AttributeKeyword or
            SyntaxKind.DeclspecKeyword => true,

            _ => false,
        };
    }
    private bool IsTypeNameStart(SyntaxToken token)
    {
        return token.Kind switch
        {
            SyntaxKind.VoidKeyword or
            SyntaxKind.CharKeyword or
            SyntaxKind.ShortKeyword or
            SyntaxKind.IntKeyword or
            SyntaxKind.Int128Keyword or
            SyntaxKind.LongKeyword or
            SyntaxKind.FloatKeyword or
            SyntaxKind.DoubleKeyword or
            SyntaxKind.SignedKeyword or
            SyntaxKind.UnsignedKeyword or
            SyntaxKind.BoolKeyword or
            SyntaxKind.UnderscoreBoolKeyword or
            SyntaxKind.UnderscoreComplexKeyword or
            SyntaxKind.UnderscoreImaginaryKeyword or
            SyntaxKind.UnderscoreBitIntKeyword or
            SyntaxKind.UnderscoreDecimal32Keyword or
            SyntaxKind.UnderscoreDecimal64Keyword or
            SyntaxKind.UnderscoreDecimal128Keyword or

            SyntaxKind.StructKeyword or
            SyntaxKind.UnionKeyword or
            SyntaxKind.EnumKeyword or
            SyntaxKind.TypeofKeyword or
            SyntaxKind.TypeofUnqualKeyword or
            SyntaxKind.TypeofExtensionKeyword or

            SyntaxKind.ConstKeyword or
            SyntaxKind.VolatileKeyword or
            SyntaxKind.RestrictKeyword or
            SyntaxKind.AtomicKeyword or
            SyntaxKind.UnderscoreAtomicKeyword or

            SyntaxKind.ConstExtensionKeyword or
            SyntaxKind.VolatileExtensionKeyword or
            SyntaxKind.RestrictExtensionKeyword or

            SyntaxKind.TypedefNameToken => true,

            _ => false,
        };
    }

    private static bool IsDesignatorStart(SyntaxKind kind)
    {
        return kind is SyntaxKind.DotToken or SyntaxKind.OpenBracketToken;
    }

    private bool IsCastExpressionStart()
    {
        return Current.Kind == SyntaxKind.OpenParenToken &&
               IsTypeNameStart(Peek(1)) &&
               !IsCompoundLiteralExpressionStart();
    }

    // The closing type parenthesis must be followed by an initializer brace
    private bool IsCompoundLiteralExpressionStart()
    {
        if (Current.Kind != SyntaxKind.OpenParenToken ||
            !IsTypeNameStart(Peek(1)))
            return false;

        var depth = 0;
        var offset = 0;

        while (true)
        {
            var kind = Peek(offset).Kind;

            if (kind == SyntaxKind.EndOfFileToken)
                return false;

            if (kind == SyntaxKind.OpenParenToken)
                depth++;
            else if (kind == SyntaxKind.CloseParenToken)
            {
                depth--;

                if (depth == 0)
                    return Peek(offset + 1).Kind == SyntaxKind.OpenBraceToken;
            }

            offset++;
        }
    }

    private static bool IsSizeofLikeOperator(SyntaxKind kind)
    {
        return kind is SyntaxKind.SizeofKeyword or
            SyntaxKind.AlignofKeyword or
            SyntaxKind.UnderscoreAlignofKeyword;
    }

    private static bool IsAsmKeyword(SyntaxKind kind)
        => kind is SyntaxKind.AsmKeyword or SyntaxKind.AsmExtensionKeyword;

    private static bool IsAsmQualifierKeyword(SyntaxToken token)
    {
        return (token.Kind is SyntaxKind.VolatileKeyword or
            SyntaxKind.VolatileExtensionKeyword or
            SyntaxKind.InlineKeyword or
            SyntaxKind.InlineExtensionKeyword or
            SyntaxKind.GotoKeyword) ||
            token.Text == "__goto__";
    }

    private static bool IsStringLiteral(SyntaxKind kind)
    {
        return kind is SyntaxKind.StringLiteralToken or
            SyntaxKind.WideStringLiteralToken or
            SyntaxKind.Utf8StringLiteralToken or
            SyntaxKind.Utf16StringLiteralToken or
            SyntaxKind.Utf32StringLiteralToken;
    }

    private static bool IsTypeQualifier(SyntaxKind kind)
    {
        return kind switch
        {
            SyntaxKind.ConstKeyword or
            SyntaxKind.VolatileKeyword or
            SyntaxKind.RestrictKeyword or
            SyntaxKind.AtomicKeyword or
            SyntaxKind.UnderscoreAtomicKeyword or
            SyntaxKind.ConstExtensionKeyword or
            SyntaxKind.VolatileExtensionKeyword or
            SyntaxKind.RestrictExtensionKeyword => true,

            _ => false,
        };
    }

    private static bool IsDeclaratorRecoveryPoint(SyntaxKind kind)
    {
        return kind switch
        {
            SyntaxKind.CommaToken or
            SyntaxKind.SemicolonToken or
            SyntaxKind.EqualsToken or
            SyntaxKind.OpenBraceToken or
            SyntaxKind.CloseParenToken or
            SyntaxKind.CloseBracketToken or
            SyntaxKind.EndOfFileToken => true,

            _ => false,
        };
    }

    private static bool IsStatementExpressionTerminator(SyntaxKind kind)
    {
        return kind switch
        {
            SyntaxKind.SemicolonToken or
            SyntaxKind.CloseParenToken or
            SyntaxKind.CloseBracketToken or
            SyntaxKind.CloseBraceToken or
            SyntaxKind.EndOfFileToken => true,

            _ => false,
        };
    }

    private static bool IsExpressionRecoveryPoint(SyntaxKind kind)
    {
        return kind switch
        {
            SyntaxKind.SemicolonToken or
            SyntaxKind.CommaToken or
            SyntaxKind.ColonToken or
            SyntaxKind.CloseParenToken or
            SyntaxKind.CloseBracketToken or
            SyntaxKind.CloseBraceToken or
            SyntaxKind.EndOfFileToken => true,

            _ => false,
        };
    }

    private static bool IsOpenDelimiter(SyntaxKind kind)
    {
        return kind switch
        {
            SyntaxKind.OpenParenToken or
            SyntaxKind.OpenBracketToken or
            SyntaxKind.OpenBraceToken => true,

            _ => false,
        };
    }

    private static bool IsCloseDelimiter(SyntaxKind kind)
    {
        return kind switch
        {
            SyntaxKind.CloseParenToken or
            SyntaxKind.CloseBracketToken or
            SyntaxKind.CloseBraceToken => true,

            _ => false,
        };
    }

    private static int GetUnaryOperatorPrecedence(SyntaxKind kind)
    {
        return kind switch
        {
            SyntaxKind.PlusToken or
            SyntaxKind.MinusToken or
            SyntaxKind.BangToken or
            SyntaxKind.TildeToken or
            SyntaxKind.StarToken or
            SyntaxKind.AmpersandToken or
            SyntaxKind.PlusPlusToken or
            SyntaxKind.MinusMinusToken => 12,

            _ => 0,
        };
    }

    private static int GetBinaryOperatorPrecedence(SyntaxKind kind)
    {
        return kind switch
        {
            SyntaxKind.PipePipeToken => 2,
            SyntaxKind.AmpersandAmpersandToken => 3,
            SyntaxKind.PipeToken => 4,
            SyntaxKind.HatToken => 5,
            SyntaxKind.AmpersandToken => 6,

            SyntaxKind.EqualsEqualsToken or
            SyntaxKind.BangEqualsToken => 7,

            SyntaxKind.LessThanToken or
            SyntaxKind.LessThanEqualsToken or
            SyntaxKind.GreaterThanToken or
            SyntaxKind.GreaterThanEqualsToken => 8,

            SyntaxKind.LessThanLessThanToken or
            SyntaxKind.GreaterThanGreaterThanToken => 9,

            SyntaxKind.PlusToken or
            SyntaxKind.MinusToken => 10,

            SyntaxKind.StarToken or
            SyntaxKind.SlashToken or
            SyntaxKind.PercentToken => 11,

            _ => 0,
        };
    }

    private static bool IsAssignmentOperator(SyntaxKind kind)
    {
        return kind switch
        {
            SyntaxKind.EqualsToken or
            SyntaxKind.PlusEqualsToken or
            SyntaxKind.MinusEqualsToken or
            SyntaxKind.StarEqualsToken or
            SyntaxKind.SlashEqualsToken or
            SyntaxKind.PercentEqualsToken or
            SyntaxKind.AmpersandEqualsToken or
            SyntaxKind.PipeEqualsToken or
            SyntaxKind.HatEqualsToken or
            SyntaxKind.LessThanLessThanEqualsToken or
            SyntaxKind.GreaterThanGreaterThanEqualsToken => true,

            _ => false,
        };
    }
}
