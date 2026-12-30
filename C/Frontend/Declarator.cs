using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;

namespace Cnidaria.C;


/// <summary>Identifies the storage class of a declaration</summary>
public enum StorageClass : byte
{
    None,
    Typedef,
    Extern,
    Static,
    Auto,
    Register,
    ThreadLocal
}

[Flags]
/// <summary>Flags that alter function declaration semantics</summary>
public enum FunctionSpecifiers : byte
{
    None = 0,
    Inline = 1,
    NoReturn = 2,
    NoInline = 4,
    /// <summary>Every operation rounds on its own, so a product never fuses with the sum that reads it</summary>
    NoContraction = 8
}


/// <summary>Normalized declaration specifiers shared by all declarators in a declaration</summary>
internal readonly struct DeclarationSpecifiers
{
    public QualifiedType BaseType { get; }
    public StorageClass StorageClass { get; }
    public TypeQualifiers Qualifiers { get; }
    public FunctionSpecifiers FunctionSpecifiers { get; }

    /// <summary>Gets the strictest alignment that is asked for, or zero without one</summary>
    public int Alignment { get; }

    public bool IsTypedef => StorageClass == StorageClass.Typedef;

    public DeclarationSpecifiers(
        QualifiedType baseType,
        StorageClass storageClass,
        TypeQualifiers qualifiers,
        FunctionSpecifiers functionSpecifiers,
        int alignment)
    {
        BaseType = baseType;
        StorageClass = storageClass;
        Qualifiers = qualifiers;
        FunctionSpecifiers = functionSpecifiers;
        Alignment = alignment;
    }
}
/// <summary>What only the first parse of a declaration uses: the target for sizeof and a sink for its diagnostics</summary>
internal sealed class DeclarationContext
{
    public TargetInfo Target { get; }
    public List<SemanticDiagnostic> Diagnostics { get; }

    public DeclarationContext(TargetInfo target, List<SemanticDiagnostic> diagnostics)
    {
        Target = target;
        Diagnostics = diagnostics;
    }
}

internal static class OffsetofEvaluator
{
    public static bool TryEvaluate(
        QualifiedType type,
        ImmutableArray<SyntaxToken> member,
        Scope scope,
        TargetInfo target,
        DeclarationContext? context,
        out long offset,
        out string error)
    {
        offset = 0;
        error = string.Empty;
        var current = type;
        var position = 0;
        var expectMember = true;
        try
        {
            while (expectMember || position < member.Length)
            {
                if (expectMember)
                {
                    if (position >= member.Length || member[position].Kind != SyntaxKind.IdentifierToken)
                    {
                        error = "Expected a member name in offsetof.";
                        return false;
                    }
                    if (current.Type is not TagType tagType || tagType.Symbol is not TagSymbol tag || tag.TagKind is not (TagKind.Struct or TagKind.Union) || !tag.IsComplete)
                    {
                        error = "offsetof requires a complete struct or union type.";
                        return false;
                    }
                    var name = member[position].Text;
                    if (!TryAddMemberOffset(tag, name, target, ref offset, out var field))
                    {
                        error = $"'{tag.TagKind.ToString().ToLowerInvariant()} {tag.Name}' has no member named '{name}'.";
                        return false;
                    }
                    if (field.IsBitField)
                    {
                        error = "offsetof cannot name a bit-field.";
                        return false;
                    }
                    current = field.Type;
                    position++;
                    expectMember = false;
                    continue;
                }

                if (member[position].Kind == SyntaxKind.DotToken)
                {
                    position++;
                    expectMember = true;
                    continue;
                }

                var close = FindClosingBracket(member, position);
                if (close < 0)
                {
                    error = "Expected '.' or '[' in the offsetof member designator.";
                    return false;
                }
                if (current.Type is not ArrayType array)
                {
                    error = "Subscripted offsetof member is not an array.";
                    return false;
                }
                if (!new DeclaratorParser.ArrayLengthExpressionEvaluator(member[(position + 1)..close], scope, context).TryEvaluate(out var index))
                {
                    error = "offsetof array index must be an integer constant expression.";
                    return false;
                }
                offset = checked(offset + index * target.SizeOf(array.ElementType));
                current = array.ElementType;
                position = close + 1;
            }
        }
        catch (OverflowException)
        {
            error = "offsetof result cannot be represented.";
            return false;
        }
        return true;
    }

    private static int FindClosingBracket(ImmutableArray<SyntaxToken> tokens, int open)
    {
        if (tokens[open].Kind != SyntaxKind.OpenBracketToken)
            return -1;
        var depth = 0;
        for (var i = open; i < tokens.Length; i++)
        {
            if (tokens[i].Kind == SyntaxKind.OpenBracketToken)
                depth++;
            else if (tokens[i].Kind == SyntaxKind.CloseBracketToken && --depth == 0)
                return i;
        }
        return -1;
    }

    private static bool TryAddMemberOffset(TagSymbol tag, string name, TargetInfo target, ref long offset, out FieldSymbol field)
    {
        if (tag.TryGetField(name, out var direct) && direct is not null)
        {
            offset = checked(offset + target.GetFieldPlacement(direct).ByteOffset);
            field = direct;
            return true;
        }
        foreach (var anonymous in tag.Fields)
        {
            if (anonymous.Name.Length != 0 || anonymous.Type.Type is not TagType tagType || tagType.Symbol is not TagSymbol inner || inner.TagKind is not (TagKind.Struct or TagKind.Union))
                continue;
            var inside = checked(offset + target.GetFieldPlacement(anonymous).ByteOffset);
            if (TryAddMemberOffset(inner, name, target, ref inside, out field))
            {
                offset = inside;
                return true;
            }
        }
        field = null!;
        return false;
    }
}

/// <summary>Resolves a type name such as the operand of a cast or of sizeof</summary>
internal static class TypeNameParser
{
    public static QualifiedType? Parse(ImmutableArray<SyntaxToken> tokens, Scope scope, TypeCatalog types, DeclarationContext? context = null)
    {
        if (tokens.IsDefaultOrEmpty)
            return null;

        // Type names reuse declaration parsing with an abstract declarator
        SplitTypeNameTokens(tokens, scope, out var specifierTokens, out var declaratorTokens);

        if (specifierTokens.Length == 0)
            return null;

        var specifiers = DeclarationTypeParser.ParseSpecifiers(specifierTokens, scope, types, context);
        if (declaratorTokens.Length == 0)
            return specifiers.BaseType;

        return DeclaratorTypeBuilder.Build(
            new DeclaratorSyntax(declaratorTokens, identifier: null),
            specifiers.BaseType,
            types,
            scope,
            context);
    }

    /// <summary>Reports whether a token can open a type name</summary>
    public static bool StartsTypeName(SyntaxToken token, Scope scope)
        => IsTypeNameSpecifierToken(token.Kind) || IsTypedefNameToken(token, scope);

    private static void SplitTypeNameTokens(
        ImmutableArray<SyntaxToken> tokens,
        Scope scope,
        out ImmutableArray<SyntaxToken> specifierTokens,
        out ImmutableArray<SyntaxToken> declaratorTokens)
    {
        var index = 0;
        var sawTypeSpecifier = false;

        while (index < tokens.Length)
        {
            var token = tokens[index];
            bool namesType = token.Kind == SyntaxKind.TypedefNameToken || IsTypedefNameToken(token, scope);
            if (!IsTypeNameSpecifierToken(token.Kind) && !namesType || sawTypeSpecifier && namesType)
                break;

            sawTypeSpecifier |= DeclarationTypeParser.IsTypeSpecifier(token.Kind) || namesType;
            index++;

            if (token.Kind is SyntaxKind.StructKeyword or SyntaxKind.UnionKeyword or SyntaxKind.EnumKeyword)
            {
                if (index < tokens.Length &&
                    tokens[index].Kind is SyntaxKind.IdentifierToken or SyntaxKind.TypedefNameToken)
                {
                    index++;
                }

                if (index < tokens.Length && tokens[index].Kind == SyntaxKind.OpenBraceToken)
                    SkipBalancedTokenSequence(tokens, ref index);

                continue;
            }

            if (IsParenthesizedTypeSpecifier(token.Kind) &&
                index < tokens.Length &&
                tokens[index].Kind == SyntaxKind.OpenParenToken)
            {
                SkipBalancedTokenSequence(tokens, ref index);
                continue;
            }
        }

        specifierTokens = tokens[..index];
        declaratorTokens = tokens[index..];
    }

    private static void SkipBalancedTokenSequence(
        ImmutableArray<SyntaxToken> tokens,
        ref int index)
    {
        if (index >= tokens.Length)
            return;

        var openKind = tokens[index].Kind;
        var closeKind = openKind switch
        {
            SyntaxKind.OpenParenToken => SyntaxKind.CloseParenToken,
            SyntaxKind.OpenBraceToken => SyntaxKind.CloseBraceToken,
            SyntaxKind.OpenBracketToken => SyntaxKind.CloseBracketToken,
            _ => SyntaxKind.None,
        };

        if (closeKind == SyntaxKind.None)
            return;

        var depth = 0;
        while (index < tokens.Length)
        {
            var token = tokens[index++];

            if (token.Kind == openKind)
            {
                depth++;
                continue;
            }

            if (token.Kind == closeKind)
            {
                depth--;
                if (depth == 0)
                    break;
            }
        }
    }

    private static bool IsParenthesizedTypeSpecifier(SyntaxKind kind)
    {
        return kind is SyntaxKind.AtomicKeyword
            or SyntaxKind.UnderscoreAtomicKeyword
            or SyntaxKind.TypeofKeyword
            or SyntaxKind.TypeofUnqualKeyword
            or SyntaxKind.TypeofExtensionKeyword;
    }
    private static bool IsTypedefNameToken(SyntaxToken token, Scope scope)
    {
        return token.Kind == SyntaxKind.IdentifierToken &&
            scope.LookupOrdinary(token.Text) is TypeAliasSymbol;
    }
    private static bool IsTypeNameSpecifierToken(SyntaxKind kind)
    {
        switch (kind)
        {
            case SyntaxKind.VoidKeyword:
            case SyntaxKind.BoolKeyword:
            case SyntaxKind.UnderscoreBoolKeyword:
            case SyntaxKind.CharKeyword:
            case SyntaxKind.ShortKeyword:
            case SyntaxKind.IntKeyword:
            case SyntaxKind.Int128Keyword:
            case SyntaxKind.LongKeyword:
            case SyntaxKind.SignedKeyword:
            case SyntaxKind.UnsignedKeyword:
            case SyntaxKind.FloatKeyword:
            case SyntaxKind.DoubleKeyword:
            case SyntaxKind.StructKeyword:
            case SyntaxKind.UnionKeyword:
            case SyntaxKind.EnumKeyword:
            case SyntaxKind.TypedefNameToken:
            case SyntaxKind.TypeofKeyword:
            case SyntaxKind.TypeofUnqualKeyword:
            case SyntaxKind.TypeofExtensionKeyword:
            case SyntaxKind.ConstKeyword:
            case SyntaxKind.ConstExtensionKeyword:
            case SyntaxKind.VolatileKeyword:
            case SyntaxKind.VolatileExtensionKeyword:
            case SyntaxKind.RestrictKeyword:
            case SyntaxKind.RestrictExtensionKeyword:
            case SyntaxKind.AtomicKeyword:
            case SyntaxKind.UnderscoreAtomicKeyword:
                return true;

            default:
                return false;
        }
    }
}

/// <summary>Builds scopes and symbol maps before expression binding</summary>
internal sealed class DeclarationCollector
{
    private readonly Compilation _compilation;
    private readonly TypeCatalog _types = TypeCatalog.Instance;
    private readonly List<SemanticDiagnostic> _diagnostics = new();
    private readonly Dictionary<SyntaxNode, Symbol> _declaredSymbols = new();
    private readonly Dictionary<ExpressionSyntax, Symbol> _referencedSymbols = new();
    private readonly Dictionary<SyntaxNode, Scope> _scopes = new();
    private readonly DeclarationContext _context;
    private SyntaxTree? _tree;
    private Scope? _globalScope;

    private DeclarationCollector(Compilation compilation)
    {
        _compilation = compilation ?? throw new ArgumentNullException(nameof(compilation));
        _context = new DeclarationContext(compilation.Options.Target, _diagnostics);
    }

    /// <summary>Collects symbols scopes and early diagnostics</summary>
    public static SemanticState Collect(Compilation compilation)
    {
        var collector = new DeclarationCollector(compilation);
        var globalScope = new Scope(parent: null, declaringSyntax: null);

        // Declarations from all trees share one global scope
        collector._globalScope = globalScope;
        foreach (var tree in compilation.SyntaxTrees)
        {
            collector._tree = tree;
            collector.CollectTranslationUnit(tree.Root, globalScope);
        }

        return new SemanticState(
            globalScope,
            collector._declaredSymbols,
            collector._referencedSymbols,
            collector._scopes,
            collector._diagnostics.ToImmutableArray());
    }

    private void CollectTranslationUnit(TranslationUnitSyntax root, Scope globalScope)
    {
        _scopes[root] = globalScope;

        foreach (var member in root.Members)
        {
            switch (member)
            {
                case DeclarationSyntax declaration:
                    CollectDeclaration(declaration, globalScope);
                    break;

                case FunctionDefinitionSyntax functionDefinition:
                    CollectFunctionDefinition(functionDefinition, globalScope);
                    break;

                case StaticAssertDeclarationSyntax staticAssert:
                    _scopes[staticAssert] = globalScope;
                    VisitExpression(staticAssert.Condition, globalScope);
                    if (staticAssert.Message is not null)
                        VisitExpression(staticAssert.Message, globalScope);
                    break;

                default:
                    _scopes[member] = globalScope;
                    break;
            }
        }
    }

    private void CollectFunctionDefinition(FunctionDefinitionSyntax functionDefinition, Scope scope)
    {
        _scopes[functionDefinition] = scope;

        var specifiers = DeclarationTypeParser.ParseSpecifiers(functionDefinition.Specifiers, scope, _types, _context);
        CollectEnumConstants(functionDefinition.Specifiers, scope);
        var type = DeclaratorTypeBuilder.Build(functionDefinition.Declarator, specifiers.BaseType, _types, scope, _context);

        if (functionDefinition.Declarator.Identifier is null)
            return;

        var name = functionDefinition.Declarator.Identifier.Value.Text;
        var symbol = new FunctionSymbol(
            name,
            EnsureFunctionType(type),
            specifiers.StorageClass,
            specifiers.FunctionSpecifiers,
            isDefinition: true,
            functionDefinition,
            GetRuntimeIntrinsicKind(name));

        DeclareOrdinary(scope, symbol);
        _declaredSymbols[functionDefinition] = symbol;
        _declaredSymbols[functionDefinition.Declarator] = symbol;

        // Parameters and the body share the function scope
        var functionScope = new Scope(scope, functionDefinition);
        DeclareParameters(symbol.FunctionType, functionScope);
        _scopes[functionDefinition.Body] = functionScope;
        CollectCompoundStatement(functionDefinition.Body, functionScope);
    }

    private void DeclareParameters(FunctionType? functionType, Scope functionScope)
    {
        if (functionType is null)
            return;

        foreach (var parameter in functionType.Parameters)
        {
            if (string.IsNullOrEmpty(parameter.Name))
                continue;

            DeclareOrdinary(functionScope, parameter);
        }
    }

    private QualifiedType EnsureFunctionType(QualifiedType type)
    {
        if (type.Type is FunctionType)
            return type;

        return new QualifiedType(
            _types.FunctionReturning(
                type,
                ImmutableArray<ParameterSymbol>.Empty,
                hasPrototype: false,
                isVariadic: false));
    }
    internal static RuntimeIntrinsicKind GetRuntimeIntrinsicKind(string name)
    {
        if (name == StandardHeaders.PrintfIntrinsicName)
            return RuntimeIntrinsicKind.CStringWrite;

        if (name == StandardHeaders.HeapMapIntrinsicName)
            return RuntimeIntrinsicKind.HeapMap;

        if (name == StandardHeaders.UnwindQueryIntrinsicName)
            return RuntimeIntrinsicKind.UnwindQuery;

        if (name == StandardHeaders.UnwindLandIntrinsicName)
            return RuntimeIntrinsicKind.UnwindLand;

        if (name == StandardHeaders.BuiltinVaStartName)
            return RuntimeIntrinsicKind.BuiltinVaStart;

        if (name == StandardHeaders.BuiltinVaArgName)
            return RuntimeIntrinsicKind.BuiltinVaArg;

        return RuntimeIntrinsicKind.None;
    }
    private void CollectDeclaration(DeclarationSyntax declaration, Scope scope)
    {
        _scopes[declaration] = scope;

        var specifiers = DeclarationTypeParser.ParseSpecifiers(declaration.Specifiers, scope, _types, _context);
        CollectEnumConstants(declaration.Specifiers, scope);

        if (declaration.Declarators.Length == 0)
            return;

        foreach (var initDeclarator in declaration.Declarators)
            CollectInitDeclarator(initDeclarator, declaration, specifiers, scope);

        if (declaration.Declarators.Length == 1 &&
            _declaredSymbols.TryGetValue(declaration.Declarators[0], out var singleSymbol))
        {
            _declaredSymbols[declaration] = singleSymbol;
        }
    }

    private void CollectEnumConstants(ImmutableArray<SyntaxToken> specifierTokens, Scope scope)
    {
        for (var i = 0; i < specifierTokens.Length; i++)
        {
            if (specifierTokens[i].Kind != SyntaxKind.EnumKeyword)
                continue;

            var openBraceIndex = -1;
            for (var j = i + 1; j < specifierTokens.Length; j++)
            {
                if (specifierTokens[j].Kind == SyntaxKind.OpenBraceToken)
                {
                    openBraceIndex = j;
                    break;
                }
            }

            if (openBraceIndex < 0 ||
                !TryReadEnumBody(specifierTokens, openBraceIndex, out var bodyTokens, out var closeBraceIndex))
            {
                continue;
            }

            CollectEnumBody(bodyTokens, scope);
            i = closeBraceIndex;
        }
    }

    private void CollectEnumBody(ImmutableArray<SyntaxToken> bodyTokens, Scope scope)
    {
        long nextValue = 0;

        foreach (var enumeratorTokens in SplitEnumMembers(bodyTokens))
        {
            if (enumeratorTokens.IsDefaultOrEmpty)
                continue;

            var nameToken = enumeratorTokens[0];
            if (nameToken.Kind is not SyntaxKind.IdentifierToken and not SyntaxKind.TypedefNameToken)
                continue;

            var value = nextValue;
            var equalsIndex = -1;
            for (var i = 1; i < enumeratorTokens.Length; i++)
            {
                if (enumeratorTokens[i].Kind == SyntaxKind.EqualsToken)
                {
                    equalsIndex = i;
                    break;
                }
            }

            if (equalsIndex >= 0 &&
                !new DeclaratorParser.ArrayLengthExpressionEvaluator(enumeratorTokens[(equalsIndex + 1)..], scope, _context).TryEvaluate(out value))
            {
                _diagnostics.Add(SemanticDiagnostic.Error(
                    "Enumerator value for '" + nameToken.Text + "' is not a supported integer constant expression.",
                    nameToken.Span));
            }

            DeclareOrdinary(scope, new EnumConstantSymbol(
                nameToken.Text,
                _types.Builtin(BuiltinTypeKind.Int),
                value,
                declaringSyntax: null));

            nextValue = unchecked(value + 1);
        }
    }

    private static bool TryReadEnumBody(
        ImmutableArray<SyntaxToken> tokens,
        int openBraceIndex,
        out ImmutableArray<SyntaxToken> bodyTokens,
        out int closeBraceIndex)
    {
        var depth = 0;

        for (var i = openBraceIndex + 1; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.Kind == SyntaxKind.CloseBraceToken && depth == 0)
            {
                bodyTokens = tokens[(openBraceIndex + 1)..i];
                closeBraceIndex = i;
                return true;
            }

            if (token.Kind == SyntaxKind.OpenBraceToken)
                depth++;
            else if (token.Kind == SyntaxKind.CloseBraceToken && depth > 0)
                depth--;
        }

        bodyTokens = ImmutableArray<SyntaxToken>.Empty;
        closeBraceIndex = -1;
        return false;
    }

    private static IEnumerable<ImmutableArray<SyntaxToken>> SplitEnumMembers(
        ImmutableArray<SyntaxToken> tokens)
    {
        var start = 0;
        var depth = 0;

        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.Kind == SyntaxKind.CommaToken && depth == 0)
            {
                yield return tokens[start..i];
                start = i + 1;
                continue;
            }

            if (token.Kind is SyntaxKind.OpenParenToken or SyntaxKind.OpenBracketToken or SyntaxKind.OpenBraceToken)
                depth++;
            else if (depth > 0 &&
                     (token.Kind is SyntaxKind.CloseParenToken or SyntaxKind.CloseBracketToken or SyntaxKind.CloseBraceToken))
                depth--;
        }

        if (start < tokens.Length)
            yield return tokens[start..];
    }

    internal static bool TryEvaluateEnumeratorAtom(
        SyntaxToken token,
        Scope scope,
        out long value)
    {
        if (token.Kind == SyntaxKind.IntegerLiteralToken)
            return SyntaxFacts.TryParseIntegerLiteral(token.Text, out value);

        if (token.Kind is SyntaxKind.CharacterLiteralToken or
            SyntaxKind.WideCharacterLiteralToken or
            SyntaxKind.Utf8CharacterLiteralToken or
            SyntaxKind.Utf16CharacterLiteralToken or
            SyntaxKind.Utf32CharacterLiteralToken)
        {
            try
            {
                value = Convert.ToInt64(token.Value, CultureInfo.InvariantCulture);
                return true;
            }
            catch (Exception exception) when (exception is FormatException or InvalidCastException or OverflowException)
            {
                value = 0;
                return false;
            }
        }

        if ((token.Kind is SyntaxKind.IdentifierToken or SyntaxKind.TypedefNameToken) &&
            scope.LookupOrdinary(token.Text) is EnumConstantSymbol enumConstant)
        {
            value = enumConstant.Value;
            return true;
        }

        value = 0;
        return false;
    }

    private void CollectInitDeclarator(
        InitDeclaratorSyntax initDeclarator,
        DeclarationSyntax declaration,
        DeclarationSpecifiers specifiers,
        Scope scope)
    {
        _scopes[initDeclarator] = scope;
        _scopes[initDeclarator.Declarator] = scope;

        var identifier = initDeclarator.Declarator.Identifier;
        if (identifier is null)
            return;

        var name = identifier.Value.Text;
        QualifiedType baseType = DeclarationTypeParser.ApplyTrailingAttributes(specifiers.BaseType, initDeclarator.TrailingAttributeTokens, _types, _context);
        QualifiedType declaredType = DeclaratorTypeBuilder.Build(initDeclarator.Declarator, baseType, _types, scope, _context);
        // An initializer completes an otherwise unspecified array bound
        declaredType = CompleteArrayTypeFromInitializer(declaredType, initDeclarator.Initializer, scope);

        Symbol symbol;
        if (specifiers.IsTypedef)
        {
            symbol = new TypeAliasSymbol(name, declaredType, initDeclarator);
        }
        else if (declaredType.Type is FunctionType)
        {
            symbol = new FunctionSymbol(
                name,
                declaredType,
                specifiers.StorageClass,
                specifiers.FunctionSpecifiers | DeclarationTypeParser.ParseAttributeSpecifiers(initDeclarator.TrailingAttributeTokens),
                isDefinition: false,
                initDeclarator,
                GetRuntimeIntrinsicKind(name));
        }
        else
        {
            symbol = new VariableSymbol(
                name,
                declaredType,
                specifiers.StorageClass,
                initDeclarator,
                initDeclarator.ExplicitRegisterName) { Alignment = specifiers.Alignment };
        }

        DeclareOrdinary(scope, symbol);
        _declaredSymbols[initDeclarator] = symbol;
        _declaredSymbols[initDeclarator.Declarator] = symbol;

        if (initDeclarator.Initializer is not null)
            VisitInitializer(initDeclarator.Initializer, scope);
    }

    internal static QualifiedType CompleteArrayTypeFromInitializer(QualifiedType type, InitializerSyntax? initializer, Scope scope)
    {
        if (initializer is null || type.Type is not ArrayType array || array.Length is not null || array is VariableArrayType)
            return type;
        if (!TryGetStringInitializerLength(array.ElementType, initializer, out var length) &&
            !TryGetInitializerListLength(array.ElementType, initializer, scope, out length))
        {
            return type;
        }

        return new QualifiedType(TypeCatalog.Instance.ArrayOf(array.ElementType, length), type.Qualifiers);
    }

    /// <summary>Completes the bound from the largest index the initializer reaches, which a designator can move</summary>
    private static bool TryGetInitializerListLength(QualifiedType elementType, InitializerSyntax initializer, Scope scope, out long length)
    {
        length = 0;
        if (initializer is not InitializerListSyntax list || list.Items.Length == 0)
            return false;

        // A string literal in braces initializes a character array the same way a bare one does
        if (list.Items.Length == 1 && list.Items[0].Designators.Length == 0 &&
            TryGetStringInitializerLength(elementType, list.Items[0].Initializer, out length))
        {
            return true;
        }

        long next = 0;
        foreach (var item in list.Items)
        {
            if (item.Designators.Length != 0)
            {
                if (item.Designators[0] is not ArrayDesignatorSyntax designator ||
                    !TryEvaluateDesignatorIndex(designator.Expression, scope, out next) ||
                    next < 0)
                {
                    length = 0;
                    return false;
                }
            }

            if (next == long.MaxValue)
            {
                length = 0;
                return false;
            }

            next++;
            if (next > length)
                length = next;
        }

        return true;
    }

    private static bool TryEvaluateDesignatorIndex(ExpressionSyntax expression, Scope scope, out long value)
    {
        value = 0;
        try
        {
            return TryEvaluateConstantExpression(expression, scope, out value);
        }
        catch (OverflowException)
        {
            value = 0;
            return false;
        }
    }

    /// <summary>Evaluates the same integer subset a fixed array bound accepts, over syntax rather than tokens</summary>
    /// <remarks>Kept iterative so that a deeply nested constant cannot overflow the evaluator's own stack</remarks>
    internal static bool TryEvaluateConstantExpression(ExpressionSyntax expression, Scope scope, out long value)
    {
        value = 0;
        var steps = new Stack<ConstantStep>();
        var operands = new Stack<long>();
        steps.Push(ConstantStep.Evaluate(expression));

        while (steps.Count != 0)
        {
            var step = steps.Pop();
            switch (step.Kind)
            {
                case ConstantStepKind.ApplyUnary:
                {
                    var operand = operands.Pop();
                    switch (step.Operator)
                    {
                        case SyntaxKind.PlusToken: break;
                        case SyntaxKind.MinusToken: operand = checked(-operand); break;
                        case SyntaxKind.TildeToken: operand = ~operand; break;
                        case SyntaxKind.BangToken: operand = operand == 0 ? 1 : 0; break;
                        default: return false;
                    }
                    operands.Push(operand);
                    continue;
                }

                case ConstantStepKind.ApplyBinary:
                {
                    var right = operands.Pop();
                    var left = operands.Pop();
                    if (!DeclaratorParser.ArrayLengthExpressionEvaluator.TryApplyBinary(step.Operator, left, right, out var applied))
                        return false;
                    operands.Push(applied);
                    continue;
                }

                case ConstantStepKind.Select:
                    steps.Push(ConstantStep.Evaluate(operands.Pop() != 0 ? step.Expression! : step.Alternative!));
                    continue;
            }

            var node = step.Expression;
            while (node is ParenthesizedExpressionSyntax parenthesized)
                node = parenthesized.Expression;
            while (node is CastExpressionSyntax cast)
                node = cast.Expression;

            switch (node)
            {
                case LiteralExpressionSyntax literal:
                    if (!TryEvaluateEnumeratorAtom(literal.LiteralToken, scope, out var literalValue))
                        return false;
                    operands.Push(literalValue);
                    break;

                case NameExpressionSyntax name:
                    if (!TryEvaluateEnumeratorAtom(name.IdentifierToken, scope, out var namedValue))
                        return false;
                    operands.Push(namedValue);
                    break;

                case UnaryExpressionSyntax unary when unary.Operand is not null:
                    steps.Push(ConstantStep.Apply(ConstantStepKind.ApplyUnary, unary.OperatorToken.Kind));
                    steps.Push(ConstantStep.Evaluate(unary.Operand));
                    break;

                case BinaryExpressionSyntax binary:
                    steps.Push(ConstantStep.Apply(ConstantStepKind.ApplyBinary, binary.OperatorToken.Kind));
                    steps.Push(ConstantStep.Evaluate(binary.Right));
                    steps.Push(ConstantStep.Evaluate(binary.Left));
                    break;

                case ConditionalExpressionSyntax conditional:
                    steps.Push(ConstantStep.Choose(conditional.WhenTrue, conditional.WhenFalse));
                    steps.Push(ConstantStep.Evaluate(conditional.Condition));
                    break;

                default:
                    return false;
            }
        }

        if (operands.Count != 1)
            return false;

        value = operands.Pop();
        return true;
    }

    private enum ConstantStepKind : byte { Evaluate, ApplyUnary, ApplyBinary, Select }

    /// <summary>One entry of the evaluator's work list: a subexpression to read or an operator to apply</summary>
    private readonly struct ConstantStep
    {
        public ConstantStepKind Kind { get; }
        public ExpressionSyntax? Expression { get; }
        public ExpressionSyntax? Alternative { get; }
        public SyntaxKind Operator { get; }

        private ConstantStep(ConstantStepKind kind, ExpressionSyntax? expression, ExpressionSyntax? alternative, SyntaxKind op)
        {
            Kind = kind;
            Expression = expression;
            Alternative = alternative;
            Operator = op;
        }

        public static ConstantStep Evaluate(ExpressionSyntax expression)
            => new ConstantStep(ConstantStepKind.Evaluate, expression, null, SyntaxKind.None);

        public static ConstantStep Apply(ConstantStepKind kind, SyntaxKind op)
            => new ConstantStep(kind, null, null, op);

        public static ConstantStep Choose(ExpressionSyntax whenTrue, ExpressionSyntax whenFalse)
            => new ConstantStep(ConstantStepKind.Select, whenTrue, whenFalse, SyntaxKind.None);
    }

    private static bool TryGetStringInitializerLength(QualifiedType elementType, InitializerSyntax initializer, out long length)
    {
        if (!IsNarrowCharacterType(elementType) ||
            initializer is not ExpressionInitializerSyntax expressionInitializer ||
            expressionInitializer.Expression is not LiteralExpressionSyntax literal ||
            literal.LiteralToken.Kind is not SyntaxKind.StringLiteralToken and not SyntaxKind.Utf8StringLiteralToken ||
            literal.LiteralToken.Value is not string text)
        {
            length = 0;
            return false;
        }

        length = checked((long)NarrowStringEncoding.GetByteCount(text) + 1L);
        return true;
    }

    private static bool IsNarrowCharacterType(QualifiedType type)
        => type.Type is BuiltinType builtin && builtin.BuiltinKind is BuiltinTypeKind.Char or BuiltinTypeKind.SignedChar or BuiltinTypeKind.UnsignedChar;

    private void CollectCompoundStatement(CompoundStatementSyntax statement, Scope scope)
    {
        _scopes[statement] = scope;

        foreach (var member in statement.Members)
        {
            switch (member)
            {
                case DeclarationSyntax declaration:
                    CollectDeclaration(declaration, scope);
                    break;

                case StaticAssertDeclarationSyntax staticAssert:
                    _scopes[staticAssert] = scope;
                    VisitExpression(staticAssert.Condition, scope);
                    if (staticAssert.Message is not null)
                        VisitExpression(staticAssert.Message, scope);
                    break;

                case StatementSyntax childStatement:
                    CollectStatement(childStatement, scope);
                    break;

                default:
                    _scopes[member] = scope;
                    break;
            }
        }
    }

    private void CollectStatement(StatementSyntax statement, Scope scope)
    {
        _scopes[statement] = scope;

        switch (statement)
        {
            case CompoundStatementSyntax compound:
                CollectCompoundStatement(compound, new Scope(scope, compound));
                break;

            case IfStatementSyntax ifStatement:
                VisitExpression(ifStatement.Condition, scope);
                CollectStatement(ifStatement.ThenStatement, scope);
                if (ifStatement.ElseStatement is not null)
                    CollectStatement(ifStatement.ElseStatement, scope);
                break;

            case SwitchStatementSyntax switchStatement:
                VisitExpression(switchStatement.Expression, scope);
                CollectStatement(switchStatement.Statement, scope);
                break;

            case WhileStatementSyntax whileStatement:
                VisitExpression(whileStatement.Condition, scope);
                CollectStatement(whileStatement.Statement, scope);
                break;

            case DoStatementSyntax doStatement:
                CollectStatement(doStatement.Statement, scope);
                VisitExpression(doStatement.Condition, scope);
                break;

            case ForStatementSyntax forStatement:
                CollectForStatement(forStatement, scope);
                break;

            case LabelStatementSyntax labelStatement:
                DeclareLabel(scope, new LabelSymbol(labelStatement.IdentifierToken.Text, labelStatement));
                CollectStatement(labelStatement.Statement, scope);
                break;

            case IndirectGotoStatementSyntax indirectGoto:
                VisitExpression(indirectGoto.Expression, scope);
                break;

            case CaseStatementSyntax caseStatement:
                VisitExpression(caseStatement.Expression, scope);
                CollectStatement(caseStatement.Statement, scope);
                break;

            case DefaultStatementSyntax defaultStatement:
                CollectStatement(defaultStatement.Statement, scope);
                break;

            case ReturnStatementSyntax returnStatement:
                if (returnStatement.Expression is not null)
                    VisitExpression(returnStatement.Expression, scope);
                break;

            case ExpressionStatementSyntax expressionStatement:
                if (expressionStatement.Expression is not null)
                    VisitExpression(expressionStatement.Expression, scope);
                break;

            case AsmStatementSyntax asmStatement:
                CollectAsmStatement(asmStatement, scope);
                break;
        }
    }

    private void CollectAsmStatement(AsmStatementSyntax statement, Scope scope)
    {
        foreach (var operand in statement.OutputOperands)
        {
            _scopes[operand] = scope;
            VisitExpression(operand.Expression, scope);
        }

        foreach (var operand in statement.InputOperands)
        {
            _scopes[operand] = scope;
            VisitExpression(operand.Expression, scope);
        }

        foreach (var clobber in statement.Clobbers)
            _scopes[clobber] = scope;
    }

    private void CollectForStatement(ForStatementSyntax forStatement, Scope parentScope)
    {
        var forScope = new Scope(parentScope, forStatement);
        _scopes[forStatement] = forScope;

        if (forStatement.Initializer is DeclarationSyntax declaration)
            CollectDeclaration(declaration, forScope);
        else if (forStatement.Initializer is ExpressionSyntax initializerExpression)
            VisitExpression(initializerExpression, forScope);

        if (forStatement.Condition is not null)
            VisitExpression(forStatement.Condition, forScope);

        if (forStatement.Increment is not null)
            VisitExpression(forStatement.Increment, forScope);

        CollectStatement(forStatement.Statement, forScope);
    }

    private Symbol? DeclareRiscVVectorIntrinsic(string name)
    {
        if (_tree is not SyntaxTree tree || !tree.ParseResult.DeclaresRiscVVectorIntrinsics || _globalScope is null ||
            !name.StartsWith("__riscv_", StringComparison.Ordinal) ||
            !RiscVVectorIntrinsics.TryGetDeclaration(name, out var text) ||
            Parser.ParseDeclaration(text, tree.ParseResult.TypeNames) is not DeclarationSyntax declaration)
            return null;

        CollectDeclaration(declaration, _globalScope);
        return _globalScope.LookupOrdinary(name);
    }

    private void VisitExpression(ExpressionSyntax expression, Scope scope)
    {
        _scopes[expression] = scope;

        switch (expression)
        {
            case NameExpressionSyntax nameExpression:
                {
                    var name = nameExpression.IdentifierToken.Text;
                    var symbol = scope.LookupOrdinary(name) ?? DeclareRiscVVectorIntrinsic(name);
                    if (symbol is not null)
                        _referencedSymbols[nameExpression] = symbol;
                    break;
                }

            case UnaryExpressionSyntax unary:
                VisitExpression(unary.Operand, scope);
                break;

            case BinaryExpressionSyntax binary:
                VisitExpression(binary.Left, scope);
                VisitExpression(binary.Right, scope);
                break;

            case AssignmentExpressionSyntax assignment:
                VisitExpression(assignment.Left, scope);
                VisitExpression(assignment.Right, scope);
                break;

            case ConditionalExpressionSyntax conditional:
                VisitExpression(conditional.Condition, scope);
                VisitExpression(conditional.WhenTrue, scope);
                VisitExpression(conditional.WhenFalse, scope);
                break;

            case CastExpressionSyntax cast:
                VisitExpression(cast.Expression, scope);
                break;

            case SizeofExpressionSyntax sizeofExpression:
                if (sizeofExpression.Expression is not null)
                    VisitExpression(sizeofExpression.Expression, scope);
                break;

            case OffsetofExpressionSyntax:
                break;

            case ParenthesizedExpressionSyntax parenthesized:
                VisitExpression(parenthesized.Expression, scope);
                break;

            case CompoundLiteralExpressionSyntax compoundLiteral:
                if (compoundLiteral.InitializerList is not null)
                    VisitInitializer(compoundLiteral.InitializerList, scope);
                break;

            case GenericSelectionExpressionSyntax generic:
                VisitExpression(generic.ControlExpression, scope);
                foreach (var association in generic.Associations)
                    VisitExpression(association.Expression, scope);
                break;

            case StatementExpressionSyntax statementExpression:
                CollectCompoundStatement(statementExpression.Statement, new Scope(scope, statementExpression));
                break;

            case CallExpressionSyntax call:
                VisitExpression(call.Expression, scope);
                foreach (var argument in call.Arguments)
                    VisitExpression(argument, scope);
                break;

            case ElementAccessExpressionSyntax elementAccess:
                VisitExpression(elementAccess.Expression, scope);
                if (elementAccess.Index is not null)
                    VisitExpression(elementAccess.Index, scope);
                break;

            case MemberAccessExpressionSyntax memberAccess:
                VisitExpression(memberAccess.Expression, scope);
                break;

            case PostfixUnaryExpressionSyntax postfix:
                VisitExpression(postfix.Expression, scope);
                break;
        }
    }

    private void VisitInitializer(InitializerSyntax initializer, Scope scope)
    {
        _scopes[initializer] = scope;

        switch (initializer)
        {
            case ExpressionInitializerSyntax expressionInitializer:
                VisitExpression(expressionInitializer.Expression, scope);
                break;

            case InitializerListSyntax initializerList:
                foreach (var item in initializerList.Items)
                {
                    _scopes[item] = scope;

                    foreach (var designator in item.Designators)
                    {
                        _scopes[designator] = scope;

                        if (designator is ArrayDesignatorSyntax arrayDesignator)
                            VisitExpression(arrayDesignator.Expression, scope);
                    }

                    VisitInitializer(item.Initializer, scope);
                }
                break;
        }
    }

    private void DeclareOrdinary(Scope scope, Symbol symbol)
    {
        if (!scope.TryDeclareOrdinary(symbol, out var existing))
        {
            if (existing is FunctionSymbol existingFunction && symbol is FunctionSymbol redeclaration)
            {
                // Specifiers spread over a prototype and a definition all belong to the one function
                var merged = existingFunction.FunctionSpecifiers | redeclaration.FunctionSpecifiers;
                existingFunction.MergeFunctionSpecifiers(merged);
                redeclaration.MergeFunctionSpecifiers(merged);

                if (existingFunction.IsIntrinsic)
                    scope.ReplaceOrdinary(symbol);
            }
        }
    }

    private void DeclareLabel(Scope scope, LabelSymbol symbol)
    {
        if (!scope.TryDeclareLabel(symbol, out _))
        {
            _diagnostics.Add(SemanticDiagnostic.Error(
                "Duplicate label '" + symbol.Name + "'.",
                GetDeclarationSpan(symbol.DeclaringSyntax)));
        }

        if (symbol.DeclaringSyntax is not null)
            _declaredSymbols[symbol.DeclaringSyntax] = symbol;
    }

    private static TextSpan GetDeclarationSpan(SyntaxNode? syntax)
    {
        switch (syntax)
        {
            case LabelStatementSyntax label:
                return label.IdentifierToken.Span;
            case InitDeclaratorSyntax init when init.Declarator.Identifier.HasValue:
                return init.Declarator.Identifier.Value.Span;
            case FunctionDefinitionSyntax function when function.Declarator.Identifier.HasValue:
                return function.Declarator.Identifier.Value.Span;
            default:
                return new TextSpan(0, 0);
        }
    }
}
/// <summary>Resolves declaration specifier tokens to a normalized base type</summary>
internal sealed class DeclarationTypeParser
{
    private readonly ImmutableArray<SyntaxToken> _tokens;
    private readonly Scope _scope;
    private readonly TypeCatalog _types;
    private readonly DeclarationContext? _context;

    private DeclarationTypeParser(
        ImmutableArray<SyntaxToken> tokens,
        Scope scope,
        TypeCatalog types,
        DeclarationContext? context)
    {
        _tokens = tokens;
        _scope = scope;
        _types = types;
        _context = context;
    }

    /// <summary>Parses storage class type qualifiers and function specifiers</summary>
    /// <remarks>Only the first parse of a declaration passes diagnostics, since later parses meet the tags it declared</remarks>
    public static DeclarationSpecifiers ParseSpecifiers(
        ImmutableArray<SyntaxToken> tokens,
        Scope scope,
        TypeCatalog types,
        DeclarationContext? context = null)
    {
        var parser = new DeclarationTypeParser(tokens, scope, types, context);
        return parser.Parse();
    }

    /// <summary>Reads function specifiers out of a standalone run of attribute specifiers</summary>
    public static FunctionSpecifiers ParseAttributeSpecifiers(ImmutableArray<SyntaxToken> tokens)
    {
        if (tokens.IsDefaultOrEmpty)
            return FunctionSpecifiers.None;

        var specifiers = FunctionSpecifiers.None;
        for (var i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Kind is SyntaxKind.AttributeKeyword or SyntaxKind.DeclspecKeyword)
                specifiers |= ReadAttributeSpecifiers(tokens, ref i);
        }

        return specifiers;
    }

    private DeclarationSpecifiers Parse()
    {
        var storageClass = StorageClass.None;
        var qualifiers = TypeQualifiers.None;
        var functionSpecifiers = FunctionSpecifiers.None;
        var specified = new TypeSpecifierSet();
        QualifiedType? namedBaseType = null;
        var tagNamePending = false;
        // Tokens inside a tag body belong to field declarations
        var braceDepth = 0;
        int vectorAttribute = -1;
        long vectorSize = 0;
        int alignment = 0;

        for (var i = 0; i < _tokens.Length; i++)
        {
            var token = _tokens[i];

            if (token.Kind is SyntaxKind.OpenBraceToken or SyntaxKind.OpenBraceDigraphToken)
            {
                braceDepth++;
                tagNamePending = false;
                continue;
            }

            if (token.Kind is SyntaxKind.CloseBraceToken or SyntaxKind.CloseBraceDigraphToken)
            {
                if (braceDepth > 0)
                    braceDepth--;
                continue;
            }

            if (braceDepth != 0)
                continue;

            if (token.Kind is SyntaxKind.AttributeKeyword or SyntaxKind.DeclspecKeyword)
            {
                int start = i;
                functionSpecifiers |= ReadAttributeSpecifiers(_tokens, ref i);
                if (TryFindVectorSize(_tokens, start, i, out long size))
                {
                    vectorAttribute = start;
                    vectorSize = size;
                }
                continue;
            }

            if (tagNamePending && token.Kind is SyntaxKind.IdentifierToken or SyntaxKind.TypedefNameToken)
            {
                tagNamePending = false;
                continue;
            }

            switch (token.Kind)
            {
                case SyntaxKind.TypedefKeyword:
                    storageClass = StorageClass.Typedef;
                    break;

                case SyntaxKind.ExternKeyword:
                    storageClass = StorageClass.Extern;
                    break;

                case SyntaxKind.StaticKeyword:
                    storageClass = StorageClass.Static;
                    break;

                case SyntaxKind.AutoKeyword:
                    storageClass = StorageClass.Auto;
                    break;

                case SyntaxKind.RegisterKeyword:
                    storageClass = StorageClass.Register;
                    break;

                case SyntaxKind.ThreadLocalKeyword:
                case SyntaxKind.UnderscoreThreadLocalKeyword:
                    storageClass = StorageClass.ThreadLocal;
                    break;

                case SyntaxKind.ConstKeyword:
                case SyntaxKind.ConstExtensionKeyword:
                    qualifiers |= TypeQualifiers.Const;
                    break;

                case SyntaxKind.VolatileKeyword:
                case SyntaxKind.VolatileExtensionKeyword:
                    qualifiers |= TypeQualifiers.Volatile;
                    break;

                case SyntaxKind.RestrictKeyword:
                case SyntaxKind.RestrictExtensionKeyword:
                    qualifiers |= TypeQualifiers.Restrict;
                    break;

                case SyntaxKind.AtomicKeyword:
                case SyntaxKind.UnderscoreAtomicKeyword:
                    qualifiers |= TypeQualifiers.Atomic;
                    if (i + 1 < _tokens.Length && _tokens[i + 1].Kind == SyntaxKind.OpenParenToken)
                    {
                        AddTypeSpecifier(ref specified, i);
                        int close = ClosingParenthesis(i + 1);
                        namedBaseType ??= TypeNameParser.Parse(_tokens[(i + 2)..close], _scope, _types, _context) ?? new QualifiedType(CErrorType.Instance);
                        i = close;
                    }
                    break;

                case SyntaxKind.AlignasKeyword:
                case SyntaxKind.UnderscoreAlignasKeyword:
                    if (i + 1 < _tokens.Length && _tokens[i + 1].Kind == SyntaxKind.OpenParenToken)
                    {
                        int close = ClosingParenthesis(i + 1);
                        alignment = Math.Max(alignment, EvaluateAlignment(_tokens[(i + 2)..close]));
                        i = close;
                    }

                    break;

                case SyntaxKind.TypeofKeyword:
                case SyntaxKind.TypeofUnqualKeyword:
                case SyntaxKind.TypeofExtensionKeyword:
                    AddTypeSpecifier(ref specified, i);
                    namedBaseType ??= ResolveTypeof(ref i);
                    break;

                case SyntaxKind.UnderscoreComplexKeyword:
                case SyntaxKind.UnderscoreImaginaryKeyword:
                case SyntaxKind.UnderscoreBitIntKeyword:
                case SyntaxKind.UnderscoreDecimal32Keyword:
                case SyntaxKind.UnderscoreDecimal64Keyword:
                case SyntaxKind.UnderscoreDecimal128Keyword:
                    Report($"'{token.Text}' is not supported.", i);
                    namedBaseType ??= new QualifiedType(CErrorType.Instance);
                    if (i + 1 < _tokens.Length && _tokens[i + 1].Kind == SyntaxKind.OpenParenToken)
                        i = ClosingParenthesis(i + 1);
                    break;

                case SyntaxKind.InlineKeyword:
                case SyntaxKind.InlineExtensionKeyword:
                    functionSpecifiers |= FunctionSpecifiers.Inline;
                    break;

                case SyntaxKind.UnderscoreNoreturnKeyword:
                    functionSpecifiers |= FunctionSpecifiers.NoReturn;
                    break;

                case SyntaxKind.VoidKeyword:
                case SyntaxKind.BoolKeyword:
                case SyntaxKind.UnderscoreBoolKeyword:
                case SyntaxKind.CharKeyword:
                case SyntaxKind.ShortKeyword:
                case SyntaxKind.IntKeyword:
                case SyntaxKind.Int128Keyword:
                case SyntaxKind.LongKeyword:
                case SyntaxKind.SignedKeyword:
                case SyntaxKind.UnsignedKeyword:
                case SyntaxKind.FloatKeyword:
                case SyntaxKind.DoubleKeyword:
                    AddTypeSpecifier(ref specified, i);
                    break;

                case SyntaxKind.TypedefNameToken:
                    AddTypeSpecifier(ref specified, i);
                    namedBaseType ??= ResolveTypedefName(token);
                    break;

                case SyntaxKind.StructKeyword:
                case SyntaxKind.UnionKeyword:
                case SyntaxKind.EnumKeyword:
                    AddTypeSpecifier(ref specified, i);
                    namedBaseType ??= ResolveTagType(token.Kind, i);
                    tagNamePending = true;
                    break;
            }
        }

        QualifiedType baseType = namedBaseType.HasValue
            ? new QualifiedType(namedBaseType.Value.Type, namedBaseType.Value.Qualifiers | qualifiers)
            : _types.Builtin(specified.BuiltinKind, qualifiers);
        if (vectorAttribute >= 0)
            baseType = CreateVectorType(baseType, vectorSize, _types, _context, _tokens[vectorAttribute]);

        return new DeclarationSpecifiers(
            baseType,
            storageClass,
            qualifiers,
            functionSpecifiers,
            alignment);
    }

    private int EvaluateAlignment(ImmutableArray<SyntaxToken> tokens)
    {
        if (_context is null || tokens.IsEmpty)
            return 0;

        if (TypeNameParser.StartsTypeName(tokens[0], _scope))
            return TypeNameParser.Parse(tokens, _scope, _types, _context) is QualifiedType type ? _context.Target.AlignOf(type) : 0;

        if (new DeclaratorParser.ArrayLengthExpressionEvaluator(tokens, _scope, _context).TryEvaluate(out long value) &&
            value is >= 0 and <= int.MaxValue && (value & (value - 1)) == 0)
            return (int)value;

        _context.Diagnostics.Add(SemanticDiagnostic.Error("An alignment has to be a power of two that is known at compile time.", tokens[0].Span));
        return 0;
    }

    public static QualifiedType ApplyTrailingAttributes(QualifiedType baseType, ImmutableArray<SyntaxToken> tokens, TypeCatalog types, DeclarationContext? context)
    {
        if (tokens.IsDefaultOrEmpty)
            return baseType;

        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Kind is not (SyntaxKind.AttributeKeyword or SyntaxKind.DeclspecKeyword))
                continue;
            int start = i;
            ReadAttributeSpecifiers(tokens, ref i);
            if (TryFindVectorSize(tokens, start, i, out long size))
                return CreateVectorType(baseType, size, types, context, tokens[start]);
        }

        return baseType;
    }

    private static bool TryFindVectorSize(ImmutableArray<SyntaxToken> tokens, int start, int end, out long size)
    {
        size = 0;
        for (int i = start; i + 3 <= end && i + 3 < tokens.Length; i++)
        {
            if (tokens[i].Kind != SyntaxKind.IdentifierToken || tokens[i].Text is not ("vector_size" or "__vector_size__") ||
                tokens[i + 1].Kind != SyntaxKind.OpenParenToken || tokens[i + 3].Kind != SyntaxKind.CloseParenToken)
                continue;
            if (!SyntaxFacts.TryParseIntegerLiteral(tokens[i + 2].Text, out size))
                size = -1;
            return true;
        }

        return false;
    }

    private static QualifiedType CreateVectorType(QualifiedType elementType, long size, TypeCatalog types, DeclarationContext? context, SyntaxToken attribute)
    {
        if (elementType.Type is not BuiltinType element)
            return ReportVector(context, $"'vector_size' cannot apply to '{elementType.ToDisplayString()}'.", attribute);
        int elementSize = element.BuiltinKind switch
        {
            BuiltinTypeKind.Char or BuiltinTypeKind.SignedChar or BuiltinTypeKind.UnsignedChar => 1,
            BuiltinTypeKind.Short or BuiltinTypeKind.UnsignedShort => 2,
            BuiltinTypeKind.Int or BuiltinTypeKind.UnsignedInt or BuiltinTypeKind.Float => 4,
            BuiltinTypeKind.LongLong or BuiltinTypeKind.UnsignedLongLong or BuiltinTypeKind.Double => 8,
            // Re-parses carry no target, and only the LLP64 targets narrow long
            BuiltinTypeKind.Long or BuiltinTypeKind.UnsignedLong => context?.Target.SizeOf(element) ?? 8,
            _ => 0,
        };
        if (elementSize == 0)
            return ReportVector(context, $"'vector_size' cannot apply to '{elementType.ToDisplayString()}'.", attribute);
        if (size is not (16 or 32 or 64))
            return ReportVector(context, $"A vector of {size} bytes is not supported. The size must be 16, 32 or 64.", attribute);

        VectorType vector = types.VectorOf(new QualifiedType(element), elementSize, (int)size);

        return new QualifiedType(vector, elementType.Qualifiers);
    }

    private static QualifiedType ReportVector(DeclarationContext? context, string message, SyntaxToken attribute)
    {
        if (context is not null && !context.Diagnostics.Exists(diagnostic => diagnostic.Position == attribute.Span && diagnostic.Message == message))
            context.Diagnostics.Add(SemanticDiagnostic.Error(message, attribute.Span));

        return new QualifiedType(CErrorType.Instance);
    }

    /// <summary>Reports whether a token is a type specifier, after which a typedef name is the declared identifier instead</summary>
    public static bool IsTypeSpecifier(SyntaxKind kind)
        => kind is SyntaxKind.VoidKeyword or SyntaxKind.BoolKeyword or SyntaxKind.UnderscoreBoolKeyword or SyntaxKind.CharKeyword
            or SyntaxKind.ShortKeyword or SyntaxKind.IntKeyword or SyntaxKind.Int128Keyword or SyntaxKind.LongKeyword or SyntaxKind.SignedKeyword
            or SyntaxKind.UnsignedKeyword or SyntaxKind.FloatKeyword or SyntaxKind.DoubleKeyword or SyntaxKind.UnderscoreComplexKeyword
            or SyntaxKind.UnderscoreImaginaryKeyword or SyntaxKind.UnderscoreBitIntKeyword or SyntaxKind.UnderscoreDecimal32Keyword
            or SyntaxKind.UnderscoreDecimal64Keyword or SyntaxKind.UnderscoreDecimal128Keyword or SyntaxKind.StructKeyword
            or SyntaxKind.UnionKeyword or SyntaxKind.EnumKeyword or SyntaxKind.TypeofKeyword or SyntaxKind.TypeofUnqualKeyword
            or SyntaxKind.TypeofExtensionKeyword or SyntaxKind.TypedefNameToken;

    private void AddTypeSpecifier(ref TypeSpecifierSet specified, int index)
    {
        if (!specified.TryAdd(_tokens[index].Kind))
            Report($"'{_tokens[index].Text}' cannot be combined with the type specifiers before it.", index);
    }

    private QualifiedType ResolveTypeof(ref int index)
    {
        SyntaxToken keyword = _tokens[index];
        if (index + 1 >= _tokens.Length || _tokens[index + 1].Kind != SyntaxKind.OpenParenToken)
        {
            Report($"'{keyword.Text}' requires a parenthesized operand.", index);
            return new QualifiedType(CErrorType.Instance);
        }

        int close = ClosingParenthesis(index + 1);
        ImmutableArray<SyntaxToken> operand = _tokens[(index + 2)..close];
        int start = index;
        index = close;
        if (operand.Length == 0 || !TypeNameParser.StartsTypeName(operand[0], _scope))
        {
            Report($"'{keyword.Text}' of an expression is not supported.", start);
            return new QualifiedType(CErrorType.Instance);
        }

        QualifiedType type = TypeNameParser.Parse(operand, _scope, _types, _context) ?? new QualifiedType(CErrorType.Instance);
        return keyword.Kind == SyntaxKind.TypeofUnqualKeyword ? new QualifiedType(type.Type) : type;
    }

    private int ClosingParenthesis(int open)
    {
        var depth = 0;
        for (var i = open; i < _tokens.Length; i++)
        {
            if (_tokens[i].Kind == SyntaxKind.OpenParenToken)
                depth++;
            else if (_tokens[i].Kind == SyntaxKind.CloseParenToken && --depth == 0)
                return i;
        }
        return _tokens.Length;
    }

    /// <summary>Consumes one attribute specifier and reports the function specifiers its names carry</summary>
    /// <remarks>Its contents never take part in base type selection, so an attribute cannot qualify the declared type</remarks>
    private static FunctionSpecifiers ReadAttributeSpecifiers(ImmutableArray<SyntaxToken> tokens, ref int index)
    {
        var specifiers = FunctionSpecifiers.None;
        var i = index + 1;
        if (i >= tokens.Length || tokens[i].Kind != SyntaxKind.OpenParenToken)
        {
            index = i - 1;
            return specifiers;
        }

        var depth = 0;
        for (; i < tokens.Length; i++)
        {
            var kind = tokens[i].Kind;
            if (kind == SyntaxKind.OpenParenToken)
            {
                depth++;
                continue;
            }

            if (kind == SyntaxKind.CloseParenToken)
            {
                if (--depth == 0)
                    break;
                continue;
            }

            if (kind == SyntaxKind.IdentifierToken && IsNoInlineAttributeName(tokens[i].Text))
                specifiers |= FunctionSpecifiers.NoInline;
        }

        index = i;
        return specifiers;
    }

    private static bool IsNoInlineAttributeName(string text)
        => text == "noinline" ||
           text == "__noinline__";

    private QualifiedType ResolveTypedefName(SyntaxToken token)
    {
        if (RVVectorType.TryParseBuiltinName(token.Text, out var vectorType))
            return new QualifiedType(vectorType);

        if (_scope.LookupOrdinary(token.Text) is TypeAliasSymbol alias)
            return alias.TargetType;

        return new QualifiedType(CErrorType.Instance);
    }

    private QualifiedType ResolveTagType(SyntaxKind keywordKind, int keywordIndex)
    {
        var tagKind = keywordKind == SyntaxKind.StructKeyword
            ? TagKind.Struct
            : keywordKind == SyntaxKind.UnionKeyword
                ? TagKind.Union
                : TagKind.Enum;

        var name = FindTagName(keywordIndex);
        var named = !string.IsNullOrEmpty(name);
        if (!named)
            name = "<anonymous@" + _tokens[keywordIndex].Position.ToString() + "#" + _tokens[keywordIndex].Ordinal.ToString() + ">";

        // A body declares the tag in this scope, hiding an outer one; a bare reference reuses the nearest
        var hasBody = TryFindTagBody(keywordIndex, out var bodyTokens);
        var existing = hasBody ? _scope.LookupOwnTag(name!) : _scope.LookupTag(name!);
        if (existing is not null && existing.TagKind != tagKind)
        {
            Report($"'{name}' was declared as a different kind of tag.", keywordIndex);
            existing = null;
        }
        if (existing is null)
        {
            existing = new TagSymbol(name!, tagKind, declaringSyntax: null);
            _scope.TryDeclareTag(existing, out _);
        }

        if (tagKind != TagKind.Enum && hasBody)
        {
            if (!existing.IsComplete)
                existing.TryDefineFields(StructUnionFieldParser.ParseFields(bodyTokens, _scope, _types, existing, _context));
            else if (named)
                Report($"Redefinition of '{(tagKind == TagKind.Struct ? "struct" : "union")} {name}'.", keywordIndex);
        }

        if (tagKind == TagKind.Enum)
            return new QualifiedType(new EnumType(existing));

        return new QualifiedType(new TagType(existing));
    }

    // A declaration is parsed again wherever its type is needed, and one mistake is one diagnostic
    private void Report(string message, int tokenIndex)
    {
        TextSpan span = _tokens[tokenIndex].Span;
        if (_context is not null && !_context.Diagnostics.Exists(diagnostic => diagnostic.Position == span && diagnostic.Message == message))
            _context.Diagnostics.Add(SemanticDiagnostic.Error(message, span));
    }

    private string? FindTagName(int keywordIndex)
    {
        for (var i = keywordIndex + 1; i < _tokens.Length; i++)
        {
            var token = _tokens[i];

            if (token.Kind is SyntaxKind.IdentifierToken or SyntaxKind.TypedefNameToken)
                return token.Text;

            if (token.Kind == SyntaxKind.OpenBraceToken)
                return null;
        }

        return null;
    }

    private bool TryFindTagBody(int keywordIndex, out ImmutableArray<SyntaxToken> bodyTokens)
    {
        for (var i = keywordIndex + 1; i < _tokens.Length; i++)
        {
            if (_tokens[i].Kind == SyntaxKind.OpenBraceToken)
                return TryReadBalancedContent(i, SyntaxKind.OpenBraceToken, SyntaxKind.CloseBraceToken, out bodyTokens);

            if (_tokens[i].Kind == SyntaxKind.SemicolonToken ||
                _tokens[i].Kind == SyntaxKind.CommaToken)
                break;
        }

        bodyTokens = ImmutableArray<SyntaxToken>.Empty;
        return false;
    }

    private bool TryReadBalancedContent(
        int openIndex,
        SyntaxKind openKind,
        SyntaxKind closeKind,
        out ImmutableArray<SyntaxToken> content)
    {
        var depth = 0;

        for (var i = openIndex + 1; i < _tokens.Length; i++)
        {
            var token = _tokens[i];

            if (token.Kind == closeKind && depth == 0)
            {
                content = _tokens[(openIndex + 1)..i];
                return true;
            }

            if (token.Kind == openKind)
                depth++;
            else if (token.Kind == closeKind && depth > 0)
                depth--;
        }

        content = ImmutableArray<SyntaxToken>.Empty;
        return false;
    }

    private struct TypeSpecifierSet
    {
        private bool _void;
        private bool _bool;
        private bool _char;
        private bool _short;
        private bool _int;
        private bool _int128;
        private bool _float;
        private bool _double;
        private bool _signed;
        private bool _unsigned;
        private bool _named;
        private int _long;

        private readonly bool Any => _void || _bool || _char || _short || _int || _int128 || _float || _double || _signed || _unsigned || _named || _long != 0;

        /// <summary>Adds a type specifier, or reports that no type in C11 6.7.2 spells it together with the ones already seen</summary>
        public bool TryAdd(SyntaxKind kind)
        {
            bool conflicts = kind switch
            {
                SyntaxKind.Int128Keyword => _void || _bool || _char || _short || _int || _int128 || _float || _double || _named || _long != 0,
                SyntaxKind.CharKeyword => _void || _bool || _char || _short || _int || _float || _double || _named || _long != 0,
                SyntaxKind.ShortKeyword => _void || _bool || _char || _short || _float || _double || _named || _long != 0,
                SyntaxKind.IntKeyword => _void || _bool || _char || _int || _float || _double || _named,
                SyntaxKind.LongKeyword => _void || _bool || _char || _short || _float || _named || _long == 2 || _double && _long == 1,
                SyntaxKind.DoubleKeyword => _void || _bool || _char || _short || _int || _float || _double || _signed || _unsigned || _named || _long > 1,
                SyntaxKind.SignedKeyword or SyntaxKind.UnsignedKeyword => _void || _bool || _float || _double || _signed || _unsigned || _named,
                _ => Any,
            };
            if (conflicts || _int128 && kind is not (SyntaxKind.SignedKeyword or SyntaxKind.UnsignedKeyword))
                return false;

            switch (kind)
            {
                case SyntaxKind.VoidKeyword:
                    _void = true;
                    break;
                case SyntaxKind.BoolKeyword:
                case SyntaxKind.UnderscoreBoolKeyword:
                    _bool = true;
                    break;
                case SyntaxKind.CharKeyword:
                    _char = true;
                    break;
                case SyntaxKind.ShortKeyword:
                    _short = true;
                    break;
                case SyntaxKind.IntKeyword:
                    _int = true;
                    break;
                case SyntaxKind.Int128Keyword:
                    _int128 = true;
                    break;
                case SyntaxKind.LongKeyword:
                    _long++;
                    break;
                case SyntaxKind.FloatKeyword:
                    _float = true;
                    break;
                case SyntaxKind.DoubleKeyword:
                    _double = true;
                    break;
                case SyntaxKind.SignedKeyword:
                    _signed = true;
                    break;
                case SyntaxKind.UnsignedKeyword:
                    _unsigned = true;
                    break;
                default:
                    _named = true;
                    break;
            }
            return true;
        }

        public readonly BuiltinTypeKind BuiltinKind
        {
            get
            {
                if (_void)
                    return BuiltinTypeKind.Void;
                if (_bool)
                    return BuiltinTypeKind.Bool;
                if (_char)
                    return _unsigned ? BuiltinTypeKind.UnsignedChar : _signed ? BuiltinTypeKind.SignedChar : BuiltinTypeKind.Char;
                if (_float)
                    return BuiltinTypeKind.Float;
                if (_double)
                    return _long > 0 ? BuiltinTypeKind.LongDouble : BuiltinTypeKind.Double;
                if (_int128)
                    return _unsigned ? BuiltinTypeKind.UnsignedInt128 : BuiltinTypeKind.Int128;
                if (_short)
                    return _unsigned ? BuiltinTypeKind.UnsignedShort : BuiltinTypeKind.Short;
                if (_long >= 2)
                    return _unsigned ? BuiltinTypeKind.UnsignedLongLong : BuiltinTypeKind.LongLong;
                if (_long == 1)
                    return _unsigned ? BuiltinTypeKind.UnsignedLong : BuiltinTypeKind.Long;
                return _unsigned ? BuiltinTypeKind.UnsignedInt : BuiltinTypeKind.Int;
            }
        }
    }
}
/// <summary>Builds field symbols from a structure or union body</summary>
internal static class StructUnionFieldParser
{
    /// <summary>Parses fields in declaration order</summary>
    public static ImmutableArray<FieldSymbol> ParseFields(
        ImmutableArray<SyntaxToken> bodyTokens,
        Scope scope,
        TypeCatalog types,
        TagSymbol containingTag,
        DeclarationContext? context = null)
    {
        if (bodyTokens.IsDefaultOrEmpty)
            return ImmutableArray<FieldSymbol>.Empty;

        var fields = ImmutableArray.CreateBuilder<FieldSymbol>();

        foreach (var declarationTokens in SplitTopLevel(bodyTokens, SyntaxKind.SemicolonToken))
            ParseFieldDeclaration(declarationTokens, scope, types, containingTag, fields, context);

        return fields.ToImmutable();
    }

    private static void ParseFieldDeclaration(
        ImmutableArray<SyntaxToken> declarationTokens,
        Scope scope,
        TypeCatalog types,
        TagSymbol containingTag,
        ImmutableArray<FieldSymbol>.Builder fields,
        DeclarationContext? context)
    {
        if (declarationTokens.IsDefaultOrEmpty)
            return;

        var specifierTokens = ReadSpecifierTokens(declarationTokens, out var declaratorStart);
        if (specifierTokens.Length == 0)
            return;

        var specifiers = DeclarationTypeParser.ParseSpecifiers(specifierTokens, scope, types, context);
        var declaratorTokens = declarationTokens[declaratorStart..];

        if (declaratorTokens.Length == 0)
        {
            // Unnamed aggregates participate in recursive member lookup
            AddAnonymousAggregateField(specifiers.BaseType, containingTag, fields);
            return;
        }

        foreach (var rawDeclarator in SplitTopLevel(declaratorTokens, SyntaxKind.CommaToken))
        {
            var cleanDeclarator = StripFieldSuffix(rawDeclarator);
            var bitWidth = TryReadFieldWidth(rawDeclarator, scope, context);
            var identifier = FindDeclaratorIdentifier(cleanDeclarator);

            if (!identifier.HasValue)
            {
                // An unnamed bit-field declares no member but still moves the ones that follow
                if (bitWidth.HasValue)
                    fields.Add(new FieldSymbol(string.Empty, specifiers.BaseType, containingTag, fields.Count, null, bitWidth));
                continue;
            }

            var type = DeclaratorTypeBuilder.Build(
                new DeclaratorSyntax(cleanDeclarator, identifier),
                specifiers.BaseType,
                types,
                scope,
                context);
            if (ArrayType.IsVariablyModified(type))
                context?.Diagnostics.Add(SemanticDiagnostic.Error("A struct or union member cannot have a variably modified type.", identifier.Value.Span));
            if (bitWidth.HasValue && (type.Qualifiers & TypeQualifiers.Atomic) != 0)
                context?.Diagnostics.Add(SemanticDiagnostic.Error("A bit-field cannot have an atomic type.", identifier.Value.Span));

            fields.Add(new FieldSymbol(
                identifier.Value.Text,
                type,
                containingTag,
                fields.Count,
                declaringSyntax: null,
                bitWidth) { Alignment = specifiers.Alignment });
        }
    }

    /// <summary>Reads the constant width a member declarator carries after a colon</summary>
    private static int? TryReadFieldWidth(ImmutableArray<SyntaxToken> tokens, Scope scope, DeclarationContext? context)
    {
        var colon = FindTopLevelColon(tokens);
        if (colon < 0)
            return null;

        var widthTokens = tokens[(colon + 1)..];
        if (widthTokens.Length == 0)
            return null;

        var evaluator = new DeclaratorParser.ArrayLengthExpressionEvaluator(widthTokens, scope, context);
        return evaluator.TryEvaluate(out var value) && value >= 0 && value <= int.MaxValue
            ? (int)value
            : null;
    }

    private static int FindTopLevelColon(ImmutableArray<SyntaxToken> tokens)
    {
        var parenDepth = 0;
        var bracketDepth = 0;
        var braceDepth = 0;

        for (var index = 0; index < tokens.Length; index++)
        {
            switch (tokens[index].Kind)
            {
                case SyntaxKind.ColonToken when parenDepth == 0 && bracketDepth == 0 && braceDepth == 0:
                    return index;
                case SyntaxKind.OpenParenToken:
                    parenDepth++;
                    break;
                case SyntaxKind.CloseParenToken when parenDepth > 0:
                    parenDepth--;
                    break;
                case SyntaxKind.OpenBracketToken:
                case SyntaxKind.OpenBracketDigraphToken:
                    bracketDepth++;
                    break;
                case SyntaxKind.CloseBracketToken when bracketDepth > 0:
                case SyntaxKind.CloseBracketDigraphToken when bracketDepth > 0:
                    bracketDepth--;
                    break;
                case SyntaxKind.OpenBraceToken:
                case SyntaxKind.OpenBraceDigraphToken:
                    braceDepth++;
                    break;
                case SyntaxKind.CloseBraceToken when braceDepth > 0:
                case SyntaxKind.CloseBraceDigraphToken when braceDepth > 0:
                    braceDepth--;
                    break;
            }
        }

        return -1;
    }

    private static void AddAnonymousAggregateField(
        QualifiedType type,
        TagSymbol containingTag,
        ImmutableArray<FieldSymbol>.Builder fields)
    {
        if (type.Type.Kind is not TypeKind.Struct and not TypeKind.Union)
            return;

        fields.Add(new FieldSymbol(
            string.Empty,
            type,
            containingTag,
            fields.Count,
            declaringSyntax: null));
    }

    internal static ImmutableArray<SyntaxToken> ReadSpecifierTokens(
        ImmutableArray<SyntaxToken> tokens,
        out int nextIndex)
    {
        var index = 0;
        var sawTypeSpecifier = false;

        while (index < tokens.Length && IsDeclarationSpecifierStart(tokens[index].Kind))
        {
            var token = tokens[index];
            if (token.Kind == SyntaxKind.TypedefNameToken && sawTypeSpecifier)
                break;
            sawTypeSpecifier |= DeclarationTypeParser.IsTypeSpecifier(token.Kind);
            index++;

            if (token.Kind is SyntaxKind.StructKeyword or SyntaxKind.UnionKeyword or SyntaxKind.EnumKeyword)
            {
                if (index < tokens.Length &&
                    tokens[index].Kind is SyntaxKind.IdentifierToken or SyntaxKind.TypedefNameToken)
                {
                    index++;
                }

                if (index < tokens.Length && tokens[index].Kind == SyntaxKind.OpenBraceToken)
                    SkipBalancedTokenSequence(tokens, ref index, SyntaxKind.OpenBraceToken, SyntaxKind.CloseBraceToken);

                continue;
            }

            if (IsParenthesizedDeclarationSpecifier(token.Kind) &&
                index < tokens.Length &&
                tokens[index].Kind == SyntaxKind.OpenParenToken)
            {
                SkipBalancedTokenSequence(tokens, ref index, SyntaxKind.OpenParenToken, SyntaxKind.CloseParenToken);
            }
        }

        nextIndex = index;
        return tokens[..index];
    }

    private static ImmutableArray<ImmutableArray<SyntaxToken>> SplitTopLevel(
        ImmutableArray<SyntaxToken> tokens,
        SyntaxKind separator)
    {
        var result = ImmutableArray.CreateBuilder<ImmutableArray<SyntaxToken>>();
        var start = 0;
        var parenDepth = 0;
        var bracketDepth = 0;
        var braceDepth = 0;

        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.Kind == separator && parenDepth == 0 && bracketDepth == 0 && braceDepth == 0)
            {
                result.Add(tokens[start..i]);
                start = i + 1;
                continue;
            }

            switch (token.Kind)
            {
                case SyntaxKind.OpenParenToken:
                    parenDepth++;
                    break;
                case SyntaxKind.CloseParenToken when parenDepth > 0:
                    parenDepth--;
                    break;
                case SyntaxKind.OpenBracketToken:
                case SyntaxKind.OpenBracketDigraphToken:
                    bracketDepth++;
                    break;
                case SyntaxKind.CloseBracketToken when bracketDepth > 0:
                case SyntaxKind.CloseBracketDigraphToken when bracketDepth > 0:
                    bracketDepth--;
                    break;
                case SyntaxKind.OpenBraceToken:
                case SyntaxKind.OpenBraceDigraphToken:
                    braceDepth++;
                    break;
                case SyntaxKind.CloseBraceToken when braceDepth > 0:
                case SyntaxKind.CloseBraceDigraphToken when braceDepth > 0:
                    braceDepth--;
                    break;
            }
        }

        if (start < tokens.Length)
            result.Add(tokens[start..]);

        return result.ToImmutable();
    }

    private static ImmutableArray<SyntaxToken> StripFieldSuffix(ImmutableArray<SyntaxToken> tokens)
    {
        var parenDepth = 0;
        var bracketDepth = 0;
        var braceDepth = 0;

        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];

            // Field widths and default initializers do not affect the declared type
            if ((token.Kind == SyntaxKind.ColonToken || token.Kind == SyntaxKind.EqualsToken) &&
                parenDepth == 0 && bracketDepth == 0 && braceDepth == 0)
            {
                return tokens[..i];
            }

            switch (token.Kind)
            {
                case SyntaxKind.OpenParenToken:
                    parenDepth++;
                    break;
                case SyntaxKind.CloseParenToken when parenDepth > 0:
                    parenDepth--;
                    break;
                case SyntaxKind.OpenBracketToken:
                case SyntaxKind.OpenBracketDigraphToken:
                    bracketDepth++;
                    break;
                case SyntaxKind.CloseBracketToken when bracketDepth > 0:
                case SyntaxKind.CloseBracketDigraphToken when bracketDepth > 0:
                    bracketDepth--;
                    break;
                case SyntaxKind.OpenBraceToken:
                case SyntaxKind.OpenBraceDigraphToken:
                    braceDepth++;
                    break;
                case SyntaxKind.CloseBraceToken when braceDepth > 0:
                case SyntaxKind.CloseBraceDigraphToken when braceDepth > 0:
                    braceDepth--;
                    break;
            }
        }

        return tokens;
    }

    private static SyntaxToken? FindDeclaratorIdentifier(ImmutableArray<SyntaxToken> tokens)
    {
        foreach (var token in tokens)
        {
            if (token.Kind is SyntaxKind.IdentifierToken or SyntaxKind.TypedefNameToken)
                return token;
        }

        return null;
    }

    private static void SkipBalancedTokenSequence(
        ImmutableArray<SyntaxToken> tokens,
        ref int index,
        SyntaxKind openKind,
        SyntaxKind closeKind)
    {
        if (index >= tokens.Length || tokens[index].Kind != openKind)
            return;

        var depth = 0;
        while (index < tokens.Length)
        {
            var token = tokens[index];
            index++;

            if (token.Kind == openKind)
                depth++;
            else if (token.Kind == closeKind)
            {
                depth--;
                if (depth == 0)
                    return;
            }
        }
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
            SyntaxKind.LongKeyword or
            SyntaxKind.Int128Keyword or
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
}

/// <summary>Combines a base type with pointer array and function declarator layers</summary>
internal static class DeclaratorTypeBuilder
{
    /// <summary>Constructs the declared type from its base type and declarator</summary>
    public static QualifiedType Build(
        DeclaratorSyntax declarator,
        QualifiedType baseType,
        TypeCatalog types,
        Scope? scope = null,
        DeclarationContext? context = null)
    {
        if (declarator is null)
            throw new ArgumentNullException(nameof(declarator));
        if (types is null)
            throw new ArgumentNullException(nameof(types));

        var parser = new DeclaratorParser(declarator.Tokens, types, scope ?? new Scope(parent: null, declaringSyntax: null), context);
        var node = parser.ParseDeclarator();
        // Applying inward nodes preserves declarator precedence
        return node.Apply(baseType, types);
    }
}

/// <summary>Parses declarator tokens into a type construction tree</summary>
internal sealed class DeclaratorParser
{
    private readonly ImmutableArray<SyntaxToken> _tokens;
    private readonly TypeCatalog _types;
    private readonly Scope _scope;
    private readonly DeclarationContext? _context;
    private int _position;

    public DeclaratorParser(ImmutableArray<SyntaxToken> tokens, TypeCatalog types, Scope scope, DeclarationContext? context = null)
    {
        _tokens = tokens;
        _types = types ?? throw new ArgumentNullException(nameof(types));
        _scope = scope ?? throw new ArgumentNullException(nameof(scope));
        _context = context;
    }

    /// <summary>Parses a complete or abstract declarator</summary>
    public DeclaratorNode ParseDeclarator()
    {
        // Prefix pointers wrap the recursively parsed declarator
        if (Current.Kind == SyntaxKind.StarToken)
        {
            NextToken();

            var qualifiers = TypeQualifiers.None;
            while (IsTypeQualifier(Current.Kind))
            {
                qualifiers |= ToQualifier(Current.Kind);
                NextToken();
            }

            var inner = ParseDeclarator();
            return new PointerDeclaratorNode(inner, qualifiers);
        }

        return ParseDirectDeclarator();
    }

    private DeclaratorNode ParseDirectDeclarator()
    {
        DeclaratorNode node;

        if (Current.Kind is SyntaxKind.IdentifierToken or SyntaxKind.TypedefNameToken)
        {
            node = new IdentifierDeclaratorNode(NextToken());
        }
        else if (Current.Kind == SyntaxKind.OpenParenToken)
        {
            NextToken();
            node = ParseDeclarator();

            if (Current.Kind == SyntaxKind.CloseParenToken)
                NextToken();
        }
        else
        {
            node = new MissingDeclaratorNode();
        }

        // Postfix layers are applied from left to right
        while (true)
        {
            if (Current.Kind == SyntaxKind.OpenBracketToken)
            {
                var content = ReadBalancedContent(SyntaxKind.OpenBracketToken, SyntaxKind.CloseBracketToken);
                var length = TryReadArrayLength(content, out var variableLength);
                node = new ArrayDeclaratorNode(node, length, variableLength, _scope);
                continue;
            }

            if (Current.Kind == SyntaxKind.OpenParenToken)
            {
                var content = ReadBalancedContent(SyntaxKind.OpenParenToken, SyntaxKind.CloseParenToken);
                var parameters = ParseParameterList(content, out var hasPrototype, out var isVariadic);
                node = new FunctionDeclaratorNode(
                    node,
                    parameters,
                    hasPrototype,
                    isVariadic);
                continue;
            }

            return node;
        }
    }

    private ImmutableArray<SyntaxToken> ReadBalancedContent(SyntaxKind openKind, SyntaxKind closeKind)
    {
        if (Current.Kind != openKind)
            return ImmutableArray<SyntaxToken>.Empty;

        NextToken();
        var start = _position;
        var end = _position;
        var depth = 0;

        while (Current.Kind != SyntaxKind.EndOfFileToken &&
               Current.Kind != SyntaxKind.MissingToken)
        {
            if (Current.Kind == closeKind && depth == 0)
            {
                NextToken();
                break;
            }

            var token = NextToken();
            end = _position;

            if (token.Kind == openKind)
                depth++;
            else if (token.Kind == closeKind && depth > 0)
                depth--;
        }

        return _tokens[start..end];
    }

    private long? TryReadArrayLength(ImmutableArray<SyntaxToken> tokens, out ExpressionSyntax? variableLength)
    {
        variableLength = null;
        var start = 0;
        while (start < tokens.Length && tokens[start].Kind is SyntaxKind.StaticKeyword or SyntaxKind.ConstKeyword or
            SyntaxKind.VolatileKeyword or SyntaxKind.RestrictKeyword or SyntaxKind.AtomicKeyword or SyntaxKind.UnderscoreAtomicKeyword or
            SyntaxKind.ConstExtensionKeyword or SyntaxKind.VolatileExtensionKeyword or SyntaxKind.RestrictExtensionKeyword)
        {
            start++;
        }
        if (start == tokens.Length || start == tokens.Length - 1 && tokens[start].Kind == SyntaxKind.StarToken)
            return null;
        tokens = tokens[start..];

        var evaluator = new ArrayLengthExpressionEvaluator(tokens, _scope, _context);
        if (!evaluator.TryEvaluate(out var value))
        {
            if (_scope.Parent is not null && Parser.ParseExpression(tokens) is ExpressionSyntax expression)
            {
                variableLength = expression;
                return null;
            }
            _context?.Diagnostics.Add(SemanticDiagnostic.Error(
                _scope.Parent is null ? "Array size at file scope must be an integer constant expression." : "Array size is not an expression.",
                tokens[0].Span));
            return null;
        }
        if (value < 0)
        {
            _context?.Diagnostics.Add(SemanticDiagnostic.Error("Array size is negative.", tokens[0].Span));
            return null;
        }
        return value;
    }

    /// <summary>Evaluates the integer-only subset accepted for fixed array bounds</summary>
    internal sealed class ArrayLengthExpressionEvaluator
    {
        private readonly ImmutableArray<SyntaxToken> _tokens;
        private readonly Scope _scope;
        private readonly DeclarationContext? _context;
        private int _position;

        public ArrayLengthExpressionEvaluator(ImmutableArray<SyntaxToken> tokens, Scope scope, DeclarationContext? context = null)
        {
            _tokens = tokens;
            _scope = scope;
            _context = context;
        }

        /// <summary>Evaluates the full token sequence without overflow</summary>
        public bool TryEvaluate(out long value)
        {
            value = 0;
            try
            {
                return TryParseConditional(out value) && _position == _tokens.Length;
            }
            catch (OverflowException)
            {
                value = 0;
                return false;
            }
        }

        private bool TryParseConditional(out long value)
        {
            if (!TryParseBinary(1, out value))
                return false;

            if (!Match(SyntaxKind.QuestionToken))
                return true;

            var condition = value;
            if (!TryParseConditional(out var whenTrue) ||
                !Match(SyntaxKind.ColonToken) ||
                !TryParseConditional(out var whenFalse))
            {
                value = 0;
                return false;
            }

            value = condition != 0 ? whenTrue : whenFalse;
            return true;
        }

        private bool TryParseBinary(int minimumPrecedence, out long value)
        {
            if (!TryParseUnary(out value))
                return false;

            while (_position < _tokens.Length &&
                   TryGetBinaryPrecedence(_tokens[_position].Kind, out var precedence) &&
                   precedence >= minimumPrecedence)
            {
                var operatorKind = _tokens[_position].Kind;
                _position++;
                if (!TryParseBinary(precedence + 1, out var right) ||
                    !TryApplyBinary(operatorKind, value, right, out value))
                {
                    return false;
                }
            }

            return true;
        }

        private bool TryParseUnary(out long value)
        {
            if (Match(SyntaxKind.PlusToken))
                return TryParseUnary(out value);

            if (Match(SyntaxKind.MinusToken))
            {
                if (!TryParseUnary(out value))
                    return false;
                value = checked(-value);
                return true;
            }

            if (Match(SyntaxKind.TildeToken))
            {
                if (!TryParseUnary(out value))
                    return false;
                value = ~value;
                return true;
            }

            if (Match(SyntaxKind.BangToken))
            {
                if (!TryParseUnary(out value))
                    return false;
                value = value == 0 ? 1 : 0;
                return true;
            }

            if (Match(SyntaxKind.SizeofKeyword))
                return TryParseSizeof(out value);

            if (Match(SyntaxKind.BuiltinOffsetofKeyword))
                return TryParseOffsetof(out value);

            return TryParsePrimary(out value);
        }

        private bool TryParseOffsetof(out long value)
        {
            value = 0;
            if (_context is null || _position >= _tokens.Length || _tokens[_position].Kind != SyntaxKind.OpenParenToken)
                return false;
            var close = FindClosingParen(_position);
            var comma = -1;
            var depth = 0;
            for (var i = _position + 1; i < close && comma < 0; i++)
            {
                var kind = _tokens[i].Kind;
                if (kind is SyntaxKind.OpenParenToken or SyntaxKind.OpenBracketToken)
                    depth++;
                else if (kind is SyntaxKind.CloseParenToken or SyntaxKind.CloseBracketToken)
                    depth--;
                else if (kind == SyntaxKind.CommaToken && depth == 0)
                    comma = i;
            }
            if (close < 0 || comma < 0 ||
                TypeNameParser.Parse(_tokens[(_position + 1)..comma], _scope, TypeCatalog.Instance, _context) is not QualifiedType type || type.IsError ||
                !OffsetofEvaluator.TryEvaluate(type, _tokens[(comma + 1)..close], _scope, _context.Target, _context, out value, out _))
            {
                return false;
            }
            _position = close + 1;
            return true;
        }

        private bool TryParseSizeof(out long value)
        {
            value = 0;
            QualifiedType? type;
            if (_context is null)
                return false;
            if (_position + 1 < _tokens.Length && _tokens[_position].Kind == SyntaxKind.OpenParenToken &&
                TypeNameParser.StartsTypeName(_tokens[_position + 1], _scope))
            {
                var close = FindClosingParen(_position);
                if (close < 0)
                    return false;
                type = TypeNameParser.Parse(_tokens[(_position + 1)..close], _scope, TypeCatalog.Instance, _context);
                _position = close + 1;
            }
            else
            {
                type = TryParseOperandType();
            }

            if (type is not QualifiedType operand || operand.IsError)
                return false;
            value = _context.Target.SizeOf(operand);
            return value > 0;
        }

        // Enough of an expression's type for sizeof: a name, dereferences, subscripts and parentheses
        private QualifiedType? TryParseOperandType()
        {
            QualifiedType? type;
            if (Match(SyntaxKind.StarToken))
                type = TryParseOperandType()?.Type is PointerType pointer ? pointer.PointeeType : null;
            else if (Match(SyntaxKind.OpenParenToken))
                type = TryParseOperandType() is QualifiedType inner && Match(SyntaxKind.CloseParenToken) ? inner : null;
            else if (_position < _tokens.Length && _tokens[_position].Kind == SyntaxKind.IdentifierToken &&
                _scope.LookupOrdinary(_tokens[_position].Text) is TypedSymbol symbol && symbol is not EnumConstantSymbol)
            {
                _position++;
                type = symbol.Type;
            }
            else
            {
                return null;
            }

            while (type is QualifiedType current && _position < _tokens.Length && _tokens[_position].Kind == SyntaxKind.OpenBracketToken)
            {
                var close = FindClosing(_position, SyntaxKind.OpenBracketToken, SyntaxKind.CloseBracketToken);
                if (close < 0)
                    return null;
                _position = close + 1;
                type = current.Type switch
                {
                    ArrayType array => array.ElementType,
                    PointerType pointer => pointer.PointeeType,
                    _ => null,
                };
            }
            return type;
        }

        private int FindClosingParen(int open)
            => FindClosing(open, SyntaxKind.OpenParenToken, SyntaxKind.CloseParenToken);

        private int FindClosing(int open, SyntaxKind openKind, SyntaxKind closeKind)
        {
            var depth = 0;
            for (var i = open; i < _tokens.Length; i++)
            {
                if (_tokens[i].Kind == openKind)
                    depth++;
                else if (_tokens[i].Kind == closeKind && --depth == 0)
                    return i;
            }
            return -1;
        }

        private bool TryParsePrimary(out long value)
        {
            value = 0;

            if (Match(SyntaxKind.OpenParenToken))
                return TryParseConditional(out value) && Match(SyntaxKind.CloseParenToken);

            if (_position >= _tokens.Length)
                return false;

            var token = _tokens[_position];
            if (token.Kind == SyntaxKind.IntegerLiteralToken && SyntaxFacts.TryParseIntegerLiteral(token.Text, out value))
            {
                _position++;
                return true;
            }

            if (token.Kind is SyntaxKind.TrueKeyword or SyntaxKind.FalseKeyword)
            {
                _position++;
                value = token.Kind == SyntaxKind.TrueKeyword ? 1 : 0;
                return true;
            }

            if (DeclarationCollector.TryEvaluateEnumeratorAtom(token, _scope, out value))
            {
                _position++;
                return true;
            }

            return false;
        }

        private bool Match(SyntaxKind kind)
        {
            if (_position >= _tokens.Length || _tokens[_position].Kind != kind)
                return false;

            _position++;
            return true;
        }

        private static bool TryGetBinaryPrecedence(SyntaxKind kind, out int precedence)
        {
            precedence = kind switch
            {
                SyntaxKind.PipePipeToken => 1,
                SyntaxKind.AmpersandAmpersandToken => 2,
                SyntaxKind.PipeToken => 3,
                SyntaxKind.HatToken => 4,
                SyntaxKind.AmpersandToken => 5,
                SyntaxKind.EqualsEqualsToken or SyntaxKind.BangEqualsToken => 6,
                SyntaxKind.LessThanToken or SyntaxKind.LessThanEqualsToken or
                SyntaxKind.GreaterThanToken or SyntaxKind.GreaterThanEqualsToken => 7,
                SyntaxKind.LessThanLessThanToken or SyntaxKind.GreaterThanGreaterThanToken => 8,
                SyntaxKind.PlusToken or SyntaxKind.MinusToken => 9,
                SyntaxKind.StarToken or SyntaxKind.SlashToken or SyntaxKind.PercentToken => 10,
                _ => 0,
            };
            return precedence != 0;
        }

        internal static bool TryApplyBinary(
            SyntaxKind kind,
            long left,
            long right,
            out long value)
        {
            value = 0;
            switch (kind)
            {
                case SyntaxKind.StarToken:
                    value = checked(left * right);
                    return true;
                case SyntaxKind.SlashToken:
                    if (right == 0)
                        return false;
                    value = left / right;
                    return true;
                case SyntaxKind.PercentToken:
                    if (right == 0)
                        return false;
                    value = left % right;
                    return true;
                case SyntaxKind.PlusToken:
                    value = checked(left + right);
                    return true;
                case SyntaxKind.MinusToken:
                    value = checked(left - right);
                    return true;
                case SyntaxKind.LessThanLessThanToken:
                    if (right < 0 || right >= 64)
                        return false;
                    value = left << (int)right;
                    return true;
                case SyntaxKind.GreaterThanGreaterThanToken:
                    if (right < 0 || right >= 64)
                        return false;
                    value = left >> (int)right;
                    return true;
                case SyntaxKind.LessThanToken:
                    value = left < right ? 1 : 0;
                    return true;
                case SyntaxKind.LessThanEqualsToken:
                    value = left <= right ? 1 : 0;
                    return true;
                case SyntaxKind.GreaterThanToken:
                    value = left > right ? 1 : 0;
                    return true;
                case SyntaxKind.GreaterThanEqualsToken:
                    value = left >= right ? 1 : 0;
                    return true;
                case SyntaxKind.EqualsEqualsToken:
                    value = left == right ? 1 : 0;
                    return true;
                case SyntaxKind.BangEqualsToken:
                    value = left != right ? 1 : 0;
                    return true;
                case SyntaxKind.AmpersandToken:
                    value = left & right;
                    return true;
                case SyntaxKind.HatToken:
                    value = left ^ right;
                    return true;
                case SyntaxKind.PipeToken:
                    value = left | right;
                    return true;
                case SyntaxKind.AmpersandAmpersandToken:
                    value = left != 0 && right != 0 ? 1 : 0;
                    return true;
                case SyntaxKind.PipePipeToken:
                    value = left != 0 || right != 0 ? 1 : 0;
                    return true;
                default:
                    return false;
            }
        }
    }

    private ImmutableArray<ParameterSymbol> ParseParameterList(
        ImmutableArray<SyntaxToken> tokens,
        out bool hasPrototype,
        out bool isVariadic)
    {
        // Identifier lists without declaration specifiers do not form a prototype
        hasPrototype = LooksLikePrototype(tokens);
        isVariadic = tokens.Any(static t => t.Kind == SyntaxKind.EllipsisToken);

        if (!hasPrototype || tokens.IsDefaultOrEmpty)
            return ImmutableArray<ParameterSymbol>.Empty;

        if (tokens.Length == 1 && tokens[0].Kind == SyntaxKind.VoidKeyword)
            return ImmutableArray<ParameterSymbol>.Empty;

        var parameters = ImmutableArray.CreateBuilder<ParameterSymbol>();
        var prototypeScope = new Scope(_scope, declaringSyntax: null);
        foreach (var parameterTokens in SplitTopLevel(tokens, SyntaxKind.CommaToken))
        {
            if (parameterTokens.Length == 0 || parameterTokens.Any(static t => t.Kind == SyntaxKind.EllipsisToken))
                continue;

            ImmutableArray<SyntaxToken> specifierTokens = StructUnionFieldParser.ReadSpecifierTokens(parameterTokens, out int declaratorStart);
            if (specifierTokens.Length == 0)
                continue;

            if (specifierTokens.Length == 1 &&
                specifierTokens[0].Kind == SyntaxKind.VoidKeyword &&
                declaratorStart >= parameterTokens.Length)
            {
                continue;
            }

            DeclarationSpecifiers specifiers = DeclarationTypeParser.ParseSpecifiers(specifierTokens, prototypeScope, _types, _context);
            if (specifiers.StorageClass is not (StorageClass.None or StorageClass.Register))
                _context?.Diagnostics.Add(SemanticDiagnostic.Error("A parameter takes no storage class but 'register'.", specifierTokens[0].Span));
            var declaratorTokens = parameterTokens[declaratorStart..];
            var identifier = FindDeclaratorIdentifier(declaratorTokens);
            var parameterDeclarator = new DeclaratorSyntax(declaratorTokens, identifier);
            var type = DeclaratorTypeBuilder.Build(parameterDeclarator, specifiers.BaseType, _types, prototypeScope);

            var parameter = new ParameterSymbol(
                identifier?.Text ?? string.Empty,
                AdjustParameterType(type),
                declaringSyntax: null);
            parameters.Add(parameter);
            if (parameter.Name.Length != 0)
                prototypeScope.TryDeclareOrdinary(parameter, out _);
        }

        return parameters.ToImmutable();
    }

    private QualifiedType AdjustParameterType(QualifiedType type)
    {
        // Parameter arrays and functions are adjusted to pointer types
        if (type.Type is ArrayType array)
            return new QualifiedType(_types.PointerTo(array.ElementType), type.Qualifiers);

        if (type.Type is FunctionType)
            return new QualifiedType(_types.PointerTo(type), type.Qualifiers);

        return type;
    }

    private static ImmutableArray<ImmutableArray<SyntaxToken>> SplitTopLevel(
        ImmutableArray<SyntaxToken> tokens,
        SyntaxKind separator)
    {
        var result = ImmutableArray.CreateBuilder<ImmutableArray<SyntaxToken>>();
        var start = 0;
        var parenDepth = 0;
        var bracketDepth = 0;
        var braceDepth = 0;

        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.Kind == separator && parenDepth == 0 && bracketDepth == 0 && braceDepth == 0)
            {
                result.Add(tokens[start..i]);
                start = i + 1;
                continue;
            }

            switch (token.Kind)
            {
                case SyntaxKind.OpenParenToken:
                    parenDepth++;
                    break;
                case SyntaxKind.CloseParenToken when parenDepth > 0:
                    parenDepth--;
                    break;
                case SyntaxKind.OpenBracketToken:
                case SyntaxKind.OpenBracketDigraphToken:
                    bracketDepth++;
                    break;
                case SyntaxKind.CloseBracketToken when bracketDepth > 0:
                case SyntaxKind.CloseBracketDigraphToken when bracketDepth > 0:
                    bracketDepth--;
                    break;
                case SyntaxKind.OpenBraceToken:
                case SyntaxKind.OpenBraceDigraphToken:
                    braceDepth++;
                    break;
                case SyntaxKind.CloseBraceToken when braceDepth > 0:
                case SyntaxKind.CloseBraceDigraphToken when braceDepth > 0:
                    braceDepth--;
                    break;
            }
        }

        if (start < tokens.Length)
            result.Add(tokens[start..]);

        return result.ToImmutable();
    }

    private static void SkipBalancedTokenSequence(
        ImmutableArray<SyntaxToken> tokens,
        ref int index,
        SyntaxKind openKind,
        SyntaxKind closeKind)
    {
        if (index >= tokens.Length || tokens[index].Kind != openKind)
            return;

        var depth = 0;
        while (index < tokens.Length)
        {
            var token = tokens[index];
            index++;

            if (token.Kind == openKind)
                depth++;
            else if (token.Kind == closeKind)
            {
                depth--;
                if (depth == 0)
                    return;
            }
        }
    }

    private static SyntaxToken? FindDeclaratorIdentifier(ImmutableArray<SyntaxToken> tokens)
    {
        foreach (var token in tokens)
        {
            if (token.Kind is SyntaxKind.IdentifierToken or SyntaxKind.TypedefNameToken)
                return token;
        }

        return null;
    }

    private static bool LooksLikePrototype(ImmutableArray<SyntaxToken> tokens)
    {
        if (tokens.Length == 0)
            return false;

        if (tokens.Length == 1 && tokens[0].Kind == SyntaxKind.VoidKeyword)
            return true;

        return tokens.Any(static t => IsDeclarationSpecifierToken(t.Kind));
    }

    private static bool IsDeclarationSpecifierToken(SyntaxKind kind)
    {
        switch (kind)
        {
            case SyntaxKind.VoidKeyword:
            case SyntaxKind.CharKeyword:
            case SyntaxKind.ShortKeyword:
            case SyntaxKind.IntKeyword:
            case SyntaxKind.Int128Keyword:
            case SyntaxKind.LongKeyword:
            case SyntaxKind.FloatKeyword:
            case SyntaxKind.DoubleKeyword:
            case SyntaxKind.SignedKeyword:
            case SyntaxKind.UnsignedKeyword:
            case SyntaxKind.StructKeyword:
            case SyntaxKind.UnionKeyword:
            case SyntaxKind.EnumKeyword:
            case SyntaxKind.TypedefNameToken:
            case SyntaxKind.BoolKeyword:
            case SyntaxKind.UnderscoreBoolKeyword:
            case SyntaxKind.ConstKeyword:
            case SyntaxKind.ConstExtensionKeyword:
            case SyntaxKind.VolatileKeyword:
            case SyntaxKind.VolatileExtensionKeyword:
            case SyntaxKind.RestrictKeyword:
            case SyntaxKind.RestrictExtensionKeyword:
            case SyntaxKind.AtomicKeyword:
            case SyntaxKind.UnderscoreAtomicKeyword:
                return true;

            default:
                return false;
        }
    }

    private SyntaxToken Current
        => _position < _tokens.Length
            ? _tokens[_position]
            : new SyntaxToken(
                SyntaxKind.EndOfFileToken,
                0,
                string.Empty,
                null,
                ImmutableArray<SyntaxTrivia>.Empty,
                ImmutableArray<SyntaxTrivia>.Empty);

    private SyntaxToken NextToken()
    {
        var current = Current;
        if (_position < _tokens.Length)
            _position++;
        return current;
    }

    private static bool IsTypeQualifier(SyntaxKind kind)
        => kind is SyntaxKind.ConstKeyword
            or SyntaxKind.ConstExtensionKeyword
            or SyntaxKind.VolatileKeyword
            or SyntaxKind.VolatileExtensionKeyword
            or SyntaxKind.RestrictKeyword
            or SyntaxKind.RestrictExtensionKeyword
            or SyntaxKind.AtomicKeyword
            or SyntaxKind.UnderscoreAtomicKeyword;

    private static TypeQualifiers ToQualifier(SyntaxKind kind)
    {
        switch (kind)
        {
            case SyntaxKind.ConstKeyword:
            case SyntaxKind.ConstExtensionKeyword:
                return TypeQualifiers.Const;

            case SyntaxKind.VolatileKeyword:
            case SyntaxKind.VolatileExtensionKeyword:
                return TypeQualifiers.Volatile;

            case SyntaxKind.RestrictKeyword:
            case SyntaxKind.RestrictExtensionKeyword:
                return TypeQualifiers.Restrict;

            case SyntaxKind.AtomicKeyword:
            case SyntaxKind.UnderscoreAtomicKeyword:
                return TypeQualifiers.Atomic;

            default:
                return TypeQualifiers.None;
        }
    }
}

/// <summary>Applies one declarator layer to a base type</summary>
internal abstract class DeclaratorNode
{
    public abstract QualifiedType Apply(QualifiedType baseType, TypeCatalog types);
}

/// <summary>Terminates a declarator at its identifier</summary>
internal sealed class IdentifierDeclaratorNode : DeclaratorNode
{
    public SyntaxToken Identifier { get; }

    public IdentifierDeclaratorNode(SyntaxToken identifier)
    {
        Identifier = identifier;
    }

    public override QualifiedType Apply(QualifiedType baseType, TypeCatalog types)
        => baseType;
}

/// <summary>Terminates a malformed or abstract declarator without changing its type</summary>
internal sealed class MissingDeclaratorNode : DeclaratorNode
{
    public override QualifiedType Apply(QualifiedType baseType, TypeCatalog types)
        => baseType;
}

/// <summary>Adds a qualified pointer layer</summary>
internal sealed class PointerDeclaratorNode : DeclaratorNode
{
    private readonly DeclaratorNode _inner;
    private readonly TypeQualifiers _qualifiers;

    public PointerDeclaratorNode(DeclaratorNode inner, TypeQualifiers qualifiers)
    {
        _inner = inner ?? new MissingDeclaratorNode();
        _qualifiers = qualifiers;
    }

    public override QualifiedType Apply(QualifiedType baseType, TypeCatalog types)
    {
        var pointer = new QualifiedType(types.PointerTo(baseType), _qualifiers);
        return _inner.Apply(pointer, types);
    }
}

/// <summary>Adds an array layer with an optional fixed bound</summary>
internal sealed class ArrayDeclaratorNode : DeclaratorNode
{
    private readonly DeclaratorNode _inner;
    private readonly long? _length;
    private readonly ExpressionSyntax? _variableLength;
    private readonly Scope _scope;

    public ArrayDeclaratorNode(DeclaratorNode inner, long? length, ExpressionSyntax? variableLength, Scope scope)
    {
        _inner = inner ?? new MissingDeclaratorNode();
        _length = length;
        _variableLength = variableLength;
        _scope = scope;
    }

    public override QualifiedType Apply(QualifiedType baseType, TypeCatalog types)
    {
        var array = _variableLength is not null
            ? new QualifiedType(new VariableArrayType(baseType, _variableLength, _scope))
            : new QualifiedType(types.ArrayOf(baseType, _length));
        return _inner.Apply(array, types);
    }
}

/// <summary>Adds a function layer with prototype and variadic metadata</summary>
internal sealed class FunctionDeclaratorNode : DeclaratorNode
{
    private readonly DeclaratorNode _inner;
    private readonly ImmutableArray<ParameterSymbol> _parameters;
    private readonly bool _hasPrototype;
    private readonly bool _isVariadic;

    public FunctionDeclaratorNode(
        DeclaratorNode inner,
        ImmutableArray<ParameterSymbol> parameters,
        bool hasPrototype,
        bool isVariadic)
    {
        _inner = inner ?? new MissingDeclaratorNode();
        _parameters = parameters.IsDefault
            ? ImmutableArray<ParameterSymbol>.Empty
            : parameters;
        _hasPrototype = hasPrototype;
        _isVariadic = isVariadic;
    }

    public override QualifiedType Apply(QualifiedType baseType, TypeCatalog types)
    {
        var function = new QualifiedType(types.FunctionReturning(
            baseType,
            _parameters,
            _hasPrototype,
            _isVariadic));

        return _inner.Apply(function, types);
    }
}
