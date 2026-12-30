using System;
using System.Collections;
using System.Collections.Generic;

namespace Cnidaria.Java;

///<summary>Builds source spans</summary>
internal static class NodeSpan
{
    public static TextSpan From(TextSpan first, TextSpan last)
        => new TextSpan(first.Start, last.End - first.Start);

    ///<summary>Builds the span of a declaration that annotations and modifiers can precede in any order</summary>
    public static TextSpan From(SyntaxList<AnnotationSyntax> annotations, SyntaxTokenList modifiers, TextSpan first, TextSpan last)
    {
        int start = first.Start;
        if (annotations.Count > 0)
            start = Math.Min(start, annotations[0].Span.Start);
        if (modifiers.Count > 0)
            start = Math.Min(start, modifiers[0].Span.Start);

        return new TextSpan(start, last.End - start);
    }

    public static TextSpan From<T>(SeparatedSyntaxList<T> list) where T : SyntaxNode
        => From(list[0].Span, list[list.Count - 1].Span);
}

///<summary>Base class for source-backed syntax</summary>
public abstract class SyntaxNode
{
    public SyntaxKind Kind { get; }
    public TextSpan Span { get; }

    protected SyntaxNode(SyntaxKind kind, TextSpan span)
    {
        Kind = kind;
        Span = span;
    }

    public override string ToString() => $"{Kind} {Span}";
}

///<summary>Stores an ordered node sequence without separators</summary>
public readonly struct SyntaxList<T> : IEnumerable<T> where T : SyntaxNode
{
    private readonly T[]? _items;

    public static SyntaxList<T> Empty => default;

    public SyntaxList(T[] items) => _items = items;

    private T[] Items => _items ?? [];

    public int Count => Items.Length;
    public T this[int index] => Items[index];

    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)Items).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public T[] ToArray() => Items;
}

///<summary>Stores nodes and the separator tokens between them</summary>
///<remarks>A separator can follow the last node, and '{ , }' has a separator without any node</remarks>
public readonly struct SeparatedSyntaxList<T> : IEnumerable<T> where T : SyntaxNode
{
    private readonly T[]? _nodes;
    private readonly SyntaxToken[]? _separators;

    public static SeparatedSyntaxList<T> Empty => default;

    public SeparatedSyntaxList(T[] nodes, SyntaxToken[] separators)
    {
        _nodes = nodes;
        _separators = separators;
    }

    private T[] Nodes => _nodes ?? [];
    private SyntaxToken[] Separators => _separators ?? [];

    public int Count => Nodes.Length;
    public int SeparatorCount => Separators.Length;

    public T this[int index] => Nodes[index];
    public SyntaxToken GetSeparator(int index) => Separators[index];

    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)Nodes).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public T[] ToArray() => Nodes;
}

///<summary>Stores an ordered token sequence</summary>
public readonly struct SyntaxTokenList : IEnumerable<SyntaxToken>
{
    private readonly SyntaxToken[]? _tokens;

    public static SyntaxTokenList Empty => default;

    public SyntaxTokenList(SyntaxToken[] tokens) => _tokens = tokens;

    private SyntaxToken[] Tokens => _tokens ?? [];

    public int Count => Tokens.Length;
    public SyntaxToken this[int index] => Tokens[index];

    public IEnumerator<SyntaxToken> GetEnumerator() => ((IEnumerable<SyntaxToken>)Tokens).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public SyntaxToken[] ToArray() => Tokens;
}

// Abstract nodes

///<summary>Base class for syntax that can be bound as an expression</summary>
public abstract class ExpressionSyntax(SyntaxKind kind, TextSpan span) : SyntaxNode(kind, span);

///<summary>Base class for syntax interpreted as a type</summary>
public abstract class TypeSyntax(SyntaxKind kind, TextSpan span) : ExpressionSyntax(kind, span);

///<summary>Base class for qualified and simple names</summary>
public abstract class NameSyntax(SyntaxKind kind, TextSpan span) : TypeSyntax(kind, span);

///<summary>Base class for identifier and generic names</summary>
public abstract class SimpleNameSyntax(SyntaxKind kind, SyntaxToken identifier, TextSpan span) : NameSyntax(kind, span)
{
    public SyntaxToken Identifier { get; } = identifier;
}

///<summary>Base class for executable statement syntax</summary>
public abstract class StatementSyntax(SyntaxKind kind, TextSpan span) : SyntaxNode(kind, span);

///<summary>Base class for syntax accepted in pattern positions</summary>
public abstract class PatternSyntax(SyntaxKind kind, TextSpan span) : SyntaxNode(kind, span);

///<summary>Base class for declarations allowed in a compilation unit or type</summary>
public abstract class MemberDeclarationSyntax(
    SyntaxKind kind,
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxTokenList modifiers,
    TextSpan span) : SyntaxNode(kind, span)
{
    public SyntaxList<AnnotationSyntax> Annotations { get; } = annotations;
    public SyntaxTokenList Modifiers { get; } = modifiers;
}

///<summary>Base class for class, record, interface, enum and annotation type declarations</summary>
public abstract class TypeDeclarationSyntax(
    SyntaxKind kind,
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxTokenList modifiers,
    SyntaxToken keyword,
    SyntaxToken identifier,
    TypeParameterListSyntax? typeParameterList,
    SyntaxToken openBraceToken,
    SyntaxList<MemberDeclarationSyntax> members,
    SyntaxToken closeBraceToken,
    TextSpan span) : MemberDeclarationSyntax(kind, annotations, modifiers, span)
{
    public SyntaxToken Keyword { get; } = keyword;
    public SyntaxToken Identifier { get; } = identifier;
    public TypeParameterListSyntax? TypeParameterList { get; } = typeParameterList;
    public SyntaxToken OpenBraceToken { get; } = openBraceToken;
    public SyntaxList<MemberDeclarationSyntax> Members { get; } = members;
    public SyntaxToken CloseBraceToken { get; } = closeBraceToken;
}

///<summary>Base class for the directives of a module declaration</summary>
public abstract class ModuleDirectiveSyntax(SyntaxKind kind, SyntaxToken keyword, SyntaxToken semicolonToken)
    : SyntaxNode(kind, NodeSpan.From(keyword.Span, semicolonToken.Span))
{
    public SyntaxToken Keyword { get; } = keyword;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Base class for the resources of a try statement</summary>
public abstract class ResourceSyntax(SyntaxKind kind, TextSpan span) : SyntaxNode(kind, span);

///<summary>Base class for the labels of a switch section</summary>
public abstract class SwitchLabelSyntax(SyntaxKind kind, SyntaxToken keyword, SyntaxToken separatorToken)
    : SyntaxNode(kind, NodeSpan.From(keyword.Span, separatorToken.Span))
{
    public SyntaxToken Keyword { get; } = keyword;
    public SyntaxToken SeparatorToken { get; } = separatorToken; // ':' or '->'
}

// Names and types

///<summary>Represents a single identifier</summary>
public sealed class IdentifierNameSyntax(SyntaxToken identifier)
    : SimpleNameSyntax(SyntaxKind.IdentifierName, identifier, identifier.Span);

///<summary>Represents an identifier followed by type arguments</summary>
public sealed class GenericNameSyntax(SyntaxToken identifier, TypeArgumentListSyntax typeArgumentList)
    : SimpleNameSyntax(SyntaxKind.GenericName, identifier, NodeSpan.From(identifier.Span, typeArgumentList.Span))
{
    public TypeArgumentListSyntax TypeArgumentList { get; } = typeArgumentList;
}

///<summary>Represents a dotted name</summary>
public sealed class QualifiedNameSyntax(
    NameSyntax left,
    SyntaxToken dotToken,
    SyntaxList<AnnotationSyntax> annotations,
    SimpleNameSyntax right) : NameSyntax(SyntaxKind.QualifiedName, NodeSpan.From(left.Span, right.Span))
{
    public NameSyntax Left { get; } = left;
    public SyntaxToken DotToken { get; } = dotToken;
    public SyntaxList<AnnotationSyntax> Annotations { get; } = annotations;
    public SimpleNameSyntax Right { get; } = right;
}

///<summary>Represents a primitive type or void</summary>
public sealed class PredefinedTypeSyntax(SyntaxToken unsignedKeyword, SyntaxToken keyword) : TypeSyntax(
    SyntaxKind.PredefinedType,
    unsignedKeyword.Kind != SyntaxKind.None ? NodeSpan.From(unsignedKeyword.Span, keyword.Span) : keyword.Span)
{
    public SyntaxToken UnsignedKeyword { get; } = unsignedKeyword; // optional
    public SyntaxToken Keyword { get; } = keyword;
}

///<summary>Represents one pair of brackets, with a size only in an array creation</summary>
public sealed class ArrayRankSpecifierSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxToken openBracketToken,
    ExpressionSyntax? size,
    SyntaxToken closeBracketToken) : SyntaxNode(
        SyntaxKind.ArrayRankSpecifier,
        NodeSpan.From(annotations, default, openBracketToken.Span, closeBracketToken.Span))
{
    public SyntaxList<AnnotationSyntax> Annotations { get; } = annotations;
    public SyntaxToken OpenBracketToken { get; } = openBracketToken;
    public ExpressionSyntax? Size { get; } = size;
    public SyntaxToken CloseBracketToken { get; } = closeBracketToken;
}

///<summary>Represents an element type followed by one or more array rank specifiers</summary>
public sealed class ArrayTypeSyntax(TypeSyntax elementType, SyntaxList<ArrayRankSpecifierSyntax> rankSpecifiers) : TypeSyntax(
    SyntaxKind.ArrayType,
    rankSpecifiers.Count > 0 ? NodeSpan.From(elementType.Span, rankSpecifiers[rankSpecifiers.Count - 1].Span) : elementType.Span)
{
    public TypeSyntax ElementType { get; } = elementType;
    public SyntaxList<ArrayRankSpecifierSyntax> RankSpecifiers { get; } = rankSpecifiers;
}

///<summary>Represents annotations in front of a type</summary>
public sealed class AnnotatedTypeSyntax(SyntaxList<AnnotationSyntax> annotations, TypeSyntax type)
    : TypeSyntax(SyntaxKind.AnnotatedType, NodeSpan.From(annotations, default, type.Span, type.Span))
{
    public SyntaxList<AnnotationSyntax> Annotations { get; } = annotations;
    public TypeSyntax Type { get; } = type;
}

///<summary>Represents a wildcard type argument with an optional bound</summary>
public sealed class WildcardTypeSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxToken questionToken,
    SyntaxToken boundKeyword,
    TypeSyntax? bound) : TypeSyntax(
        SyntaxKind.WildcardType,
        NodeSpan.From(annotations, default, questionToken.Span, bound?.Span ?? questionToken.Span))
{
    public SyntaxList<AnnotationSyntax> Annotations { get; } = annotations;
    public SyntaxToken QuestionToken { get; } = questionToken;
    public SyntaxToken BoundKeyword { get; } = boundKeyword; // 'extends', 'super' or absent
    public TypeSyntax? Bound { get; } = bound;
}

///<summary>Represents the '&amp;' separated types of a cast</summary>
public sealed class IntersectionTypeSyntax(SeparatedSyntaxList<TypeSyntax> types)
    : TypeSyntax(SyntaxKind.IntersectionType, NodeSpan.From(types))
{
    public SeparatedSyntaxList<TypeSyntax> Types { get; } = types;
}

///<summary>Represents the '|' separated types of a catch clause</summary>
public sealed class UnionTypeSyntax(SeparatedSyntaxList<TypeSyntax> types)
    : TypeSyntax(SyntaxKind.UnionType, NodeSpan.From(types))
{
    public SeparatedSyntaxList<TypeSyntax> Types { get; } = types;
}

///<summary>Represents type arguments in angle brackets, a diamond has none</summary>
public sealed class TypeArgumentListSyntax(
    SyntaxToken lessThanToken,
    SeparatedSyntaxList<TypeSyntax> arguments,
    SyntaxToken greaterThanToken)
    : SyntaxNode(SyntaxKind.TypeArgumentList, NodeSpan.From(lessThanToken.Span, greaterThanToken.Span))
{
    public SyntaxToken LessThanToken { get; } = lessThanToken;
    public SeparatedSyntaxList<TypeSyntax> Arguments { get; } = arguments;
    public SyntaxToken GreaterThanToken { get; } = greaterThanToken;
}

///<summary>Represents type parameters in angle brackets</summary>
public sealed class TypeParameterListSyntax(
    SyntaxToken lessThanToken,
    SeparatedSyntaxList<TypeParameterSyntax> parameters,
    SyntaxToken greaterThanToken)
    : SyntaxNode(SyntaxKind.TypeParameterList, NodeSpan.From(lessThanToken.Span, greaterThanToken.Span))
{
    public SyntaxToken LessThanToken { get; } = lessThanToken;
    public SeparatedSyntaxList<TypeParameterSyntax> Parameters { get; } = parameters;
    public SyntaxToken GreaterThanToken { get; } = greaterThanToken;
}

///<summary>Represents one type parameter with its '&amp;' separated bounds</summary>
public sealed class TypeParameterSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxToken identifier,
    SyntaxToken extendsKeyword,
    SeparatedSyntaxList<TypeSyntax> bounds) : SyntaxNode(
        SyntaxKind.TypeParameter,
        NodeSpan.From(annotations, default, identifier.Span, bounds.Count > 0 ? bounds[bounds.Count - 1].Span : identifier.Span))
{
    public SyntaxList<AnnotationSyntax> Annotations { get; } = annotations;
    public SyntaxToken Identifier { get; } = identifier;
    public SyntaxToken ExtendsKeyword { get; } = extendsKeyword; // optional
    public SeparatedSyntaxList<TypeSyntax> Bounds { get; } = bounds;
}

// Compilation units and modules

///<summary>Represents the complete source file</summary>
///<remarks>Fields and methods among the members make it a compact compilation unit</remarks>
public sealed class CompilationUnitSyntax(
    PackageDeclarationSyntax? package,
    SyntaxList<ImportDeclarationSyntax> imports,
    ModuleDeclarationSyntax? module,
    SyntaxList<MemberDeclarationSyntax> members,
    SyntaxToken endOfFileToken) : SyntaxNode(SyntaxKind.CompilationUnit, new TextSpan(0, endOfFileToken.Span.End))
{
    public PackageDeclarationSyntax? Package { get; } = package;
    public SyntaxList<ImportDeclarationSyntax> Imports { get; } = imports;
    public ModuleDeclarationSyntax? Module { get; } = module;
    public SyntaxList<MemberDeclarationSyntax> Members { get; } = members;
    public SyntaxToken EndOfFileToken { get; } = endOfFileToken;
}

///<summary>Represents a package declaration</summary>
public sealed class PackageDeclarationSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxToken packageKeyword,
    NameSyntax name,
    SyntaxToken semicolonToken) : SyntaxNode(
        SyntaxKind.PackageDeclaration,
        NodeSpan.From(annotations, default, packageKeyword.Span, semicolonToken.Span))
{
    public SyntaxList<AnnotationSyntax> Annotations { get; } = annotations;
    public SyntaxToken PackageKeyword { get; } = packageKeyword;
    public NameSyntax Name { get; } = name;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents an import of a type, package, static member or module</summary>
public sealed class ImportDeclarationSyntax(
    SyntaxToken importKeyword,
    SyntaxToken modifierKeyword,
    NameSyntax name,
    SyntaxToken dotToken,
    SyntaxToken asteriskToken,
    SyntaxToken semicolonToken)
    : SyntaxNode(SyntaxKind.ImportDeclaration, NodeSpan.From(importKeyword.Span, semicolonToken.Span))
{
    public SyntaxToken ImportKeyword { get; } = importKeyword;
    public SyntaxToken ModifierKeyword { get; } = modifierKeyword; // 'static', 'module' or absent
    public NameSyntax Name { get; } = name;
    public SyntaxToken DotToken { get; } = dotToken; // optional
    public SyntaxToken AsteriskToken { get; } = asteriskToken; // optional
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents a module declaration with its directives</summary>
public sealed class ModuleDeclarationSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxToken openKeyword,
    SyntaxToken moduleKeyword,
    NameSyntax name,
    SyntaxToken openBraceToken,
    SyntaxList<ModuleDirectiveSyntax> directives,
    SyntaxToken closeBraceToken) : SyntaxNode(
        SyntaxKind.ModuleDeclaration,
        NodeSpan.From(
            annotations,
            default,
            openKeyword.Kind != SyntaxKind.None ? openKeyword.Span : moduleKeyword.Span,
            closeBraceToken.Span))
{
    public SyntaxList<AnnotationSyntax> Annotations { get; } = annotations;
    public SyntaxToken OpenKeyword { get; } = openKeyword; // optional
    public SyntaxToken ModuleKeyword { get; } = moduleKeyword;
    public NameSyntax Name { get; } = name;
    public SyntaxToken OpenBraceToken { get; } = openBraceToken;
    public SyntaxList<ModuleDirectiveSyntax> Directives { get; } = directives;
    public SyntaxToken CloseBraceToken { get; } = closeBraceToken;
}

///<summary>Represents a dependence on another module</summary>
public sealed class RequiresDirectiveSyntax(
    SyntaxToken requiresKeyword,
    SyntaxTokenList modifiers,
    NameSyntax name,
    SyntaxToken semicolonToken) : ModuleDirectiveSyntax(SyntaxKind.RequiresDirective, requiresKeyword, semicolonToken)
{
    public SyntaxTokenList Modifiers { get; } = modifiers; // 'transitive' and 'static'
    public NameSyntax Name { get; } = name;
}

///<summary>Represents an exports or opens directive with the modules it is limited to</summary>
public sealed class PackageAccessDirectiveSyntax(
    SyntaxKind kind,
    SyntaxToken keyword,
    NameSyntax package,
    SyntaxToken toKeyword,
    SeparatedSyntaxList<NameSyntax> modules,
    SyntaxToken semicolonToken) : ModuleDirectiveSyntax(kind, keyword, semicolonToken)
{
    public NameSyntax Package { get; } = package;
    public SyntaxToken ToKeyword { get; } = toKeyword; // optional
    public SeparatedSyntaxList<NameSyntax> Modules { get; } = modules;
}

///<summary>Represents a use of a service</summary>
public sealed class UsesDirectiveSyntax(SyntaxToken usesKeyword, NameSyntax service, SyntaxToken semicolonToken)
    : ModuleDirectiveSyntax(SyntaxKind.UsesDirective, usesKeyword, semicolonToken)
{
    public NameSyntax Service { get; } = service;
}

///<summary>Represents a service with the types that implement it</summary>
public sealed class ProvidesDirectiveSyntax(
    SyntaxToken providesKeyword,
    NameSyntax service,
    SyntaxToken withKeyword,
    SeparatedSyntaxList<NameSyntax> implementations,
    SyntaxToken semicolonToken) : ModuleDirectiveSyntax(SyntaxKind.ProvidesDirective, providesKeyword, semicolonToken)
{
    public NameSyntax Service { get; } = service;
    public SyntaxToken WithKeyword { get; } = withKeyword;
    public SeparatedSyntaxList<NameSyntax> Implementations { get; } = implementations;
}

// Type declarations

///<summary>Represents an extends, implements, permits or throws clause</summary>
public sealed class TypeClauseSyntax(SyntaxKind kind, SyntaxToken keyword, SeparatedSyntaxList<TypeSyntax> types)
    : SyntaxNode(kind, NodeSpan.From(keyword.Span, types[types.Count - 1].Span))
{
    public SyntaxToken Keyword { get; } = keyword;
    public SeparatedSyntaxList<TypeSyntax> Types { get; } = types;
}

///<summary>Represents a class declaration</summary>
public sealed class ClassDeclarationSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxTokenList modifiers,
    SyntaxToken classKeyword,
    SyntaxToken identifier,
    TypeParameterListSyntax? typeParameterList,
    TypeClauseSyntax? extendsClause,
    TypeClauseSyntax? implementsClause,
    TypeClauseSyntax? permitsClause,
    SyntaxToken openBraceToken,
    SyntaxList<MemberDeclarationSyntax> members,
    SyntaxToken closeBraceToken) : TypeDeclarationSyntax(
        SyntaxKind.ClassDeclaration,
        annotations,
        modifiers,
        classKeyword,
        identifier,
        typeParameterList,
        openBraceToken,
        members,
        closeBraceToken,
        NodeSpan.From(annotations, modifiers, classKeyword.Span, closeBraceToken.Span))
{
    public TypeClauseSyntax? ExtendsClause { get; } = extendsClause;
    public TypeClauseSyntax? ImplementsClause { get; } = implementsClause;
    public TypeClauseSyntax? PermitsClause { get; } = permitsClause;
}

///<summary>Represents a record declaration with its components</summary>
public sealed class RecordDeclarationSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxTokenList modifiers,
    SyntaxToken recordKeyword,
    SyntaxToken identifier,
    TypeParameterListSyntax? typeParameterList,
    ParameterListSyntax parameterList,
    TypeClauseSyntax? implementsClause,
    SyntaxToken openBraceToken,
    SyntaxList<MemberDeclarationSyntax> members,
    SyntaxToken closeBraceToken) : TypeDeclarationSyntax(
        SyntaxKind.RecordDeclaration,
        annotations,
        modifiers,
        recordKeyword,
        identifier,
        typeParameterList,
        openBraceToken,
        members,
        closeBraceToken,
        NodeSpan.From(annotations, modifiers, recordKeyword.Span, closeBraceToken.Span))
{
    public ParameterListSyntax ParameterList { get; } = parameterList;
    public TypeClauseSyntax? ImplementsClause { get; } = implementsClause;
}

///<summary>Represents an interface declaration</summary>
public sealed class InterfaceDeclarationSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxTokenList modifiers,
    SyntaxToken interfaceKeyword,
    SyntaxToken identifier,
    TypeParameterListSyntax? typeParameterList,
    TypeClauseSyntax? extendsClause,
    TypeClauseSyntax? permitsClause,
    SyntaxToken openBraceToken,
    SyntaxList<MemberDeclarationSyntax> members,
    SyntaxToken closeBraceToken) : TypeDeclarationSyntax(
        SyntaxKind.InterfaceDeclaration,
        annotations,
        modifiers,
        interfaceKeyword,
        identifier,
        typeParameterList,
        openBraceToken,
        members,
        closeBraceToken,
        NodeSpan.From(annotations, modifiers, interfaceKeyword.Span, closeBraceToken.Span))
{
    public TypeClauseSyntax? ExtendsClause { get; } = extendsClause;
    public TypeClauseSyntax? PermitsClause { get; } = permitsClause;
}

///<summary>Represents an enum declaration with its constants</summary>
public sealed class EnumDeclarationSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxTokenList modifiers,
    SyntaxToken enumKeyword,
    SyntaxToken identifier,
    TypeClauseSyntax? implementsClause,
    SyntaxToken openBraceToken,
    SeparatedSyntaxList<EnumConstantDeclarationSyntax> constants,
    SyntaxToken semicolonToken,
    SyntaxList<MemberDeclarationSyntax> members,
    SyntaxToken closeBraceToken) : TypeDeclarationSyntax(
        SyntaxKind.EnumDeclaration,
        annotations,
        modifiers,
        enumKeyword,
        identifier,
        typeParameterList: null,
        openBraceToken,
        members,
        closeBraceToken,
        NodeSpan.From(annotations, modifiers, enumKeyword.Span, closeBraceToken.Span))
{
    public TypeClauseSyntax? ImplementsClause { get; } = implementsClause;
    public SeparatedSyntaxList<EnumConstantDeclarationSyntax> Constants { get; } = constants;
    public SyntaxToken SemicolonToken { get; } = semicolonToken; // optional
}

///<summary>Represents an annotation interface declaration</summary>
public sealed class AnnotationTypeDeclarationSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxTokenList modifiers,
    SyntaxToken atToken,
    SyntaxToken interfaceKeyword,
    SyntaxToken identifier,
    SyntaxToken openBraceToken,
    SyntaxList<MemberDeclarationSyntax> members,
    SyntaxToken closeBraceToken) : TypeDeclarationSyntax(
        SyntaxKind.AnnotationTypeDeclaration,
        annotations,
        modifiers,
        interfaceKeyword,
        identifier,
        typeParameterList: null,
        openBraceToken,
        members,
        closeBraceToken,
        NodeSpan.From(annotations, modifiers, atToken.Span, closeBraceToken.Span))
{
    public SyntaxToken AtToken { get; } = atToken;
}

///<summary>Represents an enum constant with optional arguments and body</summary>
public sealed class EnumConstantDeclarationSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxToken identifier,
    ArgumentListSyntax? argumentList,
    ClassBodySyntax? body) : SyntaxNode(
        SyntaxKind.EnumConstantDeclaration,
        NodeSpan.From(annotations, default, identifier.Span, body?.Span ?? argumentList?.Span ?? identifier.Span))
{
    public SyntaxList<AnnotationSyntax> Annotations { get; } = annotations;
    public SyntaxToken Identifier { get; } = identifier;
    public ArgumentListSyntax? ArgumentList { get; } = argumentList;
    public ClassBodySyntax? Body { get; } = body;
}

///<summary>Represents the body of an anonymous class or enum constant</summary>
public sealed class ClassBodySyntax(
    SyntaxToken openBraceToken,
    SyntaxList<MemberDeclarationSyntax> members,
    SyntaxToken closeBraceToken) : SyntaxNode(SyntaxKind.ClassBody, NodeSpan.From(openBraceToken.Span, closeBraceToken.Span))
{
    public SyntaxToken OpenBraceToken { get; } = openBraceToken;
    public SyntaxList<MemberDeclarationSyntax> Members { get; } = members;
    public SyntaxToken CloseBraceToken { get; } = closeBraceToken;
}

// Members

///<summary>Represents a field declaration</summary>
public sealed class FieldDeclarationSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxTokenList modifiers,
    VariableDeclarationSyntax declaration,
    SyntaxToken semicolonToken) : MemberDeclarationSyntax(
        SyntaxKind.FieldDeclaration,
        annotations,
        modifiers,
        NodeSpan.From(annotations, modifiers, declaration.Span, semicolonToken.Span))
{
    public VariableDeclarationSyntax Declaration { get; } = declaration;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents a method or an element of an annotation interface</summary>
public sealed class MethodDeclarationSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxTokenList modifiers,
    TypeParameterListSyntax? typeParameterList,
    TypeSyntax returnType,
    SyntaxToken identifier,
    ParameterListSyntax parameterList,
    SyntaxList<ArrayRankSpecifierSyntax> rankSpecifiers,
    TypeClauseSyntax? throwsClause,
    DefaultValueClauseSyntax? defaultValue,
    BlockSyntax? body,
    SyntaxToken semicolonToken) : MemberDeclarationSyntax(
        SyntaxKind.MethodDeclaration,
        annotations,
        modifiers,
        NodeSpan.From(annotations, modifiers, typeParameterList?.Span ?? returnType.Span, body?.Span ?? semicolonToken.Span))
{
    public TypeParameterListSyntax? TypeParameterList { get; } = typeParameterList;
    public TypeSyntax ReturnType { get; } = returnType;
    public SyntaxToken Identifier { get; } = identifier;
    public ParameterListSyntax ParameterList { get; } = parameterList;
    public SyntaxList<ArrayRankSpecifierSyntax> RankSpecifiers { get; } = rankSpecifiers; // Belong to the return type
    public TypeClauseSyntax? ThrowsClause { get; } = throwsClause;
    public DefaultValueClauseSyntax? DefaultValue { get; } = defaultValue;
    public BlockSyntax? Body { get; } = body;
    public SyntaxToken SemicolonToken { get; } = semicolonToken; // Absent with a body
}

///<summary>Represents the default value of an annotation interface element</summary>
public sealed class DefaultValueClauseSyntax(SyntaxToken defaultKeyword, ExpressionSyntax value)
    : SyntaxNode(SyntaxKind.DefaultValueClause, NodeSpan.From(defaultKeyword.Span, value.Span))
{
    public SyntaxToken DefaultKeyword { get; } = defaultKeyword;
    public ExpressionSyntax Value { get; } = value;
}

///<summary>Represents a constructor declaration</summary>
public sealed class ConstructorDeclarationSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxTokenList modifiers,
    TypeParameterListSyntax? typeParameterList,
    SyntaxToken identifier,
    ParameterListSyntax parameterList,
    TypeClauseSyntax? throwsClause,
    BlockSyntax body) : MemberDeclarationSyntax(
        SyntaxKind.ConstructorDeclaration,
        annotations,
        modifiers,
        NodeSpan.From(annotations, modifiers, typeParameterList?.Span ?? identifier.Span, body.Span))
{
    public TypeParameterListSyntax? TypeParameterList { get; } = typeParameterList;
    public SyntaxToken Identifier { get; } = identifier;
    public ParameterListSyntax ParameterList { get; } = parameterList;
    public TypeClauseSyntax? ThrowsClause { get; } = throwsClause;
    public BlockSyntax Body { get; } = body;
}

///<summary>Represents a record constructor without a parameter list</summary>
public sealed class CompactConstructorDeclarationSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxTokenList modifiers,
    SyntaxToken identifier,
    BlockSyntax body) : MemberDeclarationSyntax(
        SyntaxKind.CompactConstructorDeclaration,
        annotations,
        modifiers,
        NodeSpan.From(annotations, modifiers, identifier.Span, body.Span))
{
    public SyntaxToken Identifier { get; } = identifier;
    public BlockSyntax Body { get; } = body;
}

///<summary>Represents an instance or static initializer</summary>
public sealed class InitializerDeclarationSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxTokenList modifiers,
    BlockSyntax body) : MemberDeclarationSyntax(
        SyntaxKind.InitializerDeclaration,
        annotations,
        modifiers,
        NodeSpan.From(annotations, modifiers, body.Span, body.Span))
{
    public BlockSyntax Body { get; } = body;
}

///<summary>Represents a stray semicolon between members</summary>
public sealed class EmptyMemberDeclarationSyntax(SyntaxToken semicolonToken)
    : MemberDeclarationSyntax(SyntaxKind.EmptyMemberDeclaration, default, default, semicolonToken.Span)
{
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents a comma-separated parameter list in parentheses</summary>
public sealed class ParameterListSyntax(
    SyntaxToken openParenToken,
    ReceiverParameterSyntax? receiver,
    SeparatedSyntaxList<ParameterSyntax> parameters,
    SyntaxToken closeParenToken) : SyntaxNode(SyntaxKind.ParameterList, NodeSpan.From(openParenToken.Span, closeParenToken.Span))
{
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ReceiverParameterSyntax? Receiver { get; } = receiver;
    public SeparatedSyntaxList<ParameterSyntax> Parameters { get; } = parameters;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents a parameter that names the type of 'this' to hold its annotations</summary>
public sealed class ReceiverParameterSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    TypeSyntax type,
    NameSyntax? qualifier,
    SyntaxToken dotToken,
    SyntaxToken thisKeyword,
    SyntaxToken commaToken) : SyntaxNode(
        SyntaxKind.ReceiverParameter,
        NodeSpan.From(annotations, default, type.Span, thisKeyword.Span))
{
    public SyntaxList<AnnotationSyntax> Annotations { get; } = annotations;
    public TypeSyntax Type { get; } = type;
    public NameSyntax? Qualifier { get; } = qualifier;
    public SyntaxToken DotToken { get; } = dotToken; // optional
    public SyntaxToken ThisKeyword { get; } = thisKeyword;
    public SyntaxToken CommaToken { get; } = commaToken; // Absent without parameters after it
}

///<summary>Represents one parameter or record component</summary>
public sealed class ParameterSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxTokenList modifiers,
    TypeSyntax? type,
    SyntaxList<AnnotationSyntax> ellipsisAnnotations,
    SyntaxToken ellipsisToken,
    SyntaxToken identifier,
    SyntaxList<ArrayRankSpecifierSyntax> rankSpecifiers) : SyntaxNode(
        SyntaxKind.Parameter,
        NodeSpan.From(
            annotations,
            modifiers,
            type?.Span ?? identifier.Span,
            rankSpecifiers.Count > 0 ? rankSpecifiers[rankSpecifiers.Count - 1].Span : identifier.Span))
{
    public SyntaxList<AnnotationSyntax> Annotations { get; } = annotations;
    public SyntaxTokenList Modifiers { get; } = modifiers;
    public TypeSyntax? Type { get; } = type; // Omitted by lambdas
    public SyntaxList<AnnotationSyntax> EllipsisAnnotations { get; } = ellipsisAnnotations;
    public SyntaxToken EllipsisToken { get; } = ellipsisToken; // optional
    public SyntaxToken Identifier { get; } = identifier;
    public SyntaxList<ArrayRankSpecifierSyntax> RankSpecifiers { get; } = rankSpecifiers;
}

///<summary>Represents a type followed by one or more variable declarators</summary>
public sealed class VariableDeclarationSyntax(TypeSyntax type, SeparatedSyntaxList<VariableDeclaratorSyntax> variables)
    : SyntaxNode(SyntaxKind.VariableDeclaration, NodeSpan.From(type.Span, variables[variables.Count - 1].Span))
{
    public TypeSyntax Type { get; } = type;
    public SeparatedSyntaxList<VariableDeclaratorSyntax> Variables { get; } = variables;
}

///<summary>Represents a variable name with optional array brackets and initializer</summary>
public sealed class VariableDeclaratorSyntax(
    SyntaxToken identifier,
    SyntaxList<ArrayRankSpecifierSyntax> rankSpecifiers,
    EqualsValueClauseSyntax? initializer) : SyntaxNode(
        SyntaxKind.VariableDeclarator,
        NodeSpan.From(
            identifier.Span,
            initializer?.Span ??
            (rankSpecifiers.Count > 0 ? rankSpecifiers[rankSpecifiers.Count - 1].Span : identifier.Span)))
{
    public SyntaxToken Identifier { get; } = identifier;
    public SyntaxList<ArrayRankSpecifierSyntax> RankSpecifiers { get; } = rankSpecifiers;
    public EqualsValueClauseSyntax? Initializer { get; } = initializer;
}

///<summary>Represents an initializer introduced by '='</summary>
public sealed class EqualsValueClauseSyntax(SyntaxToken equalsToken, ExpressionSyntax value)
    : SyntaxNode(SyntaxKind.EqualsValueClause, NodeSpan.From(equalsToken.Span, value.Span))
{
    public SyntaxToken EqualsToken { get; } = equalsToken;
    public ExpressionSyntax Value { get; } = value;
}

///<summary>Represents an annotation, which is an expression as the value of another annotation's element</summary>
public sealed class AnnotationSyntax(SyntaxToken atToken, NameSyntax name, AnnotationArgumentListSyntax? argumentList)
    : ExpressionSyntax(SyntaxKind.Annotation, NodeSpan.From(atToken.Span, argumentList?.Span ?? name.Span))
{
    public SyntaxToken AtToken { get; } = atToken;
    public NameSyntax Name { get; } = name;
    public AnnotationArgumentListSyntax? ArgumentList { get; } = argumentList;
}

///<summary>Represents the parenthesized element values of an annotation</summary>
public sealed class AnnotationArgumentListSyntax(
    SyntaxToken openParenToken,
    SeparatedSyntaxList<AnnotationArgumentSyntax> arguments,
    SyntaxToken closeParenToken)
    : SyntaxNode(SyntaxKind.AnnotationArgumentList, NodeSpan.From(openParenToken.Span, closeParenToken.Span))
{
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public SeparatedSyntaxList<AnnotationArgumentSyntax> Arguments { get; } = arguments;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents one element value of an annotation</summary>
public sealed class AnnotationArgumentSyntax(SyntaxToken identifier, SyntaxToken equalsToken, ExpressionSyntax value) : SyntaxNode(
    SyntaxKind.AnnotationArgument,
    NodeSpan.From(identifier.Kind != SyntaxKind.None ? identifier.Span : value.Span, value.Span))
{
    public SyntaxToken Identifier { get; } = identifier; // Omitted by a single value
    public SyntaxToken EqualsToken { get; } = equalsToken; // Omitted together with the name
    public ExpressionSyntax Value { get; } = value;
}

// Statements

///<summary>Represents statements in braces</summary>
public sealed class BlockSyntax(SyntaxToken openBraceToken, SyntaxList<StatementSyntax> statements, SyntaxToken closeBraceToken)
    : StatementSyntax(SyntaxKind.Block, NodeSpan.From(openBraceToken.Span, closeBraceToken.Span))
{
    public SyntaxToken OpenBraceToken { get; } = openBraceToken;
    public SyntaxList<StatementSyntax> Statements { get; } = statements;
    public SyntaxToken CloseBraceToken { get; } = closeBraceToken;
}

///<summary>Represents a local variable declaration</summary>
public sealed class LocalDeclarationStatementSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxTokenList modifiers,
    VariableDeclarationSyntax declaration,
    SyntaxToken semicolonToken) : StatementSyntax(
        SyntaxKind.LocalDeclarationStatement,
        NodeSpan.From(annotations, modifiers, declaration.Span, semicolonToken.Span))
{
    public SyntaxList<AnnotationSyntax> Annotations { get; } = annotations;
    public SyntaxTokenList Modifiers { get; } = modifiers;
    public VariableDeclarationSyntax Declaration { get; } = declaration;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents a type declared in a block</summary>
public sealed class LocalTypeDeclarationStatementSyntax(TypeDeclarationSyntax declaration)
    : StatementSyntax(SyntaxKind.LocalTypeDeclarationStatement, declaration.Span)
{
    public TypeDeclarationSyntax Declaration { get; } = declaration;
}

///<summary>Represents a statement with only a semicolon</summary>
public sealed class EmptyStatementSyntax(SyntaxToken semicolonToken)
    : StatementSyntax(SyntaxKind.EmptyStatement, semicolonToken.Span)
{
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents an expression used as a statement or as the value of a switch rule</summary>
public sealed class ExpressionStatementSyntax(ExpressionSyntax expression, SyntaxToken semicolonToken)
    : StatementSyntax(SyntaxKind.ExpressionStatement, NodeSpan.From(expression.Span, semicolonToken.Span))
{
    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents a statement with a label</summary>
public sealed class LabeledStatementSyntax(SyntaxToken identifier, SyntaxToken colonToken, StatementSyntax statement)
    : StatementSyntax(SyntaxKind.LabeledStatement, NodeSpan.From(identifier.Span, statement.Span))
{
    public SyntaxToken Identifier { get; } = identifier;
    public SyntaxToken ColonToken { get; } = colonToken;
    public StatementSyntax Statement { get; } = statement;
}

///<summary>Represents an if statement</summary>
public sealed class IfStatementSyntax(
    SyntaxToken ifKeyword,
    SyntaxToken openParenToken,
    ExpressionSyntax condition,
    SyntaxToken closeParenToken,
    StatementSyntax statement,
    ElseClauseSyntax? elseClause)
    : StatementSyntax(SyntaxKind.IfStatement, NodeSpan.From(ifKeyword.Span, elseClause?.Span ?? statement.Span))
{
    public SyntaxToken IfKeyword { get; } = ifKeyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ExpressionSyntax Condition { get; } = condition;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
    public StatementSyntax Statement { get; } = statement;
    public ElseClauseSyntax? Else { get; } = elseClause;
}

///<summary>Represents the else part of an if statement</summary>
public sealed class ElseClauseSyntax(SyntaxToken elseKeyword, StatementSyntax statement)
    : SyntaxNode(SyntaxKind.ElseClause, NodeSpan.From(elseKeyword.Span, statement.Span))
{
    public SyntaxToken ElseKeyword { get; } = elseKeyword;
    public StatementSyntax Statement { get; } = statement;
}

///<summary>Represents a while loop</summary>
public sealed class WhileStatementSyntax(
    SyntaxToken whileKeyword,
    SyntaxToken openParenToken,
    ExpressionSyntax condition,
    SyntaxToken closeParenToken,
    StatementSyntax statement) : StatementSyntax(SyntaxKind.WhileStatement, NodeSpan.From(whileKeyword.Span, statement.Span))
{
    public SyntaxToken WhileKeyword { get; } = whileKeyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ExpressionSyntax Condition { get; } = condition;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
    public StatementSyntax Statement { get; } = statement;
}

///<summary>Represents a do loop</summary>
public sealed class DoStatementSyntax(
    SyntaxToken doKeyword,
    StatementSyntax statement,
    SyntaxToken whileKeyword,
    SyntaxToken openParenToken,
    ExpressionSyntax condition,
    SyntaxToken closeParenToken,
    SyntaxToken semicolonToken) : StatementSyntax(SyntaxKind.DoStatement, NodeSpan.From(doKeyword.Span, semicolonToken.Span))
{
    public SyntaxToken DoKeyword { get; } = doKeyword;
    public StatementSyntax Statement { get; } = statement;
    public SyntaxToken WhileKeyword { get; } = whileKeyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ExpressionSyntax Condition { get; } = condition;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents a for loop with either a declaration or initializer expressions</summary>
public sealed class ForStatementSyntax(
    SyntaxToken forKeyword,
    SyntaxToken openParenToken,
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxTokenList modifiers,
    VariableDeclarationSyntax? declaration,
    SeparatedSyntaxList<ExpressionSyntax> initializers,
    SyntaxToken firstSemicolonToken,
    ExpressionSyntax? condition,
    SyntaxToken secondSemicolonToken,
    SeparatedSyntaxList<ExpressionSyntax> incrementors,
    SyntaxToken closeParenToken,
    StatementSyntax statement) : StatementSyntax(SyntaxKind.ForStatement, NodeSpan.From(forKeyword.Span, statement.Span))
{
    public SyntaxToken ForKeyword { get; } = forKeyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public SyntaxList<AnnotationSyntax> Annotations { get; } = annotations;
    public SyntaxTokenList Modifiers { get; } = modifiers;
    public VariableDeclarationSyntax? Declaration { get; } = declaration;
    public SeparatedSyntaxList<ExpressionSyntax> Initializers { get; } = initializers;
    public SyntaxToken FirstSemicolonToken { get; } = firstSemicolonToken;
    public ExpressionSyntax? Condition { get; } = condition;
    public SyntaxToken SecondSemicolonToken { get; } = secondSemicolonToken;
    public SeparatedSyntaxList<ExpressionSyntax> Incrementors { get; } = incrementors;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
    public StatementSyntax Statement { get; } = statement;
}

///<summary>Represents a for loop over the elements of an array or iterable</summary>
public sealed class ForEachStatementSyntax(
    SyntaxToken forKeyword,
    SyntaxToken openParenToken,
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxTokenList modifiers,
    TypeSyntax type,
    VariableDeclaratorSyntax variable,
    SyntaxToken colonToken,
    ExpressionSyntax expression,
    SyntaxToken closeParenToken,
    StatementSyntax statement) : StatementSyntax(SyntaxKind.ForEachStatement, NodeSpan.From(forKeyword.Span, statement.Span))
{
    public SyntaxToken ForKeyword { get; } = forKeyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public SyntaxList<AnnotationSyntax> Annotations { get; } = annotations;
    public SyntaxTokenList Modifiers { get; } = modifiers;
    public TypeSyntax Type { get; } = type;
    public VariableDeclaratorSyntax Variable { get; } = variable;
    public SyntaxToken ColonToken { get; } = colonToken;
    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
    public StatementSyntax Statement { get; } = statement;
}

///<summary>Represents a switch statement</summary>
public sealed class SwitchStatementSyntax(
    SyntaxToken switchKeyword,
    SyntaxToken openParenToken,
    ExpressionSyntax expression,
    SyntaxToken closeParenToken,
    SyntaxToken openBraceToken,
    SyntaxList<SwitchSectionSyntax> sections,
    SyntaxToken closeBraceToken)
    : StatementSyntax(SyntaxKind.SwitchStatement, NodeSpan.From(switchKeyword.Span, closeBraceToken.Span))
{
    public SyntaxToken SwitchKeyword { get; } = switchKeyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
    public SyntaxToken OpenBraceToken { get; } = openBraceToken;
    public SyntaxList<SwitchSectionSyntax> Sections { get; } = sections;
    public SyntaxToken CloseBraceToken { get; } = closeBraceToken;
}

///<summary>Represents a statement that gives a switch expression its value</summary>
public sealed class YieldStatementSyntax(SyntaxToken yieldKeyword, ExpressionSyntax expression, SyntaxToken semicolonToken)
    : StatementSyntax(SyntaxKind.YieldStatement, NodeSpan.From(yieldKeyword.Span, semicolonToken.Span))
{
    public SyntaxToken YieldKeyword { get; } = yieldKeyword;
    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents a return statement</summary>
public sealed class ReturnStatementSyntax(SyntaxToken returnKeyword, ExpressionSyntax? expression, SyntaxToken semicolonToken)
    : StatementSyntax(SyntaxKind.ReturnStatement, NodeSpan.From(returnKeyword.Span, semicolonToken.Span))
{
    public SyntaxToken ReturnKeyword { get; } = returnKeyword;
    public ExpressionSyntax? Expression { get; } = expression;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents a break statement</summary>
public sealed class BreakStatementSyntax(SyntaxToken breakKeyword, SyntaxToken label, SyntaxToken semicolonToken)
    : StatementSyntax(SyntaxKind.BreakStatement, NodeSpan.From(breakKeyword.Span, semicolonToken.Span))
{
    public SyntaxToken BreakKeyword { get; } = breakKeyword;
    public SyntaxToken Label { get; } = label; // optional
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents a continue statement</summary>
public sealed class ContinueStatementSyntax(SyntaxToken continueKeyword, SyntaxToken label, SyntaxToken semicolonToken)
    : StatementSyntax(SyntaxKind.ContinueStatement, NodeSpan.From(continueKeyword.Span, semicolonToken.Span))
{
    public SyntaxToken ContinueKeyword { get; } = continueKeyword;
    public SyntaxToken Label { get; } = label; // optional
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents a throw statement</summary>
public sealed class ThrowStatementSyntax(SyntaxToken throwKeyword, ExpressionSyntax expression, SyntaxToken semicolonToken)
    : StatementSyntax(SyntaxKind.ThrowStatement, NodeSpan.From(throwKeyword.Span, semicolonToken.Span))
{
    public SyntaxToken ThrowKeyword { get; } = throwKeyword;
    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents an assert statement with an optional detail message</summary>
public sealed class AssertStatementSyntax(
    SyntaxToken assertKeyword,
    ExpressionSyntax condition,
    SyntaxToken colonToken,
    ExpressionSyntax? message,
    SyntaxToken semicolonToken)
    : StatementSyntax(SyntaxKind.AssertStatement, NodeSpan.From(assertKeyword.Span, semicolonToken.Span))
{
    public SyntaxToken AssertKeyword { get; } = assertKeyword;
    public ExpressionSyntax Condition { get; } = condition;
    public SyntaxToken ColonToken { get; } = colonToken; // optional
    public ExpressionSyntax? Message { get; } = message;
    public SyntaxToken SemicolonToken { get; } = semicolonToken;
}

///<summary>Represents a synchronized statement</summary>
public sealed class SynchronizedStatementSyntax(
    SyntaxToken synchronizedKeyword,
    SyntaxToken openParenToken,
    ExpressionSyntax expression,
    SyntaxToken closeParenToken,
    BlockSyntax block)
    : StatementSyntax(SyntaxKind.SynchronizedStatement, NodeSpan.From(synchronizedKeyword.Span, block.Span))
{
    public SyntaxToken SynchronizedKeyword { get; } = synchronizedKeyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
    public BlockSyntax Block { get; } = block;
}

///<summary>Represents a try statement</summary>
public sealed class TryStatementSyntax(
    SyntaxToken tryKeyword,
    ResourceListSyntax? resourceList,
    BlockSyntax block,
    SyntaxList<CatchClauseSyntax> catches,
    FinallyClauseSyntax? finallyClause) : StatementSyntax(
        SyntaxKind.TryStatement,
        NodeSpan.From(
            tryKeyword.Span,
            finallyClause?.Span ?? (catches.Count > 0 ? catches[catches.Count - 1].Span : block.Span)))
{
    public SyntaxToken TryKeyword { get; } = tryKeyword;
    public ResourceListSyntax? ResourceList { get; } = resourceList;
    public BlockSyntax Block { get; } = block;
    public SyntaxList<CatchClauseSyntax> Catches { get; } = catches;
    public FinallyClauseSyntax? Finally { get; } = finallyClause;
}

///<summary>Represents the semicolon-separated resources of a try statement</summary>
public sealed class ResourceListSyntax(
    SyntaxToken openParenToken,
    SeparatedSyntaxList<ResourceSyntax> resources,
    SyntaxToken closeParenToken) : SyntaxNode(SyntaxKind.ResourceList, NodeSpan.From(openParenToken.Span, closeParenToken.Span))
{
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public SeparatedSyntaxList<ResourceSyntax> Resources { get; } = resources;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents a resource declared as a variable</summary>
public sealed class DeclarationResourceSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxTokenList modifiers,
    TypeSyntax type,
    VariableDeclaratorSyntax variable) : ResourceSyntax(
        SyntaxKind.DeclarationResource,
        NodeSpan.From(annotations, modifiers, type.Span, variable.Span))
{
    public SyntaxList<AnnotationSyntax> Annotations { get; } = annotations;
    public SyntaxTokenList Modifiers { get; } = modifiers;
    public TypeSyntax Type { get; } = type;
    public VariableDeclaratorSyntax Variable { get; } = variable;
}

///<summary>Represents a resource that is an existing variable</summary>
public sealed class ExpressionResourceSyntax(ExpressionSyntax expression)
    : ResourceSyntax(SyntaxKind.ExpressionResource, expression.Span)
{
    public ExpressionSyntax Expression { get; } = expression;
}

///<summary>Represents a catch clause</summary>
public sealed class CatchClauseSyntax(SyntaxToken catchKeyword, CatchDeclarationSyntax declaration, BlockSyntax block)
    : SyntaxNode(SyntaxKind.CatchClause, NodeSpan.From(catchKeyword.Span, block.Span))
{
    public SyntaxToken CatchKeyword { get; } = catchKeyword;
    public CatchDeclarationSyntax Declaration { get; } = declaration;
    public BlockSyntax Block { get; } = block;
}

///<summary>Represents the parenthesized parameter of a catch clause</summary>
public sealed class CatchDeclarationSyntax(
    SyntaxToken openParenToken,
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxTokenList modifiers,
    TypeSyntax type,
    SyntaxToken identifier,
    SyntaxToken closeParenToken)
    : SyntaxNode(SyntaxKind.CatchDeclaration, NodeSpan.From(openParenToken.Span, closeParenToken.Span))
{
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public SyntaxList<AnnotationSyntax> Annotations { get; } = annotations;
    public SyntaxTokenList Modifiers { get; } = modifiers;
    public TypeSyntax Type { get; } = type;
    public SyntaxToken Identifier { get; } = identifier;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents a finally clause</summary>
public sealed class FinallyClauseSyntax(SyntaxToken finallyKeyword, BlockSyntax block)
    : SyntaxNode(SyntaxKind.FinallyClause, NodeSpan.From(finallyKeyword.Span, block.Span))
{
    public SyntaxToken FinallyKeyword { get; } = finallyKeyword;
    public BlockSyntax Block { get; } = block;
}

// Switch bodies and patterns

///<summary>Represents the labels and statements of a switch section</summary>
///<remarks>A rule has a single label that ends with '->' and a single statement</remarks>
public sealed class SwitchSectionSyntax(SyntaxList<SwitchLabelSyntax> labels, SyntaxList<StatementSyntax> statements) : SyntaxNode(
    SyntaxKind.SwitchSection,
    NodeSpan.From(labels[0].Span, statements.Count > 0 ? statements[statements.Count - 1].Span : labels[labels.Count - 1].Span))
{
    public SyntaxList<SwitchLabelSyntax> Labels { get; } = labels;
    public SyntaxList<StatementSyntax> Statements { get; } = statements;
    public bool IsRule => Labels[Labels.Count - 1].SeparatorToken.Kind == SyntaxKind.MinusGreaterThanToken;
}

///<summary>Represents a case label with one or more constants or patterns</summary>
public sealed class CaseSwitchLabelSyntax(
    SyntaxToken caseKeyword,
    SeparatedSyntaxList<PatternSyntax> patterns,
    WhenClauseSyntax? whenClause,
    SyntaxToken separatorToken) : SwitchLabelSyntax(SyntaxKind.CaseSwitchLabel, caseKeyword, separatorToken)
{
    public SeparatedSyntaxList<PatternSyntax> Patterns { get; } = patterns;
    public WhenClauseSyntax? WhenClause { get; } = whenClause;
}

///<summary>Represents a default label</summary>
public sealed class DefaultSwitchLabelSyntax(SyntaxToken defaultKeyword, SyntaxToken separatorToken)
    : SwitchLabelSyntax(SyntaxKind.DefaultSwitchLabel, defaultKeyword, separatorToken);

///<summary>Represents the guard of a case label</summary>
public sealed class WhenClauseSyntax(SyntaxToken whenKeyword, ExpressionSyntax condition)
    : SyntaxNode(SyntaxKind.WhenClause, NodeSpan.From(whenKeyword.Span, condition.Span))
{
    public SyntaxToken WhenKeyword { get; } = whenKeyword;
    public ExpressionSyntax Condition { get; } = condition;
}

///<summary>Represents an expression matched by value</summary>
public sealed class ConstantPatternSyntax(ExpressionSyntax expression)
    : PatternSyntax(SyntaxKind.ConstantPattern, expression.Span)
{
    public ExpressionSyntax Expression { get; } = expression;
}

///<summary>Represents 'default' after 'null' in a case label</summary>
public sealed class DefaultPatternSyntax(SyntaxToken defaultKeyword)
    : PatternSyntax(SyntaxKind.DefaultPattern, defaultKeyword.Span)
{
    public SyntaxToken DefaultKeyword { get; } = defaultKeyword;
}

///<summary>Represents the type of an instanceof expression that declares no variable</summary>
public sealed class TypePatternSyntax(TypeSyntax type) : PatternSyntax(SyntaxKind.TypePattern, type.Span)
{
    public TypeSyntax Type { get; } = type;
}

///<summary>Represents a type test that declares a variable</summary>
public sealed class DeclarationPatternSyntax(
    SyntaxList<AnnotationSyntax> annotations,
    SyntaxTokenList modifiers,
    TypeSyntax type,
    SyntaxToken identifier) : PatternSyntax(
        SyntaxKind.DeclarationPattern,
        NodeSpan.From(annotations, modifiers, type.Span, identifier.Span))
{
    public SyntaxList<AnnotationSyntax> Annotations { get; } = annotations;
    public SyntaxTokenList Modifiers { get; } = modifiers;
    public TypeSyntax Type { get; } = type;
    public SyntaxToken Identifier { get; } = identifier;
}

///<summary>Represents a record type with patterns for its components</summary>
public sealed class RecordPatternSyntax(
    TypeSyntax type,
    SyntaxToken openParenToken,
    SeparatedSyntaxList<PatternSyntax> subpatterns,
    SyntaxToken closeParenToken) : PatternSyntax(SyntaxKind.RecordPattern, NodeSpan.From(type.Span, closeParenToken.Span))
{
    public TypeSyntax Type { get; } = type;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public SeparatedSyntaxList<PatternSyntax> Subpatterns { get; } = subpatterns;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents '_', which matches any record component</summary>
public sealed class UnnamedPatternSyntax(SyntaxToken underscoreToken)
    : PatternSyntax(SyntaxKind.UnnamedPattern, underscoreToken.Span)
{
    public SyntaxToken UnderscoreToken { get; } = underscoreToken;
}

// Expressions

///<summary>Represents a literal</summary>
public sealed class LiteralExpressionSyntax(SyntaxKind kind, SyntaxToken literalToken) : ExpressionSyntax(kind, literalToken.Span)
{
    public SyntaxToken LiteralToken { get; } = literalToken;
}

///<summary>Represents an expression in parentheses</summary>
public sealed class ParenthesizedExpressionSyntax(
    SyntaxToken openParenToken,
    ExpressionSyntax expression,
    SyntaxToken closeParenToken)
    : ExpressionSyntax(SyntaxKind.ParenthesizedExpression, NodeSpan.From(openParenToken.Span, closeParenToken.Span))
{
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents 'this', possibly of an enclosing class</summary>
///<remarks>An invocation of it is an explicit constructor invocation, which can have type arguments</remarks>
public sealed class ThisExpressionSyntax(
    ExpressionSyntax? qualifier,
    SyntaxToken dotToken,
    TypeArgumentListSyntax? typeArgumentList,
    SyntaxToken thisKeyword) : ExpressionSyntax(
        SyntaxKind.ThisExpression,
        NodeSpan.From(qualifier?.Span ?? typeArgumentList?.Span ?? thisKeyword.Span, thisKeyword.Span))
{
    public ExpressionSyntax? Qualifier { get; } = qualifier;
    public SyntaxToken DotToken { get; } = dotToken; // Absent without a qualifier
    public TypeArgumentListSyntax? TypeArgumentList { get; } = typeArgumentList;
    public SyntaxToken ThisKeyword { get; } = thisKeyword;
}

///<summary>Represents 'super', possibly of an enclosing class or a superinterface</summary>
///<remarks>An invocation of it is an explicit constructor invocation, which can have type arguments</remarks>
public sealed class SuperExpressionSyntax(
    ExpressionSyntax? qualifier,
    SyntaxToken dotToken,
    TypeArgumentListSyntax? typeArgumentList,
    SyntaxToken superKeyword) : ExpressionSyntax(
        SyntaxKind.SuperExpression,
        NodeSpan.From(qualifier?.Span ?? typeArgumentList?.Span ?? superKeyword.Span, superKeyword.Span))
{
    public ExpressionSyntax? Qualifier { get; } = qualifier;
    public SyntaxToken DotToken { get; } = dotToken; // Absent without a qualifier
    public TypeArgumentListSyntax? TypeArgumentList { get; } = typeArgumentList;
    public SyntaxToken SuperKeyword { get; } = superKeyword;
}

///<summary>Represents a type followed by '.class'</summary>
public sealed class ClassLiteralExpressionSyntax(TypeSyntax type, SyntaxToken dotToken, SyntaxToken classKeyword)
    : ExpressionSyntax(SyntaxKind.ClassLiteralExpression, NodeSpan.From(type.Span, classKeyword.Span))
{
    public TypeSyntax Type { get; } = type;
    public SyntaxToken DotToken { get; } = dotToken;
    public SyntaxToken ClassKeyword { get; } = classKeyword;
}

///<summary>Represents a member selected from an expression, package or type</summary>
public sealed class MemberAccessExpressionSyntax(
    ExpressionSyntax expression,
    SyntaxToken dotToken,
    TypeArgumentListSyntax? typeArgumentList,
    IdentifierNameSyntax name)
    : ExpressionSyntax(SyntaxKind.MemberAccessExpression, NodeSpan.From(expression.Span, name.Span))
{
    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken DotToken { get; } = dotToken;
    public TypeArgumentListSyntax? TypeArgumentList { get; } = typeArgumentList; // Arguments of an invoked generic method
    public IdentifierNameSyntax Name { get; } = name;
}

///<summary>Represents an array element access</summary>
public sealed class ElementAccessExpressionSyntax(
    ExpressionSyntax expression,
    SyntaxToken openBracketToken,
    ExpressionSyntax index,
    SyntaxToken closeBracketToken)
    : ExpressionSyntax(SyntaxKind.ElementAccessExpression, NodeSpan.From(expression.Span, closeBracketToken.Span))
{
    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken OpenBracketToken { get; } = openBracketToken;
    public ExpressionSyntax Index { get; } = index;
    public SyntaxToken CloseBracketToken { get; } = closeBracketToken;
}

///<summary>Represents a method or constructor invocation</summary>
public sealed class InvocationExpressionSyntax(ExpressionSyntax expression, ArgumentListSyntax argumentList)
    : ExpressionSyntax(SyntaxKind.InvocationExpression, NodeSpan.From(expression.Span, argumentList.Span))
{
    public ExpressionSyntax Expression { get; } = expression;
    public ArgumentListSyntax ArgumentList { get; } = argumentList;
}

///<summary>Represents comma-separated arguments in parentheses</summary>
public sealed class ArgumentListSyntax(
    SyntaxToken openParenToken,
    SeparatedSyntaxList<ExpressionSyntax> arguments,
    SyntaxToken closeParenToken) : SyntaxNode(SyntaxKind.ArgumentList, NodeSpan.From(openParenToken.Span, closeParenToken.Span))
{
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public SeparatedSyntaxList<ExpressionSyntax> Arguments { get; } = arguments;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
}

///<summary>Represents a reference to a method, constructor or array creation</summary>
public sealed class MethodReferenceExpressionSyntax(
    ExpressionSyntax expression,
    SyntaxToken colonColonToken,
    TypeArgumentListSyntax? typeArgumentList,
    SyntaxToken nameToken)
    : ExpressionSyntax(SyntaxKind.MethodReferenceExpression, NodeSpan.From(expression.Span, nameToken.Span))
{
    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken ColonColonToken { get; } = colonColonToken;
    public TypeArgumentListSyntax? TypeArgumentList { get; } = typeArgumentList;
    public SyntaxToken NameToken { get; } = nameToken; // Identifier or 'new'
}

///<summary>Represents the creation of a class instance</summary>
public sealed class ObjectCreationExpressionSyntax(
    ExpressionSyntax? qualifier,
    SyntaxToken dotToken,
    SyntaxToken newKeyword,
    TypeArgumentListSyntax? typeArgumentList,
    TypeSyntax type,
    ArgumentListSyntax argumentList,
    ClassBodySyntax? body) : ExpressionSyntax(
        SyntaxKind.ObjectCreationExpression,
        NodeSpan.From(qualifier?.Span ?? newKeyword.Span, body?.Span ?? argumentList.Span))
{
    public ExpressionSyntax? Qualifier { get; } = qualifier;
    public SyntaxToken DotToken { get; } = dotToken; // Absent without a qualifier
    public SyntaxToken NewKeyword { get; } = newKeyword;
    public TypeArgumentListSyntax? TypeArgumentList { get; } = typeArgumentList; // Arguments of a generic constructor
    public TypeSyntax Type { get; } = type;
    public ArgumentListSyntax ArgumentList { get; } = argumentList;
    public ClassBodySyntax? Body { get; } = body;
}

///<summary>Represents the creation of an array with sizes or an initializer</summary>
public sealed class ArrayCreationExpressionSyntax(
    SyntaxToken newKeyword,
    ArrayTypeSyntax type,
    ArrayInitializerExpressionSyntax? initializer)
    : ExpressionSyntax(SyntaxKind.ArrayCreationExpression, NodeSpan.From(newKeyword.Span, initializer?.Span ?? type.Span))
{
    public SyntaxToken NewKeyword { get; } = newKeyword;
    public ArrayTypeSyntax Type { get; } = type;
    public ArrayInitializerExpressionSyntax? Initializer { get; } = initializer;
}

///<summary>Represents the elements of an array in braces</summary>
public sealed class ArrayInitializerExpressionSyntax(
    SyntaxToken openBraceToken,
    SeparatedSyntaxList<ExpressionSyntax> expressions,
    SyntaxToken closeBraceToken)
    : ExpressionSyntax(SyntaxKind.ArrayInitializerExpression, NodeSpan.From(openBraceToken.Span, closeBraceToken.Span))
{
    public SyntaxToken OpenBraceToken { get; } = openBraceToken;
    public SeparatedSyntaxList<ExpressionSyntax> Expressions { get; } = expressions;
    public SyntaxToken CloseBraceToken { get; } = closeBraceToken;
}

///<summary>Represents an operator in front of its operand</summary>
public sealed class PrefixUnaryExpressionSyntax(SyntaxKind kind, SyntaxToken operatorToken, ExpressionSyntax operand)
    : ExpressionSyntax(kind, NodeSpan.From(operatorToken.Span, operand.Span))
{
    public SyntaxToken OperatorToken { get; } = operatorToken;
    public ExpressionSyntax Operand { get; } = operand;
}

///<summary>Represents an operator after its operand</summary>
public sealed class PostfixUnaryExpressionSyntax(SyntaxKind kind, ExpressionSyntax operand, SyntaxToken operatorToken)
    : ExpressionSyntax(kind, NodeSpan.From(operand.Span, operatorToken.Span))
{
    public ExpressionSyntax Operand { get; } = operand;
    public SyntaxToken OperatorToken { get; } = operatorToken;
}

///<summary>Represents a conversion to a type in parentheses</summary>
public sealed class CastExpressionSyntax(
    SyntaxToken openParenToken,
    TypeSyntax type,
    SyntaxToken closeParenToken,
    ExpressionSyntax expression) : ExpressionSyntax(SyntaxKind.CastExpression, NodeSpan.From(openParenToken.Span, expression.Span))
{
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public TypeSyntax Type { get; } = type;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
    public ExpressionSyntax Expression { get; } = expression;
}

///<summary>Represents an operator between two operands</summary>
public sealed class BinaryExpressionSyntax(
    SyntaxKind kind,
    ExpressionSyntax left,
    SyntaxToken operatorToken,
    ExpressionSyntax right) : ExpressionSyntax(kind, NodeSpan.From(left.Span, right.Span))
{
    public ExpressionSyntax Left { get; } = left;
    public SyntaxToken OperatorToken { get; } = operatorToken;
    public ExpressionSyntax Right { get; } = right;
}

///<summary>Represents a type test, a plain type is a type pattern</summary>
public sealed class InstanceOfExpressionSyntax(
    ExpressionSyntax expression,
    SyntaxToken instanceOfKeyword,
    PatternSyntax pattern) : ExpressionSyntax(SyntaxKind.InstanceOfExpression, NodeSpan.From(expression.Span, pattern.Span))
{
    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken InstanceOfKeyword { get; } = instanceOfKeyword;
    public PatternSyntax Pattern { get; } = pattern;
}

///<summary>Represents a conditional expression</summary>
public sealed class ConditionalExpressionSyntax(
    ExpressionSyntax condition,
    SyntaxToken questionToken,
    ExpressionSyntax whenTrue,
    SyntaxToken colonToken,
    ExpressionSyntax whenFalse)
    : ExpressionSyntax(SyntaxKind.ConditionalExpression, NodeSpan.From(condition.Span, whenFalse.Span))
{
    public ExpressionSyntax Condition { get; } = condition;
    public SyntaxToken QuestionToken { get; } = questionToken;
    public ExpressionSyntax WhenTrue { get; } = whenTrue;
    public SyntaxToken ColonToken { get; } = colonToken;
    public ExpressionSyntax WhenFalse { get; } = whenFalse;
}

///<summary>Represents a simple or compound assignment</summary>
public sealed class AssignmentExpressionSyntax(
    SyntaxKind kind,
    ExpressionSyntax left,
    SyntaxToken operatorToken,
    ExpressionSyntax right) : ExpressionSyntax(kind, NodeSpan.From(left.Span, right.Span))
{
    public ExpressionSyntax Left { get; } = left;
    public SyntaxToken OperatorToken { get; } = operatorToken;
    public ExpressionSyntax Right { get; } = right;
}

///<summary>Represents a switch expression</summary>
public sealed class SwitchExpressionSyntax(
    SyntaxToken switchKeyword,
    SyntaxToken openParenToken,
    ExpressionSyntax expression,
    SyntaxToken closeParenToken,
    SyntaxToken openBraceToken,
    SyntaxList<SwitchSectionSyntax> sections,
    SyntaxToken closeBraceToken)
    : ExpressionSyntax(SyntaxKind.SwitchExpression, NodeSpan.From(switchKeyword.Span, closeBraceToken.Span))
{
    public SyntaxToken SwitchKeyword { get; } = switchKeyword;
    public SyntaxToken OpenParenToken { get; } = openParenToken;
    public ExpressionSyntax Expression { get; } = expression;
    public SyntaxToken CloseParenToken { get; } = closeParenToken;
    public SyntaxToken OpenBraceToken { get; } = openBraceToken;
    public SyntaxList<SwitchSectionSyntax> Sections { get; } = sections;
    public SyntaxToken CloseBraceToken { get; } = closeBraceToken;
}

///<summary>Base class for lambdas, whose body is a block or an expression</summary>
public abstract class LambdaExpressionSyntax(SyntaxKind kind, SyntaxToken arrowToken, SyntaxNode body, TextSpan span)
    : ExpressionSyntax(kind, span)
{
    public SyntaxToken ArrowToken { get; } = arrowToken;
    public BlockSyntax? Block { get; } = body as BlockSyntax;
    public ExpressionSyntax? ExpressionBody { get; } = body as ExpressionSyntax;
}

///<summary>Represents a lambda with one unparenthesized parameter</summary>
public sealed class SimpleLambdaExpressionSyntax(ParameterSyntax parameter, SyntaxToken arrowToken, SyntaxNode body)
    : LambdaExpressionSyntax(SyntaxKind.SimpleLambdaExpression, arrowToken, body, NodeSpan.From(parameter.Span, body.Span))
{
    public ParameterSyntax Parameter { get; } = parameter;
}

///<summary>Represents a lambda with a parenthesized parameter list</summary>
public sealed class ParenthesizedLambdaExpressionSyntax(ParameterListSyntax parameterList, SyntaxToken arrowToken, SyntaxNode body)
    : LambdaExpressionSyntax(
        SyntaxKind.ParenthesizedLambdaExpression, arrowToken, body, NodeSpan.From(parameterList.Span, body.Span))
{
    public ParameterListSyntax ParameterList { get; } = parameterList;
}
