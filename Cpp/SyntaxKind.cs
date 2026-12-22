namespace Cnidaria.Cpp;

public enum SyntaxKind : ushort
{
    None = 0,

    // Special tokens

    BadToken,
    MissingToken,
    EndOfFileToken,

    // Trivia

    WhitespaceTrivia,
    EndOfLineTrivia,
    SingleLineCommentTrivia,
    MultiLineCommentTrivia,
    LineContinuationTrivia,
    DirectiveTrivia,
    DisabledTextTrivia,
    BomTrivia,

    // Identifiers

    IdentifierToken,

    // Literals

    IntegerLiteralToken,
    FloatingLiteralToken,

    CharacterLiteralToken,
    MulticharacterLiteralToken,      // 'ab', of type int
    WideCharacterLiteralToken,       // L'x'
    Utf8CharacterLiteralToken,       // u8'x'
    Utf16CharacterLiteralToken,      // u'x'
    Utf32CharacterLiteralToken,      // U'x'

    StringLiteralToken,
    WideStringLiteralToken,          // L"..."
    Utf8StringLiteralToken,          // u8"..."
    Utf16StringLiteralToken,         // u"..."
    Utf32StringLiteralToken,         // U"..."

    HeaderNameToken,                 // <...> or "..." after import

    // Punctuators / operators, which digraphs and alternative tokens share

    OpenParenToken,                  // (
    CloseParenToken,                 // )

    OpenBraceToken,                  // { <%
    CloseBraceToken,                 // } %>

    OpenBracketToken,                // [ <:
    CloseBracketToken,               // ] :>

    SemicolonToken,                  // ;
    ColonToken,                      // :
    ColonColonToken,                 // ::
    CommaToken,                      // ,
    DotToken,                        // .
    DotStarToken,                    // .*
    ArrowToken,                      // ->
    ArrowStarToken,                  // ->*
    QuestionToken,                   // ?
    EllipsisToken,                   // ...

    PlusToken,                       // +
    PlusPlusToken,                   // ++
    PlusEqualsToken,                 // +=

    MinusToken,                      // -
    MinusMinusToken,                 // --
    MinusEqualsToken,                // -=

    StarToken,                       // *
    StarEqualsToken,                 // *=

    SlashToken,                      // /
    SlashEqualsToken,                // /=

    PercentToken,                    // %
    PercentEqualsToken,              // %=

    AmpersandToken,                  // & bitand
    AmpersandAmpersandToken,         // && and
    AmpersandEqualsToken,            // &= and_eq

    PipeToken,                       // | bitor
    PipePipeToken,                   // || or
    PipeEqualsToken,                 // |= or_eq

    HatToken,                        // ^ xor
    HatEqualsToken,                  // ^= xor_eq

    TildeToken,                      // ~ compl

    BangToken,                       // ! not
    BangEqualsToken,                 // != not_eq

    EqualsToken,                     // =
    EqualsEqualsToken,               // ==

    LessThanToken,                   // <
    LessThanEqualsToken,             // <=
    LessThanEqualsGreaterThanToken,  // <=>
    LessThanLessThanToken,           // <<
    LessThanLessThanEqualsToken,     // <<=

    GreaterThanToken,                // >
    GreaterThanEqualsToken,          // >=
    GreaterThanGreaterThanToken,     // >>
    GreaterThanGreaterThanEqualsToken, // >>=

    HashToken,                       // # %:
    HashHashToken,                   // ## %:%:

    // Keywords

    AlignasKeyword,
    AlignofKeyword,                  // alignof, __alignof, __alignof__
    AsmKeyword,                      // asm, __asm, __asm__
    AutoKeyword,
    BoolKeyword,
    BreakKeyword,
    CaseKeyword,
    CatchKeyword,
    CharKeyword,
    Char8Keyword,                    // char8_t
    Char16Keyword,                   // char16_t
    Char32Keyword,                   // char32_t
    ClassKeyword,
    ConceptKeyword,
    ConstKeyword,                    // const, __const, __const__
    ConstevalKeyword,
    ConstexprKeyword,
    ConstinitKeyword,
    ConstCastKeyword,                // const_cast
    ContinueKeyword,
    CoAwaitKeyword,                  // co_await
    CoReturnKeyword,                 // co_return
    CoYieldKeyword,                  // co_yield
    DecltypeKeyword,                 // decltype, __decltype
    DefaultKeyword,
    DeleteKeyword,
    DoKeyword,
    DoubleKeyword,
    DynamicCastKeyword,              // dynamic_cast
    ElseKeyword,
    EnumKeyword,
    ExplicitKeyword,
    ExportKeyword,
    ExternKeyword,
    FalseKeyword,
    FloatKeyword,
    ForKeyword,
    FriendKeyword,
    GotoKeyword,
    IfKeyword,
    InlineKeyword,                   // inline, __inline, __inline__
    IntKeyword,
    LongKeyword,
    MutableKeyword,
    NamespaceKeyword,
    NewKeyword,
    NoexceptKeyword,
    NullptrKeyword,
    OperatorKeyword,
    PrivateKeyword,
    ProtectedKeyword,
    PublicKeyword,
    RegisterKeyword,
    ReinterpretCastKeyword,          // reinterpret_cast
    RequiresKeyword,
    ReturnKeyword,
    ShortKeyword,
    SignedKeyword,                   // signed, __signed, __signed__
    SizeofKeyword,
    StaticKeyword,
    StaticAssertKeyword,             // static_assert
    StaticCastKeyword,               // static_cast
    StructKeyword,
    SwitchKeyword,
    TemplateKeyword,
    ThisKeyword,
    ThreadLocalKeyword,              // thread_local, __thread
    ThrowKeyword,
    TrueKeyword,
    TryKeyword,
    TypedefKeyword,
    TypeidKeyword,
    TypenameKeyword,
    UnionKeyword,
    UnsignedKeyword,
    UsingKeyword,
    VirtualKeyword,
    VoidKeyword,
    VolatileKeyword,                 // volatile, __volatile, __volatile__
    WcharKeyword,                    // wchar_t
    WhileKeyword,

    // Extension keywords

    Int128Keyword,                   // __int128
    RestrictKeyword,                 // restrict, __restrict, __restrict__
    TypeofKeyword,                   // __typeof, __typeof__
    ExtensionKeyword,                // __extension__
    AttributeKeyword,                // __attribute, __attribute__
    DeclspecKeyword,                 // __declspec
    BuiltinOffsetofKeyword,          // __builtin_offsetof
    ComplexKeyword,                  // _Complex, __complex, __complex__
    ImagKeyword,                     // __imag, __imag__
    NullKeyword,                     // __null
    RealKeyword,                     // __real, __real__

    // Contextual keywords, which stay identifiers until the grammar gives them their meaning

    FinalKeyword,
    ImportKeyword,                   // a token of this kind only where it begins a directive
    ModuleKeyword,                   // likewise
    OverrideKeyword,

    // Syntax nodes

    // Translation unit

    TranslationUnit,

    // Names

    IdentifierName,
    TemplateName,
    QualifiedName,
    DecltypeName,
    DestructorName,
    OperatorName,
    ConversionFunctionName,
    LiteralOperatorName,

    // Attributes

    AttributeList,
    VendorAttribute,
    AlignasSpecifier,
    Attribute,

    // Specifiers and types

    KeywordSpecifier,
    ExplicitSpecifier,
    NamedTypeSpecifier,
    ConstrainedAutoSpecifier,
    DecltypeSpecifier,
    TypeOperatorSpecifier,
    ElaboratedTypeSpecifier,
    ClassSpecifier,
    BaseSpecifier,
    EnumSpecifier,
    Enumerator,
    TypeId,
    PackExpansion,

    // Declarators

    NameDeclarator,
    PointerDeclarator,
    PackDeclarator,
    ParenthesizedDeclarator,
    ArrayDeclarator,
    FunctionDeclarator,
    StructuredBindingDeclarator,
    ParameterList,
    Parameter,
    ExceptionSpecifier,
    InitDeclarator,
    AsmLabel,

    // Initializers

    EqualsInitializer,
    ParenthesizedInitializer,
    BracedInitializer,
    InitializerList,
    InitializerListItem,
    FieldDesignator,
    ArrayDesignator,

    // Declarations

    SimpleDeclaration,
    FunctionDefinition,
    BlockFunctionBody,
    SpecialFunctionBody,
    ConstructorInitializer,
    MemberInitializer,
    ConditionDeclaration,
    EmptyDeclaration,
    AttributedDeclaration,
    ExtensionDeclaration,
    AccessDeclaration,
    StaticAssertDeclaration,
    AliasDeclaration,
    UsingDeclaration,
    UsingDeclarator,
    UsingDirective,
    UsingEnumDeclaration,
    NamespaceDefinition,
    NamespaceNamePart,
    NamespaceAlias,
    LinkageDeclaration,
    TemplateDeclaration,
    ExplicitInstantiation,
    TemplateParameterList,
    TypeParameter,
    TemplateTemplateParameter,
    RequiresClause,
    ConceptDefinition,
    AsmDeclaration,
    AsmOperand,
    AsmClobber,
    SkippedDeclaration,

    // Modules

    ModuleName,
    ModulePartition,
    GlobalModuleFragment,
    ModuleDeclaration,
    PrivateModuleFragment,
    ImportDeclaration,
    ExportDeclaration,

    // Statements

    CompoundStatement,
    DeclarationStatement,
    AttributedStatement,
    ExpressionStatement,
    IfStatement,
    IfConstevalStatement,
    SwitchStatement,
    WhileStatement,
    DoStatement,
    ForStatement,
    RangeForStatement,
    BreakStatement,
    ContinueStatement,
    GotoStatement,
    IndirectGotoStatement,
    ReturnStatement,
    LabelStatement,
    CaseStatement,
    DefaultStatement,
    TryStatement,
    CatchClause,
    SkippedStatement,

    // Expressions

    LiteralExpression,
    StringLiteralExpression,
    ThisExpression,
    ParenthesizedExpression,
    UnaryExpression,
    PostfixUnaryExpression,
    BinaryExpression,
    AssignmentExpression,
    ConditionalExpression,
    CastExpression,
    CompoundLiteralExpression,
    NamedCastExpression,
    ConstructionExpression,
    CallExpression,
    ElementAccessExpression,
    MemberAccessExpression,
    TypeQueryExpression,
    SizeofPackExpression,
    OffsetofExpression,
    NewExpression,
    DeleteExpression,
    ThrowExpression,
    YieldExpression,
    FoldExpression,
    LambdaExpression,
    LambdaCapture,
    RequiresExpression,
    SimpleRequirement,
    TypeRequirement,
    CompoundRequirement,
    NestedRequirement,
    StatementExpression,
    LabelAddressExpression,
    InvalidExpression,
}
