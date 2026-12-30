using System.Collections.Immutable;

namespace Cnidaria.Cpp;

///<summary>Contains the translation unit and the diagnostics of the lexer and parser</summary>
public sealed class ParseResult(TranslationUnitSyntax root, ImmutableArray<C.SyntaxDiagnostic> diagnostics, bool declaresRiscVVectorIntrinsics = false)
{
    public TranslationUnitSyntax Root { get; } = root;
    public ImmutableArray<C.SyntaxDiagnostic> Diagnostics { get; } = diagnostics;
    public bool DeclaresRiscVVectorIntrinsics { get; } = declaresRiscVVectorIntrinsics;
}

///<summary>Base class for parsed source constructs</summary>
public abstract class SyntaxNode
{
    // Semantic maps key nodes by identity, and a stored hash spares the runtime from assigning each node one
    private static int s_nextHashCode;
    private readonly int _hashCode = s_nextHashCode++;

    public abstract SyntaxKind Kind { get; }

    public sealed override bool Equals(object? obj) => ReferenceEquals(this, obj);

    public sealed override int GetHashCode() => _hashCode;
}

// Translation unit

///<summary>Represents the complete source file</summary>
public sealed class TranslationUnitSyntax(ImmutableArray<DeclarationSyntax> members, SyntaxToken endOfFileToken) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.TranslationUnit;

    public ImmutableArray<DeclarationSyntax> Members { get; } = members;
    public SyntaxToken EndOfFileToken { get; } = endOfFileToken;
}

// Names

///<summary>Base class for names, which also stand for types and templates until they are bound</summary>
public abstract class NameSyntax : ExpressionSyntax;

///<summary>Represents a single identifier</summary>
public sealed class IdentifierNameSyntax(SyntaxToken identifierToken) : NameSyntax
{
    public override SyntaxKind Kind => SyntaxKind.IdentifierName;

    public SyntaxToken IdentifierToken { get; } = identifierToken;
}

///<summary>Represents a name followed by template arguments</summary>
public sealed class TemplateNameSyntax(
    NameSyntax name,
    SyntaxToken lessThanToken,
    ImmutableArray<ExpressionSyntax> arguments,
    SyntaxToken greaterThanToken) : NameSyntax
{
    public override SyntaxKind Kind => SyntaxKind.TemplateName;

    public NameSyntax Name { get; } = name;
    public SyntaxToken LessThanToken { get; } = lessThanToken;
    public ImmutableArray<ExpressionSyntax> Arguments { get; } = arguments;
    public SyntaxToken GreaterThanToken { get; } = greaterThanToken;
}

///<summary>Represents a name looked up in a namespace or class, or in the global namespace when nothing is on the left</summary>
public sealed class QualifiedNameSyntax(
    NameSyntax? left,
    SyntaxToken colonColonToken,
    SyntaxToken? templateKeyword,
    NameSyntax right) : NameSyntax
{
    public override SyntaxKind Kind => SyntaxKind.QualifiedName;

    public NameSyntax? Left { get; } = left;
    public SyntaxToken ColonColonToken { get; } = colonColonToken;
    public SyntaxToken? TemplateKeyword { get; } = templateKeyword;
    public NameSyntax Right { get; } = right;
}

///<summary>Represents a decltype specifier used as a name, in front of '::' for example</summary>
public sealed class DecltypeNameSyntax(DecltypeSpecifierSyntax specifier) : NameSyntax
{
    public override SyntaxKind Kind => SyntaxKind.DecltypeName;

    public DecltypeSpecifierSyntax Specifier { get; } = specifier;
}

///<summary>Represents '~' followed by the name of a type</summary>
public sealed class DestructorNameSyntax(SyntaxToken tildeToken, NameSyntax typeName) : NameSyntax
{
    public override SyntaxKind Kind => SyntaxKind.DestructorName;

    public SyntaxToken TildeToken { get; } = tildeToken;
    public NameSyntax TypeName { get; } = typeName;
}

///<summary>Represents the name of an operator function</summary>
public sealed class OperatorNameSyntax(SyntaxToken operatorKeyword, ImmutableArray<SyntaxToken> operatorTokens) : NameSyntax
{
    public override SyntaxKind Kind => SyntaxKind.OperatorName;

    public SyntaxToken OperatorKeyword { get; } = operatorKeyword;
    public ImmutableArray<SyntaxToken> OperatorTokens { get; } = operatorTokens;
}

///<summary>Represents 'operator' followed by the type a conversion function gives</summary>
public sealed class ConversionFunctionNameSyntax(SyntaxToken operatorKeyword, TypeIdSyntax type) : NameSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ConversionFunctionName;

    public SyntaxToken OperatorKeyword { get; } = operatorKeyword;
    public TypeIdSyntax Type { get; } = type;
}

///<summary>Represents the name of a literal operator</summary>
public sealed class LiteralOperatorNameSyntax(SyntaxToken operatorKeyword, SyntaxToken literalToken, SyntaxToken? suffixToken) : NameSyntax
{
    public override SyntaxKind Kind => SyntaxKind.LiteralOperatorName;

    public SyntaxToken OperatorKeyword { get; } = operatorKeyword;
    public SyntaxToken LiteralToken { get; } = literalToken; // an empty string, which carries the suffix unless a space separates them
    public SyntaxToken? SuffixToken { get; } = suffixToken;
}

// Attributes

///<summary>Base class for every spelling of attributes</summary>
public abstract class AttributeSpecifierSyntax : SpecifierSyntax;

///<summary>Represents attributes in double square brackets</summary>
public sealed class AttributeListSyntax(
    SyntaxToken firstOpenBracketToken,
    SyntaxToken secondOpenBracketToken,
    SyntaxToken? usingKeyword,
    SyntaxToken? namespaceToken,
    SyntaxToken? colonToken,
    ImmutableArray<AttributeSyntax> attributes,
    SyntaxToken firstCloseBracketToken,
    SyntaxToken secondCloseBracketToken) : AttributeSpecifierSyntax
{
    public override SyntaxKind Kind => SyntaxKind.AttributeList;

    public SyntaxToken FirstOpenBracketToken { get; } = firstOpenBracketToken;
    public SyntaxToken SecondOpenBracketToken { get; } = secondOpenBracketToken;
    public SyntaxToken? UsingKeyword { get; } = usingKeyword;
    public SyntaxToken? NamespaceToken { get; } = namespaceToken;
    public SyntaxToken? ColonToken { get; } = colonToken;
    public ImmutableArray<AttributeSyntax> Attributes { get; } = attributes;
    public SyntaxToken FirstCloseBracketToken { get; } = firstCloseBracketToken;
    public SyntaxToken SecondCloseBracketToken { get; } = secondCloseBracketToken;
}

///<summary>Represents an '__attribute__' or '__declspec' specifier</summary>
public sealed class VendorAttributeSyntax(
    SyntaxToken keyword,
    ImmutableArray<SyntaxToken> openParenTokens,
    ImmutableArray<AttributeSyntax> attributes,
    ImmutableArray<SyntaxToken> closeParenTokens) : AttributeSpecifierSyntax
{
    public override SyntaxKind Kind => SyntaxKind.VendorAttribute;

    public SyntaxToken Keyword { get; } = keyword;
    public ImmutableArray<SyntaxToken> OpenParenTokens { get; } = openParenTokens;
    public ImmutableArray<AttributeSyntax> Attributes { get; } = attributes;
    public ImmutableArray<SyntaxToken> CloseParenTokens { get; } = closeParenTokens;
}

///<summary>Represents an alignment given as a type or a constant</summary>
public sealed class AlignasSpecifierSyntax(
    SyntaxToken alignasKeyword,
    SyntaxToken openParenToken,
    ExpressionSyntax operand,
    SyntaxToken closeParenToken) : AttributeSpecifierSyntax
{
    public override SyntaxKind Kind => SyntaxKind.AlignasSpecifier;

    public SyntaxToken AlignasKeyword { get; } = alignasKeyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ExpressionSyntax Operand { get; } = operand;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents one attribute with the unparsed tokens of its arguments</summary>
public sealed class AttributeSyntax(
    SyntaxToken? namespaceToken,
    SyntaxToken? colonColonToken,
    SyntaxToken nameToken,
    ImmutableArray<SyntaxToken> argumentTokens,
    SyntaxToken? ellipsisToken) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.Attribute;

    public SyntaxToken? NamespaceToken { get; } = namespaceToken;
    public SyntaxToken? ColonColonToken { get; } = colonColonToken;
    public SyntaxToken NameToken { get; } = nameToken;
    public ImmutableArray<SyntaxToken> ArgumentTokens { get; } = argumentTokens;
    public SyntaxToken? EllipsisToken { get; } = ellipsisToken;
}

// Specifiers and types

///<summary>Base class for the parts of a specifier sequence</summary>
public abstract class SpecifierSyntax : SyntaxNode;

///<summary>Represents a storage class, qualifier, function specifier or built-in type</summary>
public sealed class KeywordSpecifierSyntax(SyntaxToken keyword) : SpecifierSyntax
{
    public override SyntaxKind Kind => SyntaxKind.KeywordSpecifier;

    public SyntaxToken Keyword { get; } = keyword;
}

///<summary>Represents 'explicit' with an optional condition</summary>
public sealed class ExplicitSpecifierSyntax(
    SyntaxToken explicitKeyword,
    SyntaxToken? openParenToken,
    ExpressionSyntax? condition,
    SyntaxToken? closeParenToken) : SpecifierSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ExplicitSpecifier;

    public SyntaxToken ExplicitKeyword { get; } = explicitKeyword;
    public SyntaxToken? OpenParenToken { get; } = openParenToken;
    public ExpressionSyntax? Condition { get; } = condition;
    public SyntaxToken? CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents a type given by its name</summary>
public sealed class NamedTypeSpecifierSyntax(SyntaxToken? typenameKeyword, NameSyntax name) : SpecifierSyntax
{
    public override SyntaxKind Kind => SyntaxKind.NamedTypeSpecifier;

    public SyntaxToken? TypenameKeyword { get; } = typenameKeyword;
    public NameSyntax Name { get; } = name;
}

///<summary>Represents a placeholder type constrained by a concept</summary>
public sealed class ConstrainedAutoSpecifierSyntax(NameSyntax constraint, SpecifierSyntax placeholder) : SpecifierSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ConstrainedAutoSpecifier;

    public NameSyntax Constraint { get; } = constraint;
    public SpecifierSyntax Placeholder { get; } = placeholder;
}

///<summary>Represents the type of an expression, or 'decltype(auto)' when there is none</summary>
public sealed class DecltypeSpecifierSyntax(
    SyntaxToken decltypeKeyword,
    SyntaxToken openParenToken,
    ExpressionSyntax? expression,
    SyntaxToken? autoKeyword,
    SyntaxToken closeParenToken) : SpecifierSyntax
{
    public override SyntaxKind Kind => SyntaxKind.DecltypeSpecifier;

    public SyntaxToken DecltypeKeyword { get; } = decltypeKeyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ExpressionSyntax? Expression { get; } = expression;
    public SyntaxToken? AutoKeyword { get; } = autoKeyword;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents 'typeof' or a built-in transformation such as '__underlying_type'</summary>
public sealed class TypeOperatorSpecifierSyntax(
    SyntaxToken keyword,
    SyntaxToken openParenToken,
    ExpressionSyntax operand,
    SyntaxToken closeParenToken) : SpecifierSyntax
{
    public override SyntaxKind Kind => SyntaxKind.TypeOperatorSpecifier;

    public SyntaxToken Keyword { get; } = keyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ExpressionSyntax Operand { get; } = operand;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents a class or enumeration named together with its key</summary>
public sealed class ElaboratedTypeSpecifierSyntax(SyntaxToken keyword, ImmutableArray<AttributeSpecifierSyntax> attributes, NameSyntax name) : SpecifierSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ElaboratedTypeSpecifier;

    public SyntaxToken Keyword { get; } = keyword;
    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
    public NameSyntax Name { get; } = name;
}

///<summary>Represents the definition of a class, struct or union</summary>
public sealed class ClassSpecifierSyntax(
    SyntaxToken keyword,
    ImmutableArray<AttributeSpecifierSyntax> attributes,
    NameSyntax? name,
    SyntaxToken? finalKeyword,
    SyntaxToken? colonToken,
    ImmutableArray<BaseSpecifierSyntax> bases,
    SyntaxToken openBraceToken,
    ImmutableArray<DeclarationSyntax> members,
    SyntaxToken closeBraceToken) : SpecifierSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ClassSpecifier;

    public SyntaxToken Keyword { get; } = keyword;
    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
    public NameSyntax? Name { get; } = name;
    public SyntaxToken? FinalKeyword { get; } = finalKeyword;
    public SyntaxToken? ColonToken { get; } = colonToken;
    public ImmutableArray<BaseSpecifierSyntax> Bases { get; } = bases;
    public SyntaxToken OpenBraceToken { get; } = openBraceToken;
    public ImmutableArray<DeclarationSyntax> Members { get; } = members;
    public SyntaxToken CloseBraceToken { get; } = closeBraceToken;
}

///<summary>Represents one base class</summary>
public sealed class BaseSpecifierSyntax(
    ImmutableArray<AttributeSpecifierSyntax> attributes,
    ImmutableArray<SyntaxToken> modifiers,
    NameSyntax name,
    SyntaxToken? ellipsisToken) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.BaseSpecifier;

    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
    public ImmutableArray<SyntaxToken> Modifiers { get; } = modifiers; // 'virtual' and an access keyword, in either order
    public NameSyntax Name { get; } = name;
    public SyntaxToken? EllipsisToken { get; } = ellipsisToken;
}

///<summary>Represents the definition of an enumeration, or its opaque declaration when it has no body</summary>
public sealed class EnumSpecifierSyntax(
    SyntaxToken enumKeyword,
    SyntaxToken? classKeyword,
    ImmutableArray<AttributeSpecifierSyntax> attributes,
    NameSyntax? name,
    SyntaxToken? colonToken,
    TypeIdSyntax? underlyingType,
    SyntaxToken? openBraceToken,
    ImmutableArray<EnumeratorSyntax> enumerators,
    SyntaxToken? closeBraceToken) : SpecifierSyntax
{
    public override SyntaxKind Kind => SyntaxKind.EnumSpecifier;

    public SyntaxToken EnumKeyword { get; } = enumKeyword;
    public SyntaxToken? ClassKeyword { get; } = classKeyword;
    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
    public NameSyntax? Name { get; } = name;
    public SyntaxToken? ColonToken { get; } = colonToken;
    public TypeIdSyntax? UnderlyingType { get; } = underlyingType;
    public SyntaxToken? OpenBraceToken { get; } = openBraceToken;
    public ImmutableArray<EnumeratorSyntax> Enumerators { get; } = enumerators;
    public SyntaxToken? CloseBraceToken { get; } = closeBraceToken;
}

///<summary>Represents one enumerator</summary>
public sealed class EnumeratorSyntax(
    SyntaxToken identifierToken,
    ImmutableArray<AttributeSpecifierSyntax> attributes,
    SyntaxToken? equalsToken,
    ExpressionSyntax? value) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.Enumerator;

    public SyntaxToken IdentifierToken { get; } = identifierToken;
    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
    public SyntaxToken? EqualsToken { get; } = equalsToken;
    public ExpressionSyntax? Value { get; } = value;
}

///<summary>Represents a type without a declared name</summary>
public sealed class TypeIdSyntax(ImmutableArray<SpecifierSyntax> specifiers, DeclaratorSyntax? declarator) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.TypeId;

    public ImmutableArray<SpecifierSyntax> Specifiers { get; } = specifiers;
    public DeclaratorSyntax? Declarator { get; } = declarator;
}

///<summary>Represents a type or expression followed by an ellipsis</summary>
public sealed class PackExpansionSyntax(ExpressionSyntax pattern, SyntaxToken ellipsisToken) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.PackExpansion;

    public ExpressionSyntax Pattern { get; } = pattern;
    public SyntaxToken EllipsisToken { get; } = ellipsisToken;
}

// Declarators

///<summary>Base class for declarators, each holding the one it modifies</summary>
public abstract class DeclaratorSyntax : SyntaxNode;

///<summary>Represents the declared name</summary>
public sealed class NameDeclaratorSyntax(NameSyntax name, ImmutableArray<AttributeSpecifierSyntax> attributes) : DeclaratorSyntax
{
    public override SyntaxKind Kind => SyntaxKind.NameDeclarator;

    public NameSyntax Name { get; } = name;
    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
}

///<summary>Represents a pointer, reference or pointer to member</summary>
public sealed class PointerDeclaratorSyntax(
    NameSyntax? className,
    SyntaxToken? colonColonToken,
    SyntaxToken operatorToken,
    ImmutableArray<AttributeSpecifierSyntax> attributes,
    ImmutableArray<SyntaxToken> qualifiers,
    DeclaratorSyntax? declarator) : DeclaratorSyntax
{
    public override SyntaxKind Kind => SyntaxKind.PointerDeclarator;

    public NameSyntax? ClassName { get; } = className;
    public SyntaxToken? ColonColonToken { get; } = colonColonToken;
    public SyntaxToken OperatorToken { get; } = operatorToken; // '*', '&' or '&&'
    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
    public ImmutableArray<SyntaxToken> Qualifiers { get; } = qualifiers;
    public DeclaratorSyntax? Declarator { get; } = declarator;
}

///<summary>Represents an ellipsis in front of the name of a pack</summary>
public sealed class PackDeclaratorSyntax(SyntaxToken ellipsisToken, DeclaratorSyntax? declarator) : DeclaratorSyntax
{
    public override SyntaxKind Kind => SyntaxKind.PackDeclarator;

    public SyntaxToken EllipsisToken { get; } = ellipsisToken;
    public DeclaratorSyntax? Declarator { get; } = declarator;
}

///<summary>Represents a declarator enclosed in parentheses</summary>
public sealed class ParenthesizedDeclaratorSyntax(
    SyntaxToken openParenToken,
    ImmutableArray<AttributeSpecifierSyntax> attributes,
    DeclaratorSyntax declarator,
    SyntaxToken closeParenToken) : DeclaratorSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ParenthesizedDeclarator;

    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
    public DeclaratorSyntax Declarator { get; } = declarator;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents an array with an optional bound</summary>
public sealed class ArrayDeclaratorSyntax(
    DeclaratorSyntax? declarator,
    SyntaxToken openBracketToken,
    ImmutableArray<SyntaxToken> qualifiers,
    ExpressionSyntax? size,
    SyntaxToken closeBracketToken,
    ImmutableArray<AttributeSpecifierSyntax> attributes) : DeclaratorSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ArrayDeclarator;

    public DeclaratorSyntax? Declarator { get; } = declarator;
    public SyntaxToken OpenBracketToken { get; } = openBracketToken;
    public ImmutableArray<SyntaxToken> Qualifiers { get; } = qualifiers; // 'restrict', 'static' and others that C allows in a parameter
    public ExpressionSyntax? Size { get; } = size;
    public SyntaxToken CloseBracketToken { get; } = closeBracketToken;
    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
}

///<summary>Represents a function with everything that follows its parameters</summary>
public sealed class FunctionDeclaratorSyntax(
    DeclaratorSyntax? declarator,
    ParameterListSyntax parameterList,
    ImmutableArray<SyntaxToken> qualifiers,
    ExceptionSpecifierSyntax? exceptionSpecifier,
    ImmutableArray<AttributeSpecifierSyntax> attributes,
    SyntaxToken? arrowToken,
    TypeIdSyntax? returnType) : DeclaratorSyntax
{
    public override SyntaxKind Kind => SyntaxKind.FunctionDeclarator;

    public DeclaratorSyntax? Declarator { get; } = declarator;
    public ParameterListSyntax ParameterList { get; } = parameterList;
    public ImmutableArray<SyntaxToken> Qualifiers { get; } = qualifiers; // 'const', 'volatile', '__restrict', '&' and '&&'
    public ExceptionSpecifierSyntax? ExceptionSpecifier { get; } = exceptionSpecifier;
    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
    public SyntaxToken? ArrowToken { get; } = arrowToken;
    public TypeIdSyntax? ReturnType { get; } = returnType;
}

///<summary>Represents the names a structured binding declares</summary>
public sealed class StructuredBindingDeclaratorSyntax(
    SyntaxToken openBracketToken,
    ImmutableArray<NameDeclaratorSyntax> names,
    SyntaxToken closeBracketToken,
    ImmutableArray<AttributeSpecifierSyntax> attributes) : DeclaratorSyntax
{
    public override SyntaxKind Kind => SyntaxKind.StructuredBindingDeclarator;

    public SyntaxToken OpenBracketToken { get; } = openBracketToken;
    public ImmutableArray<NameDeclaratorSyntax> Names { get; } = names;
    public SyntaxToken CloseBracketToken { get; } = closeBracketToken;
    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
}

///<summary>Represents the parameters of a function</summary>
public sealed class ParameterListSyntax(
    SyntaxToken openParenToken,
    ImmutableArray<ParameterSyntax> parameters,
    SyntaxToken? ellipsisToken,
    SyntaxToken closeParenToken) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.ParameterList;

    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ImmutableArray<ParameterSyntax> Parameters { get; } = parameters;
    public SyntaxToken? EllipsisToken { get; } = ellipsisToken;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents a function parameter or a template parameter that is not a type</summary>
public sealed class ParameterSyntax(
    SyntaxToken? thisKeyword,
    ImmutableArray<SpecifierSyntax> specifiers,
    DeclaratorSyntax? declarator,
    EqualsInitializerSyntax? @default) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.Parameter;

    public SyntaxToken? ThisKeyword { get; } = thisKeyword;
    public ImmutableArray<SpecifierSyntax> Specifiers { get; } = specifiers;
    public DeclaratorSyntax? Declarator { get; } = declarator;
    public EqualsInitializerSyntax? Default { get; } = @default;
}

///<summary>Represents 'noexcept' or 'throw' with its operands</summary>
public sealed class ExceptionSpecifierSyntax(
    SyntaxToken keyword,
    SyntaxToken? openParenToken,
    ImmutableArray<ExpressionSyntax> operands,
    SyntaxToken? closeParenToken) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.ExceptionSpecifier;

    public SyntaxToken Keyword { get; } = keyword;
    public SyntaxToken? OpenParenToken { get; } = openParenToken;
    public ImmutableArray<ExpressionSyntax> Operands { get; } = operands;
    public SyntaxToken? CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents a declarator and what follows it in a declaration</summary>
public sealed class InitDeclaratorSyntax(
    DeclaratorSyntax? declarator,
    RequiresClauseSyntax? requiresClause,
    ImmutableArray<SyntaxToken> virtualSpecifiers,
    AsmLabelSyntax? asmLabel,
    ImmutableArray<AttributeSpecifierSyntax> attributes,
    SyntaxToken? colonToken,
    ExpressionSyntax? bitFieldWidth,
    InitializerSyntax? initializer) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.InitDeclarator;

    public DeclaratorSyntax? Declarator { get; } = declarator;
    public RequiresClauseSyntax? RequiresClause { get; } = requiresClause;
    public ImmutableArray<SyntaxToken> VirtualSpecifiers { get; } = virtualSpecifiers; // 'override' and 'final'
    public AsmLabelSyntax? AsmLabel { get; } = asmLabel;
    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
    public SyntaxToken? ColonToken { get; } = colonToken;
    public ExpressionSyntax? BitFieldWidth { get; } = bitFieldWidth;
    public InitializerSyntax? Initializer { get; } = initializer;
}

///<summary>Represents the assembly name of a declared entity</summary>
public sealed class AsmLabelSyntax(
    SyntaxToken asmKeyword,
    SyntaxToken openParenToken,
    ImmutableArray<SyntaxToken> stringLiteralTokens,
    SyntaxToken closeParenToken) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.AsmLabel;

    public SyntaxToken AsmKeyword { get; } = asmKeyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ImmutableArray<SyntaxToken> StringLiteralTokens { get; } = stringLiteralTokens;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

// Initializers

///<summary>Base class for the initializer of a variable, member or new expression</summary>
public abstract class InitializerSyntax : SyntaxNode;

///<summary>Represents '=' followed by an expression or a braced list</summary>
public sealed class EqualsInitializerSyntax(SyntaxToken equalsToken, ExpressionSyntax value) : InitializerSyntax
{
    public override SyntaxKind Kind => SyntaxKind.EqualsInitializer;

    public SyntaxToken EqualsToken { get; } = equalsToken;
    public ExpressionSyntax Value { get; } = value;
}

///<summary>Represents arguments in parentheses</summary>
public sealed class ParenthesizedInitializerSyntax(SyntaxToken openParenToken, ImmutableArray<ExpressionSyntax> arguments, SyntaxToken closeParenToken) : InitializerSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ParenthesizedInitializer;

    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ImmutableArray<ExpressionSyntax> Arguments { get; } = arguments;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents a braced list directly after the declarator</summary>
public sealed class BracedInitializerSyntax(InitializerListSyntax list) : InitializerSyntax
{
    public override SyntaxKind Kind => SyntaxKind.BracedInitializer;

    public InitializerListSyntax List { get; } = list;
}

///<summary>Represents a brace-delimited initializer list</summary>
public sealed class InitializerListSyntax(
    SyntaxToken openBraceToken,
    ImmutableArray<InitializerListItemSyntax> items,
    SyntaxToken closeBraceToken) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.InitializerList;

    public SyntaxToken OpenBraceToken { get; } = openBraceToken;
    public ImmutableArray<InitializerListItemSyntax> Items { get; } = items;
    public SyntaxToken CloseBraceToken { get; } = closeBraceToken;
}

///<summary>Represents one initializer with optional designators</summary>
public sealed class InitializerListItemSyntax(ImmutableArray<DesignatorSyntax> designators, SyntaxToken? equalsToken, ExpressionSyntax value) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.InitializerListItem;

    public ImmutableArray<DesignatorSyntax> Designators { get; } = designators;
    public SyntaxToken? EqualsToken { get; } = equalsToken;
    public ExpressionSyntax Value { get; } = value;
}

///<summary>Base class for field and array designators in an initializer list</summary>
public abstract class DesignatorSyntax : SyntaxNode;

///<summary>Represents a '.field' initializer designator</summary>
public sealed class FieldDesignatorSyntax(SyntaxToken dotToken, SyntaxToken nameToken) : DesignatorSyntax
{
    public override SyntaxKind Kind => SyntaxKind.FieldDesignator;

    public SyntaxToken DotToken { get; } = dotToken;
    public SyntaxToken NameToken { get; } = nameToken;
}

///<summary>Represents a bracketed index initializer designator</summary>
public sealed class ArrayDesignatorSyntax(SyntaxToken openBracketToken, ExpressionSyntax index, SyntaxToken closeBracketToken) : DesignatorSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ArrayDesignator;

    public SyntaxToken OpenBracketToken { get; } = openBracketToken;
    public ExpressionSyntax Index { get; } = index;
    public SyntaxToken CloseBracketToken { get; } = closeBracketToken;
}

// Declarations

///<summary>Base class for declarations</summary>
public abstract class DeclarationSyntax : SyntaxNode;

///<summary>Represents specifiers followed by init declarators</summary>
public sealed class SimpleDeclarationSyntax(
    ImmutableArray<SpecifierSyntax> specifiers,
    ImmutableArray<InitDeclaratorSyntax> declarators,
    SyntaxToken semicolonToken) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.SimpleDeclaration;

    public ImmutableArray<SpecifierSyntax> Specifiers { get; } = specifiers;
    public ImmutableArray<InitDeclaratorSyntax> Declarators { get; } = declarators;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents specifiers, a function declarator and its body</summary>
public sealed class FunctionDefinitionSyntax(
    ImmutableArray<SpecifierSyntax> specifiers,
    InitDeclaratorSyntax declarator,
    FunctionBodySyntax body) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.FunctionDefinition;

    public ImmutableArray<SpecifierSyntax> Specifiers { get; } = specifiers;
    public InitDeclaratorSyntax Declarator { get; } = declarator;
    public FunctionBodySyntax Body { get; } = body;
}

///<summary>Base class for the forms of a function body</summary>
public abstract class FunctionBodySyntax : SyntaxNode;

///<summary>Represents a compound statement, with handlers when the whole function is a try block</summary>
public sealed class BlockFunctionBodySyntax(
    SyntaxToken? tryKeyword,
    ConstructorInitializerSyntax? initializer,
    CompoundStatementSyntax statement,
    ImmutableArray<CatchClauseSyntax> handlers) : FunctionBodySyntax
{
    public override SyntaxKind Kind => SyntaxKind.BlockFunctionBody;

    public SyntaxToken? TryKeyword { get; } = tryKeyword;
    public ConstructorInitializerSyntax? Initializer { get; } = initializer;
    public CompoundStatementSyntax Statement { get; } = statement;
    public ImmutableArray<CatchClauseSyntax> Handlers { get; } = handlers;
}

///<summary>Represents '= default' or '= delete'</summary>
public sealed class SpecialFunctionBodySyntax(SyntaxToken equalsToken, SyntaxToken keyword, SyntaxToken semicolonToken) : FunctionBodySyntax
{
    public override SyntaxKind Kind => SyntaxKind.SpecialFunctionBody;

    public SyntaxToken EqualsToken { get; } = equalsToken;
    public SyntaxToken Keyword { get; } = keyword;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents the member initializers of a constructor</summary>
public sealed class ConstructorInitializerSyntax(SyntaxToken colonToken, ImmutableArray<MemberInitializerSyntax> initializers) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.ConstructorInitializer;

    public SyntaxToken ColonToken { get; } = colonToken;
    public ImmutableArray<MemberInitializerSyntax> Initializers { get; } = initializers;
}

///<summary>Represents the initializer of one member or base class</summary>
public sealed class MemberInitializerSyntax(NameSyntax name, InitializerSyntax initializer, SyntaxToken? ellipsisToken) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.MemberInitializer;

    public NameSyntax Name { get; } = name;
    public InitializerSyntax Initializer { get; } = initializer;
    public SyntaxToken? EllipsisToken { get; } = ellipsisToken;
}

///<summary>Represents the declaration in a condition or in a range-based for loop</summary>
public sealed class ConditionDeclarationSyntax(ImmutableArray<SpecifierSyntax> specifiers, InitDeclaratorSyntax declarator) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ConditionDeclaration;

    public ImmutableArray<SpecifierSyntax> Specifiers { get; } = specifiers;
    public InitDeclaratorSyntax Declarator { get; } = declarator;
}

///<summary>Represents a lone semicolon</summary>
public sealed class EmptyDeclarationSyntax(SyntaxToken semicolonToken) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.EmptyDeclaration;

    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents attributes in front of a declaration that has no specifiers</summary>
public sealed class AttributedDeclarationSyntax(ImmutableArray<AttributeSpecifierSyntax> attributes, DeclarationSyntax declaration) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.AttributedDeclaration;

    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
    public DeclarationSyntax Declaration { get; } = declaration;
}

///<summary>Represents '__extension__' in front of a declaration that has no specifiers</summary>
public sealed class ExtensionDeclarationSyntax(SyntaxToken extensionKeyword, DeclarationSyntax declaration) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ExtensionDeclaration;

    public SyntaxToken ExtensionKeyword { get; } = extensionKeyword;
    public DeclarationSyntax Declaration { get; } = declaration;
}

///<summary>Represents an access label among class members</summary>
public sealed class AccessDeclarationSyntax(SyntaxToken keyword, SyntaxToken colonToken) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.AccessDeclaration;

    public SyntaxToken Keyword { get; } = keyword;
    public SyntaxToken ColonToken { get; } = colonToken;
}

///<summary>Represents a static assertion with an optional message expression</summary>
public sealed class StaticAssertDeclarationSyntax(
    SyntaxToken staticAssertKeyword,
    SyntaxToken openParenToken,
    ExpressionSyntax condition,
    SyntaxToken? commaToken,
    ExpressionSyntax? message,
    SyntaxToken closeParenToken,
    SyntaxToken semicolonToken) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.StaticAssertDeclaration;

    public SyntaxToken StaticAssertKeyword { get; } = staticAssertKeyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ExpressionSyntax Condition { get; } = condition;
    public SyntaxToken? CommaToken { get; } = commaToken;
    public ExpressionSyntax? Message { get; } = message;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents a type alias</summary>
public sealed class AliasDeclarationSyntax(
    SyntaxToken usingKeyword,
    SyntaxToken identifierToken,
    ImmutableArray<AttributeSpecifierSyntax> attributes,
    SyntaxToken equalsToken,
    TypeIdSyntax type,
    SyntaxToken semicolonToken) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.AliasDeclaration;

    public SyntaxToken UsingKeyword { get; } = usingKeyword;
    public SyntaxToken IdentifierToken { get; } = identifierToken;
    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
    public SyntaxToken EqualsToken { get; } = equalsToken;
    public TypeIdSyntax Type { get; } = type;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents names brought in from other scopes</summary>
public sealed class UsingDeclarationSyntax(
    SyntaxToken usingKeyword,
    ImmutableArray<UsingDeclaratorSyntax> declarators,
    SyntaxToken semicolonToken) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.UsingDeclaration;

    public SyntaxToken UsingKeyword { get; } = usingKeyword;
    public ImmutableArray<UsingDeclaratorSyntax> Declarators { get; } = declarators;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents one name of a using declaration</summary>
public sealed class UsingDeclaratorSyntax(
    SyntaxToken? typenameKeyword,
    NameSyntax name,
    SyntaxToken? ellipsisToken,
    ImmutableArray<AttributeSpecifierSyntax> attributes) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.UsingDeclarator;

    public SyntaxToken? TypenameKeyword { get; } = typenameKeyword;
    public NameSyntax Name { get; } = name;
    public SyntaxToken? EllipsisToken { get; } = ellipsisToken;
    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
}

///<summary>Represents 'using namespace'</summary>
public sealed class UsingDirectiveSyntax(
    SyntaxToken usingKeyword,
    SyntaxToken namespaceKeyword,
    NameSyntax name,
    ImmutableArray<AttributeSpecifierSyntax> attributes,
    SyntaxToken semicolonToken) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.UsingDirective;

    public SyntaxToken UsingKeyword { get; } = usingKeyword;
    public SyntaxToken NamespaceKeyword { get; } = namespaceKeyword;
    public NameSyntax Name { get; } = name;
    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents the enumerators of an enumeration brought into scope</summary>
public sealed class UsingEnumDeclarationSyntax(
    SyntaxToken usingKeyword,
    SyntaxToken enumKeyword,
    NameSyntax name,
    SyntaxToken semicolonToken) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.UsingEnumDeclaration;

    public SyntaxToken UsingKeyword { get; } = usingKeyword;
    public SyntaxToken EnumKeyword { get; } = enumKeyword;
    public NameSyntax Name { get; } = name;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents a namespace and its members</summary>
public sealed class NamespaceDefinitionSyntax(
    SyntaxToken? inlineKeyword,
    SyntaxToken namespaceKeyword,
    ImmutableArray<AttributeSpecifierSyntax> attributes,
    ImmutableArray<NamespaceNamePartSyntax> nameParts,
    ImmutableArray<AttributeSpecifierSyntax> trailingAttributes,
    SyntaxToken openBraceToken,
    ImmutableArray<DeclarationSyntax> members,
    SyntaxToken closeBraceToken) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.NamespaceDefinition;

    public SyntaxToken? InlineKeyword { get; } = inlineKeyword;
    public SyntaxToken NamespaceKeyword { get; } = namespaceKeyword;
    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
    public ImmutableArray<NamespaceNamePartSyntax> NameParts { get; } = nameParts; // empty when it has no name
    public ImmutableArray<AttributeSpecifierSyntax> TrailingAttributes { get; } = trailingAttributes;
    public SyntaxToken OpenBraceToken { get; } = openBraceToken;
    public ImmutableArray<DeclarationSyntax> Members { get; } = members;
    public SyntaxToken CloseBraceToken { get; } = closeBraceToken;
}

///<summary>Represents one component of the name in a namespace definition</summary>
public sealed class NamespaceNamePartSyntax(SyntaxToken? colonColonToken, SyntaxToken? inlineKeyword, SyntaxToken identifierToken) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.NamespaceNamePart;

    public SyntaxToken? ColonColonToken { get; } = colonColonToken;
    public SyntaxToken? InlineKeyword { get; } = inlineKeyword;
    public SyntaxToken IdentifierToken { get; } = identifierToken;
}

///<summary>Represents another name for a namespace</summary>
public sealed class NamespaceAliasSyntax(
    SyntaxToken namespaceKeyword,
    SyntaxToken identifierToken,
    SyntaxToken equalsToken,
    NameSyntax name,
    SyntaxToken semicolonToken) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.NamespaceAlias;

    public SyntaxToken NamespaceKeyword { get; } = namespaceKeyword;
    public SyntaxToken IdentifierToken { get; } = identifierToken;
    public SyntaxToken EqualsToken { get; } = equalsToken;
    public NameSyntax Name { get; } = name;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents a language linkage given to one declaration or to those in braces</summary>
public sealed class LinkageDeclarationSyntax(
    SyntaxToken externKeyword,
    SyntaxToken languageToken,
    SyntaxToken? openBraceToken,
    ImmutableArray<DeclarationSyntax> members,
    SyntaxToken? closeBraceToken) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.LinkageDeclaration;

    public SyntaxToken ExternKeyword { get; } = externKeyword;
    public SyntaxToken LanguageToken { get; } = languageToken;
    public SyntaxToken? OpenBraceToken { get; } = openBraceToken;
    public ImmutableArray<DeclarationSyntax> Members { get; } = members;
    public SyntaxToken? CloseBraceToken { get; } = closeBraceToken;
}

///<summary>Represents a template, or an explicit specialization when it has no parameters</summary>
public sealed class TemplateDeclarationSyntax(
    SyntaxToken templateKeyword,
    TemplateParameterListSyntax parameterList,
    RequiresClauseSyntax? requiresClause,
    DeclarationSyntax declaration) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.TemplateDeclaration;

    public SyntaxToken TemplateKeyword { get; } = templateKeyword;
    public TemplateParameterListSyntax ParameterList { get; } = parameterList;
    public RequiresClauseSyntax? RequiresClause { get; } = requiresClause;
    public DeclarationSyntax Declaration { get; } = declaration;
}

///<summary>Represents an explicit instantiation or its declaration</summary>
public sealed class ExplicitInstantiationSyntax(SyntaxToken? externKeyword, SyntaxToken templateKeyword, DeclarationSyntax declaration) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ExplicitInstantiation;

    public SyntaxToken? ExternKeyword { get; } = externKeyword;
    public SyntaxToken TemplateKeyword { get; } = templateKeyword;
    public DeclarationSyntax Declaration { get; } = declaration;
}

///<summary>Represents the parameters of a template or generic lambda</summary>
public sealed class TemplateParameterListSyntax(SyntaxToken lessThanToken, ImmutableArray<SyntaxNode> parameters, SyntaxToken greaterThanToken) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.TemplateParameterList;

    public SyntaxToken LessThanToken { get; } = lessThanToken;
    public ImmutableArray<SyntaxNode> Parameters { get; } = parameters; // type and template parameters, or Parameter for the rest
    public SyntaxToken GreaterThanToken { get; } = greaterThanToken;
}

///<summary>Represents a template parameter that is a type</summary>
public sealed class TypeParameterSyntax(
    SyntaxToken? keyword,
    NameSyntax? constraint,
    SyntaxToken? ellipsisToken,
    SyntaxToken? identifierToken,
    SyntaxToken? equalsToken,
    TypeIdSyntax? @default) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.TypeParameter;

    public SyntaxToken? Keyword { get; } = keyword; // 'typename' or 'class'
    public NameSyntax? Constraint { get; } = constraint;
    public SyntaxToken? EllipsisToken { get; } = ellipsisToken;
    public SyntaxToken? IdentifierToken { get; } = identifierToken;
    public SyntaxToken? EqualsToken { get; } = equalsToken;
    public TypeIdSyntax? Default { get; } = @default;
}

///<summary>Represents a template parameter that is a template</summary>
public sealed class TemplateTemplateParameterSyntax(
    SyntaxToken templateKeyword,
    TemplateParameterListSyntax parameterList,
    RequiresClauseSyntax? requiresClause,
    SyntaxToken keyword,
    SyntaxToken? ellipsisToken,
    SyntaxToken? identifierToken,
    SyntaxToken? equalsToken,
    ExpressionSyntax? @default) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.TemplateTemplateParameter;

    public SyntaxToken TemplateKeyword { get; } = templateKeyword;
    public TemplateParameterListSyntax ParameterList { get; } = parameterList;
    public RequiresClauseSyntax? RequiresClause { get; } = requiresClause;
    public SyntaxToken Keyword { get; } = keyword;
    public SyntaxToken? EllipsisToken { get; } = ellipsisToken;
    public SyntaxToken? IdentifierToken { get; } = identifierToken;
    public SyntaxToken? EqualsToken { get; } = equalsToken;
    public ExpressionSyntax? Default { get; } = @default;
}

///<summary>Represents the constraint on a template or function</summary>
public sealed class RequiresClauseSyntax(SyntaxToken requiresKeyword, ExpressionSyntax constraint) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.RequiresClause;

    public SyntaxToken RequiresKeyword { get; } = requiresKeyword;
    public ExpressionSyntax Constraint { get; } = constraint;
}

///<summary>Represents a named constraint</summary>
public sealed class ConceptDefinitionSyntax(
    SyntaxToken conceptKeyword,
    SyntaxToken identifierToken,
    ImmutableArray<AttributeSpecifierSyntax> attributes,
    SyntaxToken equalsToken,
    ExpressionSyntax constraint,
    SyntaxToken semicolonToken) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ConceptDefinition;

    public SyntaxToken ConceptKeyword { get; } = conceptKeyword;
    public SyntaxToken IdentifierToken { get; } = identifierToken;
    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
    public SyntaxToken EqualsToken { get; } = equalsToken;
    public ExpressionSyntax Constraint { get; } = constraint;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents basic or extended assembly including operands, clobbers and goto labels</summary>
public sealed class AsmDeclarationSyntax(
    SyntaxToken asmKeyword,
    ImmutableArray<SyntaxToken> qualifiers,
    SyntaxToken openParenToken,
    ImmutableArray<SyntaxToken> stringLiteralTokens,
    ImmutableArray<AsmOperandSyntax> outputOperands,
    ImmutableArray<AsmOperandSyntax> inputOperands,
    ImmutableArray<AsmClobberSyntax> clobbers,
    ImmutableArray<SyntaxToken> gotoLabelTokens,
    SyntaxToken closeParenToken,
    SyntaxToken semicolonToken) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.AsmDeclaration;

    public SyntaxToken AsmKeyword { get; } = asmKeyword;
    public ImmutableArray<SyntaxToken> Qualifiers { get; } = qualifiers;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ImmutableArray<SyntaxToken> StringLiteralTokens { get; } = stringLiteralTokens;
    public ImmutableArray<AsmOperandSyntax> OutputOperands { get; } = outputOperands;
    public ImmutableArray<AsmOperandSyntax> InputOperands { get; } = inputOperands;
    public ImmutableArray<AsmClobberSyntax> Clobbers { get; } = clobbers;
    public ImmutableArray<SyntaxToken> GotoLabelTokens { get; } = gotoLabelTokens;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents one named or unnamed assembly operand with constraint and expression</summary>
public sealed class AsmOperandSyntax(
    SyntaxToken? openBracketToken,
    SyntaxToken? nameToken,
    SyntaxToken? closeBracketToken,
    ImmutableArray<SyntaxToken> constraintLiteralTokens,
    SyntaxToken openParenToken,
    ExpressionSyntax expression,
    SyntaxToken closeParenToken) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.AsmOperand;

    public SyntaxToken? OpenBracketToken { get; } = openBracketToken;
    public SyntaxToken? NameToken { get; } = nameToken;
    public SyntaxToken? CloseBracketToken { get; } = closeBracketToken;
    public ImmutableArray<SyntaxToken> ConstraintLiteralTokens { get; } = constraintLiteralTokens;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents one assembly clobber name assembled from adjacent string literals</summary>
public sealed class AsmClobberSyntax(ImmutableArray<SyntaxToken> stringLiteralTokens) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.AsmClobber;

    public ImmutableArray<SyntaxToken> StringLiteralTokens { get; } = stringLiteralTokens;
}

///<summary>Preserves tokens skipped while recovering</summary>
public sealed class SkippedDeclarationSyntax(ImmutableArray<SyntaxToken> tokens) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.SkippedDeclaration;

    public ImmutableArray<SyntaxToken> Tokens { get; } = tokens;
}

// Modules

///<summary>Represents identifiers separated by dots</summary>
public sealed class ModuleNameSyntax(ImmutableArray<SyntaxToken> tokens) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.ModuleName;

    public ImmutableArray<SyntaxToken> Tokens { get; } = tokens;
}

///<summary>Represents the partition of a module</summary>
public sealed class ModulePartitionSyntax(SyntaxToken colonToken, ModuleNameSyntax name) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.ModulePartition;

    public SyntaxToken ColonToken { get; } = colonToken;
    public ModuleNameSyntax Name { get; } = name;
}

///<summary>Represents 'module;', which starts the global module fragment</summary>
public sealed class GlobalModuleFragmentSyntax(SyntaxToken moduleKeyword, SyntaxToken semicolonToken) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.GlobalModuleFragment;

    public SyntaxToken ModuleKeyword { get; } = moduleKeyword;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents the module a translation unit belongs to</summary>
public sealed class ModuleDeclarationSyntax(
    SyntaxToken? exportKeyword,
    SyntaxToken moduleKeyword,
    ModuleNameSyntax name,
    ModulePartitionSyntax? partition,
    ImmutableArray<AttributeSpecifierSyntax> attributes,
    SyntaxToken semicolonToken) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ModuleDeclaration;

    public SyntaxToken? ExportKeyword { get; } = exportKeyword;
    public SyntaxToken ModuleKeyword { get; } = moduleKeyword;
    public ModuleNameSyntax Name { get; } = name;
    public ModulePartitionSyntax? Partition { get; } = partition;
    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents 'module :private;', which starts the private module fragment</summary>
public sealed class PrivateModuleFragmentSyntax(
    SyntaxToken moduleKeyword,
    SyntaxToken colonToken,
    SyntaxToken privateKeyword,
    SyntaxToken semicolonToken) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.PrivateModuleFragment;

    public SyntaxToken ModuleKeyword { get; } = moduleKeyword;
    public SyntaxToken ColonToken { get; } = colonToken;
    public SyntaxToken PrivateKeyword { get; } = privateKeyword;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents an imported module, partition or header</summary>
public sealed class ImportDeclarationSyntax(
    SyntaxToken? exportKeyword,
    SyntaxToken importKeyword,
    ModuleNameSyntax? name,
    ModulePartitionSyntax? partition,
    SyntaxToken? headerToken,
    ImmutableArray<AttributeSpecifierSyntax> attributes,
    SyntaxToken semicolonToken) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ImportDeclaration;

    public SyntaxToken? ExportKeyword { get; } = exportKeyword;
    public SyntaxToken ImportKeyword { get; } = importKeyword;
    public ModuleNameSyntax? Name { get; } = name;
    public ModulePartitionSyntax? Partition { get; } = partition;
    public SyntaxToken? HeaderToken { get; } = headerToken;
    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents one exported declaration or those in braces</summary>
public sealed class ExportDeclarationSyntax(
    SyntaxToken exportKeyword,
    SyntaxToken? openBraceToken,
    ImmutableArray<DeclarationSyntax> members,
    SyntaxToken? closeBraceToken) : DeclarationSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ExportDeclaration;

    public SyntaxToken ExportKeyword { get; } = exportKeyword;
    public SyntaxToken? OpenBraceToken { get; } = openBraceToken;
    public ImmutableArray<DeclarationSyntax> Members { get; } = members;
    public SyntaxToken? CloseBraceToken { get; } = closeBraceToken;
}

// Statements

///<summary>Base class for statements</summary>
public abstract class StatementSyntax : SyntaxNode;

///<summary>Represents a brace-delimited sequence of statements</summary>
public sealed class CompoundStatementSyntax(SyntaxToken openBraceToken, ImmutableArray<StatementSyntax> statements, SyntaxToken closeBraceToken) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.CompoundStatement;

    public SyntaxToken OpenBraceToken { get; } = openBraceToken;
    public ImmutableArray<StatementSyntax> Statements { get; } = statements;
    public SyntaxToken CloseBraceToken { get; } = closeBraceToken;
}

///<summary>Represents a declaration in a block</summary>
public sealed class DeclarationStatementSyntax(DeclarationSyntax declaration) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.DeclarationStatement;

    public DeclarationSyntax Declaration { get; } = declaration;
}

///<summary>Represents attributes in front of a statement</summary>
public sealed class AttributedStatementSyntax(ImmutableArray<AttributeSpecifierSyntax> attributes, StatementSyntax statement) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.AttributedStatement;

    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
    public StatementSyntax Statement { get; } = statement;
}

///<summary>Represents an optional expression followed by a semicolon</summary>
public sealed class ExpressionStatementSyntax(ExpressionSyntax? expression, SyntaxToken semicolonToken) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ExpressionStatement;

    public ExpressionSyntax? Expression { get; } = expression;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents an if statement with an optional else branch</summary>
public sealed class IfStatementSyntax(
    SyntaxToken ifKeyword,
    SyntaxToken? constexprKeyword,
    SyntaxToken openParenToken,
    StatementSyntax? initializer,
    SyntaxNode condition,
    SyntaxToken closeParenToken,
    StatementSyntax thenStatement,
    SyntaxToken? elseKeyword,
    StatementSyntax? elseStatement) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.IfStatement;

    public SyntaxToken IfKeyword { get; } = ifKeyword;
    public SyntaxToken? ConstexprKeyword { get; } = constexprKeyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public StatementSyntax? Initializer { get; } = initializer;
    public SyntaxNode Condition { get; } = condition; // an expression or ConditionDeclaration
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
    public StatementSyntax ThenStatement { get; } = thenStatement;
    public SyntaxToken? ElseKeyword { get; } = elseKeyword;
    public StatementSyntax? ElseStatement { get; } = elseStatement;
}

///<summary>Represents a branch on whether the evaluation is a constant one</summary>
public sealed class IfConstevalStatementSyntax(
    SyntaxToken ifKeyword,
    SyntaxToken? bangToken,
    SyntaxToken constevalKeyword,
    StatementSyntax thenStatement,
    SyntaxToken? elseKeyword,
    StatementSyntax? elseStatement) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.IfConstevalStatement;

    public SyntaxToken IfKeyword { get; } = ifKeyword;
    public SyntaxToken? BangToken { get; } = bangToken;
    public SyntaxToken ConstevalKeyword { get; } = constevalKeyword;
    public StatementSyntax ThenStatement { get; } = thenStatement;
    public SyntaxToken? ElseKeyword { get; } = elseKeyword;
    public StatementSyntax? ElseStatement { get; } = elseStatement;
}

///<summary>Represents a switch controlling expression and embedded statement</summary>
public sealed class SwitchStatementSyntax(
    SyntaxToken switchKeyword,
    SyntaxToken openParenToken,
    StatementSyntax? initializer,
    SyntaxNode condition,
    SyntaxToken closeParenToken,
    StatementSyntax statement) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.SwitchStatement;

    public SyntaxToken SwitchKeyword { get; } = switchKeyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public StatementSyntax? Initializer { get; } = initializer;
    public SyntaxNode Condition { get; } = condition; // an expression or ConditionDeclaration
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
    public StatementSyntax Statement { get; } = statement;
}

///<summary>Represents a pre-tested while loop</summary>
public sealed class WhileStatementSyntax(
    SyntaxToken whileKeyword,
    SyntaxToken openParenToken,
    SyntaxNode condition,
    SyntaxToken closeParenToken,
    StatementSyntax statement) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.WhileStatement;

    public SyntaxToken WhileKeyword { get; } = whileKeyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public SyntaxNode Condition { get; } = condition; // an expression or ConditionDeclaration
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
    public StatementSyntax Statement { get; } = statement;
}

///<summary>Represents a post-tested do-while loop</summary>
public sealed class DoStatementSyntax(
    SyntaxToken doKeyword,
    StatementSyntax statement,
    SyntaxToken whileKeyword,
    SyntaxToken openParenToken,
    ExpressionSyntax condition,
    SyntaxToken closeParenToken,
    SyntaxToken semicolonToken) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.DoStatement;

    public SyntaxToken DoKeyword { get; } = doKeyword;
    public StatementSyntax Statement { get; } = statement;
    public SyntaxToken WhileKeyword { get; } = whileKeyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ExpressionSyntax Condition { get; } = condition;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents a for loop with initializer, condition and increment</summary>
public sealed class ForStatementSyntax(
    SyntaxToken forKeyword,
    SyntaxToken openParenToken,
    StatementSyntax initializer,
    SyntaxNode? condition,
    SyntaxToken semicolonToken,
    ExpressionSyntax? increment,
    SyntaxToken closeParenToken,
    StatementSyntax statement) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ForStatement;

    public SyntaxToken ForKeyword { get; } = forKeyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public StatementSyntax Initializer { get; } = initializer;
    public SyntaxNode? Condition { get; } = condition; // an expression or ConditionDeclaration
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
    public ExpressionSyntax? Increment { get; } = increment;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
    public StatementSyntax Statement { get; } = statement;
}

///<summary>Represents a loop over the elements of a range</summary>
public sealed class RangeForStatementSyntax(
    SyntaxToken forKeyword,
    SyntaxToken openParenToken,
    StatementSyntax? initializer,
    ConditionDeclarationSyntax declaration,
    SyntaxToken colonToken,
    ExpressionSyntax range,
    SyntaxToken closeParenToken,
    StatementSyntax statement) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.RangeForStatement;

    public SyntaxToken ForKeyword { get; } = forKeyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public StatementSyntax? Initializer { get; } = initializer;
    public ConditionDeclarationSyntax Declaration { get; } = declaration;
    public SyntaxToken ColonToken { get; } = colonToken;
    public ExpressionSyntax Range { get; } = range;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
    public StatementSyntax Statement { get; } = statement;
}

///<summary>Represents a 'break;' statement</summary>
public sealed class BreakStatementSyntax(SyntaxToken breakKeyword, SyntaxToken semicolonToken) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.BreakStatement;

    public SyntaxToken BreakKeyword { get; } = breakKeyword;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents a 'continue;' statement</summary>
public sealed class ContinueStatementSyntax(SyntaxToken continueKeyword, SyntaxToken semicolonToken) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ContinueStatement;

    public SyntaxToken ContinueKeyword { get; } = continueKeyword;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents a goto statement targeting an identifier label</summary>
public sealed class GotoStatementSyntax(SyntaxToken gotoKeyword, SyntaxToken identifierToken, SyntaxToken semicolonToken) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.GotoStatement;

    public SyntaxToken GotoKeyword { get; } = gotoKeyword;
    public SyntaxToken IdentifierToken { get; } = identifierToken;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents a goto statement whose target is a label address computed at run time</summary>
public sealed class IndirectGotoStatementSyntax(
    SyntaxToken gotoKeyword,
    SyntaxToken starToken,
    ExpressionSyntax expression,
    SyntaxToken semicolonToken) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.IndirectGotoStatement;

    public SyntaxToken GotoKeyword { get; } = gotoKeyword;
    public SyntaxToken StarToken { get; } = starToken;
    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents 'return' or 'co_return' with an optional value</summary>
public sealed class ReturnStatementSyntax(SyntaxToken keyword, ExpressionSyntax? expression, SyntaxToken semicolonToken) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ReturnStatement;

    public SyntaxToken Keyword { get; } = keyword;
    public ExpressionSyntax? Expression { get; } = expression;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents an identifier label, with no statement when it ends a block</summary>
public sealed class LabelStatementSyntax(
    SyntaxToken identifierToken,
    SyntaxToken colonToken,
    ImmutableArray<AttributeSpecifierSyntax> attributes,
    StatementSyntax? statement) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.LabelStatement;

    public SyntaxToken IdentifierToken { get; } = identifierToken;
    public SyntaxToken ColonToken { get; } = colonToken;
    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
    public StatementSyntax? Statement { get; } = statement;
}

///<summary>Represents a case label or range, with no statement when it ends a block</summary>
public sealed class CaseStatementSyntax(
    SyntaxToken caseKeyword,
    ExpressionSyntax expression,
    SyntaxToken? ellipsisToken,
    ExpressionSyntax? upperBound,
    SyntaxToken colonToken,
    StatementSyntax? statement) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.CaseStatement;

    public SyntaxToken CaseKeyword { get; } = caseKeyword;
    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken? EllipsisToken { get; } = ellipsisToken;
    public ExpressionSyntax? UpperBound { get; } = upperBound;
    public SyntaxToken ColonToken { get; } = colonToken;
    public StatementSyntax? Statement { get; } = statement;
}

///<summary>Represents a default label, with no statement when it ends a block</summary>
public sealed class DefaultStatementSyntax(SyntaxToken defaultKeyword, SyntaxToken colonToken, StatementSyntax? statement) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.DefaultStatement;

    public SyntaxToken DefaultKeyword { get; } = defaultKeyword;
    public SyntaxToken ColonToken { get; } = colonToken;
    public StatementSyntax? Statement { get; } = statement;
}

///<summary>Represents a try block and its handlers</summary>
public sealed class TryStatementSyntax(SyntaxToken tryKeyword, CompoundStatementSyntax block, ImmutableArray<CatchClauseSyntax> handlers) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.TryStatement;

    public SyntaxToken TryKeyword { get; } = tryKeyword;
    public CompoundStatementSyntax Block { get; } = block;
    public ImmutableArray<CatchClauseSyntax> Handlers { get; } = handlers;
}

///<summary>Represents one exception handler</summary>
public sealed class CatchClauseSyntax(
    SyntaxToken catchKeyword,
    SyntaxToken openParenToken,
    ParameterSyntax? parameter,
    SyntaxToken? ellipsisToken,
    SyntaxToken closeParenToken,
    CompoundStatementSyntax block) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.CatchClause;

    public SyntaxToken CatchKeyword { get; } = catchKeyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ParameterSyntax? Parameter { get; } = parameter;
    public SyntaxToken? EllipsisToken { get; } = ellipsisToken;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
    public CompoundStatementSyntax Block { get; } = block;
}

///<summary>Preserves tokens skipped while recovering inside a block</summary>
public sealed class SkippedStatementSyntax(ImmutableArray<SyntaxToken> tokens) : StatementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.SkippedStatement;

    public ImmutableArray<SyntaxToken> Tokens { get; } = tokens;
}

// Expressions

///<summary>Base class for expressions, names and types, which share the places where only the binder tells them apart</summary>
public abstract class ExpressionSyntax : SyntaxNode;

///<summary>Represents one literal token</summary>
public sealed class LiteralExpressionSyntax(SyntaxToken literalToken) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.LiteralExpression;

    public SyntaxToken LiteralToken { get; } = literalToken;
}

///<summary>Represents adjacent string literals</summary>
public sealed class StringLiteralExpressionSyntax(ImmutableArray<SyntaxToken> literalTokens) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.StringLiteralExpression;

    public ImmutableArray<SyntaxToken> LiteralTokens { get; } = literalTokens;
}

///<summary>Represents 'this'</summary>
public sealed class ThisExpressionSyntax(SyntaxToken thisKeyword) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ThisExpression;

    public SyntaxToken ThisKeyword { get; } = thisKeyword;
}

///<summary>Represents an expression enclosed in parentheses</summary>
public sealed class ParenthesizedExpressionSyntax(SyntaxToken openParenToken, ExpressionSyntax expression, SyntaxToken closeParenToken) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ParenthesizedExpression;

    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents a prefix operator, including '__extension__', '__real__', '__imag__' and 'co_await'</summary>
public sealed class UnaryExpressionSyntax(SyntaxToken operatorToken, ExpressionSyntax operand) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.UnaryExpression;

    public SyntaxToken OperatorToken { get; } = operatorToken;
    public ExpressionSyntax Operand { get; } = operand;
}

///<summary>Represents a postfix increment or decrement expression</summary>
public sealed class PostfixUnaryExpressionSyntax(ExpressionSyntax expression, SyntaxToken operatorToken) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.PostfixUnaryExpression;

    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken OperatorToken { get; } = operatorToken;
}

///<summary>Represents a binary operator, comma and member pointer access included</summary>
public sealed class BinaryExpressionSyntax(ExpressionSyntax left, SyntaxToken operatorToken, ExpressionSyntax right) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.BinaryExpression;

    public ExpressionSyntax Left { get; } = left;
    public SyntaxToken OperatorToken { get; } = operatorToken;
    public ExpressionSyntax Right { get; } = right;
}

///<summary>Represents an assignment operator and its operands</summary>
public sealed class AssignmentExpressionSyntax(ExpressionSyntax left, SyntaxToken operatorToken, ExpressionSyntax right) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.AssignmentExpression;

    public ExpressionSyntax Left { get; } = left;
    public SyntaxToken OperatorToken { get; } = operatorToken;
    public ExpressionSyntax Right { get; } = right;
}

///<summary>Represents the ternary conditional expression</summary>
public sealed class ConditionalExpressionSyntax(
    ExpressionSyntax condition,
    SyntaxToken questionToken,
    ExpressionSyntax? whenTrue,
    SyntaxToken colonToken,
    ExpressionSyntax whenFalse) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ConditionalExpression;

    public ExpressionSyntax Condition { get; } = condition;
    public SyntaxToken QuestionToken { get; } = questionToken;
    public ExpressionSyntax? WhenTrue { get; } = whenTrue; // omitted in the GNU form 'a ?: b'
    public SyntaxToken ColonToken { get; } = colonToken;
    public ExpressionSyntax WhenFalse { get; } = whenFalse;
}

///<summary>Represents a parenthesized type followed by the expression being cast</summary>
public sealed class CastExpressionSyntax(
    SyntaxToken openParenToken,
    TypeIdSyntax type,
    SyntaxToken closeParenToken,
    ExpressionSyntax expression) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.CastExpression;

    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public TypeIdSyntax Type { get; } = type;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
    public ExpressionSyntax Expression { get; } = expression;
}

///<summary>Represents a parenthesized type followed by a brace initializer</summary>
public sealed class CompoundLiteralExpressionSyntax(
    SyntaxToken openParenToken,
    TypeIdSyntax type,
    SyntaxToken closeParenToken,
    InitializerListSyntax list) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.CompoundLiteralExpression;

    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public TypeIdSyntax Type { get; } = type;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
    public InitializerListSyntax List { get; } = list;
}

///<summary>Represents 'static_cast' and its relatives</summary>
public sealed class NamedCastExpressionSyntax(
    SyntaxToken keyword,
    SyntaxToken lessThanToken,
    TypeIdSyntax type,
    SyntaxToken greaterThanToken,
    SyntaxToken openParenToken,
    ExpressionSyntax expression,
    SyntaxToken closeParenToken) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.NamedCastExpression;

    public SyntaxToken Keyword { get; } = keyword;
    public SyntaxToken LessThanToken { get; } = lessThanToken;
    public TypeIdSyntax Type { get; } = type;
    public SyntaxToken GreaterThanToken { get; } = greaterThanToken;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents a type followed by an initializer. A plain name with parentheses is a CallExpression instead</summary>
public sealed class ConstructionExpressionSyntax(SpecifierSyntax type, InitializerSyntax initializer) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ConstructionExpression;

    public SpecifierSyntax Type { get; } = type;
    public InitializerSyntax Initializer { get; } = initializer;
}

///<summary>Represents invocation of an expression, or construction when the expression names a type</summary>
public sealed class CallExpressionSyntax(
    ExpressionSyntax expression,
    SyntaxToken openParenToken,
    ImmutableArray<ExpressionSyntax> arguments,
    SyntaxToken closeParenToken) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.CallExpression;

    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ImmutableArray<ExpressionSyntax> Arguments { get; } = arguments;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents bracketed indexing on an expression</summary>
public sealed class ElementAccessExpressionSyntax(
    ExpressionSyntax expression,
    SyntaxToken openBracketToken,
    ImmutableArray<ExpressionSyntax> arguments,
    SyntaxToken closeBracketToken) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ElementAccessExpression;

    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken OpenBracketToken { get; } = openBracketToken;
    public ImmutableArray<ExpressionSyntax> Arguments { get; } = arguments;
    public SyntaxToken CloseBracketToken { get; } = closeBracketToken;
}

///<summary>Represents member selection through '.' or '->'</summary>
public sealed class MemberAccessExpressionSyntax(
    ExpressionSyntax expression,
    SyntaxToken operatorToken,
    SyntaxToken? templateKeyword,
    NameSyntax name) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.MemberAccessExpression;

    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken OperatorToken { get; } = operatorToken;
    public SyntaxToken? TemplateKeyword { get; } = templateKeyword;
    public NameSyntax Name { get; } = name;
}

///<summary>Represents 'sizeof', 'alignof', 'typeid' or 'noexcept' applied to a type or expression</summary>
public sealed class TypeQueryExpressionSyntax(
    SyntaxToken keyword,
    SyntaxToken? openParenToken,
    ExpressionSyntax operand,
    SyntaxToken? closeParenToken) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.TypeQueryExpression;

    public SyntaxToken Keyword { get; } = keyword;
    public SyntaxToken? OpenParenToken { get; } = openParenToken;
    public ExpressionSyntax Operand { get; } = operand;
    public SyntaxToken? CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents the number of elements in a pack</summary>
public sealed class SizeofPackExpressionSyntax(
    SyntaxToken sizeofKeyword,
    SyntaxToken ellipsisToken,
    SyntaxToken openParenToken,
    SyntaxToken identifierToken,
    SyntaxToken closeParenToken) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.SizeofPackExpression;

    public SyntaxToken SizeofKeyword { get; } = sizeofKeyword;
    public SyntaxToken EllipsisToken { get; } = ellipsisToken;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public SyntaxToken IdentifierToken { get; } = identifierToken;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents the offset of a member given as an expression that starts with its name</summary>
public sealed class OffsetofExpressionSyntax(
    SyntaxToken keyword,
    SyntaxToken openParenToken,
    TypeIdSyntax type,
    SyntaxToken commaToken,
    ExpressionSyntax member,
    SyntaxToken closeParenToken) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.OffsetofExpression;

    public SyntaxToken Keyword { get; } = keyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public TypeIdSyntax Type { get; } = type;
    public SyntaxToken CommaToken { get; } = commaToken;
    public ExpressionSyntax Member { get; } = member;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents an allocation with optional placement arguments and initializer</summary>
public sealed class NewExpressionSyntax(
    SyntaxToken? colonColonToken,
    SyntaxToken newKeyword,
    ParenthesizedInitializerSyntax? placement,
    SyntaxToken? openParenToken,
    TypeIdSyntax type,
    SyntaxToken? closeParenToken,
    InitializerSyntax? initializer) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.NewExpression;

    public SyntaxToken? ColonColonToken { get; } = colonColonToken;
    public SyntaxToken NewKeyword { get; } = newKeyword;
    public ParenthesizedInitializerSyntax? Placement { get; } = placement;
    public SyntaxToken? OpenParenToken { get; } = openParenToken;
    public TypeIdSyntax Type { get; } = type;
    public SyntaxToken? CloseParenToken { get; } = closeParenToken;
    public InitializerSyntax? Initializer { get; } = initializer;
}

///<summary>Represents a deallocation of an object or array</summary>
public sealed class DeleteExpressionSyntax(
    SyntaxToken? colonColonToken,
    SyntaxToken deleteKeyword,
    SyntaxToken? openBracketToken,
    SyntaxToken? closeBracketToken,
    ExpressionSyntax expression) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.DeleteExpression;

    public SyntaxToken? ColonColonToken { get; } = colonColonToken;
    public SyntaxToken DeleteKeyword { get; } = deleteKeyword;
    public SyntaxToken? OpenBracketToken { get; } = openBracketToken;
    public SyntaxToken? CloseBracketToken { get; } = closeBracketToken;
    public ExpressionSyntax Expression { get; } = expression;
}

///<summary>Represents 'throw' with an optional value</summary>
public sealed class ThrowExpressionSyntax(SyntaxToken throwKeyword, ExpressionSyntax? expression) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.ThrowExpression;

    public SyntaxToken ThrowKeyword { get; } = throwKeyword;
    public ExpressionSyntax? Expression { get; } = expression;
}

///<summary>Represents 'co_yield' and its value</summary>
public sealed class YieldExpressionSyntax(SyntaxToken yieldKeyword, ExpressionSyntax expression) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.YieldExpression;

    public SyntaxToken YieldKeyword { get; } = yieldKeyword;
    public ExpressionSyntax Expression { get; } = expression;
}

///<summary>Represents a parenthesized fold over a pack, with a side left out when it is unary</summary>
public sealed class FoldExpressionSyntax(
    SyntaxToken openParenToken,
    ExpressionSyntax? left,
    SyntaxToken? operatorToken,
    SyntaxToken ellipsisToken,
    SyntaxToken? secondOperatorToken,
    ExpressionSyntax? right,
    SyntaxToken closeParenToken) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.FoldExpression;

    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ExpressionSyntax? Left { get; } = left;
    public SyntaxToken? OperatorToken { get; } = operatorToken;
    public SyntaxToken EllipsisToken { get; } = ellipsisToken;
    public SyntaxToken? SecondOperatorToken { get; } = secondOperatorToken;
    public ExpressionSyntax? Right { get; } = right;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents a lambda with everything between its captures and body</summary>
public sealed class LambdaExpressionSyntax(
    SyntaxToken openBracketToken,
    SyntaxToken? captureDefaultToken,
    ImmutableArray<LambdaCaptureSyntax> captures,
    SyntaxToken closeBracketToken,
    TemplateParameterListSyntax? templateParameters,
    RequiresClauseSyntax? templateRequiresClause,
    ImmutableArray<AttributeSpecifierSyntax> attributes,
    ParameterListSyntax? parameterList,
    ImmutableArray<SyntaxToken> specifiers,
    ExceptionSpecifierSyntax? exceptionSpecifier,
    ImmutableArray<AttributeSpecifierSyntax> typeAttributes,
    SyntaxToken? arrowToken,
    TypeIdSyntax? returnType,
    RequiresClauseSyntax? requiresClause,
    CompoundStatementSyntax body,
    ImmutableArray<string> bodyNames) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.LambdaExpression;

    public SyntaxToken OpenBracketToken { get; } = openBracketToken;
    public SyntaxToken? CaptureDefaultToken { get; } = captureDefaultToken;
    public ImmutableArray<LambdaCaptureSyntax> Captures { get; } = captures;
    public SyntaxToken CloseBracketToken { get; } = closeBracketToken;
    public TemplateParameterListSyntax? TemplateParameters { get; } = templateParameters;
    public RequiresClauseSyntax? TemplateRequiresClause { get; } = templateRequiresClause;
    public ImmutableArray<AttributeSpecifierSyntax> Attributes { get; } = attributes;
    public ParameterListSyntax? ParameterList { get; } = parameterList;
    public ImmutableArray<SyntaxToken> Specifiers { get; } = specifiers;
    public ExceptionSpecifierSyntax? ExceptionSpecifier { get; } = exceptionSpecifier;
    public ImmutableArray<AttributeSpecifierSyntax> TypeAttributes { get; } = typeAttributes; // GNU ones can also stand in front of the specifiers
    public SyntaxToken? ArrowToken { get; } = arrowToken;
    public TypeIdSyntax? ReturnType { get; } = returnType;
    public RequiresClauseSyntax? RequiresClause { get; } = requiresClause;
    public CompoundStatementSyntax Body { get; } = body;

    ///<summary>Gets every identifier in the body once, and 'this' if it occurs</summary>
    public ImmutableArray<string> BodyNames { get; } = bodyNames;
}

///<summary>Represents one captured entity, 'this' included</summary>
public sealed class LambdaCaptureSyntax(
    SyntaxToken? operatorToken,
    SyntaxToken? leadingEllipsisToken,
    SyntaxToken nameToken,
    SyntaxToken? ellipsisToken,
    InitializerSyntax? initializer) : SyntaxNode
{
    public override SyntaxKind Kind => SyntaxKind.LambdaCapture;

    public SyntaxToken? OperatorToken { get; } = operatorToken; // '&', or '*' in front of 'this'
    public SyntaxToken? LeadingEllipsisToken { get; } = leadingEllipsisToken;
    public SyntaxToken NameToken { get; } = nameToken;
    public SyntaxToken? EllipsisToken { get; } = ellipsisToken;
    public InitializerSyntax? Initializer { get; } = initializer;
}

///<summary>Represents a list of requirements with optional parameters</summary>
public sealed class RequiresExpressionSyntax(
    SyntaxToken requiresKeyword,
    ParameterListSyntax? parameterList,
    SyntaxToken openBraceToken,
    ImmutableArray<RequirementSyntax> requirements,
    SyntaxToken closeBraceToken) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.RequiresExpression;

    public SyntaxToken RequiresKeyword { get; } = requiresKeyword;
    public ParameterListSyntax? ParameterList { get; } = parameterList;
    public SyntaxToken OpenBraceToken { get; } = openBraceToken;
    public ImmutableArray<RequirementSyntax> Requirements { get; } = requirements;
    public SyntaxToken CloseBraceToken { get; } = closeBraceToken;
}

///<summary>Base class for the requirements in a requires expression</summary>
public abstract class RequirementSyntax : SyntaxNode;

///<summary>Requires an expression to be valid</summary>
public sealed class SimpleRequirementSyntax(ExpressionSyntax expression, SyntaxToken semicolonToken) : RequirementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.SimpleRequirement;

    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Requires a type to exist</summary>
public sealed class TypeRequirementSyntax(SyntaxToken typenameKeyword, NameSyntax name, SyntaxToken semicolonToken) : RequirementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.TypeRequirement;

    public SyntaxToken TypenameKeyword { get; } = typenameKeyword;
    public NameSyntax Name { get; } = name;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Requires an expression to be valid and its type to satisfy a constraint</summary>
public sealed class CompoundRequirementSyntax(
    SyntaxToken openBraceToken,
    ExpressionSyntax expression,
    SyntaxToken closeBraceToken,
    SyntaxToken? noexceptKeyword,
    SyntaxToken? arrowToken,
    NameSyntax? typeConstraint,
    SyntaxToken semicolonToken) : RequirementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.CompoundRequirement;

    public SyntaxToken OpenBraceToken { get; } = openBraceToken;
    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken CloseBraceToken { get; } = closeBraceToken;
    public SyntaxToken? NoexceptKeyword { get; } = noexceptKeyword;
    public SyntaxToken? ArrowToken { get; } = arrowToken;
    public NameSyntax? TypeConstraint { get; } = typeConstraint;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Requires a constant expression to be true</summary>
public sealed class NestedRequirementSyntax(SyntaxToken requiresKeyword, ExpressionSyntax constraint, SyntaxToken semicolonToken) : RequirementSyntax
{
    public override SyntaxKind Kind => SyntaxKind.NestedRequirement;

    public SyntaxToken RequiresKeyword { get; } = requiresKeyword;
    public ExpressionSyntax Constraint { get; } = constraint;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents a compound statement used as an expression</summary>
public sealed class StatementExpressionSyntax(SyntaxToken openParenToken, CompoundStatementSyntax statement, SyntaxToken closeParenToken) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.StatementExpression;

    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public CompoundStatementSyntax Statement { get; } = statement;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents the address of a label in the enclosing function, spelled '&&' followed by the label name</summary>
public sealed class LabelAddressExpressionSyntax(SyntaxToken operatorToken, SyntaxToken identifierToken) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.LabelAddressExpression;

    public SyntaxToken OperatorToken { get; } = operatorToken;
    public SyntaxToken IdentifierToken { get; } = identifierToken;
}

///<summary>Preserves the token that produced an expression recovery node</summary>
public sealed class InvalidExpressionSyntax(SyntaxToken token) : ExpressionSyntax
{
    public override SyntaxKind Kind => SyntaxKind.InvalidExpression;

    public SyntaxToken Token { get; } = token;
}
