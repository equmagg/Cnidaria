using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Cnidaria.C;

namespace Cnidaria.Cpp;

///<summary>Builds a C++23 syntax tree from preprocessed tokens</summary>
///<remarks>
///Where the grammar depends on what a name is, the declarations parsed so far decide it.
///A name they do not cover is judged by the tokens around it, and the binder has the last word
///</remarks>
public sealed class Parser
{
    private const int RetainedTokenCount = 1024;

    private enum DeclarationContext : byte
    {
        Namespace,
        Class,
        Block,
    }

    private enum SpecifierContext : byte
    {
        Declaration,
        Parameter,
        Type,
    }

    private enum DeclaratorForm : byte
    {
        Named,
        Parameter,
        Abstract,
        New,
        Conversion,
    }

    private enum NameContext : byte
    {
        Expression,
        Member,
        Type,
        Declarator,
    }

    private struct SpecifierInfo
    {
        public bool HasType;
        public bool IsTypedef;
        public bool IsFriend;
        public bool IsBareName;
        public NameMeaning Meaning;
        public NameScope? TypeScope;
        public NameScope? UnnamedScope;
    }

    private struct DeclaratorState
    {
        public string? Name;
        public bool HasSpecialName;
        public bool HasType;
        public bool CanBeInitialized;
        public bool IsInBlock;
        public NameScope? ParameterScope;
    }

    private readonly record struct ParsedName(
        NameSyntax Syntax,
        NameEntry? Entry,
        NameScope? QualifierScope = null,
        string? Identifier = null,
        bool IsDependent = false)
    {
        public NameMeaning Meaning => IsDependent ? NameMeaning.Dependent : Entry?.Meaning ?? NameMeaning.Unknown;
        public bool IsConcept => Entry is not null && Entry.Has(NameKinds.Concept);
    }

    private readonly record struct TypeIdScan(
        bool IsTypeId,
        bool IsBareName,
        bool IsFunction,
        bool IsArray,
        NameMeaning Meaning,
        SyntaxKind Next,
        SyntaxKind AfterNext)
    {
        public bool IsType => IsTypeId && (Meaning == NameMeaning.Type || !(IsBareName || IsFunction || IsArray));
    }

    private readonly record struct Mark(int Position, bool IsSplit, int DiagnosticCount, int ScopeDepth, bool IsScan);

    private readonly Lexer _lexer;
    private readonly NameTable _names = new();
    private readonly List<SyntaxToken> _buffer = [];
    private readonly List<SyntaxDiagnostic> _diagnostics = [];
    private readonly Dictionary<int, NameScope> _tagScopes = [];

    // Answers keyed by the token they are about, without which nested constructs would be tried again at every level
    private readonly Dictionary<int, TypeIdScan> _typeIdScans = [];

    // The questions asked about one token never overlap, so their answers share a table
    private readonly Dictionary<int, bool> _decisions = [];

    private int _bufferStart;
    private int _position;
    private int _markCount;
    private int _scanCount;
    private bool _isSplit;
    private SyntaxToken _secondHalf;
    private int _missingSemicolonPosition = -1;
    private bool _isTooDeep;
    private SyntaxToken _endOfFile;

    private bool _stopAtGreaterThan;
    private NameMeaning _parameterMeaning;
    private DeclaratorState _declarator;
    private NameScope? _currentClass;

    // Collects the identifiers in the body of a lambda expression
    private HashSet<string>? _lambdaNames;

    // Bodies in a class see all of its members, so its declarations are read ahead once with the bodies skipped
    private int _readUntil;

    private Parser(Lexer lexer)
    {
        _lexer = lexer;
    }

    ///<summary>Parses a translation unit</summary>
    ///<remarks>Combines lexer and parser diagnostics</remarks>
    public static ParseResult Parse(string text, PreprocessorOptions? options = null)
    {
        var lexer = new Lexer(text, options);
        var parser = new Parser(lexer);
        TranslationUnitSyntax root = parser.ParseTranslationUnit();
        return new ParseResult(root, [.. lexer.Diagnostics, .. parser._diagnostics], lexer.DeclaresRiscVVectorIntrinsics);
    }

    private TranslationUnitSyntax ParseTranslationUnit()
    {
        ImmutableArray<DeclarationSyntax> members = ParseMembers(DeclarationContext.Namespace, SyntaxKind.EndOfFileToken);
        SyntaxToken endOfFile = NextToken();
        if (_isTooDeep)
            Report(endOfFile, "The program is nested too deeply to be parsed.");
        return new TranslationUnitSyntax(members, endOfFile);
    }

    // Declarations

    private ImmutableArray<DeclarationSyntax> ParseMembers(DeclarationContext context, SyntaxKind terminator)
    {
        ImmutableArray<DeclarationSyntax>.Builder members = ImmutableArray.CreateBuilder<DeclarationSyntax>();
        while (Kind != SyntaxKind.EndOfFileToken && Kind != terminator)
        {
            int start = _position;
            members.Add(ParseDeclaration(context));

            if (_position == start || IsStrayAfterMissingSemicolon())
                members.Add(ParseSkippedDeclaration());
        }

        return members.ToImmutable();
    }

    private DeclarationSyntax ParseDeclaration(DeclarationContext context, bool isTemplated = false)
    {
        _lexer.Options.CancellationToken.ThrowIfCancellationRequested();
        if (!HasStackLeft())
            return ParseSkippedDeclaration();

        if (!IsAttributeStart())
        {
            return IsUnspecifiedDeclarationStart(context)
                ? ParseUnspecifiedDeclaration(context, isTemplated)
                : ParseSimpleDeclaration(context, [], isTemplated);
        }

        ImmutableArray<AttributeSpecifierSyntax> attributes = ParseAttributeSpecifiers();
        return IsUnspecifiedDeclarationStart(context)
            ? new AttributedDeclarationSyntax(attributes, ParseUnspecifiedDeclaration(context, isTemplated))
            : ParseSimpleDeclaration(context, attributes, isTemplated);
    }

    private bool IsUnspecifiedDeclarationStart(DeclarationContext context)
    {
        int offset = Kind == SyntaxKind.ExtensionKeyword ? 1 : 0;
        SyntaxKind next = PeekKind(offset + 1);
        return PeekKind(offset) switch
        {
            SyntaxKind.SemicolonToken or
            SyntaxKind.StaticAssertKeyword or
            SyntaxKind.UsingKeyword or
            SyntaxKind.NamespaceKeyword or
            SyntaxKind.TemplateKeyword or
            SyntaxKind.AsmKeyword or
            SyntaxKind.ConceptKeyword => true,

            SyntaxKind.InlineKeyword => next == SyntaxKind.NamespaceKeyword,
            SyntaxKind.ExternKeyword => next is SyntaxKind.TemplateKeyword or SyntaxKind.StringLiteralToken,

            SyntaxKind.PublicKeyword or
            SyntaxKind.ProtectedKeyword or
            SyntaxKind.PrivateKeyword => context == DeclarationContext.Class,

            SyntaxKind.ExportKeyword or
            SyntaxKind.ImportKeyword or
            SyntaxKind.ModuleKeyword => true,

            _ => false,
        };
    }

    private DeclarationSyntax ParseUnspecifiedDeclaration(DeclarationContext context, bool isTemplated)
    {
        switch (Kind)
        {
            case SyntaxKind.ExtensionKeyword:
                return new ExtensionDeclarationSyntax(NextToken(), ParseUnspecifiedDeclaration(context, isTemplated));

            case SyntaxKind.SemicolonToken:
                return new EmptyDeclarationSyntax(NextToken());

            case SyntaxKind.StaticAssertKeyword:
                return ParseStaticAssertDeclaration();

            case SyntaxKind.UsingKeyword:
                return ParseUsing(isTemplated);

            case SyntaxKind.NamespaceKeyword when PeekKind(1) == SyntaxKind.IdentifierToken && PeekKind(2) == SyntaxKind.EqualsToken:
                return ParseNamespaceAlias();

            case SyntaxKind.NamespaceKeyword:
            case SyntaxKind.InlineKeyword:
                return ParseNamespaceDefinition();

            case SyntaxKind.TemplateKeyword:
                return PeekKind(1) == SyntaxKind.LessThanToken
                    ? ParseTemplateDeclaration(context)
                    : new ExplicitInstantiationSyntax(null, NextToken(), ParseDeclaration(context));

            case SyntaxKind.ExternKeyword when PeekKind(1) == SyntaxKind.TemplateKeyword:
                return new ExplicitInstantiationSyntax(NextToken(), NextToken(), ParseDeclaration(context));

            case SyntaxKind.ExternKeyword:
                return ParseLinkageDeclaration(context);

            case SyntaxKind.AsmKeyword:
                return ParseAsmDeclaration();

            case SyntaxKind.ConceptKeyword:
                return ParseConceptDefinition();

            case SyntaxKind.ExportKeyword:
            case SyntaxKind.ImportKeyword:
            case SyntaxKind.ModuleKeyword:
                return ParseModuleDeclaration(context);

            default:
                return new AccessDeclarationSyntax(NextToken(), MatchToken(SyntaxKind.ColonToken));
        }
    }

    private DeclarationSyntax ParseSimpleDeclaration(
        DeclarationContext context,
        ImmutableArray<AttributeSpecifierSyntax> attributes,
        bool isTemplated)
    {
        int depth = _names.Depth;
        ImmutableArray<SpecifierSyntax> specifiers = ParseSpecifiers(SpecifierContext.Declaration, attributes, isTemplated, out SpecifierInfo info, context);
        if (Kind == SyntaxKind.SemicolonToken && !specifiers.IsEmpty)
        {
            // The members of an unnamed union belong to the scope around it
            _names.Current.Import(info.UnnamedScope);
            return new SimpleDeclarationSyntax(specifiers, [], NextToken());
        }

        if (specifiers.IsEmpty && !IsDeclaratorStart(Kind))
        {
            Report(Current, $"Expected a declaration, got '{Kind}'.");
            return ParseSkippedDeclaration();
        }

        ImmutableArray<InitDeclaratorSyntax>.Builder declarators = ImmutableArray.CreateBuilder<InitDeclaratorSyntax>();
        while (true)
        {
            DeclaratorState saved = _declarator;
            InitDeclaratorSyntax declarator = ParseInitDeclarator(context, info, isTemplated, out bool isFunction);
            if (isFunction && declarators.Count == 0 && context != DeclarationContext.Block && IsFunctionBodyStart())
            {
                FunctionBodySyntax body = ParseFunctionBody(_declarator.ParameterScope);
                _names.PopTo(depth);
                _declarator = saved;
                return new FunctionDefinitionSyntax(specifiers, declarator, body);
            }

            _names.PopTo(depth);
            _declarator = saved;
            declarators.Add(declarator);
            if (Kind != SyntaxKind.CommaToken)
                break;
            NextToken();
        }

        return new SimpleDeclarationSyntax(specifiers, declarators.ToImmutable(), MatchToken(SyntaxKind.SemicolonToken));
    }

    // Leaves the scope of a qualified name open, which the function body is still parsed in
    private InitDeclaratorSyntax ParseInitDeclarator(DeclarationContext context, in SpecifierInfo info, bool isTemplated, out bool isFunction)
    {
        _declarator = new DeclaratorState
        {
            HasType = info.HasType,
            CanBeInitialized = context != DeclarationContext.Class && !info.IsTypedef,
            IsInBlock = context == DeclarationContext.Block,
        };

        DeclaratorSyntax? declarator = context == DeclarationContext.Class && Kind == SyntaxKind.ColonToken
            ? null
            : ParseDeclarator(DeclaratorForm.Named);
        isFunction = IsFunctionDeclarator(declarator);

        RequiresClauseSyntax? requiresClause = null;
        if (Kind == SyntaxKind.RequiresKeyword)
        {
            int depth = _names.Depth;
            if (_declarator.ParameterScope is NameScope parameters)
                _names.Push(parameters);
            requiresClause = ParseRequiresClause();
            _names.PopTo(depth);
        }

        ImmutableArray<SyntaxToken> virtualSpecifiers = [];
        while (Current.ContextualKind is SyntaxKind.OverrideKeyword or SyntaxKind.FinalKeyword)
            virtualSpecifiers = virtualSpecifiers.Add(NextToken());

        AsmLabelSyntax? asmLabel = Kind == SyntaxKind.AsmKeyword
            ? new AsmLabelSyntax(NextToken(), MatchToken(SyntaxKind.OpenParenToken), ParseStringLiterals(), MatchToken(SyntaxKind.CloseParenToken))
            : null;
        ImmutableArray<AttributeSpecifierSyntax> attributes = ParseAttributeSpecifiers();

        // Constructors and deduction guides share the name of their class
        if (_declarator.Name is string name && info.HasType && !info.IsFriend)
        {
            NameKinds kinds = info.IsTypedef ? NameKinds.Type : isFunction ? NameKinds.Function : NameKinds.Value;
            _names.Current.Declare(
                name,
                isTemplated ? kinds | NameKinds.Template : kinds,
                info.IsTypedef && declarator is NameDeclaratorSyntax ? info.TypeScope : null);
        }

        SyntaxToken? colon = null;
        ExpressionSyntax? width = null;
        if (context == DeclarationContext.Class && !isFunction && Kind == SyntaxKind.ColonToken)
        {
            colon = NextToken();
            width = ParseConstantExpression();
        }

        return new InitDeclaratorSyntax(
            declarator,
            requiresClause,
            virtualSpecifiers,
            asmLabel,
            attributes,
            colon,
            width,
            isFunction && (IsFunctionBodyStart() || Kind == SyntaxKind.OpenBraceToken) ? null : ParseOptionalInitializer());
    }

    private InitializerSyntax? ParseOptionalInitializer()
        => Kind switch
        {
            SyntaxKind.EqualsToken => ParseEqualsInitializer(),
            SyntaxKind.OpenBraceToken => ParseBracedInitializer(),
            SyntaxKind.OpenParenToken => ParseParenthesizedInitializer(),
            _ => null,
        };

    // Default arguments and member initializers see the whole class, as function bodies do
    private EqualsInitializerSyntax ParseEqualsInitializer()
    {
        bool savedSeesAhead = _names.SeesAhead;
        _names.SeesAhead = true;
        var initializer = new EqualsInitializerSyntax(NextToken(), ParseInitializerClause());
        _names.SeesAhead = savedSeesAhead;
        return initializer;
    }

    private BracedInitializerSyntax ParseBracedInitializer()
    {
        bool savedSeesAhead = _names.SeesAhead;
        _names.SeesAhead = true;
        var initializer = new BracedInitializerSyntax(ParseInitializerList());
        _names.SeesAhead = savedSeesAhead;
        return initializer;
    }

    private ParenthesizedInitializerSyntax ParseParenthesizedInitializer()
        => new(NextToken(), ParseArguments(SyntaxKind.CloseParenToken), MatchToken(SyntaxKind.CloseParenToken));

    private static bool IsFunctionDeclarator(DeclaratorSyntax? declarator)
    {
        bool isFunction = false;
        while (true)
        {
            switch (declarator)
            {
                case FunctionDeclaratorSyntax function:
                    isFunction = true;
                    declarator = function.Declarator;
                    break;

                case ParenthesizedDeclaratorSyntax parenthesized:
                    declarator = parenthesized.Declarator;
                    break;

                case PointerDeclaratorSyntax pointer:
                    isFunction = false;
                    declarator = pointer.Declarator;
                    break;

                case ArrayDeclaratorSyntax array:
                    isFunction = false;
                    declarator = array.Declarator;
                    break;

                default:
                    return isFunction && declarator is NameDeclaratorSyntax;
            }
        }
    }

    private bool IsFunctionBodyStart()
        => Kind switch
        {
            SyntaxKind.OpenBraceToken or SyntaxKind.ColonToken or SyntaxKind.TryKeyword => true,
            SyntaxKind.EqualsToken => PeekKind(1) is SyntaxKind.DefaultKeyword or SyntaxKind.DeleteKeyword,
            _ => false,
        };

    private FunctionBodySyntax ParseFunctionBody(NameScope? parameters)
    {
        if (Kind == SyntaxKind.EqualsToken)
            return new SpecialFunctionBodySyntax(NextToken(), NextToken(), MatchToken(SyntaxKind.SemicolonToken));

        if (_names.IsReadingAhead)
            return SkipFunctionBody();

        NameScope? savedClass = _currentClass;
        int savedReadUntil = _readUntil;
        int depth = _names.Depth;
        bool savedSeesAhead = _names.SeesAhead;
        _names.SeesAhead = true;
        _currentClass = null;
        _readUntil = 0;
        if (parameters is not null)
            _names.Push(parameters);

        SyntaxToken? tryKeyword = Kind == SyntaxKind.TryKeyword ? NextToken() : null;
        ConstructorInitializerSyntax? initializer = Kind == SyntaxKind.ColonToken ? ParseConstructorInitializer() : null;
        CompoundStatementSyntax statement = ParseCompoundStatement();
        ImmutableArray<CatchClauseSyntax> handlers = tryKeyword is null ? [] : ParseCatchClauses();

        _names.PopTo(depth);
        _currentClass = savedClass;
        _readUntil = savedReadUntil;
        _names.SeesAhead = savedSeesAhead;
        return new BlockFunctionBodySyntax(tryKeyword, initializer, statement, handlers);
    }

    private BlockFunctionBodySyntax SkipFunctionBody()
    {
        TakeOptional(SyntaxKind.TryKeyword);
        while (Kind is SyntaxKind.ColonToken or SyntaxKind.CommaToken)
        {
            NextToken();
            ParseName(NameContext.Type);
            SkipBracketedTokens();
            TakeOptional(SyntaxKind.EllipsisToken);
        }

        SyntaxToken openBrace = Current;
        SyntaxToken closeBrace = SkipBracketedTokens();
        while (Kind == SyntaxKind.CatchKeyword)
        {
            NextToken();
            SkipBracketedTokens();
            SkipBracketedTokens();
        }

        return new BlockFunctionBodySyntax(null, null, new CompoundStatementSyntax(openBrace, [], closeBrace), []);
    }

    private ConstructorInitializerSyntax ParseConstructorInitializer()
    {
        SyntaxToken colon = NextToken();
        ImmutableArray<MemberInitializerSyntax>.Builder initializers = ImmutableArray.CreateBuilder<MemberInitializerSyntax>();
        while (true)
        {
            NameSyntax name = ParseName(NameContext.Type).Syntax;
            InitializerSyntax initializer = Kind == SyntaxKind.OpenBraceToken
                ? ParseBracedInitializer()
                : new ParenthesizedInitializerSyntax(
                    MatchToken(SyntaxKind.OpenParenToken),
                    ParseArguments(SyntaxKind.CloseParenToken),
                    MatchToken(SyntaxKind.CloseParenToken));
            initializers.Add(new MemberInitializerSyntax(name, initializer, TakeOptional(SyntaxKind.EllipsisToken)));

            if (Kind != SyntaxKind.CommaToken)
                return new ConstructorInitializerSyntax(colon, initializers.ToImmutable());
            NextToken();
        }
    }

    private StaticAssertDeclarationSyntax ParseStaticAssertDeclaration()
    {
        SyntaxToken keyword = NextToken();
        SyntaxToken openParen = MatchToken(SyntaxKind.OpenParenToken);
        ExpressionSyntax condition = ParseAssignmentExpression();
        SyntaxToken? comma = TakeOptional(SyntaxKind.CommaToken);
        ExpressionSyntax? message = comma is null ? null : ParseAssignmentExpression();
        return new StaticAssertDeclarationSyntax(
            keyword,
            openParen,
            condition,
            comma,
            message,
            MatchToken(SyntaxKind.CloseParenToken),
            MatchToken(SyntaxKind.SemicolonToken));
    }

    private DeclarationSyntax ParseUsing(bool isTemplated)
    {
        SyntaxToken keyword = NextToken();
        if (Kind == SyntaxKind.NamespaceKeyword)
        {
            SyntaxToken namespaceKeyword = NextToken();
            ParsedName name = ParseName(NameContext.Type);
            _names.Current.Import(name.Entry?.Members);
            return new UsingDirectiveSyntax(keyword, namespaceKeyword, name.Syntax, ParseAttributeSpecifiers(), MatchToken(SyntaxKind.SemicolonToken));
        }

        if (Kind == SyntaxKind.EnumKeyword)
        {
            SyntaxToken enumKeyword = NextToken();
            ParsedName name = ParseName(NameContext.Type);
            _names.Current.Import(name.Entry?.Members);
            return new UsingEnumDeclarationSyntax(keyword, enumKeyword, name.Syntax, MatchToken(SyntaxKind.SemicolonToken));
        }

        if (Kind == SyntaxKind.IdentifierToken && (PeekKind(1) == SyntaxKind.EqualsToken || IsAttributeStart(1)))
            return ParseAliasDeclaration(keyword, isTemplated);

        ImmutableArray<UsingDeclaratorSyntax>.Builder declarators = ImmutableArray.CreateBuilder<UsingDeclaratorSyntax>();
        while (true)
        {
            SyntaxToken? typename = TakeOptional(SyntaxKind.TypenameKeyword);
            ParsedName name = ParseName(NameContext.Declarator);
            declarators.Add(new UsingDeclaratorSyntax(typename, name.Syntax, TakeOptional(SyntaxKind.EllipsisToken), ParseAttributeSpecifiers()));

            // Inherited constructors do not bring in the name of the base class
            if (GetLastIdentifier(name.Syntax) is string identifier && !IsConstructorName(name.Syntax))
            {
                if (name.Entry is not null)
                    _names.Current.Declare(identifier, name.Entry.Kinds, name.Entry.Members);
                else
                    _names.Current.Declare(identifier, typename is null ? NameKinds.None : NameKinds.Type);
            }

            if (Kind != SyntaxKind.CommaToken)
                return new UsingDeclarationSyntax(keyword, declarators.ToImmutable(), MatchToken(SyntaxKind.SemicolonToken));
            NextToken();
        }
    }

    private AliasDeclarationSyntax ParseAliasDeclaration(SyntaxToken keyword, bool isTemplated)
    {
        SyntaxToken identifier = NextToken();
        ImmutableArray<AttributeSpecifierSyntax> attributes = ParseAttributeSpecifiers();
        SyntaxToken equals = MatchToken(SyntaxKind.EqualsToken);
        TypeIdSyntax type = ParseTypeId(DeclaratorForm.Abstract, out SpecifierInfo info);
        _names.Current.Declare(
            identifier.Text,
            isTemplated ? NameKinds.Type | NameKinds.Template : NameKinds.Type,
            type.Declarator is null ? info.TypeScope : null);
        return new AliasDeclarationSyntax(keyword, identifier, attributes, equals, type, MatchToken(SyntaxKind.SemicolonToken));
    }

    private NamespaceAliasSyntax ParseNamespaceAlias()
    {
        SyntaxToken keyword = NextToken();
        SyntaxToken identifier = NextToken();
        SyntaxToken equals = NextToken();
        ParsedName name = ParseName(NameContext.Type);
        _names.Current.Declare(identifier.Text, NameKinds.Namespace, name.Entry?.Members);
        return new NamespaceAliasSyntax(keyword, identifier, equals, name.Syntax, MatchToken(SyntaxKind.SemicolonToken));
    }

    private NamespaceDefinitionSyntax ParseNamespaceDefinition()
    {
        int depth = _names.Depth;
        SyntaxToken? inlineKeyword = TakeOptional(SyntaxKind.InlineKeyword);
        SyntaxToken keyword = MatchToken(SyntaxKind.NamespaceKeyword);
        ImmutableArray<AttributeSpecifierSyntax> attributes = ParseAttributeSpecifiers();

        ImmutableArray<NamespaceNamePartSyntax>.Builder parts = ImmutableArray.CreateBuilder<NamespaceNamePartSyntax>();
        while (parts.Count == 0 ? Kind == SyntaxKind.IdentifierToken : Kind == SyntaxKind.ColonColonToken)
        {
            SyntaxToken? colonColon = TakeOptional(SyntaxKind.ColonColonToken);
            SyntaxToken? partInlineKeyword = TakeOptional(SyntaxKind.InlineKeyword);
            SyntaxToken identifier = MatchToken(SyntaxKind.IdentifierToken);
            parts.Add(new NamespaceNamePartSyntax(colonColon, partInlineKeyword, identifier));

            NameScope outer = _names.Current;
            NameScope inner = outer.Declare(identifier.Text, NameKinds.Namespace).Members ??= new NameScope(_names, outer);
            if (partInlineKeyword is not null || (parts.Count == 1 && inlineKeyword is not null))
                outer.Import(inner);
            _names.Push(inner);
        }

        if (parts.Count == 0)
        {
            var unnamed = new NameScope(_names, _names.Current);
            _names.Current.Import(unnamed);
            _names.Push(unnamed);
        }

        ImmutableArray<AttributeSpecifierSyntax> trailingAttributes = ParseAttributeSpecifiers();
        SyntaxToken openBrace = MatchToken(SyntaxKind.OpenBraceToken);
        ImmutableArray<DeclarationSyntax> members = ParseMembers(DeclarationContext.Namespace, SyntaxKind.CloseBraceToken);
        _names.PopTo(depth);
        return new NamespaceDefinitionSyntax(
            inlineKeyword,
            keyword,
            attributes,
            parts.ToImmutable(),
            trailingAttributes,
            openBrace,
            members,
            MatchToken(SyntaxKind.CloseBraceToken));
    }

    private LinkageDeclarationSyntax ParseLinkageDeclaration(DeclarationContext context)
    {
        SyntaxToken keyword = NextToken();
        SyntaxToken language = NextToken();
        if (Kind != SyntaxKind.OpenBraceToken)
            return new LinkageDeclarationSyntax(keyword, language, null, [ParseDeclaration(context)], null);

        return new LinkageDeclarationSyntax(
            keyword,
            language,
            NextToken(),
            ParseMembers(context, SyntaxKind.CloseBraceToken),
            MatchToken(SyntaxKind.CloseBraceToken));
    }

    private SkippedDeclarationSyntax ParseSkippedDeclaration()
    {
        ImmutableArray<SyntaxToken>.Builder tokens = ImmutableArray.CreateBuilder<SyntaxToken>();
        while (Kind != SyntaxKind.EndOfFileToken)
        {
            if (Kind == SyntaxKind.OpenBraceToken)
            {
                ReadBalancedTokens(tokens);
                break;
            }

            tokens.Add(NextToken());
            if (tokens[^1].Kind is SyntaxKind.SemicolonToken or SyntaxKind.CloseBraceToken)
                break;
        }

        return new SkippedDeclarationSyntax(tokens.ToImmutable());
    }

    // Templates and constraints

    private TemplateDeclarationSyntax ParseTemplateDeclaration(DeclarationContext context)
    {
        int depth = _names.Depth;
        SyntaxToken keyword = NextToken();
        _names.Push(new NameScope(_names, isTemplateParameters: true));
        TemplateParameterListSyntax parameters = ParseTemplateParameterList();
        RequiresClauseSyntax? requiresClause = Kind == SyntaxKind.RequiresKeyword ? ParseRequiresClause() : null;
        DeclarationSyntax declaration = ParseDeclaration(context, isTemplated: true);
        _names.PopTo(depth);
        return new TemplateDeclarationSyntax(keyword, parameters, requiresClause, declaration);
    }

    private TemplateParameterListSyntax ParseTemplateParameterList()
    {
        bool savedStop = _stopAtGreaterThan;
        SyntaxToken lessThan = MatchToken(SyntaxKind.LessThanToken);
        ImmutableArray<SyntaxNode>.Builder parameters = ImmutableArray.CreateBuilder<SyntaxNode>();
        _stopAtGreaterThan = true;
        while (!IsGreaterThan() && Kind != SyntaxKind.EndOfFileToken)
        {
            parameters.Add(ParseTemplateParameter());
            if (Kind != SyntaxKind.CommaToken)
                break;
            NextToken();
        }

        _stopAtGreaterThan = savedStop;
        return new TemplateParameterListSyntax(lessThan, parameters.ToImmutable(), MatchGreaterThan());
    }

    private SyntaxNode ParseTemplateParameter()
    {
        if (Kind == SyntaxKind.TemplateKeyword)
            return ParseTemplateTemplateParameter();

        if (Kind == SyntaxKind.ClassKeyword || (Kind == SyntaxKind.TypenameKeyword && IsTypeParameterEnd(PeekKind(1) == SyntaxKind.IdentifierToken ? 2 : 1)))
            return ParseTypeParameter(NextToken(), null);

        if (IsConstrainedTypeParameter())
            return ParseTypeParameter(null, ParseName(NameContext.Type).Syntax);

        DeclaratorState saved = _declarator;
        ParameterSyntax parameter = ParseParameter();
        _declarator = saved;
        return parameter;

        bool IsTypeParameterEnd(int offset)
            => PeekKind(offset) is SyntaxKind.CommaToken or SyntaxKind.GreaterThanToken or SyntaxKind.GreaterThanGreaterThanToken or
                SyntaxKind.EqualsToken or SyntaxKind.EllipsisToken;
    }

    private bool IsConstrainedTypeParameter()
    {
        if (Kind is not (SyntaxKind.IdentifierToken or SyntaxKind.ColonColonToken))
            return false;

        int ordinal = Current.Ordinal;
        if (_decisions.TryGetValue(ordinal, out bool decision))
            return decision;

        Mark mark = SetMark();
        decision = ParseName(NameContext.Type).IsConcept && Kind is not (SyntaxKind.AutoKeyword or SyntaxKind.DecltypeKeyword);
        Rewind(mark);
        _decisions[ordinal] = decision;
        return decision;
    }

    private TypeParameterSyntax ParseTypeParameter(SyntaxToken? keyword, NameSyntax? constraint)
    {
        SyntaxToken? ellipsis = TakeOptional(SyntaxKind.EllipsisToken);
        SyntaxToken? identifier = TakeOptional(SyntaxKind.IdentifierToken);
        if (identifier is SyntaxToken name)
            _names.DeclareTemplateParameter(name.Text, NameKinds.Type);
        SyntaxToken? equals = TakeOptional(SyntaxKind.EqualsToken);
        return new TypeParameterSyntax(keyword, constraint, ellipsis, identifier, equals, equals is null ? null : ParseTypeId());
    }

    private TemplateTemplateParameterSyntax ParseTemplateTemplateParameter()
    {
        int depth = _names.Depth;
        SyntaxToken templateKeyword = NextToken();
        _names.Push(new NameScope(_names, isTemplateParameters: true));
        TemplateParameterListSyntax parameters = ParseTemplateParameterList();
        RequiresClauseSyntax? requiresClause = Kind == SyntaxKind.RequiresKeyword ? ParseRequiresClause() : null;
        _names.PopTo(depth);

        SyntaxToken keyword = Kind is SyntaxKind.ClassKeyword or SyntaxKind.TypenameKeyword ? NextToken() : MatchToken(SyntaxKind.ClassKeyword);
        SyntaxToken? ellipsis = TakeOptional(SyntaxKind.EllipsisToken);
        SyntaxToken? identifier = TakeOptional(SyntaxKind.IdentifierToken);
        if (identifier is SyntaxToken name)
            _names.DeclareTemplateParameter(name.Text, NameKinds.Type | NameKinds.Template);
        SyntaxToken? equals = TakeOptional(SyntaxKind.EqualsToken);
        return new TemplateTemplateParameterSyntax(
            templateKeyword,
            parameters,
            requiresClause,
            keyword,
            ellipsis,
            identifier,
            equals,
            equals is null ? null : ParseName(NameContext.Type).Syntax);
    }

    private ConceptDefinitionSyntax ParseConceptDefinition()
    {
        SyntaxToken keyword = NextToken();
        SyntaxToken identifier = MatchToken(SyntaxKind.IdentifierToken);
        _names.Current.Declare(identifier.Text, NameKinds.Concept);
        return new ConceptDefinitionSyntax(
            keyword,
            identifier,
            ParseAttributeSpecifiers(),
            MatchToken(SyntaxKind.EqualsToken),
            ParseBinaryExpression(),
            MatchToken(SyntaxKind.SemicolonToken));
    }

    private RequiresClauseSyntax ParseRequiresClause()
    {
        bool savedStop = _stopAtGreaterThan;
        _stopAtGreaterThan = false;
        var clause = new RequiresClauseSyntax(NextToken(), ParseConstraint(isDisjunction: true));
        _stopAtGreaterThan = savedStop;
        return clause;
    }

    // What follows a requires clause can look like more of an expression, so only primary expressions are taken
    private ExpressionSyntax ParseConstraint(bool isDisjunction)
    {
        ExpressionSyntax left = ParseOperand();
        while (Kind == (isDisjunction ? SyntaxKind.PipePipeToken : SyntaxKind.AmpersandAmpersandToken))
            left = new BinaryExpressionSyntax(left, NextToken(), ParseOperand());
        return left;

        ExpressionSyntax ParseOperand()
        {
            if (isDisjunction)
                return ParseConstraint(isDisjunction: false);

            if (Kind is not (SyntaxKind.IdentifierToken or SyntaxKind.ColonColonToken))
                return ParsePrimaryExpression();

            NameSyntax name = ParseName(NameContext.Type).Syntax;
            return Kind == SyntaxKind.OpenParenToken && IsBuiltinFunction(name) ? ParsePostfixExpression(name) : name;
        }
    }

    // Modules

    private DeclarationSyntax ParseModuleDeclaration(DeclarationContext context)
    {
        SyntaxToken? exportKeyword = TakeOptional(SyntaxKind.ExportKeyword);
        if (Kind == SyntaxKind.ImportKeyword)
            return ParseImportDeclaration(exportKeyword);

        if (Kind != SyntaxKind.ModuleKeyword)
        {
            SyntaxToken export = exportKeyword ?? NextToken();
            if (Kind != SyntaxKind.OpenBraceToken)
                return new ExportDeclarationSyntax(export, null, [ParseDeclaration(context)], null);

            return new ExportDeclarationSyntax(
                export,
                NextToken(),
                ParseMembers(context, SyntaxKind.CloseBraceToken),
                MatchToken(SyntaxKind.CloseBraceToken));
        }

        SyntaxToken keyword = NextToken();
        if (exportKeyword is null && Kind == SyntaxKind.SemicolonToken)
            return new GlobalModuleFragmentSyntax(keyword, NextToken());

        if (exportKeyword is null && Kind == SyntaxKind.ColonToken && PeekKind(1) == SyntaxKind.PrivateKeyword)
            return new PrivateModuleFragmentSyntax(keyword, NextToken(), NextToken(), MatchToken(SyntaxKind.SemicolonToken));

        return new ModuleDeclarationSyntax(
            exportKeyword,
            keyword,
            ParseModuleName(),
            ParseModulePartition(),
            ParseAttributeSpecifiers(),
            MatchToken(SyntaxKind.SemicolonToken));
    }

    private ImportDeclarationSyntax ParseImportDeclaration(SyntaxToken? exportKeyword)
    {
        SyntaxToken keyword = NextToken();
        SyntaxToken? header = TakeOptional(SyntaxKind.HeaderNameToken);
        ModulePartitionSyntax? partition = header is null ? ParseModulePartition() : null;
        ModuleNameSyntax? name = header is null && partition is null ? ParseModuleName() : null;
        return new ImportDeclarationSyntax(
            exportKeyword,
            keyword,
            name,
            partition,
            header,
            ParseAttributeSpecifiers(),
            MatchToken(SyntaxKind.SemicolonToken));
    }

    private ModulePartitionSyntax? ParseModulePartition()
        => Kind == SyntaxKind.ColonToken ? new ModulePartitionSyntax(NextToken(), ParseModuleName()) : null;

    private ModuleNameSyntax ParseModuleName()
    {
        ImmutableArray<SyntaxToken>.Builder tokens = ImmutableArray.CreateBuilder<SyntaxToken>();
        tokens.Add(MatchToken(SyntaxKind.IdentifierToken));
        while (Kind == SyntaxKind.DotToken)
        {
            tokens.Add(NextToken());
            tokens.Add(MatchToken(SyntaxKind.IdentifierToken));
        }

        return new ModuleNameSyntax(tokens.ToImmutable());
    }

    // Attributes

    private bool IsAttributeStart(int offset = 0)
        => PeekKind(offset) switch
        {
            SyntaxKind.OpenBracketToken => PeekKind(offset + 1) == SyntaxKind.OpenBracketToken,
            SyntaxKind.AlignasKeyword or SyntaxKind.AttributeKeyword or SyntaxKind.DeclspecKeyword => true,
            _ => false,
        };

    private ImmutableArray<AttributeSpecifierSyntax> ParseAttributeSpecifiers()
    {
        if (!IsAttributeStart())
            return [];

        ImmutableArray<AttributeSpecifierSyntax>.Builder attributes = ImmutableArray.CreateBuilder<AttributeSpecifierSyntax>();
        do
            attributes.Add(ParseAttributeSpecifier());
        while (IsAttributeStart());
        return attributes.ToImmutable();
    }

    private AttributeSpecifierSyntax ParseAttributeSpecifier()
    {
        if (Kind == SyntaxKind.AlignasKeyword)
        {
            SyntaxToken keyword = NextToken();
            SyntaxToken openParen = MatchToken(SyntaxKind.OpenParenToken);
            bool savedStop = _stopAtGreaterThan;
            _stopAtGreaterThan = false;
            ExpressionSyntax operand = ParseTypeIdOrExpression();
            _stopAtGreaterThan = savedStop;
            if (Kind == SyntaxKind.EllipsisToken)
                operand = new PackExpansionSyntax(operand, NextToken());
            return new AlignasSpecifierSyntax(keyword, openParen, operand, MatchToken(SyntaxKind.CloseParenToken));
        }

        if (Kind != SyntaxKind.OpenBracketToken)
        {
            SyntaxToken keyword = NextToken();
            ImmutableArray<SyntaxToken> openParens = [MatchToken(SyntaxKind.OpenParenToken)];
            bool isDoubled = keyword.Kind == SyntaxKind.AttributeKeyword;
            if (isDoubled)
                openParens = openParens.Add(MatchToken(SyntaxKind.OpenParenToken));
            ImmutableArray<AttributeSyntax> vendorAttributes = ParseAttributes(SyntaxKind.CloseParenToken);
            ImmutableArray<SyntaxToken> closeParens = [MatchToken(SyntaxKind.CloseParenToken)];
            if (isDoubled)
                closeParens = closeParens.Add(MatchToken(SyntaxKind.CloseParenToken));
            return new VendorAttributeSyntax(keyword, openParens, vendorAttributes, closeParens);
        }

        SyntaxToken firstOpen = NextToken();
        SyntaxToken secondOpen = NextToken();
        SyntaxToken? usingKeyword = TakeOptional(SyntaxKind.UsingKeyword);
        return new AttributeListSyntax(
            firstOpen,
            secondOpen,
            usingKeyword,
            usingKeyword is null ? null : MatchToken(SyntaxKind.IdentifierToken),
            usingKeyword is null ? null : MatchToken(SyntaxKind.ColonToken),
            ParseAttributes(SyntaxKind.CloseBracketToken),
            MatchToken(SyntaxKind.CloseBracketToken),
            MatchToken(SyntaxKind.CloseBracketToken));
    }

    private ImmutableArray<AttributeSyntax> ParseAttributes(SyntaxKind terminator)
    {
        ImmutableArray<AttributeSyntax>.Builder attributes = ImmutableArray.CreateBuilder<AttributeSyntax>();
        while (Kind != terminator && Kind != SyntaxKind.EndOfFileToken)
        {
            if (Kind == SyntaxKind.CommaToken)
            {
                NextToken();
                continue;
            }

            SyntaxToken? attributeNamespace = null;
            SyntaxToken? colonColon = null;
            SyntaxToken name = NextToken();
            if (!IsWord(name))
                Report(name, $"Expected an attribute name, got '{name.Kind}'.");

            if (Kind == SyntaxKind.ColonColonToken)
            {
                attributeNamespace = name;
                colonColon = NextToken();
                name = NextToken();
            }

            ImmutableArray<SyntaxToken>.Builder arguments = ImmutableArray.CreateBuilder<SyntaxToken>();
            if (Kind == SyntaxKind.OpenParenToken)
                ReadBalancedTokens(arguments);
            attributes.Add(new AttributeSyntax(attributeNamespace, colonColon, name, arguments.ToImmutable(), TakeOptional(SyntaxKind.EllipsisToken)));
        }

        return attributes.ToImmutable();
    }

    private static bool IsWord(in SyntaxToken token)
        => token.Kind == SyntaxKind.IdentifierToken || (token.Text.Length != 0 && (char.IsLetter(token.Text[0]) || token.Text[0] == '_') && token.Value is null);

    // Specifiers and types

    private ImmutableArray<SpecifierSyntax> ParseSpecifiers(
        SpecifierContext context,
        ImmutableArray<AttributeSpecifierSyntax> attributes,
        bool isTemplated,
        out SpecifierInfo info,
        DeclarationContext declarationContext = DeclarationContext.Block)
    {
        info = default;
        ImmutableArray<SpecifierSyntax>.Builder specifiers = ImmutableArray.CreateBuilder<SpecifierSyntax>();
        specifiers.AddRange(attributes);
        bool isQualified = false;

        while (true)
        {
            SyntaxKind kind = Kind;
            if (IsQualifier(kind) || kind is SyntaxKind.ExtensionKeyword or SyntaxKind.ComplexKeyword)
            {
                isQualified |= kind != SyntaxKind.ExtensionKeyword;
                specifiers.Add(new KeywordSpecifierSyntax(NextToken()));
            }
            else if (info.HasType && IsPlainRestrict(canBeName: true))
            {
                isQualified = true;
                specifiers.Add(new KeywordSpecifierSyntax(TakePlainRestrict()));
            }
            else if (IsBuiltinType(kind))
            {
                info.HasType = true;
                info.Meaning = NameMeaning.Type;
                specifiers.Add(new KeywordSpecifierSyntax(NextToken()));
            }
            else if (context != SpecifierContext.Type && IsDeclarationModifier(kind))
            {
                info.IsTypedef |= kind == SyntaxKind.TypedefKeyword;
                info.IsFriend |= kind == SyntaxKind.FriendKeyword;
                specifiers.Add(kind == SyntaxKind.ExplicitKeyword ? ParseExplicitSpecifier() : new KeywordSpecifierSyntax(NextToken()));
            }
            else if (IsAttributeStart())
                specifiers.Add(ParseAttributeSpecifier());
            else if (info.HasType || !IsTypeStart(kind))
                break;
            else if (context == SpecifierContext.Declaration && IsUntypedDeclaratorStart(declarationContext))
                break;
            else if (ParseTypeSpecifier(isTemplated, ref info) is SpecifierSyntax type)
                specifiers.Add(type);
            else
                break;
        }

        if (isQualified && info.HasType)
        {
            info.IsBareName = false;
            info.Meaning = NameMeaning.Type;
        }

        return specifiers.ToImmutable();
    }

    private ExplicitSpecifierSyntax ParseExplicitSpecifier()
    {
        SyntaxToken keyword = NextToken();
        if (Kind != SyntaxKind.OpenParenToken)
            return new ExplicitSpecifierSyntax(keyword, null, null, null);

        return new ExplicitSpecifierSyntax(keyword, NextToken(), ParseParenthesizedContent(), MatchToken(SyntaxKind.CloseParenToken));
    }

    private SpecifierSyntax? ParseTypeSpecifier(bool isTemplated, ref SpecifierInfo info)
    {
        info.Meaning = NameMeaning.Type;
        switch (Kind)
        {
            case SyntaxKind.ClassKeyword:
            case SyntaxKind.StructKeyword:
            case SyntaxKind.UnionKeyword:
                info.HasType = true;
                return ParseClassSpecifier(isTemplated, ref info);

            case SyntaxKind.EnumKeyword:
                info.HasType = true;
                return ParseEnumSpecifier(ref info);

            case SyntaxKind.TypeofKeyword:
                info.HasType = true;
                return ParseTypeOperator();

            case SyntaxKind.IdentifierToken when IsTypeTransformationStart():
                info.HasType = true;
                return ParseTypeOperator();

            case SyntaxKind.DecltypeKeyword:
                DecltypeSpecifierSyntax decltype = ParseDecltypeSpecifier();
                info.HasType = true;
                if (Kind != SyntaxKind.ColonColonToken || PeekKind(1) == SyntaxKind.StarToken)
                    return decltype;

                ParsedName member = ParseName(NameContext.Type, new DecltypeNameSyntax(decltype));
                info.Meaning = member.Meaning;
                info.IsBareName = true;
                return new NamedTypeSpecifierSyntax(null, member.Syntax);
        }

        Mark mark = SetTentativeMark();
        SyntaxToken? typename = TakeOptional(SyntaxKind.TypenameKeyword);
        ParsedName name = ParseName(NameContext.Type);
        if (Kind is SyntaxKind.AutoKeyword or SyntaxKind.DecltypeKeyword && typename is null)
        {
            Release();
            info.HasType = true;
            SpecifierSyntax placeholder = Kind == SyntaxKind.AutoKeyword ? new KeywordSpecifierSyntax(NextToken()) : ParseDecltypeSpecifier();
            return new ConstrainedAutoSpecifierSyntax(name.Syntax, placeholder);
        }

        // Two names in a row leave the first no other role
        if (typename is null && name.Meaning == NameMeaning.Value && Kind != SyntaxKind.IdentifierToken)
        {
            Rewind(mark);
            info.Meaning = NameMeaning.Value;
            return null;
        }

        Release();
        info.HasType = true;
        info.TypeScope = name.Entry?.Members;
        if (typename is null)
        {
            info.Meaning = name.Meaning;
            info.IsBareName = true;
        }

        return new NamedTypeSpecifierSyntax(typename, name.Syntax);
    }

    private bool IsTypeTransformationStart()
        => PeekKind(1) == SyntaxKind.OpenParenToken && SyntaxFacts.IsTypeTransformation(Current.Text);

    private TypeOperatorSpecifierSyntax ParseTypeOperator()
    {
        SyntaxToken keyword = NextToken();
        SyntaxToken openParen = MatchToken(SyntaxKind.OpenParenToken);
        bool savedStop = _stopAtGreaterThan;
        _stopAtGreaterThan = false;
        ExpressionSyntax operand = ParseTypeIdOrExpression(allowComma: true);
        _stopAtGreaterThan = savedStop;
        return new TypeOperatorSpecifierSyntax(keyword, openParen, operand, MatchToken(SyntaxKind.CloseParenToken));
    }

    private DecltypeSpecifierSyntax ParseDecltypeSpecifier()
    {
        SyntaxToken keyword = NextToken();
        SyntaxToken openParen = MatchToken(SyntaxKind.OpenParenToken);
        if (Kind == SyntaxKind.AutoKeyword && PeekKind(1) == SyntaxKind.CloseParenToken)
            return new DecltypeSpecifierSyntax(keyword, openParen, null, NextToken(), NextToken());

        return new DecltypeSpecifierSyntax(keyword, openParen, ParseParenthesizedContent(), null, MatchToken(SyntaxKind.CloseParenToken));
    }

    private bool IsUntypedDeclaratorStart(DeclarationContext context)
    {
        if (Kind is not (SyntaxKind.IdentifierToken or SyntaxKind.ColonColonToken))
            return false;

        SyntaxToken token = Current;
        SyntaxKind next = Kind == SyntaxKind.ColonColonToken ? SyntaxKind.ColonColonToken : PeekKind(1);
        if (next == SyntaxKind.OpenParenToken)
        {
            // Parentheses can also enclose the name that a type declares
            SyntaxKind afterParentheses = PeekKind(SkipBrackets(1));
            if (PeekKind(2) is SyntaxKind.StarToken or SyntaxKind.AmpersandToken || afterParentheses == SyntaxKind.OpenParenToken)
                return false;

            if (_currentClass is not null && token.Text == _currentClass.ClassName)
                return true;

            if (context == DeclarationContext.Block || SyntaxFacts.IsTypeTransformation(token.Text))
                return false;

            NameEntry? entry = _names.Find(token.Text);
            return entry is null || entry.Meaning != NameMeaning.Type || (entry.Has(NameKinds.Template) && afterParentheses == SyntaxKind.ArrowToken);
        }

        if (next is not (SyntaxKind.ColonColonToken or SyntaxKind.LessThanToken) || context == DeclarationContext.Block)
            return false;

        Mark mark = SetMark();
        ParsedName name = ParseName(NameContext.Declarator);
        bool isUntyped = name.Syntax switch
        {
            QualifiedNameSyntax qualified when qualified.Right is DestructorNameSyntax or ConversionFunctionNameSyntax => true,
            QualifiedNameSyntax => Kind == SyntaxKind.OpenParenToken && IsConstructorName(name.Syntax),
            TemplateNameSyntax => Kind == SyntaxKind.OpenParenToken && _currentClass is not null && token.Text == _currentClass.ClassName,
            _ => false,
        };
        Rewind(mark);
        return isUntyped;
    }

    private SpecifierSyntax ParseClassSpecifier(bool isTemplated, ref SpecifierInfo info)
    {
        int depth = _names.Depth;
        SyntaxToken keyword = NextToken();
        ImmutableArray<AttributeSpecifierSyntax> attributes = ParseAttributeSpecifiers();
        ParsedName? name = Kind is SyntaxKind.IdentifierToken or SyntaxKind.ColonColonToken ? ParseName(NameContext.Type) : null;
        SyntaxToken? finalKeyword = Current.ContextualKind == SyntaxKind.FinalKeyword && PeekKind(1) is SyntaxKind.OpenBraceToken or SyntaxKind.ColonToken
            ? NextToken()
            : null;

        if (Kind is not (SyntaxKind.OpenBraceToken or SyntaxKind.ColonToken))
            return ParseElaboratedType(keyword, attributes, name, isTemplated ? NameKinds.Type | NameKinds.Template : NameKinds.Type, ref info);

        NameScope scope = DeclareTag(keyword, name, isTemplated ? NameKinds.Type | NameKinds.Template : NameKinds.Type);
        info.TypeScope = scope;
        if (name is null)
            info.UnnamedScope = scope;
        if (name?.QualifierScope is NameScope qualifier)
            _names.Enter(qualifier);

        SyntaxToken? colon = TakeOptional(SyntaxKind.ColonToken);
        ImmutableArray<BaseSpecifierSyntax>.Builder bases = ImmutableArray.CreateBuilder<BaseSpecifierSyntax>();
        if (colon is not null)
        {
            bases.Add(ParseBaseSpecifier(scope));
            while (Kind == SyntaxKind.CommaToken)
            {
                NextToken();
                bases.Add(ParseBaseSpecifier(scope));
            }
        }

        SyntaxToken openBrace = MatchToken(SyntaxKind.OpenBraceToken);
        ImmutableArray<DeclarationSyntax> members = ParseClassMembers(scope);
        _names.PopTo(depth);
        return new ClassSpecifierSyntax(
            keyword,
            attributes,
            name?.Syntax,
            finalKeyword,
            colon,
            bases.ToImmutable(),
            openBrace,
            members,
            MatchToken(SyntaxKind.CloseBraceToken));
    }

    private ImmutableArray<DeclarationSyntax> ParseClassMembers(NameScope scope)
    {
        if (IsScanning)
        {
            while (Kind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken))
            {
                if (Kind is SyntaxKind.OpenParenToken or SyntaxKind.OpenBraceToken)
                    SkipBracketedTokens();
                else
                    NextToken();
            }

            return [];
        }

        NameScope? savedClass = _currentClass;
        bool savedStop = _stopAtGreaterThan;
        DeclaratorState savedDeclarator = _declarator;
        bool savedSeesAhead = _names.SeesAhead;
        _names.Push(scope);
        _currentClass = scope;
        _stopAtGreaterThan = false;

        if (!_names.IsReadingAhead && _position >= _readUntil)
        {
            Mark mark = SetTentativeMark();
            _names.IsReadingAhead = true;
            _names.SeesAhead = true;
            ParseMembers(DeclarationContext.Class, SyntaxKind.CloseBraceToken);
            _names.IsReadingAhead = false;
            _readUntil = _position;
            Rewind(mark);

            _typeIdScans.Clear();
            _decisions.Clear();
        }

        _names.SeesAhead = _names.IsReadingAhead;
        ImmutableArray<DeclarationSyntax> members = ParseMembers(DeclarationContext.Class, SyntaxKind.CloseBraceToken);
        _names.SeesAhead = savedSeesAhead;
        _currentClass = savedClass;
        _stopAtGreaterThan = savedStop;
        _declarator = savedDeclarator;
        return members;
    }

    private ElaboratedTypeSpecifierSyntax ParseElaboratedType(
        SyntaxToken keyword,
        ImmutableArray<AttributeSpecifierSyntax> attributes,
        ParsedName? name,
        NameKinds kinds,
        ref SpecifierInfo info)
    {
        if (name is not ParsedName known)
            return new ElaboratedTypeSpecifierSyntax(keyword, attributes, ParseName(NameContext.Type).Syntax);

        info.TypeScope = known.Entry?.Members;
        if (known.Identifier is string identifier && !info.IsFriend && (Kind == SyntaxKind.SemicolonToken || known.Entry is null))
        {
            NameEntry entry = _names.Current.Declare(identifier, kinds);
            info.TypeScope = entry.Members ??= new NameScope(_names, _names.Current, identifier);
        }

        return new ElaboratedTypeSpecifierSyntax(keyword, attributes, known.Syntax);
    }

    private NameScope DeclareTag(in SyntaxToken keyword, ParsedName? name, NameKinds kinds)
    {
        string? identifier = name is ParsedName known ? GetLastIdentifier(known.Syntax) : null;
        if (name?.Identifier is string simple)
        {
            NameEntry entry = _names.Current.Declare(simple, kinds);
            NameScope members = entry.Members ??= new NameScope(_names, _names.Current, simple);
            members.Declare(simple, kinds, members);
            return members;
        }

        NameScope? primary = name?.Entry?.Members;
        bool isSpecialization = name?.Syntax is TemplateNameSyntax || (name?.Syntax is QualifiedNameSyntax qualified && qualified.Right is TemplateNameSyntax);
        if (primary is not null && identifier is not null && !isSpecialization)
        {
            primary.Declare(identifier, name?.Entry?.Kinds ?? kinds, primary);
            return primary;
        }

        if (!_tagScopes.TryGetValue(keyword.Ordinal, out NameScope? scope))
        {
            scope = new NameScope(_names, _names.Current, identifier);
            if (identifier is not null)
                scope.Declare(identifier, kinds | NameKinds.Template, scope);
            primary?.Import(scope);
            _tagScopes.Add(keyword.Ordinal, scope);
        }

        return scope;
    }

    private BaseSpecifierSyntax ParseBaseSpecifier(NameScope scope)
    {
        ImmutableArray<AttributeSpecifierSyntax> attributes = ParseAttributeSpecifiers();
        ImmutableArray<SyntaxToken> modifiers = [];
        while (Kind is SyntaxKind.VirtualKeyword or SyntaxKind.PublicKeyword or SyntaxKind.ProtectedKeyword or SyntaxKind.PrivateKeyword)
            modifiers = modifiers.Add(NextToken());

        ParsedName name = ParseName(NameContext.Type);
        scope.Import(name.Entry?.Members);
        return new BaseSpecifierSyntax(attributes, modifiers, name.Syntax, TakeOptional(SyntaxKind.EllipsisToken));
    }

    private SpecifierSyntax ParseEnumSpecifier(ref SpecifierInfo info)
    {
        SyntaxToken keyword = NextToken();
        SyntaxToken? classKeyword = Kind is SyntaxKind.ClassKeyword or SyntaxKind.StructKeyword ? NextToken() : null;
        ImmutableArray<AttributeSpecifierSyntax> attributes = ParseAttributeSpecifiers();
        ParsedName? name = Kind is SyntaxKind.IdentifierToken or SyntaxKind.ColonColonToken ? ParseName(NameContext.Type) : null;
        return classKeyword is null && Kind is not (SyntaxKind.OpenBraceToken or SyntaxKind.ColonToken)
            ? ParseElaboratedType(keyword, attributes, name, NameKinds.Type, ref info)
            : ParseEnumBody(keyword, classKeyword, attributes, name, ref info);
    }

    private EnumSpecifierSyntax ParseEnumBody(
        SyntaxToken keyword,
        SyntaxToken? classKeyword,
        ImmutableArray<AttributeSpecifierSyntax> attributes,
        ParsedName? name,
        ref SpecifierInfo info)
    {
        NameScope outer = _names.Current;
        NameScope scope = DeclareTag(keyword, name, NameKinds.Type);
        info.TypeScope = scope;
        SyntaxToken? colon = TakeOptional(SyntaxKind.ColonToken);
        TypeIdSyntax? underlyingType = colon is null ? null : ParseTypeId();
        if (Kind != SyntaxKind.OpenBraceToken)
            return new EnumSpecifierSyntax(keyword, classKeyword, attributes, name?.Syntax, colon, underlyingType, null, [], null);

        int depth = _names.Depth;
        bool savedStop = _stopAtGreaterThan;
        _stopAtGreaterThan = false;
        _names.Push(scope);

        SyntaxToken openBrace = NextToken();
        ImmutableArray<EnumeratorSyntax>.Builder enumerators = ImmutableArray.CreateBuilder<EnumeratorSyntax>();
        while (Kind == SyntaxKind.IdentifierToken)
        {
            SyntaxToken identifier = NextToken();
            ImmutableArray<AttributeSpecifierSyntax> enumeratorAttributes = ParseAttributeSpecifiers();
            SyntaxToken? equals = TakeOptional(SyntaxKind.EqualsToken);
            enumerators.Add(new EnumeratorSyntax(identifier, enumeratorAttributes, equals, equals is null ? null : ParseConstantExpression()));

            scope.Declare(identifier.Text, NameKinds.Value);
            if (classKeyword is null)
                outer.Declare(identifier.Text, NameKinds.Value);

            if (Kind != SyntaxKind.CommaToken)
                break;
            NextToken();
        }

        _names.PopTo(depth);
        _stopAtGreaterThan = savedStop;
        return new EnumSpecifierSyntax(
            keyword,
            classKeyword,
            attributes,
            name?.Syntax,
            colon,
            underlyingType,
            openBrace,
            enumerators.ToImmutable(),
            MatchToken(SyntaxKind.CloseBraceToken));
    }

    private TypeIdSyntax ParseTypeId(DeclaratorForm form = DeclaratorForm.Abstract)
        => ParseTypeId(form, out _);

    private TypeIdSyntax ParseTypeId(DeclaratorForm form, out SpecifierInfo info)
    {
        info = default;
        if (!HasStackLeft())
            return new TypeIdSyntax([], null);

        ImmutableArray<SpecifierSyntax> specifiers = ParseSpecifiers(SpecifierContext.Type, [], isTemplated: false, out info);
        if (!info.HasType)
            Report(Current, $"Expected a type, got '{Kind}'.");

        DeclaratorState saved = _declarator;
        _declarator = default;
        DeclaratorSyntax? declarator = ParseDeclarator(form);
        _declarator = saved;
        return new TypeIdSyntax(specifiers, declarator);
    }

    private TypeIdScan ScanTypeId()
    {
        if (!IsTypeStart(Kind) && !IsQualifier(Kind) && !IsBuiltinType(Kind) && Kind != SyntaxKind.AttributeKeyword)
            return default;

        int ordinal = Current.Ordinal;
        if (_typeIdScans.TryGetValue(ordinal, out TypeIdScan scan))
            return scan;

        Mark mark = SetMark();
        TypeIdSyntax type = ParseTypeId(DeclaratorForm.Abstract, out SpecifierInfo info);
        bool isCall = type.Declarator is FunctionDeclaratorSyntax call && !call.ParameterList.Parameters.IsEmpty && _parameterMeaning == NameMeaning.Dependent;
        scan = new TypeIdScan(
            _diagnostics.Count == mark.DiagnosticCount && !isCall,
            info.IsBareName && type.Declarator is null,
            type.Declarator is FunctionDeclaratorSyntax function && function.Declarator is null,
            type.Declarator is ArrayDeclaratorSyntax,
            info.Meaning,
            Kind,
            PeekKind(1));
        Rewind(mark);
        _typeIdScans[ordinal] = scan;
        return scan;
    }

    private ExpressionSyntax ParseTypeIdOrExpression(bool allowComma = false)
    {
        TypeIdScan scan = ScanTypeId();
        bool isType = scan.IsType && scan.Next is SyntaxKind.CommaToken or SyntaxKind.CloseParenToken or SyntaxKind.EllipsisToken or
            SyntaxKind.GreaterThanToken or SyntaxKind.GreaterThanGreaterThanToken;
        return isType ? ParseTypeId() : allowComma ? ParseExpression() : ParseAssignmentExpression();
    }

    // Names

    private ParsedName ParseName(NameContext context, NameSyntax? left = null, bool isTemplate = false)
    {
        NameScope? scope = null;
        NameEntry? entry;
        SyntaxToken colonColon = default;
        bool isDependent = left is not null;
        bool isQualified = Kind == SyntaxKind.ColonColonToken;
        if (isQualified)
        {
            colonColon = NextToken();
            scope = left is null ? _names.Global : null;
        }
        else if (Kind == SyntaxKind.DecltypeKeyword)
        {
            left = new DecltypeNameSyntax(ParseDecltypeSpecifier());
            if (Kind != SyntaxKind.ColonColonToken || PeekKind(1) == SyntaxKind.StarToken)
                return new ParsedName(left, null, IsDependent: true);

            isDependent = true;
            isQualified = true;
            colonColon = NextToken();
        }

        while (true)
        {
            SyntaxToken? templateKeyword = isQualified ? TakeOptional(SyntaxKind.TemplateKeyword) : null;
            NameSyntax part = ParseNamePart(context, isQualified, isDependent, scope, templateKeyword is not null || (isTemplate && !isQualified), out entry);
            NameSyntax name = isQualified ? new QualifiedNameSyntax(left, colonColon, templateKeyword, part) : part;
            if (Kind != SyntaxKind.ColonColonToken || PeekKind(1) == SyntaxKind.StarToken || part is not (IdentifierNameSyntax or TemplateNameSyntax))
            {
                return new ParsedName(
                    name,
                    entry,
                    isQualified ? scope : null,
                    name is IdentifierNameSyntax identifier ? identifier.IdentifierToken.Text : null,
                    isDependent);
            }

            // A type can qualify a name that the object it belongs to does not declare
            if (context == NameContext.Member && !isQualified && entry is null && GetLastIdentifier(part) is string text)
                entry = _names.Find(text);

            left = name;
            isQualified = true;
            scope = entry?.Members;
            isDependent |= entry is not null && scope is null;
            colonColon = NextToken();
        }
    }

    private NameSyntax ParseNamePart(NameContext context, bool isQualified, bool isDependent, NameScope? scope, bool isTemplate, out NameEntry? entry)
    {
        entry = null;
        NameSyntax name;
        switch (Kind)
        {
            case SyntaxKind.OperatorKeyword:
                name = ParseOperatorName();
                if (name is ConversionFunctionNameSyntax)
                    return name;
                break;

            case SyntaxKind.TildeToken:
                SyntaxToken tilde = NextToken();
                return new DestructorNameSyntax(
                    tilde,
                    Kind == SyntaxKind.DecltypeKeyword
                        ? new DecltypeNameSyntax(ParseDecltypeSpecifier())
                        : ParseNamePart(NameContext.Type, isQualified: false, isDependent: false, null, isTemplate: false, out _));

            default:
                SyntaxToken identifier = MatchToken(SyntaxKind.IdentifierToken);
                name = new IdentifierNameSyntax(identifier);
                if (isQualified || context == NameContext.Member)
                    entry = scope?.Find(identifier.Text);
                else
                    entry = _names.Find(identifier.Text);
                break;
        }

        if (!IsTemplateArgumentList(context, entry, isQualified, isDependent, isTemplate))
            return name;

        SyntaxToken lessThan = NextToken();
        return new TemplateNameSyntax(name, lessThan, ParseTemplateArguments(), MatchGreaterThan());
    }

    private bool IsTemplateArgumentList(NameContext context, NameEntry? entry, bool isQualified, bool isDependent, bool isTemplate)
    {
        if (Kind != SyntaxKind.LessThanToken)
            return false;

        if (isTemplate)
            return true;

        if (entry is not null && entry.Kinds != NameKinds.None)
        {
            if (entry.Has(NameKinds.Template | NameKinds.Concept))
                return true;

            // An unqualified function can still name templates that only its arguments bring in
            if (isQualified || context == NameContext.Member || !entry.Has(NameKinds.Function))
                return false;
        }
        else if (isDependent && context is NameContext.Expression or NameContext.Member)
        {
            // Inside a type that depends on a template parameter the 'template' keyword would be required
            return false;
        }

        if (context is NameContext.Type or NameContext.Declarator)
            return true;

        int ordinal = Current.Ordinal;
        if (_decisions.TryGetValue(ordinal, out bool decision))
            return decision;

        Mark mark = SetMark();
        NextToken();
        ImmutableArray<ExpressionSyntax> arguments = ParseTemplateArguments();
        MatchGreaterThan();
        decision = _diagnostics.Count == mark.DiagnosticCount &&
            (Kind == SyntaxKind.ColonColonToken || !IsOperandOnlyStart(Kind)) &&
            !(context == NameContext.Member && arguments.Any(static argument => argument is BinaryExpressionSyntax binary &&
                binary.OperatorToken.Kind is SyntaxKind.AmpersandAmpersandToken or SyntaxKind.PipePipeToken));
        Rewind(mark);
        _decisions[ordinal] = decision;
        return decision;
    }

    private ImmutableArray<ExpressionSyntax> ParseTemplateArguments()
    {
        bool savedStop = _stopAtGreaterThan;
        _stopAtGreaterThan = true;
        ImmutableArray<ExpressionSyntax>.Builder arguments = ImmutableArray.CreateBuilder<ExpressionSyntax>();
        while (!IsGreaterThan() && Kind != SyntaxKind.EndOfFileToken)
        {
            ExpressionSyntax argument = Kind == SyntaxKind.OpenBraceToken ? ParseInitializerList() : ParseTypeIdOrExpression();
            arguments.Add(Kind == SyntaxKind.EllipsisToken ? new PackExpansionSyntax(argument, NextToken()) : argument);
            if (Kind != SyntaxKind.CommaToken)
                break;
            NextToken();
        }

        _stopAtGreaterThan = savedStop;
        return arguments.ToImmutable();
    }

    private NameSyntax ParseOperatorName()
    {
        SyntaxToken keyword = NextToken();
        switch (Kind)
        {
            case SyntaxKind.NewKeyword:
            case SyntaxKind.DeleteKeyword:
                SyntaxToken allocation = NextToken();
                return Kind == SyntaxKind.OpenBracketToken && PeekKind(1) == SyntaxKind.CloseBracketToken
                    ? new OperatorNameSyntax(keyword, [allocation, NextToken(), NextToken()])
                    : new OperatorNameSyntax(keyword, [allocation]);

            case SyntaxKind.OpenParenToken:
                return new OperatorNameSyntax(keyword, [NextToken(), MatchToken(SyntaxKind.CloseParenToken)]);

            case SyntaxKind.OpenBracketToken:
                return new OperatorNameSyntax(keyword, [NextToken(), MatchToken(SyntaxKind.CloseBracketToken)]);

            case SyntaxKind.StringLiteralToken:
                SyntaxToken literal = NextToken();
                return new LiteralOperatorNameSyntax(keyword, literal, literal.SuffixLength != 0 ? null : MatchToken(SyntaxKind.IdentifierToken));

            case var kind when IsOverloadableOperator(kind):
                return new OperatorNameSyntax(keyword, [NextToken()]);

            default:
                return new ConversionFunctionNameSyntax(keyword, ParseTypeId(DeclaratorForm.Conversion));
        }
    }

    // Tests for a name that repeats the class in front of it, as in 'A<T>::A'
    private static bool IsConstructorName(NameSyntax name)
        => name is QualifiedNameSyntax qualified && qualified.Left is NameSyntax left && qualified.Right is IdentifierNameSyntax or TemplateNameSyntax &&
            GetLastIdentifier(left) == GetLastIdentifier(qualified.Right);

    private static string? GetLastIdentifier(NameSyntax name)
        => name switch
        {
            IdentifierNameSyntax identifier => identifier.IdentifierToken.Text,
            TemplateNameSyntax template => GetLastIdentifier(template.Name),
            QualifiedNameSyntax qualified => GetLastIdentifier(qualified.Right),
            _ => null,
        };

    // Declarators

    private DeclaratorSyntax? ParseDeclarator(DeclaratorForm form)
    {
        if (!HasStackLeft())
            return null;

        switch (Kind)
        {
            case SyntaxKind.StarToken:
            case SyntaxKind.AmpersandToken:
            case SyntaxKind.AmpersandAmpersandToken:
            case SyntaxKind.IdentifierToken or SyntaxKind.ColonColonToken or SyntaxKind.DecltypeKeyword when IsMemberPointerStart():
                return ParsePointerDeclarator(form);

            case SyntaxKind.EllipsisToken when form == DeclaratorForm.Parameter:
                return new PackDeclaratorSyntax(NextToken(), ParseDeclarator(form));

            default:
                return ParseDirectDeclarator(form);
        }
    }

    private bool IsMemberPointerStart()
    {
        if (Kind == SyntaxKind.IdentifierToken && PeekKind(1) is not (SyntaxKind.ColonColonToken or SyntaxKind.LessThanToken))
            return false;

        int ordinal = Current.Ordinal;
        if (_decisions.TryGetValue(ordinal, out bool decision))
            return decision;

        Mark mark = SetMark();
        ParseName(NameContext.Type);
        decision = Kind == SyntaxKind.ColonColonToken && PeekKind(1) == SyntaxKind.StarToken;
        Rewind(mark);
        _decisions[ordinal] = decision;
        return decision;
    }

    private PointerDeclaratorSyntax ParsePointerDeclarator(DeclaratorForm form)
    {
        NameSyntax? className = null;
        SyntaxToken? colonColon = null;
        if (Kind is SyntaxKind.IdentifierToken or SyntaxKind.ColonColonToken or SyntaxKind.DecltypeKeyword)
        {
            className = ParseName(NameContext.Type).Syntax;
            colonColon = NextToken();
        }

        SyntaxToken operatorToken = NextToken();
        ImmutableArray<AttributeSpecifierSyntax> attributes = [];
        ImmutableArray<SyntaxToken> qualifiers = [];
        while (true)
        {
            if (IsQualifier(Kind))
                qualifiers = qualifiers.Add(NextToken());
            else if (operatorToken.Kind == SyntaxKind.StarToken && IsPlainRestrict(canBeName: form is DeclaratorForm.Named or DeclaratorForm.Parameter))
                qualifiers = qualifiers.Add(TakePlainRestrict());
            else if (IsAttributeStart())
                attributes = attributes.Add(ParseAttributeSpecifier());
            else
                return new PointerDeclaratorSyntax(className, colonColon, operatorToken, attributes, qualifiers, ParseDeclarator(form));
        }
    }

    private DeclaratorSyntax? ParseDirectDeclarator(DeclaratorForm form)
    {
        bool canBeNamed = form is DeclaratorForm.Named or DeclaratorForm.Parameter;
        DeclaratorSyntax? declarator = null;
        if (canBeNamed && Kind is SyntaxKind.IdentifierToken or SyntaxKind.ColonColonToken or SyntaxKind.OperatorKeyword or SyntaxKind.TildeToken or SyntaxKind.DecltypeKeyword)
            declarator = ParseNameDeclarator();
        else if (form == DeclaratorForm.Named && Kind == SyntaxKind.OpenBracketToken && _declarator.HasType)
            declarator = ParseStructuredBindingDeclarator();
        else if (Kind == SyntaxKind.OpenParenToken && IsParenthesizedDeclarator(form))
        {
            SyntaxToken openParen = NextToken();
            ImmutableArray<AttributeSpecifierSyntax> attributes = ParseAttributeSpecifiers();
            DeclaratorSyntax inner = ParseDeclarator(form) ?? CreateMissingDeclarator();
            declarator = new ParenthesizedDeclaratorSyntax(openParen, attributes, inner, MatchToken(SyntaxKind.CloseParenToken));
        }
        else if (form == DeclaratorForm.Named)
            declarator = CreateMissingDeclarator();

        while (true)
        {
            if (Kind == SyntaxKind.OpenBracketToken && form != DeclaratorForm.Conversion && !IsAttributeStart())
                declarator = ParseArrayDeclarator(declarator);
            else if (Kind == SyntaxKind.OpenParenToken && IsParameterList(form))
                declarator = ParseFunctionDeclarator(declarator);
            else
                return declarator;
        }
    }

    private NameDeclaratorSyntax CreateMissingDeclarator()
    {
        Report(Current, $"Expected a name to declare, got '{Kind}'.");
        return new NameDeclaratorSyntax(new IdentifierNameSyntax(MissingToken()), []);
    }

    private NameDeclaratorSyntax ParseNameDeclarator()
    {
        ParsedName name = ParseName(NameContext.Declarator);
        _declarator.Name = name.Identifier;
        _declarator.HasSpecialName = (name.Syntax is not (IdentifierNameSyntax or TemplateNameSyntax) && (name.Syntax is not QualifiedNameSyntax qualified || qualified.Right is not (IdentifierNameSyntax or TemplateNameSyntax)));
        if (name.QualifierScope is NameScope qualifier)
            _names.Enter(qualifier);
        return new NameDeclaratorSyntax(name.Syntax, ParseAttributeSpecifiers());
    }

    private StructuredBindingDeclaratorSyntax ParseStructuredBindingDeclarator()
    {
        SyntaxToken openBracket = NextToken();
        ImmutableArray<NameDeclaratorSyntax>.Builder names = ImmutableArray.CreateBuilder<NameDeclaratorSyntax>();
        while (true)
        {
            SyntaxToken identifier = MatchToken(SyntaxKind.IdentifierToken);
            _names.Current.Declare(identifier.Text, NameKinds.Value);
            names.Add(new NameDeclaratorSyntax(new IdentifierNameSyntax(identifier), ParseAttributeSpecifiers()));
            if (Kind != SyntaxKind.CommaToken)
                break;
            NextToken();
        }

        return new StructuredBindingDeclaratorSyntax(openBracket, names.ToImmutable(), MatchToken(SyntaxKind.CloseBracketToken), ParseAttributeSpecifiers());
    }

    private bool IsParenthesizedDeclarator(DeclaratorForm form)
    {
        if (form is DeclaratorForm.New or DeclaratorForm.Conversion)
            return false;

        if (form == DeclaratorForm.Named)
            return true;

        switch (PeekKind(1))
        {
            case SyntaxKind.StarToken:
            case SyntaxKind.AmpersandToken:
            case SyntaxKind.AmpersandAmpersandToken:
            case SyntaxKind.OpenParenToken:
            case SyntaxKind.OpenBracketToken when PeekKind(2) != SyntaxKind.OpenBracketToken:
                return true;

            case SyntaxKind.AttributeKeyword:
                return !IsParameterAfterAttributes();

            case SyntaxKind.EllipsisToken:
                return form == DeclaratorForm.Parameter && PeekKind(2) != SyntaxKind.CloseParenToken;

            case SyntaxKind.IdentifierToken:
            case SyntaxKind.ColonColonToken:
            case SyntaxKind.DecltypeKeyword:
                Mark mark = SetMark();
                NextToken();
                bool isDeclarator = IsMemberPointerStart() ||
                    (form == DeclaratorForm.Parameter && Kind == SyntaxKind.IdentifierToken &&
                        PeekKind(1) is SyntaxKind.CloseParenToken or SyntaxKind.OpenParenToken or SyntaxKind.OpenBracketToken &&
                        _names.Find(Current.Text)?.Meaning != NameMeaning.Type);
                Rewind(mark);
                return isDeclarator;

            default:
                return false;
        }
    }

    private bool IsParameterAfterAttributes()
    {
        Mark mark = SetMark();
        NextToken();
        ParseAttributeSpecifiers();
        bool isParameter = IsParameterStart() || Kind == SyntaxKind.CloseParenToken;
        Rewind(mark);
        return isParameter;
    }

    private bool IsParameterList(DeclaratorForm form)
    {
        if (form != DeclaratorForm.Named)
            return form is DeclaratorForm.Parameter or DeclaratorForm.Abstract;

        if (!_declarator.CanBeInitialized || !_declarator.HasType || _declarator.HasSpecialName || PeekKind(1) == SyntaxKind.CloseParenToken)
            return true;

        int ordinal = Current.Ordinal;
        if (_decisions.TryGetValue(ordinal, out bool decision))
            return decision;

        bool isUnresolved = false;
        Mark mark = SetMark();
        _names.Push(new NameScope(_names, _names.Current));
        do
        {
            NextToken();
            decision = Kind == SyntaxKind.EllipsisToken || IsParameterStart();
            if (!decision)
                break;
            if (Kind != SyntaxKind.EllipsisToken)
            {
                ParseParameter();
                isUnresolved |= _parameterMeaning != NameMeaning.Type;
            }

            TakeOptional(SyntaxKind.EllipsisToken);
        }
        while (Kind == SyntaxKind.CommaToken && _diagnostics.Count == mark.DiagnosticCount);

        decision = decision && Kind == SyntaxKind.CloseParenToken && _diagnostics.Count == mark.DiagnosticCount &&
            !(isUnresolved && _declarator.IsInBlock);
        Rewind(mark);
        _decisions[ordinal] = decision;
        return decision;
    }

    private bool IsParameterStart()
        => IsTypeStart(Kind) || IsQualifier(Kind) || IsBuiltinType(Kind) || IsAttributeStart() ||
            Kind is SyntaxKind.RegisterKeyword or SyntaxKind.ThisKeyword or SyntaxKind.ExtensionKeyword;

    private ArrayDeclaratorSyntax ParseArrayDeclarator(DeclaratorSyntax? declarator)
    {
        bool savedStop = _stopAtGreaterThan;
        _stopAtGreaterThan = false;
        SyntaxToken openBracket = NextToken();
        ImmutableArray<SyntaxToken> qualifiers = [];
        while (true)
        {
            if (IsQualifier(Kind) || Kind == SyntaxKind.StaticKeyword)
                qualifiers = qualifiers.Add(NextToken());
            else if (IsPlainRestrict(canBeName: false) && (IsQualifier(PeekKind(1)) || PeekKind(1) is SyntaxKind.StaticKeyword or SyntaxKind.IdentifierToken or SyntaxKind.IntegerLiteralToken))
                qualifiers = qualifiers.Add(TakePlainRestrict());
            else
                break;
        }

        ExpressionSyntax? size = Kind == SyntaxKind.CloseBracketToken ? null : ParseExpression();
        _stopAtGreaterThan = savedStop;
        return new ArrayDeclaratorSyntax(declarator, openBracket, qualifiers, size, MatchToken(SyntaxKind.CloseBracketToken), ParseAttributeSpecifiers());
    }

    private FunctionDeclaratorSyntax ParseFunctionDeclarator(DeclaratorSyntax? declarator)
    {
        int depth = _names.Depth;
        var scope = new NameScope(_names, _names.Current);
        _declarator.ParameterScope ??= scope;
        _names.Push(scope);

        ParameterListSyntax parameters = ParseParameterList();
        ImmutableArray<SyntaxToken> qualifiers = [];
        while (IsQualifier(Kind) || Kind is SyntaxKind.AmpersandToken or SyntaxKind.AmpersandAmpersandToken)
            qualifiers = qualifiers.Add(NextToken());

        ExceptionSpecifierSyntax? exceptionSpecifier = ParseOptionalExceptionSpecifier();
        ImmutableArray<AttributeSpecifierSyntax> attributes = ParseAttributeSpecifiers();
        SyntaxToken? arrow = TakeOptional(SyntaxKind.ArrowToken);
        TypeIdSyntax? returnType = arrow is null ? null : ParseTypeId();
        _names.PopTo(depth);
        return new FunctionDeclaratorSyntax(declarator, parameters, qualifiers, exceptionSpecifier, attributes, arrow, returnType);
    }

    private ParameterListSyntax ParseParameterList()
    {
        bool savedStop = _stopAtGreaterThan;
        _stopAtGreaterThan = false;
        SyntaxToken openParen = MatchToken(SyntaxKind.OpenParenToken);
        SyntaxToken? ellipsis = null;
        ImmutableArray<ParameterSyntax>.Builder parameters = ImmutableArray.CreateBuilder<ParameterSyntax>();
        while (Kind is not (SyntaxKind.CloseParenToken or SyntaxKind.EndOfFileToken))
        {
            ellipsis = TakeOptional(SyntaxKind.EllipsisToken);
            if (ellipsis is not null)
                break;

            parameters.Add(ParseParameter());
            if (Kind == SyntaxKind.CommaToken)
                NextToken();
            else if (Kind != SyntaxKind.EllipsisToken)
                break;
        }

        _stopAtGreaterThan = savedStop;
        return new ParameterListSyntax(openParen, parameters.ToImmutable(), ellipsis, MatchToken(SyntaxKind.CloseParenToken));
    }

    private ParameterSyntax ParseParameter()
    {
        SyntaxToken? thisKeyword = TakeOptional(SyntaxKind.ThisKeyword);
        ImmutableArray<SpecifierSyntax> specifiers = ParseSpecifiers(SpecifierContext.Parameter, [], isTemplated: false, out SpecifierInfo info);
        if (!info.HasType)
            Report(Current, $"Expected a parameter type, got '{Kind}'.");

        DeclaratorState saved = _declarator;
        _declarator = new DeclaratorState { HasType = true };
        DeclaratorSyntax? declarator = ParseDeclarator(DeclaratorForm.Parameter);
        if (_declarator.Name is string name)
            _names.DeclareParameter(name, info.Meaning);
        _declarator = saved;

        EqualsInitializerSyntax? defaultValue = Kind == SyntaxKind.EqualsToken ? ParseEqualsInitializer() : null;

        // Only two names in a row prove that the first is a type
        _parameterMeaning = info.IsBareName && declarator is not NameDeclaratorSyntax ? info.Meaning : NameMeaning.Type;
        return new ParameterSyntax(thisKeyword, specifiers, declarator, defaultValue);
    }

    private ExceptionSpecifierSyntax? ParseOptionalExceptionSpecifier()
    {
        if (Kind is not (SyntaxKind.NoexceptKeyword or SyntaxKind.ThrowKeyword))
            return null;

        SyntaxToken keyword = NextToken();
        if (keyword.Kind == SyntaxKind.NoexceptKeyword && Kind != SyntaxKind.OpenParenToken)
            return new ExceptionSpecifierSyntax(keyword, null, [], null);

        bool savedSeesAhead = _names.SeesAhead;
        _names.SeesAhead = true;
        var specifier = new ExceptionSpecifierSyntax(
            keyword,
            MatchToken(SyntaxKind.OpenParenToken),
            keyword.Kind == SyntaxKind.NoexceptKeyword ? [ParseParenthesizedContent()] : ParseArguments(SyntaxKind.CloseParenToken, allowTypes: true),
            MatchToken(SyntaxKind.CloseParenToken));
        _names.SeesAhead = savedSeesAhead;
        return specifier;
    }

    // Initializers

    private ExpressionSyntax ParseInitializerClause()
        => Kind == SyntaxKind.OpenBraceToken ? ParseInitializerList() : ParseAssignmentExpression();

    private InitializerListSyntax ParseInitializerList()
    {
        SyntaxToken openBrace = MatchToken(SyntaxKind.OpenBraceToken);
        bool savedStop = _stopAtGreaterThan;
        _stopAtGreaterThan = false;
        ImmutableArray<InitializerListItemSyntax>.Builder items = ImmutableArray.CreateBuilder<InitializerListItemSyntax>();
        while (Kind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken) && HasStackLeft())
        {
            ImmutableArray<DesignatorSyntax> designators = ParseDesignators();
            SyntaxToken? equals = designators.IsEmpty ? null : TakeOptional(SyntaxKind.EqualsToken);
            ExpressionSyntax value = ParseInitializerClause();
            if (Kind == SyntaxKind.EllipsisToken)
                value = new PackExpansionSyntax(value, NextToken());
            items.Add(new InitializerListItemSyntax(designators, equals, value));

            if (Kind != SyntaxKind.CommaToken)
                break;
            NextToken();
        }

        _stopAtGreaterThan = savedStop;
        return new InitializerListSyntax(openBrace, items.ToImmutable(), MatchToken(SyntaxKind.CloseBraceToken));
    }

    private ImmutableArray<DesignatorSyntax> ParseDesignators()
    {
        if (Kind != SyntaxKind.DotToken && !IsArrayDesignator())
            return [];

        ImmutableArray<DesignatorSyntax>.Builder designators = ImmutableArray.CreateBuilder<DesignatorSyntax>();
        while (Kind is SyntaxKind.DotToken or SyntaxKind.OpenBracketToken)
        {
            designators.Add(Kind == SyntaxKind.DotToken
                ? new FieldDesignatorSyntax(NextToken(), MatchToken(SyntaxKind.IdentifierToken))
                : new ArrayDesignatorSyntax(NextToken(), ParseConstantExpression(), MatchToken(SyntaxKind.CloseBracketToken)));
        }

        return designators.ToImmutable();
    }

    // A lambda starts with a bracket too, but never has '=' or another designator after it
    private bool IsArrayDesignator()
        => Kind == SyntaxKind.OpenBracketToken &&
            PeekKind(SkipBrackets(0)) is SyntaxKind.EqualsToken or SyntaxKind.DotToken or SyntaxKind.OpenBracketToken;

    // Statements

    private StatementSyntax ParseStatement()
    {
        if (!HasStackLeft())
            return ParseSkippedStatement();

        if (IsAttributeStart())
        {
            Mark mark = SetTentativeMark();
            ImmutableArray<AttributeSpecifierSyntax> attributes = ParseAttributeSpecifiers();
            if (Kind == SyntaxKind.SemicolonToken || !IsDeclarationStatement())
            {
                Release();
                return new AttributedStatementSyntax(attributes, ParseStatement());
            }

            Rewind(mark);
            return new DeclarationStatementSyntax(ParseDeclaration(DeclarationContext.Block));
        }

        switch (Kind)
        {
            case SyntaxKind.OpenBraceToken:
                return ParseCompoundStatement();
            case SyntaxKind.IfKeyword:
                return ParseIfStatement();
            case SyntaxKind.SwitchKeyword:
                return ParseSwitchStatement();
            case SyntaxKind.WhileKeyword:
                return ParseWhileStatement();
            case SyntaxKind.DoKeyword:
                return ParseDoStatement();
            case SyntaxKind.ForKeyword:
                return ParseForStatement();
            case SyntaxKind.BreakKeyword:
                return new BreakStatementSyntax(NextToken(), MatchToken(SyntaxKind.SemicolonToken));
            case SyntaxKind.ContinueKeyword:
                return new ContinueStatementSyntax(NextToken(), MatchToken(SyntaxKind.SemicolonToken));
            case SyntaxKind.GotoKeyword when PeekKind(1) == SyntaxKind.StarToken:
                return new IndirectGotoStatementSyntax(NextToken(), NextToken(), ParseExpression(), MatchToken(SyntaxKind.SemicolonToken));
            case SyntaxKind.GotoKeyword:
                return new GotoStatementSyntax(NextToken(), MatchToken(SyntaxKind.IdentifierToken), MatchToken(SyntaxKind.SemicolonToken));
            case SyntaxKind.CaseKeyword:
                return ParseCaseStatement();
            case SyntaxKind.DefaultKeyword:
                return new DefaultStatementSyntax(NextToken(), MatchToken(SyntaxKind.ColonToken), ParseLabeledStatement());
            case SyntaxKind.ReturnKeyword:
            case SyntaxKind.CoReturnKeyword:
                return new ReturnStatementSyntax(
                    NextToken(),
                    Kind == SyntaxKind.SemicolonToken ? null : ParseExpressionOrInitializerList(),
                    MatchToken(SyntaxKind.SemicolonToken));
            case SyntaxKind.TryKeyword:
                return new TryStatementSyntax(NextToken(), ParseCompoundStatement(), ParseCatchClauses());
            case SyntaxKind.IdentifierToken when PeekKind(1) == SyntaxKind.ColonToken:
                return ParseLabelStatement();
            default:
                return ParseSimpleStatement();
        }
    }

    private StatementSyntax ParseSimpleStatement()
    {
        if (Kind == SyntaxKind.SemicolonToken)
            return new ExpressionStatementSyntax(null, NextToken());

        if (IsDeclarationStatement())
            return new DeclarationStatementSyntax(ParseDeclaration(DeclarationContext.Block));

        int start = _position;
        ExpressionSyntax expression = ParseExpression();
        return _position == start ? ParseSkippedStatement() : new ExpressionStatementSyntax(expression, MatchToken(SyntaxKind.SemicolonToken));
    }

    private bool IsDeclarationStatement(bool isCondition = false)
    {
        SyntaxKind kind = Kind;
        if (kind == SyntaxKind.ExtensionKeyword)
        {
            Mark extension = SetMark();
            NextToken();
            bool isDeclared = IsDeclarationStatement(isCondition);
            Rewind(extension);
            return isDeclared;
        }

        if (kind is SyntaxKind.ClassKeyword or SyntaxKind.StructKeyword or SyntaxKind.UnionKeyword or SyntaxKind.EnumKeyword)
            return true;

        if (IsUnspecifiedDeclarationStart(DeclarationContext.Block) || IsDeclarationModifier(kind) || IsQualifier(kind) || IsAttributeStart())
            return true;

        if (!IsTypeStart(kind) && !IsBuiltinType(kind))
            return false;

        Mark mark = SetMark();
        ParseSpecifiers(SpecifierContext.Declaration, [], isTemplated: false, out SpecifierInfo info);
        bool isDeclaration = info.HasType && _diagnostics.Count == mark.DiagnosticCount && Kind switch
        {
            _ when info.Meaning == NameMeaning.Type => (Kind == SyntaxKind.SemicolonToken && !isCondition) || IsDeclared(),
            SyntaxKind.IdentifierToken or SyntaxKind.ColonColonToken => IsDeclared(),
            SyntaxKind.StarToken or SyntaxKind.AmpersandToken => info.Meaning == NameMeaning.Unknown && IsDeclared(),
            SyntaxKind.AmpersandAmpersandToken => info.Meaning == NameMeaning.Unknown && IsDeclared() && Kind == SyntaxKind.EqualsToken,
            _ => false,
        };
        Rewind(mark);
        return isDeclaration;

        bool IsDeclared()
        {
            DeclaratorState saved = _declarator;
            _declarator = new DeclaratorState { HasType = true, CanBeInitialized = true, IsInBlock = true };
            ParseDeclarator(DeclaratorForm.Named);
            _declarator = saved;
            return _diagnostics.Count == mark.DiagnosticCount && Kind switch
            {
                SyntaxKind.EqualsToken or SyntaxKind.OpenBraceToken or SyntaxKind.ColonToken => true,
                SyntaxKind.SemicolonToken or SyntaxKind.CommaToken or SyntaxKind.OpenParenToken or SyntaxKind.AsmKeyword => !isCondition,
                _ => false,
            };
        }
    }

    private CompoundStatementSyntax ParseCompoundStatement()
    {
        if (Kind == SyntaxKind.OpenBraceToken && (_names.IsReadingAhead || IsScanning))
            return new CompoundStatementSyntax(Current, [], SkipBracketedTokens());

        int depth = _names.Depth;
        bool savedStop = _stopAtGreaterThan;
        NameScope? savedClass = _currentClass;
        _names.Push(new NameScope(_names, _names.Current));
        _stopAtGreaterThan = false;
        _currentClass = null;

        SyntaxToken openBrace = MatchToken(SyntaxKind.OpenBraceToken);
        ImmutableArray<StatementSyntax>.Builder statements = ImmutableArray.CreateBuilder<StatementSyntax>();
        while (openBrace.Kind == SyntaxKind.OpenBraceToken && Kind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken))
        {
            int start = _position;
            statements.Add(ParseStatement());
            if (_position == start || IsStrayAfterMissingSemicolon())
                statements.Add(ParseSkippedStatement());
        }

        _names.PopTo(depth);
        _stopAtGreaterThan = savedStop;
        _currentClass = savedClass;
        return new CompoundStatementSyntax(
            openBrace,
            statements.ToImmutable(),
            openBrace.Kind == SyntaxKind.OpenBraceToken ? MatchToken(SyntaxKind.CloseBraceToken) : openBrace);
    }

    private StatementSyntax ParseIfStatement()
    {
        SyntaxToken keyword = NextToken();
        if (Kind is SyntaxKind.ConstevalKeyword or SyntaxKind.BangToken)
        {
            SyntaxToken? bang = TakeOptional(SyntaxKind.BangToken);
            SyntaxToken constevalKeyword = MatchToken(SyntaxKind.ConstevalKeyword);
            StatementSyntax evaluated = ParseCompoundStatement();
            SyntaxToken? otherwise = TakeOptional(SyntaxKind.ElseKeyword);
            return new IfConstevalStatementSyntax(keyword, bang, constevalKeyword, evaluated, otherwise, otherwise is null ? null : ParseStatement());
        }

        int depth = _names.Depth;
        _names.Push(new NameScope(_names, _names.Current));
        SyntaxToken? constexprKeyword = TakeOptional(SyntaxKind.ConstexprKeyword);
        SyntaxToken openParen = MatchToken(SyntaxKind.OpenParenToken);
        StatementSyntax? initializer = CountHeaderSemicolons() != 0 ? ParseSimpleStatement() : null;
        SyntaxNode condition = ParseCondition();
        SyntaxToken closeParen = MatchToken(SyntaxKind.CloseParenToken);
        StatementSyntax thenStatement = ParseStatement();
        SyntaxToken? elseKeyword = TakeOptional(SyntaxKind.ElseKeyword);
        StatementSyntax? elseStatement = elseKeyword is null ? null : ParseStatement();
        _names.PopTo(depth);
        return new IfStatementSyntax(keyword, constexprKeyword, openParen, initializer, condition, closeParen, thenStatement, elseKeyword, elseStatement);
    }

    private SwitchStatementSyntax ParseSwitchStatement()
    {
        int depth = _names.Depth;
        _names.Push(new NameScope(_names, _names.Current));
        var statement = new SwitchStatementSyntax(
            NextToken(),
            MatchToken(SyntaxKind.OpenParenToken),
            CountHeaderSemicolons() != 0 ? ParseSimpleStatement() : null,
            ParseCondition(),
            MatchToken(SyntaxKind.CloseParenToken),
            ParseStatement());
        _names.PopTo(depth);
        return statement;
    }

    private WhileStatementSyntax ParseWhileStatement()
    {
        int depth = _names.Depth;
        _names.Push(new NameScope(_names, _names.Current));
        var statement = new WhileStatementSyntax(
            NextToken(),
            MatchToken(SyntaxKind.OpenParenToken),
            ParseCondition(),
            MatchToken(SyntaxKind.CloseParenToken),
            ParseStatement());
        _names.PopTo(depth);
        return statement;
    }

    private DoStatementSyntax ParseDoStatement()
        => new(
            NextToken(),
            ParseStatement(),
            MatchToken(SyntaxKind.WhileKeyword),
            MatchToken(SyntaxKind.OpenParenToken),
            ParseExpression(),
            MatchToken(SyntaxKind.CloseParenToken),
            MatchToken(SyntaxKind.SemicolonToken));

    private StatementSyntax ParseForStatement()
    {
        int depth = _names.Depth;
        _names.Push(new NameScope(_names, _names.Current));
        SyntaxToken keyword = NextToken();
        SyntaxToken openParen = MatchToken(SyntaxKind.OpenParenToken);
        int semicolonCount = CountHeaderSemicolons();
        StatementSyntax? initializer = semicolonCount != 0 ? ParseSimpleStatement() : null;
        StatementSyntax statement;
        if (initializer is null || semicolonCount == 1)
        {
            ConditionDeclarationSyntax declaration = ParseConditionDeclaration();
            SyntaxToken colon = MatchToken(SyntaxKind.ColonToken);
            ExpressionSyntax range = ParseExpressionOrInitializerList();
            statement = new RangeForStatementSyntax(
                keyword,
                openParen,
                initializer,
                declaration,
                colon,
                range,
                MatchToken(SyntaxKind.CloseParenToken),
                ParseStatement());
        }
        else
        {
            SyntaxNode? condition = Kind == SyntaxKind.SemicolonToken ? null : ParseCondition();
            SyntaxToken semicolon = MatchToken(SyntaxKind.SemicolonToken);
            ExpressionSyntax? increment = Kind == SyntaxKind.CloseParenToken ? null : ParseExpression();
            statement = new ForStatementSyntax(
                keyword,
                openParen,
                initializer,
                condition,
                semicolon,
                increment,
                MatchToken(SyntaxKind.CloseParenToken),
                ParseStatement());
        }

        _names.PopTo(depth);
        return statement;
    }

    private int CountHeaderSemicolons()
    {
        int count = 0;
        int offset = 0;
        while (true)
        {
            switch (PeekKind(offset))
            {
                case SyntaxKind.OpenParenToken:
                case SyntaxKind.OpenBracketToken:
                case SyntaxKind.OpenBraceToken:
                    offset = SkipBrackets(offset);
                    break;

                case SyntaxKind.CloseParenToken:
                case SyntaxKind.CloseBraceToken:
                case SyntaxKind.EndOfFileToken:
                    return count;

                case SyntaxKind.SemicolonToken:
                    count++;
                    offset++;
                    break;

                default:
                    offset++;
                    break;
            }
        }
    }

    private SyntaxNode ParseCondition()
        => IsDeclarationStatement(isCondition: true) ? ParseConditionDeclaration() : ParseExpression();

    private ConditionDeclarationSyntax ParseConditionDeclaration()
    {
        ImmutableArray<SpecifierSyntax> specifiers = ParseSpecifiers(SpecifierContext.Declaration, [], isTemplated: false, out SpecifierInfo info);
        DeclaratorState saved = _declarator;
        InitDeclaratorSyntax declarator = ParseInitDeclarator(DeclarationContext.Block, info, isTemplated: false, out _);
        _declarator = saved;
        return new ConditionDeclarationSyntax(specifiers, declarator);
    }

    private ExpressionSyntax ParseExpressionOrInitializerList()
        => Kind == SyntaxKind.OpenBraceToken ? ParseInitializerList() : ParseExpression();

    private CaseStatementSyntax ParseCaseStatement()
    {
        SyntaxToken keyword = NextToken();
        ExpressionSyntax value = ParseConstantExpression();
        SyntaxToken? ellipsis = TakeOptional(SyntaxKind.EllipsisToken);
        ExpressionSyntax? upperBound = ellipsis is null ? null : ParseConstantExpression();
        return new CaseStatementSyntax(keyword, value, ellipsis, upperBound, MatchToken(SyntaxKind.ColonToken), ParseLabeledStatement());
    }

    private LabelStatementSyntax ParseLabelStatement()
    {
        SyntaxToken identifier = NextToken();
        SyntaxToken colon = NextToken();
        ImmutableArray<AttributeSpecifierSyntax> attributes = [];
        while (Kind == SyntaxKind.AttributeKeyword)
            attributes = attributes.Add(ParseAttributeSpecifier());
        return new LabelStatementSyntax(identifier, colon, attributes, ParseLabeledStatement());
    }

    private StatementSyntax? ParseLabeledStatement()
        => Kind is SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken ? null : ParseStatement();

    private ImmutableArray<CatchClauseSyntax> ParseCatchClauses()
    {
        ImmutableArray<CatchClauseSyntax>.Builder handlers = ImmutableArray.CreateBuilder<CatchClauseSyntax>();
        do
        {
            int depth = _names.Depth;
            SyntaxToken keyword = MatchToken(SyntaxKind.CatchKeyword);
            if (keyword.Kind != SyntaxKind.CatchKeyword)
                break;

            _names.Push(new NameScope(_names, _names.Current));
            SyntaxToken openParen = MatchToken(SyntaxKind.OpenParenToken);
            SyntaxToken? ellipsis = TakeOptional(SyntaxKind.EllipsisToken);
            ParameterSyntax? parameter = ellipsis is null ? ParseParameter() : null;
            handlers.Add(new CatchClauseSyntax(
                keyword,
                openParen,
                parameter,
                ellipsis,
                MatchToken(SyntaxKind.CloseParenToken),
                ParseCompoundStatement()));
            _names.PopTo(depth);
        }
        while (Kind == SyntaxKind.CatchKeyword);

        return handlers.ToImmutable();
    }

    private SkippedStatementSyntax ParseSkippedStatement()
    {
        ImmutableArray<SyntaxToken>.Builder tokens = ImmutableArray.CreateBuilder<SyntaxToken>();
        while (Kind is not (SyntaxKind.EndOfFileToken or SyntaxKind.CloseBraceToken))
        {
            if (Kind == SyntaxKind.OpenBraceToken)
            {
                ReadBalancedTokens(tokens);
                break;
            }

            tokens.Add(NextToken());
            if (tokens[^1].Kind == SyntaxKind.SemicolonToken)
                break;
        }

        return new SkippedStatementSyntax(tokens.ToImmutable());
    }

    // Inline assembly

    private AsmDeclarationSyntax ParseAsmDeclaration()
    {
        SyntaxToken keyword = NextToken();
        ImmutableArray<SyntaxToken> qualifiers = [];
        while (Kind is SyntaxKind.VolatileKeyword or SyntaxKind.InlineKeyword or SyntaxKind.GotoKeyword)
            qualifiers = qualifiers.Add(NextToken());

        SyntaxToken openParen = MatchToken(SyntaxKind.OpenParenToken);
        ImmutableArray<SyntaxToken> template = ParseStringLiterals();
        bool isHalfTaken = false;
        ImmutableArray<AsmOperandSyntax> outputs = TakeAsmColon(ref isHalfTaken) ? ParseAsmOperands() : [];
        ImmutableArray<AsmOperandSyntax> inputs = TakeAsmColon(ref isHalfTaken) ? ParseAsmOperands() : [];
        ImmutableArray<AsmClobberSyntax>.Builder clobbers = ImmutableArray.CreateBuilder<AsmClobberSyntax>();
        if (TakeAsmColon(ref isHalfTaken))
        {
            while (Kind == SyntaxKind.StringLiteralToken)
            {
                clobbers.Add(new AsmClobberSyntax(ParseStringLiterals()));
                TakeOptional(SyntaxKind.CommaToken);
            }
        }

        ImmutableArray<SyntaxToken>.Builder labels = ImmutableArray.CreateBuilder<SyntaxToken>();
        if (TakeAsmColon(ref isHalfTaken))
        {
            while (Kind == SyntaxKind.IdentifierToken)
            {
                labels.Add(NextToken());
                TakeOptional(SyntaxKind.CommaToken);
            }
        }

        return new AsmDeclarationSyntax(
            keyword,
            qualifiers,
            openParen,
            template,
            outputs,
            inputs,
            clobbers.ToImmutable(),
            labels.ToImmutable(),
            MatchToken(SyntaxKind.CloseParenToken),
            MatchToken(SyntaxKind.SemicolonToken));
    }

    // Two sections with nothing between them are written with one '::'
    private bool TakeAsmColon(ref bool isHalfTaken)
    {
        if (Kind == SyntaxKind.ColonColonToken && !isHalfTaken)
        {
            isHalfTaken = true;
            return true;
        }

        if (Kind != SyntaxKind.ColonToken && !isHalfTaken)
            return false;

        NextToken();
        isHalfTaken = false;
        return true;
    }

    private ImmutableArray<AsmOperandSyntax> ParseAsmOperands()
    {
        ImmutableArray<AsmOperandSyntax>.Builder operands = ImmutableArray.CreateBuilder<AsmOperandSyntax>();
        while (Kind is SyntaxKind.OpenBracketToken or SyntaxKind.StringLiteralToken)
        {
            SyntaxToken? openBracket = TakeOptional(SyntaxKind.OpenBracketToken);
            operands.Add(new AsmOperandSyntax(
                openBracket,
                openBracket is null ? null : MatchToken(SyntaxKind.IdentifierToken),
                openBracket is null ? null : MatchToken(SyntaxKind.CloseBracketToken),
                ParseStringLiterals(),
                MatchToken(SyntaxKind.OpenParenToken),
                ParseParenthesizedContent(),
                MatchToken(SyntaxKind.CloseParenToken)));
            TakeOptional(SyntaxKind.CommaToken);
        }

        return operands.ToImmutable();
    }

    // Expressions

    private ExpressionSyntax ParseExpression()
    {
        ExpressionSyntax left = ParseAssignmentExpression();
        while (Kind == SyntaxKind.CommaToken && PeekKind(1) != SyntaxKind.EllipsisToken)
            left = new BinaryExpressionSyntax(left, NextToken(), ParseAssignmentExpression());
        return left;
    }

    private ExpressionSyntax ParseParenthesizedContent()
    {
        bool savedStop = _stopAtGreaterThan;
        _stopAtGreaterThan = false;
        ExpressionSyntax expression = ParseExpression();
        _stopAtGreaterThan = savedStop;
        return expression;
    }

    private ExpressionSyntax ParseAssignmentExpression()
    {
        if (Kind == SyntaxKind.ThrowKeyword)
            return new ThrowExpressionSyntax(NextToken(), IsExpressionEnd(Kind) ? null : ParseAssignmentExpression());

        if (Kind == SyntaxKind.CoYieldKeyword)
            return new YieldExpressionSyntax(NextToken(), ParseInitializerClause());

        ExpressionSyntax left = ParseConditionalExpression();
        return IsAssignmentOperator(Kind) && PeekKind(1) != SyntaxKind.EllipsisToken
            ? new AssignmentExpressionSyntax(left, NextToken(), ParseInitializerClause())
            : left;
    }

    private ExpressionSyntax ParseConstantExpression()
        => ParseConditionalExpression();

    private ExpressionSyntax ParseConditionalExpression()
    {
        ExpressionSyntax condition = ParseBinaryExpression();
        if (Kind != SyntaxKind.QuestionToken)
            return condition;

        SyntaxToken question = NextToken();
        ExpressionSyntax? whenTrue = Kind == SyntaxKind.ColonToken ? null : ParseExpression();
        return new ConditionalExpressionSyntax(condition, question, whenTrue, MatchToken(SyntaxKind.ColonToken), ParseAssignmentExpression());
    }

    private ExpressionSyntax ParseBinaryExpression(int parentPrecedence = 0)
    {
        ExpressionSyntax left = ParseUnaryExpression();
        while (true)
        {
            int precedence = GetBinaryOperatorPrecedence(Kind);
            if (precedence <= parentPrecedence || (_stopAtGreaterThan && IsGreaterThan()) || PeekKind(1) == SyntaxKind.EllipsisToken)
                return left;
            left = new BinaryExpressionSyntax(left, NextToken(), ParseBinaryExpression(precedence));
        }
    }

    private ExpressionSyntax ParseUnaryExpression()
    {
        if (!HasStackLeft())
            return new InvalidExpressionSyntax(NextToken());

        switch (Kind)
        {
            case SyntaxKind.PlusToken:
            case SyntaxKind.MinusToken:
            case SyntaxKind.StarToken:
            case SyntaxKind.AmpersandToken:
            case SyntaxKind.BangToken:
            case SyntaxKind.TildeToken:
            case SyntaxKind.PlusPlusToken:
            case SyntaxKind.MinusMinusToken:
            case SyntaxKind.ExtensionKeyword:
            case SyntaxKind.RealKeyword:
            case SyntaxKind.ImagKeyword:
            case SyntaxKind.CoAwaitKeyword:
                return new UnaryExpressionSyntax(NextToken(), ParseUnaryExpression());

            case SyntaxKind.AmpersandAmpersandToken when PeekKind(1) == SyntaxKind.IdentifierToken:
                return new LabelAddressExpressionSyntax(NextToken(), NextToken());

            case SyntaxKind.OpenParenToken:
                return ParseParenthesizedOrCastExpression();

            case SyntaxKind.SizeofKeyword when PeekKind(1) == SyntaxKind.EllipsisToken:
                return new SizeofPackExpressionSyntax(
                    NextToken(),
                    NextToken(),
                    MatchToken(SyntaxKind.OpenParenToken),
                    MatchToken(SyntaxKind.IdentifierToken),
                    MatchToken(SyntaxKind.CloseParenToken));

            case SyntaxKind.SizeofKeyword:
            case SyntaxKind.AlignofKeyword:
                return ParseSizeExpression();

            case SyntaxKind.NoexceptKeyword:
                return ParseTypeQueryExpression();

            case SyntaxKind.NewKeyword:
            case SyntaxKind.ColonColonToken when PeekKind(1) == SyntaxKind.NewKeyword:
                return ParsePostfixExpression(ParseNewExpression());

            case SyntaxKind.DeleteKeyword:
            case SyntaxKind.ColonColonToken when PeekKind(1) == SyntaxKind.DeleteKeyword:
                return ParseDeleteExpression();

            default:
                return ParsePostfixExpression(ParsePrimaryExpression());
        }
    }

    private ExpressionSyntax ParseParenthesizedOrCastExpression()
    {
        Mark mark = SetTentativeMark();
        SyntaxToken openParen = NextToken();
        bool isCast = IsCast(ScanTypeId());
        if (!isCast)
        {
            Rewind(mark);
            return ParsePostfixExpression(ParseParenthesizedExpression());
        }

        Release();
        TypeIdSyntax type = ParseTypeId();
        SyntaxToken closeParen = MatchToken(SyntaxKind.CloseParenToken);
        return Kind == SyntaxKind.OpenBraceToken
            ? ParsePostfixExpression(new CompoundLiteralExpressionSyntax(openParen, type, closeParen, ParseInitializerList()))
            : new CastExpressionSyntax(openParen, type, closeParen, ParseUnaryExpression());
    }

    private static bool IsCast(in TypeIdScan scan)
    {
        if (!scan.IsTypeId || scan.Next != SyntaxKind.CloseParenToken || scan.IsFunction)
            return false;

        return IsOperandOnlyStart(scan.AfterNext) || (scan.IsType && scan.AfterNext switch
        {
            SyntaxKind.OpenParenToken or
            SyntaxKind.OpenBraceToken or
            SyntaxKind.OpenBracketToken or
            SyntaxKind.PlusToken or
            SyntaxKind.MinusToken or
            SyntaxKind.StarToken or
            SyntaxKind.AmpersandToken or
            SyntaxKind.AmpersandAmpersandToken or
            SyntaxKind.PlusPlusToken or
            SyntaxKind.MinusMinusToken => true,
            _ => false,
        });
    }

    private ExpressionSyntax ParseParenthesizedExpression()
    {
        SyntaxToken openParen = NextToken();
        if (Kind == SyntaxKind.OpenBraceToken)
            return new StatementExpressionSyntax(openParen, ParseCompoundStatement(), MatchToken(SyntaxKind.CloseParenToken));

        bool savedStop = _stopAtGreaterThan;
        _stopAtGreaterThan = false;
        ExpressionSyntax result;
        if (Kind == SyntaxKind.EllipsisToken)
        {
            SyntaxToken ellipsis = NextToken();
            result = new FoldExpressionSyntax(
                openParen,
                null,
                null,
                ellipsis,
                NextToken(),
                ParseUnaryExpression(),
                MatchToken(SyntaxKind.CloseParenToken));
        }
        else
        {
            ExpressionSyntax expression = ParseExpression();
            result = PeekKind(1) == SyntaxKind.EllipsisToken && IsFoldOperator(Kind)
                ? ParseFoldExpression(openParen, expression)
                : new ParenthesizedExpressionSyntax(openParen, expression, MatchToken(SyntaxKind.CloseParenToken));
        }

        _stopAtGreaterThan = savedStop;
        return result;
    }

    private FoldExpressionSyntax ParseFoldExpression(SyntaxToken openParen, ExpressionSyntax left)
    {
        SyntaxToken operatorToken = NextToken();
        SyntaxToken ellipsis = NextToken();
        SyntaxToken? secondOperator = Kind == SyntaxKind.CloseParenToken ? null : NextToken();
        return new FoldExpressionSyntax(
            openParen,
            left,
            operatorToken,
            ellipsis,
            secondOperator,
            secondOperator is null ? null : ParseUnaryExpression(),
            MatchToken(SyntaxKind.CloseParenToken));
    }

    private TypeQueryExpressionSyntax ParseSizeExpression()
    {
        SyntaxToken keyword = NextToken();
        if (Kind == SyntaxKind.OpenParenToken)
        {
            Mark mark = SetTentativeMark();
            SyntaxToken openParen = NextToken();
            TypeIdScan scan = ScanTypeId();
            if (scan.IsType && scan.Next == SyntaxKind.CloseParenToken && scan.AfterNext != SyntaxKind.OpenBraceToken)
            {
                Release();
                return new TypeQueryExpressionSyntax(keyword, openParen, ParseTypeId(), MatchToken(SyntaxKind.CloseParenToken));
            }

            Rewind(mark);
        }

        return new TypeQueryExpressionSyntax(keyword, null, ParseUnaryOperand(), null);
    }

    // The operand of 'sizeof' never begins with a cast
    private ExpressionSyntax ParseUnaryOperand()
        => Kind == SyntaxKind.OpenParenToken && !IsCompoundLiteral()
            ? ParsePostfixExpression(ParseParenthesizedExpression())
            : ParseUnaryExpression();

    private bool IsCompoundLiteral()
    {
        Mark mark = SetMark();
        NextToken();
        TypeIdScan scan = ScanTypeId();
        Rewind(mark);
        return scan.IsType && scan.Next == SyntaxKind.CloseParenToken && scan.AfterNext == SyntaxKind.OpenBraceToken;
    }

    private TypeQueryExpressionSyntax ParseTypeQueryExpression()
    {
        SyntaxToken keyword = NextToken();
        SyntaxToken openParen = MatchToken(SyntaxKind.OpenParenToken);
        bool savedStop = _stopAtGreaterThan;
        _stopAtGreaterThan = false;
        ExpressionSyntax operand = keyword.Kind == SyntaxKind.TypeidKeyword ? ParseTypeIdOrExpression(allowComma: true) : ParseExpression();
        _stopAtGreaterThan = savedStop;
        return new TypeQueryExpressionSyntax(keyword, openParen, operand, MatchToken(SyntaxKind.CloseParenToken));
    }

    private NewExpressionSyntax ParseNewExpression()
    {
        SyntaxToken? colonColon = TakeOptional(SyntaxKind.ColonColonToken);
        SyntaxToken keyword = NextToken();
        ParenthesizedInitializerSyntax? placement = Kind == SyntaxKind.OpenParenToken && !IsParenthesizedNewType() ? ParseParenthesizedInitializer() : null;
        SyntaxToken? openParen = TakeOptional(SyntaxKind.OpenParenToken);
        TypeIdSyntax type = ParseTypeId(openParen is null ? DeclaratorForm.New : DeclaratorForm.Abstract);
        return new NewExpressionSyntax(
            colonColon,
            keyword,
            placement,
            openParen,
            type,
            openParen is null ? null : MatchToken(SyntaxKind.CloseParenToken),
            Kind switch
            {
                SyntaxKind.OpenParenToken => ParseParenthesizedInitializer(),
                SyntaxKind.OpenBraceToken => ParseBracedInitializer(),
                _ => null,
            });
    }

    private bool IsParenthesizedNewType()
    {
        Mark mark = SetMark();
        NextToken();
        TypeIdScan scan = ScanTypeId();
        Rewind(mark);
        return scan.IsTypeId && scan.Next == SyntaxKind.CloseParenToken &&
            !(IsTypeStart(scan.AfterNext) || IsQualifier(scan.AfterNext) || IsBuiltinType(scan.AfterNext));
    }

    private DeleteExpressionSyntax ParseDeleteExpression()
    {
        SyntaxToken? colonColon = TakeOptional(SyntaxKind.ColonColonToken);
        SyntaxToken keyword = NextToken();
        SyntaxToken? openBracket = TakeOptional(SyntaxKind.OpenBracketToken);
        return new DeleteExpressionSyntax(
            colonColon,
            keyword,
            openBracket,
            openBracket is null ? null : MatchToken(SyntaxKind.CloseBracketToken),
            ParseUnaryExpression());
    }

    private ExpressionSyntax ParsePostfixExpression(ExpressionSyntax expression)
    {
        while (true)
        {
            switch (Kind)
            {
                case SyntaxKind.OpenParenToken:
                    bool allowTypes = IsBuiltinFunction(expression);
                    expression = new CallExpressionSyntax(
                        expression,
                        NextToken(),
                        ParseArguments(SyntaxKind.CloseParenToken, allowTypes),
                        MatchToken(SyntaxKind.CloseParenToken));
                    break;

                case SyntaxKind.OpenBracketToken:
                    expression = new ElementAccessExpressionSyntax(
                        expression,
                        NextToken(),
                        ParseArguments(SyntaxKind.CloseBracketToken),
                        MatchToken(SyntaxKind.CloseBracketToken));
                    break;

                case SyntaxKind.DotToken:
                case SyntaxKind.ArrowToken:
                    SyntaxToken operatorToken = NextToken();
                    SyntaxToken? templateKeyword = TakeOptional(SyntaxKind.TemplateKeyword);
                    expression = new MemberAccessExpressionSyntax(
                        expression,
                        operatorToken,
                        templateKeyword,
                        ParseName(NameContext.Member, isTemplate: templateKeyword is not null).Syntax);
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

    // Built-in functions and type traits take types where other functions take values
    private bool IsBuiltinFunction(ExpressionSyntax expression)
        => expression is IdentifierNameSyntax identifier && identifier.IdentifierToken.Text is string name &&
            name.StartsWith("__", StringComparison.Ordinal) && _names.Find(name) is null;

    private ImmutableArray<ExpressionSyntax> ParseArguments(SyntaxKind terminator, bool allowTypes = false)
    {
        bool savedStop = _stopAtGreaterThan;
        _stopAtGreaterThan = false;
        ImmutableArray<ExpressionSyntax>.Builder arguments = ImmutableArray.CreateBuilder<ExpressionSyntax>();
        while (Kind != terminator && Kind != SyntaxKind.EndOfFileToken)
        {
            ExpressionSyntax argument = allowTypes ? ParseTypeIdOrExpression() : ParseInitializerClause();
            arguments.Add(Kind == SyntaxKind.EllipsisToken ? new PackExpansionSyntax(argument, NextToken()) : argument);
            if (Kind != SyntaxKind.CommaToken)
                break;
            NextToken();
        }

        _stopAtGreaterThan = savedStop;
        return arguments.ToImmutable();
    }

    private ExpressionSyntax ParsePrimaryExpression()
    {
        SyntaxKind kind = Kind;
        if (IsStringLiteral(kind))
            return new StringLiteralExpressionSyntax(ParseStringLiterals());

        if (IsLiteral(kind))
            return new LiteralExpressionSyntax(NextToken());

        if (IsBuiltinType(kind))
            return new ConstructionExpressionSyntax(new KeywordSpecifierSyntax(NextToken()), ParseConstructionInitializer());

        switch (kind)
        {
            case SyntaxKind.ThisKeyword:
                return new ThisExpressionSyntax(NextToken());

            case SyntaxKind.OpenParenToken:
                return ParseParenthesizedExpression();

            case SyntaxKind.OpenBracketToken:
                return ParseLambdaExpression();

            case SyntaxKind.RequiresKeyword:
                return ParseRequiresExpression();

            case SyntaxKind.TypeidKeyword:
                return ParseTypeQueryExpression();

            case SyntaxKind.StaticCastKeyword:
            case SyntaxKind.DynamicCastKeyword:
            case SyntaxKind.ReinterpretCastKeyword:
            case SyntaxKind.ConstCastKeyword:
                return new NamedCastExpressionSyntax(
                    NextToken(),
                    MatchToken(SyntaxKind.LessThanToken),
                    ParseTypeId(),
                    MatchGreaterThan(),
                    MatchToken(SyntaxKind.OpenParenToken),
                    ParseParenthesizedContent(),
                    MatchToken(SyntaxKind.CloseParenToken));

            case SyntaxKind.BuiltinOffsetofKeyword:
                return new OffsetofExpressionSyntax(
                    NextToken(),
                    MatchToken(SyntaxKind.OpenParenToken),
                    ParseTypeId(),
                    MatchToken(SyntaxKind.CommaToken),
                    ParseParenthesizedContent(),
                    MatchToken(SyntaxKind.CloseParenToken));

            case SyntaxKind.TypenameKeyword:
                return new ConstructionExpressionSyntax(
                    new NamedTypeSpecifierSyntax(NextToken(), ParseName(NameContext.Type).Syntax),
                    ParseConstructionInitializer());

            case SyntaxKind.TypeofKeyword:
            case SyntaxKind.IdentifierToken when IsTypeTransformationStart():
                return new ConstructionExpressionSyntax(ParseTypeOperator(), ParseConstructionInitializer());

            case SyntaxKind.DecltypeKeyword:
                DecltypeSpecifierSyntax decltype = ParseDecltypeSpecifier();
                return Kind == SyntaxKind.ColonColonToken
                    ? ParseNameExpression(new DecltypeNameSyntax(decltype))
                    : new ConstructionExpressionSyntax(decltype, ParseConstructionInitializer());

            case SyntaxKind.IdentifierToken:
            case SyntaxKind.ColonColonToken:
            case SyntaxKind.OperatorKeyword:
                return ParseNameExpression();

            default:
                Report(Current, $"Expected an expression, got '{kind}'.");
                return new InvalidExpressionSyntax(IsExpressionEnd(kind) ? MissingToken() : NextToken());
        }
    }

    private ExpressionSyntax ParseNameExpression(NameSyntax? left = null)
    {
        ParsedName name = ParseName(NameContext.Expression, left);
        return Kind == SyntaxKind.OpenBraceToken && name.Meaning != NameMeaning.Value
            ? new ConstructionExpressionSyntax(new NamedTypeSpecifierSyntax(null, name.Syntax), ParseBracedInitializer())
            : name.Syntax;
    }

    private InitializerSyntax ParseConstructionInitializer()
    {
        if (Kind == SyntaxKind.OpenBraceToken)
            return ParseBracedInitializer();

        if (Kind == SyntaxKind.OpenParenToken)
            return ParseParenthesizedInitializer();

        Report(Current, $"Expected an initializer after the type, got '{Kind}'.");
        return new ParenthesizedInitializerSyntax(MissingToken(), [], MissingToken());
    }

    private ImmutableArray<SyntaxToken> ParseStringLiterals()
    {
        if (!IsStringLiteral(Kind))
            return [MatchToken(SyntaxKind.StringLiteralToken)];

        ImmutableArray<SyntaxToken>.Builder literals = ImmutableArray.CreateBuilder<SyntaxToken>();
        do
            literals.Add(NextToken());
        while (IsStringLiteral(Kind));
        return literals.ToImmutable();
    }

    private LambdaExpressionSyntax ParseLambdaExpression()
    {
        int depth = _names.Depth;
        bool savedStop = _stopAtGreaterThan;
        _stopAtGreaterThan = false;
        _names.Push(new NameScope(_names, _names.Current));

        SyntaxToken openBracket = NextToken();
        SyntaxToken? captureDefault = Kind is SyntaxKind.AmpersandToken or SyntaxKind.EqualsToken &&
            PeekKind(1) is SyntaxKind.CommaToken or SyntaxKind.CloseBracketToken
                ? NextToken()
                : null;
        if (captureDefault is not null)
            TakeOptional(SyntaxKind.CommaToken);
        ImmutableArray<LambdaCaptureSyntax> captures = ParseLambdaCaptures();
        SyntaxToken closeBracket = MatchToken(SyntaxKind.CloseBracketToken);

        TemplateParameterListSyntax? templateParameters = null;
        RequiresClauseSyntax? templateRequiresClause = null;
        if (Kind == SyntaxKind.LessThanToken)
        {
            _names.Push(new NameScope(_names, isTemplateParameters: true));
            templateParameters = ParseTemplateParameterList();
            templateRequiresClause = Kind == SyntaxKind.RequiresKeyword ? ParseRequiresClause() : null;
        }

        ImmutableArray<AttributeSpecifierSyntax> attributes = ParseAttributeSpecifiers();
        _names.Push(new NameScope(_names, _names.Current));
        ParameterListSyntax? parameters = Kind == SyntaxKind.OpenParenToken ? ParseParameterList() : null;
        ImmutableArray<AttributeSpecifierSyntax> typeAttributes = parameters is null ? [] : ParseAttributeSpecifiers();
        ImmutableArray<SyntaxToken> specifiers = [];
        while (Kind is SyntaxKind.MutableKeyword or SyntaxKind.ConstexprKeyword or SyntaxKind.ConstevalKeyword or SyntaxKind.StaticKeyword)
            specifiers = specifiers.Add(NextToken());

        ExceptionSpecifierSyntax? exceptionSpecifier = ParseOptionalExceptionSpecifier();
        typeAttributes = typeAttributes.AddRange(ParseAttributeSpecifiers());
        SyntaxToken? arrow = TakeOptional(SyntaxKind.ArrowToken);
        TypeIdSyntax? returnType = arrow is null ? null : ParseTypeId();
        RequiresClauseSyntax? requiresClause = Kind == SyntaxKind.RequiresKeyword ? ParseRequiresClause() : null;
        HashSet<string>? outerNames = _lambdaNames;
        _lambdaNames = new HashSet<string>(StringComparer.Ordinal);
        CompoundStatementSyntax body = ParseCompoundStatement();
        ImmutableArray<string> bodyNames = [.. _lambdaNames];
        outerNames?.UnionWith(bodyNames);
        _lambdaNames = outerNames;
        _names.PopTo(depth);
        _stopAtGreaterThan = savedStop;
        return new LambdaExpressionSyntax(
            openBracket,
            captureDefault,
            captures,
            closeBracket,
            templateParameters,
            templateRequiresClause,
            attributes,
            parameters,
            specifiers,
            exceptionSpecifier,
            typeAttributes,
            arrow,
            returnType,
            requiresClause,
            body,
            bodyNames);
    }

    private ImmutableArray<LambdaCaptureSyntax> ParseLambdaCaptures()
    {
        ImmutableArray<LambdaCaptureSyntax>.Builder captures = ImmutableArray.CreateBuilder<LambdaCaptureSyntax>();
        while (Kind is not (SyntaxKind.CloseBracketToken or SyntaxKind.EndOfFileToken))
        {
            SyntaxToken? operatorToken = Kind is SyntaxKind.AmpersandToken or SyntaxKind.StarToken ? NextToken() : null;
            SyntaxToken? leadingEllipsis = TakeOptional(SyntaxKind.EllipsisToken);
            SyntaxToken name = Kind == SyntaxKind.ThisKeyword ? NextToken() : MatchToken(SyntaxKind.IdentifierToken);
            SyntaxToken? ellipsis = TakeOptional(SyntaxKind.EllipsisToken);
            InitializerSyntax? initializer = ParseOptionalInitializer();
            if (initializer is not null)
                _names.Current.Declare(name.Text, NameKinds.Value);
            captures.Add(new LambdaCaptureSyntax(operatorToken, leadingEllipsis, name, ellipsis, initializer));

            if (Kind != SyntaxKind.CommaToken)
                break;
            NextToken();
        }

        return captures.ToImmutable();
    }

    private RequiresExpressionSyntax ParseRequiresExpression()
    {
        int depth = _names.Depth;
        bool savedStop = _stopAtGreaterThan;
        _stopAtGreaterThan = false;
        _names.Push(new NameScope(_names, _names.Current));

        SyntaxToken keyword = NextToken();
        ParameterListSyntax? parameters = Kind == SyntaxKind.OpenParenToken ? ParseParameterList() : null;
        if (Kind == SyntaxKind.OpenBraceToken && IsScanning)
        {
            _names.PopTo(depth);
            _stopAtGreaterThan = savedStop;
            return new RequiresExpressionSyntax(keyword, parameters, Current, [], SkipBracketedTokens());
        }

        SyntaxToken openBrace = MatchToken(SyntaxKind.OpenBraceToken);
        ImmutableArray<RequirementSyntax>.Builder requirements = ImmutableArray.CreateBuilder<RequirementSyntax>();
        while (openBrace.Kind == SyntaxKind.OpenBraceToken && Kind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken))
        {
            int start = _position;
            requirements.Add(ParseRequirement());
            if (_position == start)
                requirements.Add(new SimpleRequirementSyntax(new InvalidExpressionSyntax(NextToken()), MissingToken()));
        }

        _names.PopTo(depth);
        _stopAtGreaterThan = savedStop;
        return new RequiresExpressionSyntax(keyword, parameters, openBrace, requirements.ToImmutable(), MatchToken(SyntaxKind.CloseBraceToken));
    }

    private RequirementSyntax ParseRequirement()
    {
        switch (Kind)
        {
            case SyntaxKind.RequiresKeyword:
                return new NestedRequirementSyntax(NextToken(), ParseExpression(), MatchToken(SyntaxKind.SemicolonToken));

            case SyntaxKind.OpenBraceToken:
                SyntaxToken openBrace = NextToken();
                ExpressionSyntax expression = ParseExpression();
                SyntaxToken closeBrace = MatchToken(SyntaxKind.CloseBraceToken);
                SyntaxToken? noexceptKeyword = TakeOptional(SyntaxKind.NoexceptKeyword);
                SyntaxToken? arrow = TakeOptional(SyntaxKind.ArrowToken);
                return new CompoundRequirementSyntax(
                    openBrace,
                    expression,
                    closeBrace,
                    noexceptKeyword,
                    arrow,
                    arrow is null ? null : ParseName(NameContext.Type).Syntax,
                    MatchToken(SyntaxKind.SemicolonToken));

            case SyntaxKind.TypenameKeyword:
                Mark mark = SetMark();
                NextToken();
                ParseName(NameContext.Type);
                bool isTypeRequirement = Kind == SyntaxKind.SemicolonToken;
                Rewind(mark);
                if (!isTypeRequirement)
                    goto default;

                return new TypeRequirementSyntax(NextToken(), ParseName(NameContext.Type).Syntax, MatchToken(SyntaxKind.SemicolonToken));

            default:
                return new SimpleRequirementSyntax(ParseExpression(), MatchToken(SyntaxKind.SemicolonToken));
        }
    }

    // Tokens

    private SyntaxKind Kind => PeekKind(0);

    private ref readonly SyntaxToken Current => ref Peek(0);

    private SyntaxKind PeekKind(int offset) => Peek(offset).Kind;

    private ref readonly SyntaxToken Peek(int offset)
    {
        if (_isTooDeep)
            return ref _endOfFile;

        if (_isSplit && offset == 0)
            return ref _secondHalf;

        int index = _position - _bufferStart + offset;
        while (index >= _buffer.Count)
        {
            if (_buffer.Count != 0 && _buffer[^1].Kind == SyntaxKind.EndOfFileToken)
            {
                index = _buffer.Count - 1;
                break;
            }

            _buffer.Add(_lexer.NextToken());
        }

        return ref CollectionsMarshal.AsSpan(_buffer)[index];
    }

    private SyntaxToken NextToken()
    {
        SyntaxToken token = Current;
        if (token.Kind == SyntaxKind.EndOfFileToken)
            return token;

        if (_lambdaNames is not null && _scanCount == 0 && token.Kind is SyntaxKind.IdentifierToken or SyntaxKind.ThisKeyword)
            _lambdaNames.Add(token.Text);
        _isSplit = false;
        _position++;

        int consumed = _position - _bufferStart;
        if (_markCount == 0 && consumed >= RetainedTokenCount && consumed >= _buffer.Count / 2)
        {
            _buffer.RemoveRange(0, consumed);
            _bufferStart = _position;
        }

        return token;
    }

    private SyntaxToken? TakeOptional(SyntaxKind kind)
        => Kind == kind ? NextToken() : null;

    private SyntaxToken MatchToken(SyntaxKind kind)
    {
        if (Kind == kind)
            return NextToken();

        Report(Current, $"Expected '{kind}', got '{Kind}'.");
        if (kind == SyntaxKind.SemicolonToken)
            _missingSemicolonPosition = _position;
        return MissingToken();
    }

    private SyntaxToken MissingToken()
        => new(SyntaxKind.MissingToken, new TextSpan(Current.Position, 0), string.Empty, null, [], []);

    private bool IsGreaterThan()
        => Kind is SyntaxKind.GreaterThanToken or SyntaxKind.GreaterThanGreaterThanToken;

    // Closes a template argument list, which can take only the first half of '>>'
    private SyntaxToken MatchGreaterThan()
    {
        if (Kind != SyntaxKind.GreaterThanGreaterThanToken)
            return MatchToken(SyntaxKind.GreaterThanToken);

        SyntaxToken token = Current;
        _isSplit = true;
        _secondHalf = GetSecondHalf(token);
        return new SyntaxToken(SyntaxKind.GreaterThanToken, new TextSpan(token.Position, 1), ">", null, token.LeadingTrivia, [], token.Ordinal);
    }

    private static SyntaxToken GetSecondHalf(in SyntaxToken token)
        => new(
            SyntaxKind.GreaterThanToken,
            new TextSpan(token.Position + 1, token.Span.Length - 1),
            ">",
            null,
            [],
            token.TrailingTrivia,
            token.Ordinal + 1);

    // A scan always rewinds, so it skips the bodies of lambdas and classes to keep nested scans from multiplying
    private bool IsScanning => _scanCount != 0;

    private Mark SetMark()
    {
        _scanCount++;
        return SetTentativeMark() with { IsScan = true };
    }

    // What follows this mark can be kept, which takes a Release in place of the Rewind
    private Mark SetTentativeMark()
    {
        _markCount++;
        return new Mark(_position, _isSplit, _diagnostics.Count, _names.Depth, IsScan: false);
    }

    private void Release() => _markCount--;

    private void Rewind(in Mark mark)
    {
        _markCount--;
        if (mark.IsScan)
            _scanCount--;

        _position = mark.Position;
        _isSplit = false;
        if (mark.IsSplit)
        {
            _secondHalf = GetSecondHalf(Current);
            _isSplit = true;
        }

        _diagnostics.RemoveRange(mark.DiagnosticCount, _diagnostics.Count - mark.DiagnosticCount);
        _names.PopTo(mark.ScopeDepth);
    }

    private int SkipBrackets(int offset)
    {
        int depth = 0;
        do
        {
            switch (PeekKind(offset))
            {
                case SyntaxKind.OpenParenToken:
                case SyntaxKind.OpenBracketToken:
                case SyntaxKind.OpenBraceToken:
                    depth++;
                    break;

                case SyntaxKind.CloseParenToken:
                case SyntaxKind.CloseBracketToken:
                case SyntaxKind.CloseBraceToken:
                    depth--;
                    break;

                case SyntaxKind.EndOfFileToken:
                    return offset;
            }

            offset++;
        }
        while (depth != 0);

        return offset;
    }

    private SyntaxToken SkipBracketedTokens()
    {
        SyntaxToken last = default;
        if (Kind is SyntaxKind.OpenParenToken or SyntaxKind.OpenBraceToken)
        {
            for (int count = SkipBrackets(0); count != 0; count--)
                last = NextToken();
        }

        return last;
    }

    private void ReadBalancedTokens(ImmutableArray<SyntaxToken>.Builder tokens)
    {
        for (int count = SkipBrackets(0); count != 0; count--)
            tokens.Add(NextToken());
    }

    // Past this depth the rest of the file reads as empty, so that every caller returns
    private bool HasStackLeft()
    {
        if (_isTooDeep)
            return false;

        if (RuntimeHelpers.TryEnsureSufficientExecutionStack())
            return true;

        _endOfFile = new SyntaxToken(SyntaxKind.EndOfFileToken, new TextSpan(Current.Position, 0), string.Empty, null, [], [], Current.Ordinal);
        _isTooDeep = true;
        return false;
    }

    // A new line suggests that only the semicolon was forgotten
    private bool IsStrayAfterMissingSemicolon()
        => _missingSemicolonPosition == _position && Kind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken) && !Current.IsAtStartOfLine;

    private void Report(in SyntaxToken token, string message)
        => _diagnostics.Add(SyntaxDiagnostic.Error(message, token.Span));

    // Grammar classification and precedence tables

    private static bool IsQualifier(SyntaxKind kind)
        => kind is SyntaxKind.ConstKeyword or SyntaxKind.VolatileKeyword or SyntaxKind.RestrictKeyword;

    // Without anything behind it that could be the declared name, the word is the name itself
    private bool IsPlainRestrict(bool canBeName)
        => Kind == SyntaxKind.IdentifierToken
            && Current.ContextualKind == SyntaxKind.RestrictKeyword
            && (!canBeName
                || IsQualifier(PeekKind(1))
                || PeekKind(1) is SyntaxKind.IdentifierToken or SyntaxKind.StarToken or SyntaxKind.AmpersandToken or SyntaxKind.AmpersandAmpersandToken or SyntaxKind.OperatorKeyword);

    private SyntaxToken TakePlainRestrict()
    {
        SyntaxToken token = NextToken();
        return new SyntaxToken(SyntaxKind.RestrictKeyword, token.Span, token.Text, null, token.LeadingTrivia, token.TrailingTrivia, token.Ordinal, isAtStartOfLine: token.IsAtStartOfLine);
    }

    private static bool IsBuiltinType(SyntaxKind kind)
        => kind is SyntaxKind.VoidKeyword or
            SyntaxKind.BoolKeyword or
            SyntaxKind.CharKeyword or
            SyntaxKind.Char8Keyword or
            SyntaxKind.Char16Keyword or
            SyntaxKind.Char32Keyword or
            SyntaxKind.WcharKeyword or
            SyntaxKind.ShortKeyword or
            SyntaxKind.IntKeyword or
            SyntaxKind.LongKeyword or
            SyntaxKind.Int128Keyword or
            SyntaxKind.SignedKeyword or
            SyntaxKind.UnsignedKeyword or
            SyntaxKind.FloatKeyword or
            SyntaxKind.DoubleKeyword or
            SyntaxKind.ComplexKeyword or
            SyntaxKind.AutoKeyword;

    private static bool IsTypeStart(SyntaxKind kind)
        => kind is SyntaxKind.IdentifierToken or
            SyntaxKind.ColonColonToken or
            SyntaxKind.TypenameKeyword or
            SyntaxKind.ClassKeyword or
            SyntaxKind.StructKeyword or
            SyntaxKind.UnionKeyword or
            SyntaxKind.EnumKeyword or
            SyntaxKind.DecltypeKeyword or
            SyntaxKind.TypeofKeyword;

    private static bool IsDeclarationModifier(SyntaxKind kind)
        => kind is SyntaxKind.TypedefKeyword or
            SyntaxKind.ExternKeyword or
            SyntaxKind.StaticKeyword or
            SyntaxKind.InlineKeyword or
            SyntaxKind.ConstexprKeyword or
            SyntaxKind.ConstevalKeyword or
            SyntaxKind.ConstinitKeyword or
            SyntaxKind.VirtualKeyword or
            SyntaxKind.ExplicitKeyword or
            SyntaxKind.FriendKeyword or
            SyntaxKind.MutableKeyword or
            SyntaxKind.RegisterKeyword or
            SyntaxKind.ThreadLocalKeyword;

    private static bool IsDeclaratorStart(SyntaxKind kind)
        => kind is SyntaxKind.IdentifierToken or
            SyntaxKind.ColonColonToken or
            SyntaxKind.StarToken or
            SyntaxKind.AmpersandToken or
            SyntaxKind.AmpersandAmpersandToken or
            SyntaxKind.OpenParenToken or
            SyntaxKind.OperatorKeyword or
            SyntaxKind.TildeToken or
            SyntaxKind.DecltypeKeyword;

    private static bool IsStringLiteral(SyntaxKind kind)
        => kind is SyntaxKind.StringLiteralToken or
            SyntaxKind.WideStringLiteralToken or
            SyntaxKind.Utf8StringLiteralToken or
            SyntaxKind.Utf16StringLiteralToken or
            SyntaxKind.Utf32StringLiteralToken;

    private static bool IsLiteral(SyntaxKind kind)
        => kind is SyntaxKind.IntegerLiteralToken or
            SyntaxKind.FloatingLiteralToken or
            SyntaxKind.CharacterLiteralToken or
            SyntaxKind.MulticharacterLiteralToken or
            SyntaxKind.WideCharacterLiteralToken or
            SyntaxKind.Utf8CharacterLiteralToken or
            SyntaxKind.Utf16CharacterLiteralToken or
            SyntaxKind.Utf32CharacterLiteralToken or
            SyntaxKind.TrueKeyword or
            SyntaxKind.FalseKeyword or
            SyntaxKind.NullptrKeyword or
            SyntaxKind.NullKeyword;

    // Tests for tokens that begin an operand and can neither continue an expression nor call it
    private static bool IsOperandOnlyStart(SyntaxKind kind)
        => IsStringLiteral(kind) || IsLiteral(kind) || IsBuiltinType(kind) || kind is SyntaxKind.IdentifierToken or
            SyntaxKind.ColonColonToken or
            SyntaxKind.BangToken or
            SyntaxKind.TildeToken or
            SyntaxKind.ThisKeyword or
            SyntaxKind.OperatorKeyword or
            SyntaxKind.TypenameKeyword or
            SyntaxKind.DecltypeKeyword or
            SyntaxKind.TypeofKeyword or
            SyntaxKind.SizeofKeyword or
            SyntaxKind.AlignofKeyword or
            SyntaxKind.TypeidKeyword or
            SyntaxKind.NoexceptKeyword or
            SyntaxKind.NewKeyword or
            SyntaxKind.DeleteKeyword or
            SyntaxKind.StaticCastKeyword or
            SyntaxKind.DynamicCastKeyword or
            SyntaxKind.ReinterpretCastKeyword or
            SyntaxKind.ConstCastKeyword or
            SyntaxKind.BuiltinOffsetofKeyword or
            SyntaxKind.ExtensionKeyword or
            SyntaxKind.RealKeyword or
            SyntaxKind.ImagKeyword or
            SyntaxKind.CoAwaitKeyword;

    private static bool IsExpressionEnd(SyntaxKind kind)
        => kind is SyntaxKind.CloseParenToken or
            SyntaxKind.CloseBracketToken or
            SyntaxKind.CloseBraceToken or
            SyntaxKind.SemicolonToken or
            SyntaxKind.CommaToken or
            SyntaxKind.ColonToken or
            SyntaxKind.GreaterThanToken or
            SyntaxKind.GreaterThanGreaterThanToken or
            SyntaxKind.EndOfFileToken;

    private static bool IsOverloadableOperator(SyntaxKind kind)
        => IsAssignmentOperator(kind) || (GetBinaryOperatorPrecedence(kind) != 0 && kind != SyntaxKind.DotStarToken) ||
            kind is SyntaxKind.CommaToken or
                SyntaxKind.BangToken or
                SyntaxKind.TildeToken or
                SyntaxKind.PlusPlusToken or
                SyntaxKind.MinusMinusToken or
                SyntaxKind.ArrowToken or
                SyntaxKind.CoAwaitKeyword;

    private static bool IsFoldOperator(SyntaxKind kind)
        => GetBinaryOperatorPrecedence(kind) != 0 || IsAssignmentOperator(kind) || kind == SyntaxKind.CommaToken;

    private static int GetBinaryOperatorPrecedence(SyntaxKind kind)
        => kind switch
        {
            SyntaxKind.DotStarToken or SyntaxKind.ArrowStarToken => 12,
            SyntaxKind.StarToken or SyntaxKind.SlashToken or SyntaxKind.PercentToken => 11,
            SyntaxKind.PlusToken or SyntaxKind.MinusToken => 10,
            SyntaxKind.LessThanLessThanToken or SyntaxKind.GreaterThanGreaterThanToken => 9,
            SyntaxKind.LessThanEqualsGreaterThanToken => 8,
            SyntaxKind.LessThanToken or
            SyntaxKind.LessThanEqualsToken or
            SyntaxKind.GreaterThanToken or
            SyntaxKind.GreaterThanEqualsToken => 7,
            SyntaxKind.EqualsEqualsToken or SyntaxKind.BangEqualsToken => 6,
            SyntaxKind.AmpersandToken => 5,
            SyntaxKind.HatToken => 4,
            SyntaxKind.PipeToken => 3,
            SyntaxKind.AmpersandAmpersandToken => 2,
            SyntaxKind.PipePipeToken => 1,
            _ => 0,
        };

    private static bool IsAssignmentOperator(SyntaxKind kind)
        => kind is SyntaxKind.EqualsToken or
            SyntaxKind.PlusEqualsToken or
            SyntaxKind.MinusEqualsToken or
            SyntaxKind.StarEqualsToken or
            SyntaxKind.SlashEqualsToken or
            SyntaxKind.PercentEqualsToken or
            SyntaxKind.AmpersandEqualsToken or
            SyntaxKind.PipeEqualsToken or
            SyntaxKind.HatEqualsToken or
            SyntaxKind.LessThanLessThanEqualsToken or
            SyntaxKind.GreaterThanGreaterThanEqualsToken;
}
