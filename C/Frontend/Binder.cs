using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;

namespace Cnidaria.C;

/// <summary>Produces typed bound nodes from a semantic model</summary>
public sealed class Binder
{
    private readonly SemanticModel _semanticModel;
    private readonly Compilation _compilation;
    private readonly TypeCatalog _types = TypeCatalog.Instance;
    private readonly List<SemanticDiagnostic> _diagnostics = new();
    private readonly Dictionary<VariableArrayType, BoundExpression> _variableLengths = new(ReferenceEqualityComparer.Instance);
    private Scope? _lengthScope;

    private FunctionSymbol? _currentFunction;
    private Dictionary<string, LabelSymbol>? _currentLabels;
    private HashSet<LabelSymbol>? _addressTakenLabels;
    private int _loopDepth;
    private int _switchDepth;
    private readonly Stack<SwitchContext> _switchContexts = new();

    private Binder(SemanticModel semanticModel)
    {
        _semanticModel = semanticModel ?? throw new ArgumentNullException(nameof(semanticModel));
        _compilation = semanticModel.Compilation;
    }

    /// <summary>Binds one semantic model into an immutable tree</summary>
    public static BoundTree BindTree(SemanticModel semanticModel)
    {
        var binder = new Binder(semanticModel);
        var root = binder.BindTranslationUnit(semanticModel.Root);

        var diagnostics = ImmutableArray.CreateBuilder<SemanticDiagnostic>();
        diagnostics.AddRange(semanticModel.Compilation.SemanticDiagnostics);
        diagnostics.AddRange(binder._diagnostics);

        return new BoundTree(semanticModel, root, diagnostics.ToImmutable(), binder._variableLengths);
    }

    // Top-level members

    private BoundTranslationUnit BindTranslationUnit(TranslationUnitSyntax syntax)
    {
        var members = ImmutableArray.CreateBuilder<BoundNode>();

        foreach (var member in syntax.Members)
        {
            _compilation.Options.CancellationToken.ThrowIfCancellationRequested();
            members.Add(BindExternalMember(member));
        }

        return new BoundTranslationUnit(syntax, members.ToImmutable());
    }

    private BoundNode BindExternalMember(SyntaxNode syntax)
    {
        switch (syntax)
        {
            case DeclarationSyntax declaration:
                return BindDeclaration(declaration);

            case FunctionDefinitionSyntax functionDefinition:
                return BindFunctionDefinition(functionDefinition);

            case StaticAssertDeclarationSyntax staticAssert:
                return BindStaticAssertDeclaration(staticAssert);

            default:
                return new BoundSkippedDeclaration(syntax);
        }
    }

    private BoundFunctionDefinition BindFunctionDefinition(FunctionDefinitionSyntax syntax)
    {
        var symbol = _semanticModel.GetDeclaredSymbol(syntax) as FunctionSymbol;
        var previousFunction = _currentFunction;
        var previousLabels = _currentLabels;
        HashSet<LabelSymbol>? previousAddressTakenLabels = _addressTakenLabels;

        _currentFunction = symbol;
        // Labels are function scoped and may be referenced before declaration
        _currentLabels = BuildLabelMap(syntax.Body);
        _addressTakenLabels = new HashSet<LabelSymbol>();
        if (symbol?.FunctionType is FunctionType functionType)
        {
            foreach (var parameter in functionType.Parameters)
                BindVariableLengths(parameter.Type);
        }

        var body = BindCompoundStatement(syntax.Body);
        AnalyzeFunctionControlFlow(symbol, body, _addressTakenLabels);

        _currentFunction = previousFunction;
        _currentLabels = previousLabels;
        _addressTakenLabels = previousAddressTakenLabels;

        return new BoundFunctionDefinition(syntax, symbol, body);
    }

    private Dictionary<string, LabelSymbol> BuildLabelMap(CompoundStatementSyntax body)
    {
        var labels = new Dictionary<string, LabelSymbol>(StringComparer.Ordinal);
        CollectLabels(body, labels);
        return labels;
    }

    private void CollectLabels(SyntaxNode node, Dictionary<string, LabelSymbol> labels)
    {
        switch (node)
        {
            case LabelStatementSyntax label:
                {
                    var symbol = _semanticModel.GetDeclaredSymbol(label) as LabelSymbol
                        ?? new LabelSymbol(label.IdentifierToken.Text, label);

                    if (!labels.ContainsKey(symbol.Name))
                        labels.Add(symbol.Name, symbol);

                    CollectLabels(label.Statement, labels);
                    break;
                }

            case CompoundStatementSyntax compound:
                foreach (var member in compound.Members)
                    CollectLabels(member, labels);
                break;

            case IfStatementSyntax ifStatement:
                CollectLabels(ifStatement.ThenStatement, labels);
                if (ifStatement.ElseStatement is not null)
                    CollectLabels(ifStatement.ElseStatement, labels);
                break;

            case SwitchStatementSyntax switchStatement:
                CollectLabels(switchStatement.Statement, labels);
                break;

            case WhileStatementSyntax whileStatement:
                CollectLabels(whileStatement.Statement, labels);
                break;

            case DoStatementSyntax doStatement:
                CollectLabels(doStatement.Statement, labels);
                break;

            case ForStatementSyntax forStatement:
                CollectLabels(forStatement.Statement, labels);
                break;

            case CaseStatementSyntax caseStatement:
                CollectLabels(caseStatement.Statement, labels);
                break;

            case DefaultStatementSyntax defaultStatement:
                CollectLabels(defaultStatement.Statement, labels);
                break;

            case StatementExpressionSyntax statementExpression:
                CollectLabels(statementExpression.Statement, labels);
                break;
        }
    }

    private BoundDeclaration BindDeclaration(DeclarationSyntax syntax)
    {
        var scope = ScopeOf(syntax) ?? _compilation.GlobalScope;
        var specifiers = DeclarationTypeParser.ParseSpecifiers(syntax.Specifiers, scope, _types);
        var declarators = ImmutableArray.CreateBuilder<BoundDeclarator>();

        foreach (var declarator in syntax.Declarators)
        {
            var symbol = _semanticModel.GetDeclaredSymbol(declarator);
            var type = symbol is TypedSymbol typed
                ? typed.Type
                : DeclaratorTypeBuilder.Build(declarator.Declarator, specifiers.BaseType, _types, scope);
            BindVariableLengths(type);
            ValidateVariablyModifiedDeclarator(declarator, symbol, specifiers.StorageClass, type, scope);

            var lengthFromItems = declarator.Initializer is InitializerListSyntax && type.Type is ArrayType &&
                DeclaratorTypeBuilder.Build(declarator.Declarator, specifiers.BaseType, _types, scope).Type is ArrayType array && array.Length is null;
            var initializer = declarator.Initializer is not null
                ? BindInitializer(declarator.Initializer, type, lengthFromItems)
                : null;
            if (initializer is not null && (scope.Parent is null || specifiers.StorageClass is StorageClass.Static or StorageClass.ThreadLocal))
                RequireConstantInitializer(initializer);

            ValidateExplicitRegisterDeclarator(declarator, symbol, specifiers.StorageClass, type, scope);

            declarators.Add(new BoundDeclarator(
                declarator,
                symbol,
                type,
                initializer));
        }

        return new BoundDeclaration(
            syntax,
            specifiers.StorageClass,
            declarators.ToImmutable());
    }


    private void ValidateVariablyModifiedDeclarator(InitDeclaratorSyntax declarator, Symbol? symbol, StorageClass storageClass, QualifiedType type, Scope scope)
    {
        if (!ArrayType.IsVariablyModified(type))
            return;

        var span = declarator.Declarator.Identifier?.Span ?? SpanOf(declarator);
        if (symbol is VariableSymbol && (scope.Parent is null || storageClass is StorageClass.Static or StorageClass.Extern or StorageClass.ThreadLocal))
            Report("An object with static storage duration or linkage cannot have a variably modified type.", span);
        else if (declarator.Initializer is not null && ArrayType.HasVariableSize(type))
            Report("A variable length array cannot be initialized.", span);
    }

    private void RequireConstantInitializer(BoundInitializer initializer)
    {
        if (initializer is BoundInitializerList list)
        {
            foreach (BoundInitializerListItem item in list.Items)
                RequireConstantInitializer(item.Initializer);
        }
        else if (initializer is BoundExpressionInitializer single)
        {
            if (IntegerConstantEvaluator.TryGetCompoundLiteral(single.Expression, out BoundInitializer? literal))
                RequireConstantInitializer(literal);
            else if (!IsConstantInitializer(single.Expression))
                Report("An initializer of an object with static storage duration has to be constant.", SpanOf(single.Syntax));
        }
    }

    private bool IsConstantInitializer(BoundExpression expression)
    {
        TargetInfo target = _compilation.Options.Target;
        if (expression.HasErrors || expression.ConstantValue is not null || IntegerConstantEvaluator.TryEvaluateConstant(expression, target, out _) ||
            IntegerConstantEvaluator.TryEvaluateFloating(expression, target, out _))
            return true;
        if (StaticAddress.TryEvaluate(expression, target, out StaticAddress address))
        {
            if (address.Root is BoundLiteralExpression)
                return address.TryGetText(target, out _);
            return address.Root is not BoundNameExpression name || name.Symbol is not VariableSymbol variable || variable.StorageClass != StorageClass.None ||
                ReferenceEquals(_compilation.GlobalScope.LookupOrdinary(variable.Name), variable);
        }

        while (expression is BoundParenthesizedExpression or BoundConversionExpression or BoundCastExpression)
        {
            expression = expression switch
            {
                BoundParenthesizedExpression parenthesized => parenthesized.Expression,
                BoundConversionExpression conversion => conversion.Expression,
                _ => ((BoundCastExpression)expression).Expression,
            };
        }
        return expression is BoundLabelAddressExpression;
    }

    private void ValidateExplicitRegisterDeclarator(InitDeclaratorSyntax declarator, Symbol? symbol, StorageClass storageClass, QualifiedType type, Scope scope)
    {
        if (declarator.ExplicitRegisterName is null)
            return;

        var span = declarator.AsmKeyword?.Span ?? (declarator.Declarator.Identifier?.Span ?? SpanOf(declarator));
        if (symbol is not VariableSymbol)
        {
            Report("Explicit register names are only supported on object declarations.", span);
            return;
        }

        if (storageClass != StorageClass.Register)
            Report("Explicit register variables must use the 'register' storage class.", span);

        if (scope.Parent is null)
            Report("Global explicit register variables are not supported.", span);

        if (CAbi.IsAggregate(type) || type.Type.Kind == TypeKind.Array)
            Report("Explicit register variables require scalar object type.", span);

        var registerClass = CAbi.PreferredLirRegisterClass(_compilation.Options.Target, type);
        if (!TargetRegisterInfo.TryParseExplicitRegister(_compilation.Options.Target, declarator.ExplicitRegisterName, registerClass, out _))
            Report("Invalid or unsupported explicit register name '" + declarator.ExplicitRegisterName + "'.", span);
    }

    private BoundInitializer BindInitializer(InitializerSyntax syntax, QualifiedType targetType, bool lengthFromItems = false)
    {
        switch (syntax)
        {
            case ExpressionInitializerSyntax expressionInitializer:
                return BindExpressionInitializer(expressionInitializer, BindExpression(expressionInitializer.Expression), targetType);

            case InitializerListSyntax initializerList:
                {
                    // C lets the string literal that initializes a character array be wrapped in braces
                    if (TryGetBracedNarrowStringInitializer(targetType, initializerList, out var bracedString))
                        return BindInitializer(bracedString, targetType);

                    var index = 0;
                    return BindInitializerItems(initializerList, targetType, ref index, braced: true, lengthFromItems, firstExpression: null);
                }

            default:
                throw new InvalidOperationException($"Unexpected initializer syntax: {syntax.GetType().Name}");
        }
    }

    private BoundExpressionInitializer BindExpressionInitializer(ExpressionInitializerSyntax syntax, BoundExpression expression, QualifiedType targetType)
    {
        if (IsNarrowStringArrayInitializer(targetType, expression))
            return new BoundExpressionInitializer(syntax, targetType, expression);

        expression = ApplyDefaultConversions(expression);

        if (!targetType.IsError && !expression.Type.IsError && !CanConvert(expression.Type, targetType))
        {
            Report(
                $"Cannot initialize object of type '{targetType.ToDisplayString()}' with expression of type '{expression.Type.ToDisplayString()}'.",
                SpanOf(syntax.Expression));
        }
        else
        {
            expression = ConvertImplicitValue(expression, targetType);
        }

        return new BoundExpressionInitializer(syntax, targetType, expression);
    }

    /// <summary>Binds items from the cursor on; without braces of its own an aggregate takes only as many as it has members</summary>
    private BoundInitializerList BindInitializerItems(
        InitializerListSyntax syntax,
        QualifiedType targetType,
        ref int index,
        bool braced,
        bool lengthFromItems,
        BoundExpression? firstExpression)
    {
        var items = ImmutableArray.CreateBuilder<BoundInitializerListItem>();
        var start = index;
        int nextField = 0;
        // The scope is only in reach here, so the element a designator names is resolved now
        long nextElement = targetType.Type is ArrayType ? 0 : -1;

        while (index < syntax.Items.Length)
        {
            var item = syntax.Items[index];
            // The designators of the item that opened an elided aggregate named that aggregate, not a member of it
            var designated = item.Designators.Length != 0 && (braced || index != start);
            if (!braced && (designated || IsInitializerFilled(targetType, nextField, nextElement, items.Count)))
                break;

            if (nextElement >= 0 && designated)
                nextElement = BindArrayDesignatorIndex(item.Designators);

            var elementIndex = nextElement;
            if (nextElement >= 0)
                nextElement++;

            var itemTargetType = designated
                ? GetInitializerItemTargetType(targetType, item, ref nextField)
                : GetPositionalItemTargetType(targetType, ref nextField);
            var designators = designated ? default : ImmutableArray<DesignatorSyntax>.Empty;

            if (item.Initializer is ExpressionInitializerSyntax expressionSyntax)
            {
                var expression = index == start && firstExpression is not null ? firstExpression : BindExpression(expressionSyntax.Expression);
                if (IsElidedAggregate(itemTargetType, expression))
                {
                    var opened = index;
                    var elided = BindInitializerItems(syntax, itemTargetType, ref index, braced: false, lengthFromItems: false, expression);
                    if (index != opened)
                    {
                        if (braced && lengthFromItems)
                        {
                            Report("Brace elision is not supported in an array whose size comes from its initializer.", SpanOf(expressionSyntax.Expression));
                            lengthFromItems = false;
                        }
                        items.Add(new BoundInitializerListItem(item, elided, elementIndex, designators));
                        continue;
                    }
                }

                items.Add(new BoundInitializerListItem(item, BindExpressionInitializer(expressionSyntax, expression, itemTargetType), elementIndex, designators));
            }
            else
            {
                items.Add(new BoundInitializerListItem(item, BindInitializer(item.Initializer, itemTargetType), elementIndex, designators));
            }
            index++;
        }

        return new BoundInitializerList(syntax, targetType, items.ToImmutable());
    }

    private bool IsElidedAggregate(QualifiedType targetType, BoundExpression expression)
    {
        if (expression.Type.IsError)
            return false;

        return targetType.Type switch
        {
            ArrayType => !IsNarrowStringArrayInitializer(targetType, expression),
            TagType tag when tag.Symbol.TagKind is TagKind.Struct or TagKind.Union =>
                expression.Type.Type is not TagType source || !ReferenceEquals(source.Symbol, tag.Symbol),
            _ => false,
        };
    }

    private static bool IsInitializerFilled(QualifiedType targetType, int nextField, long nextElement, int count)
    {
        switch (targetType.Type)
        {
            case ArrayType arrayType:
                return arrayType.Length is long length && nextElement >= length;

            case TagType structTagType when structTagType.Symbol.TagKind == TagKind.Struct:
                var fields = structTagType.Symbol.Fields;
                while (nextField < fields.Length && fields[nextField].IsUnnamedBitField)
                    nextField++;
                return nextField >= fields.Length;

            default:
                return count != 0;
        }
    }

    private QualifiedType GetInitializerItemTargetType(QualifiedType targetType, InitializerListItemSyntax item, ref int nextField)
    {
        if (item.Designators.IsDefaultOrEmpty)
            return GetPositionalItemTargetType(targetType, ref nextField);

        if (targetType.Type is TagType rootTagType &&
            rootTagType.Symbol.TagKind == TagKind.Struct &&
            item.Designators[0] is FieldDesignatorSyntax firstFieldDesignator &&
            rootTagType.Symbol.TryGetField(firstFieldDesignator.NameToken.Text, out var firstField) &&
            firstField is not null)
        {
            nextField = Math.Min(firstField.Ordinal + 1, rootTagType.Symbol.Fields.Length);
        }

        var itemTargetType = targetType;
        foreach (var designator in item.Designators)
        {
            switch (designator)
            {
                case ArrayDesignatorSyntax arrayDesignator:
                    if (itemTargetType.Type is ArrayType designatedArray)
                    {
                        itemTargetType = designatedArray.ElementType;
                    }
                    else
                    {
                        Report(
                            $"Array designator cannot be applied to object of type '{itemTargetType.ToDisplayString()}'.",
                            arrayDesignator.OpenBracketToken.Span);
                        return ErrorType;
                    }
                    break;

                case FieldDesignatorSyntax fieldDesignator:
                    if (itemTargetType.Type is TagType tagType &&
                        tagType.Symbol.TagKind is TagKind.Struct or TagKind.Union &&
                        TryLookupField(tagType.Symbol, fieldDesignator.NameToken.Text, out var field))
                    {
                        itemTargetType = field.Type;
                    }
                    else
                    {
                        Report(
                            $"Field designator '{fieldDesignator.NameToken.Text}' cannot be applied to object of type '{itemTargetType.ToDisplayString()}'.",
                            fieldDesignator.NameToken.Span);
                        return ErrorType;
                    }
                    break;
            }
        }

        return itemTargetType;
    }

    private QualifiedType GetPositionalItemTargetType(QualifiedType targetType, ref int nextField)
    {
        switch (targetType.Type)
        {
            case ArrayType arrayType:
                return arrayType.ElementType;

            case TagType structTagType when structTagType.Symbol.TagKind == TagKind.Struct:
                var fields = structTagType.Symbol.Fields;
                while (nextField < fields.Length && fields[nextField].IsUnnamedBitField)
                    nextField++;
                if (nextField < fields.Length)
                    return fields[nextField++].Type;

                return ErrorType;

            case TagType unionTagType when unionTagType.Symbol.TagKind == TagKind.Union:
                return unionTagType.Symbol.Fields.FirstOrDefault(static field => !field.IsUnnamedBitField)?.Type ?? ErrorType;

            default:
                return targetType;
        }
    }

    /// <summary>Returns the designated element, or -1 when the index is not a constant that folds</summary>
    private long BindArrayDesignatorIndex(ImmutableArray<DesignatorSyntax> designators)
    {
        if (designators[0] is not ArrayDesignatorSyntax arrayDesignator)
            return -1;

        var index = BindExpression(arrayDesignator.Expression);
        if (IntegerConstantEvaluator.TryConvertConstantToLong(index.ConstantValue, out var value))
            return value < 0 ? -1 : value;

        // Binding folds a literal but not arithmetic over one, so the declarator's evaluator finishes the job
        var scope = _semanticModel.GetScope(arrayDesignator.Expression) ?? _compilation.GlobalScope;
        if (DeclarationCollector.TryEvaluateConstantExpression(arrayDesignator.Expression, scope, out value) && value >= 0)
            return value;

        return -1;
    }

    private static bool TryGetBracedNarrowStringInitializer(
        QualifiedType targetType,
        InitializerListSyntax initializerList,
        out ExpressionInitializerSyntax bracedString)
    {
        bracedString = null!;
        if (targetType.Type is not ArrayType targetArray || !IsNarrowCharacterType(targetArray.ElementType))
            return false;
        if (initializerList.Items.Length != 1 || !initializerList.Items[0].Designators.IsDefaultOrEmpty)
            return false;
        if (initializerList.Items[0].Initializer is not ExpressionInitializerSyntax expressionInitializer ||
            expressionInitializer.Expression is not LiteralExpressionSyntax literal ||
            literal.LiteralToken.Kind is not SyntaxKind.StringLiteralToken and not SyntaxKind.Utf8StringLiteralToken)
        {
            return false;
        }

        bracedString = expressionInitializer;
        return true;
    }

    private static bool IsNarrowStringArrayInitializer(QualifiedType targetType, BoundExpression expression)
    {
        if (expression.ConstantValue is not string ||
            targetType.Type is not ArrayType targetArray ||
            expression.Type.Type is not ArrayType sourceArray)
        {
            return false;
        }

        return IsNarrowCharacterType(targetArray.ElementType) && IsNarrowCharacterType(sourceArray.ElementType);
    }

    private static bool IsNarrowCharacterType(QualifiedType type)
        => type.Type is BuiltinType builtin && builtin.BuiltinKind is BuiltinTypeKind.Char or BuiltinTypeKind.SignedChar or BuiltinTypeKind.UnsignedChar;

    private BoundStaticAssertDeclaration BindStaticAssertDeclaration(StaticAssertDeclarationSyntax syntax)
    {
        var condition = ApplyDefaultConversions(BindExpression(syntax.Condition));
        BoundExpression? message = null;
        if (syntax.Message is not null)
            message = ApplyDefaultConversions(BindExpression(syntax.Message));

        if (!IsIntegerType(condition.Type))
        {
            if (!condition.Type.IsError)
                Report("Static assertion expression must have integer type.", SpanOf(syntax.Condition));
        }
        else if (!IntegerConstantEvaluator.TryEvaluate(condition, _compilation.Options.Target, out var value))
        {
            Report("Static assertion expression must be an integer constant expression.", SpanOf(syntax.Condition));
        }
        else if (value == 0)
        {
            var text = syntax.Message is LiteralExpressionSyntax literalExpression && literalExpression.LiteralToken.Value is string literal ? ": " + literal : ".";
            Report("Static assertion failed" + text, syntax.StaticAssertKeyword.Span);
        }

        return new BoundStaticAssertDeclaration(syntax, condition, message);
    }

    // Statements

    private BoundStatement BindStatement(StatementSyntax syntax)
    {
        switch (syntax)
        {
            case CompoundStatementSyntax compound:
                return BindCompoundStatement(compound);

            case IfStatementSyntax ifStatement:
                return BindIfStatement(ifStatement);

            case SwitchStatementSyntax switchStatement:
                return BindSwitchStatement(switchStatement);

            case WhileStatementSyntax whileStatement:
                return BindWhileStatement(whileStatement);

            case DoStatementSyntax doStatement:
                return BindDoStatement(doStatement);

            case ForStatementSyntax forStatement:
                return BindForStatement(forStatement);

            case BreakStatementSyntax breakStatement:
                return BindBreakStatement(breakStatement);

            case ContinueStatementSyntax continueStatement:
                return BindContinueStatement(continueStatement);

            case GotoStatementSyntax gotoStatement:
                return BindGotoStatement(gotoStatement);

            case IndirectGotoStatementSyntax indirectGoto:
                return BindIndirectGotoStatement(indirectGoto);

            case LabelStatementSyntax labelStatement:
                return BindLabelStatement(labelStatement);

            case CaseStatementSyntax caseStatement:
                return BindCaseStatement(caseStatement);

            case DefaultStatementSyntax defaultStatement:
                return BindDefaultStatement(defaultStatement);

            case ReturnStatementSyntax returnStatement:
                return BindReturnStatement(returnStatement);

            case ExpressionStatementSyntax expressionStatement:
                return BindExpressionStatement(expressionStatement);

            case AsmStatementSyntax asmStatement:
                return BindAsmStatement(asmStatement);

            default:
                Report($"Unsupported statement syntax '{syntax.Kind}'.", SpanOf(syntax));
                return new BoundErrorStatement(syntax);
        }
    }

    private BoundCompoundStatement BindCompoundStatement(CompoundStatementSyntax syntax)
    {
        var scope = _semanticModel.GetScope(syntax);
        var members = ImmutableArray.CreateBuilder<BoundNode>();

        foreach (var member in syntax.Members)
        {
            switch (member)
            {
                case DeclarationSyntax declaration:
                    members.Add(BindDeclaration(declaration));
                    break;

                case StaticAssertDeclarationSyntax staticAssert:
                    members.Add(BindStaticAssertDeclaration(staticAssert));
                    break;

                case StatementSyntax statement:
                    members.Add(BindStatement(statement));
                    break;

                default:
                    members.Add(new BoundSkippedDeclaration(member));
                    break;
            }
        }

        return new BoundCompoundStatement(syntax, scope, members.ToImmutable());
    }

    private BoundIfStatement BindIfStatement(IfStatementSyntax syntax)
    {
        var condition = BindScalarCondition(syntax.Condition, "if");
        var thenStatement = BindStatement(syntax.ThenStatement);
        var elseStatement = syntax.ElseStatement is null
            ? null
            : BindStatement(syntax.ElseStatement);

        return new BoundIfStatement(syntax, condition, thenStatement, elseStatement);
    }

    private BoundSwitchStatement BindSwitchStatement(SwitchStatementSyntax syntax)
    {
        var expression = ApplyDefaultConversions(BindExpression(syntax.Expression));
        if (!IsIntegerType(expression.Type) && !expression.Type.IsError)
            Report("Switch expression must have integer type.", SpanOf(syntax.Expression));
        else
            expression = ConvertImplicitValue(expression, IntegerPromote(expression.Type));

        BoundStatement statement;
        _switchDepth++;
        _switchContexts.Push(new SwitchContext(expression.Type));
        try
        {
            statement = BindStatement(syntax.Statement);
        }
        finally
        {
            _switchContexts.Pop();
            _switchDepth--;
        }

        return new BoundSwitchStatement(syntax, expression, statement);
    }

    private BoundWhileStatement BindWhileStatement(WhileStatementSyntax syntax)
    {
        var condition = BindScalarCondition(syntax.Condition, "while");

        _loopDepth++;
        var statement = BindStatement(syntax.Statement);
        _loopDepth--;

        return new BoundWhileStatement(syntax, condition, statement);
    }

    private BoundDoStatement BindDoStatement(DoStatementSyntax syntax)
    {
        _loopDepth++;
        var statement = BindStatement(syntax.Statement);
        _loopDepth--;

        var condition = BindScalarCondition(syntax.Condition, "do");

        return new BoundDoStatement(syntax, statement, condition);
    }

    private BoundForStatement BindForStatement(ForStatementSyntax syntax)
    {
        BoundNode? initializer = null;
        if (syntax.Initializer is DeclarationSyntax declaration)
            initializer = BindDeclaration(declaration);
        else if (syntax.Initializer is ExpressionSyntax initializerExpression)
            initializer = ApplyDefaultConversions(BindExpression(initializerExpression));

        var condition = syntax.Condition is null
            ? null
            : BindScalarCondition(syntax.Condition, "for");

        var increment = syntax.Increment is null
            ? null
            : ApplyDefaultConversions(BindExpression(syntax.Increment));

        _loopDepth++;
        var statement = BindStatement(syntax.Statement);
        _loopDepth--;

        return new BoundForStatement(
            syntax,
            _semanticModel.GetScope(syntax),
            initializer,
            condition,
            increment,
            statement);
    }

    private BoundBreakStatement BindBreakStatement(BreakStatementSyntax syntax)
    {
        if (_loopDepth == 0 && _switchDepth == 0)
            Report("A break statement may only appear inside a loop or switch statement.", syntax.BreakKeyword.Span);

        return new BoundBreakStatement(syntax);
    }

    private BoundContinueStatement BindContinueStatement(ContinueStatementSyntax syntax)
    {
        if (_loopDepth == 0)
            Report("A continue statement may only appear inside a loop statement.", syntax.ContinueKeyword.Span);

        return new BoundContinueStatement(syntax);
    }

    private BoundGotoStatement BindGotoStatement(GotoStatementSyntax syntax)
    {
        LabelSymbol? label = null;

        if (_currentLabels is not null)
            _currentLabels.TryGetValue(syntax.IdentifierToken.Text, out label);

        if (label is null)
            Report($"Unknown label '{syntax.IdentifierToken.Text}'.", syntax.IdentifierToken.Span);

        return new BoundGotoStatement(syntax, label);
    }

    private BoundIndirectGotoStatement BindIndirectGotoStatement(IndirectGotoStatementSyntax syntax)
    {
        BoundExpression target = ApplyDefaultConversions(BindExpression(syntax.Expression));
        if (!target.Type.IsError && !TryGetPointeeType(target.Type, out _))
            Report("The operand of 'goto *' must be a pointer.", SpanOf(syntax.Expression));

        return new BoundIndirectGotoStatement(syntax, target);
    }

    private BoundExpression BindLabelAddress(ExpressionSyntax syntax, SyntaxToken identifier)
    {
        var type = new QualifiedType(_types.PointerTo(_types.Builtin(BuiltinTypeKind.Void)));
        if (_currentLabels is null || _addressTakenLabels is null)
        {
            Report("A label address can only be taken inside a function.", identifier.Span);
            return new BoundErrorExpression(syntax);
        }

        if (!_currentLabels.TryGetValue(identifier.Text, out LabelSymbol? label))
        {
            Report($"Unknown label '{identifier.Text}'.", identifier.Span);
            return new BoundErrorExpression(syntax);
        }

        _addressTakenLabels.Add(label);
        return new BoundLabelAddressExpression(syntax, label, type);
    }

    private BoundLabelStatement BindLabelStatement(LabelStatementSyntax syntax)
    {
        LabelSymbol? label = null;

        if (_currentLabels is not null)
            _currentLabels.TryGetValue(syntax.IdentifierToken.Text, out label);

        label ??= _semanticModel.GetDeclaredSymbol(syntax) as LabelSymbol;

        return new BoundLabelStatement(
            syntax,
            label,
            BindStatement(syntax.Statement));
    }

    private BoundCaseStatement BindCaseStatement(CaseStatementSyntax syntax)
    {
        var switchContext = _switchContexts.Count == 0 ? null : _switchContexts.Peek();

        if (_switchDepth == 0)
            Report("A case label may only appear inside a switch statement.", syntax.CaseKeyword.Span);

        var expression = ApplyDefaultConversions(BindExpression(syntax.Expression));
        if (!IsIntegerType(expression.Type) && !expression.Type.IsError)
        {
            Report("Case label expression must have integer type.", SpanOf(syntax.Expression));
        }
        else if (!expression.Type.IsError)
        {
            if (switchContext is not null)
                expression = ConvertImplicitValue(expression, switchContext.Type);
            if (!IntegerConstantEvaluator.TryEvaluateConstant(expression, _compilation.Options.Target, out object? value))
            {
                Report("Case label expression must be an integer constant expression.", SpanOf(syntax.Expression));
            }
            else if (switchContext is not null &&
                     !switchContext.TryDeclareCase(IntegerConstantEvaluator.Bits128(value), syntax, out CaseStatementSyntax? existingCase))
            {
                Report(
                    $"Duplicate case label value '{Convert.ToString(value, CultureInfo.InvariantCulture)}'.",
                    SpanOf(syntax.Expression));
            }
        }

        return new BoundCaseStatement(
            syntax,
            expression,
            BindStatement(syntax.Statement));
    }

    private BoundDefaultStatement BindDefaultStatement(DefaultStatementSyntax syntax)
    {
        var switchContext = _switchContexts.Count == 0 ? null : _switchContexts.Peek();

        if (_switchDepth == 0)
        {
            Report("A default label may only appear inside a switch statement.", syntax.DefaultKeyword.Span);
        }
        else if (switchContext is not null &&
                 !switchContext.TryDeclareDefault(syntax, out var existingDefault))
        {
            Report("Duplicate default label in switch statement.", syntax.DefaultKeyword.Span);
        }

        return new BoundDefaultStatement(
            syntax,
            BindStatement(syntax.Statement));
    }

    private BoundReturnStatement BindReturnStatement(ReturnStatementSyntax syntax)
    {
        var function = _currentFunction;
        var returnType = function?.FunctionType?.ReturnType;

        BoundExpression? expression = null;
        if (syntax.Expression is not null)
            expression = ApplyDefaultConversions(BindExpression(syntax.Expression));

        if (function is null)
        {
            Report("A return statement may only appear inside a function definition.", syntax.ReturnKeyword.Span);
        }
        else if (returnType.HasValue)
        {
            var returnsVoid = returnType.Value.Type is BuiltinType builtin &&
                              builtin.BuiltinKind == BuiltinTypeKind.Void;

            if (returnsVoid && expression is not null)
            {
                Report("A void function should not return a value.", SpanOf(syntax.Expression!));
            }
            else if (!returnsVoid && expression is null)
            {
                Report("A non-void function should return a value.", syntax.ReturnKeyword.Span);
            }
            else if (!returnsVoid && expression is not null &&
                     !CanConvert(expression.Type, returnType.Value))
            {
                Report(
                    $"Cannot convert return expression of type '{expression.Type.ToDisplayString()}' to '{returnType.Value.ToDisplayString()}'.",
                    SpanOf(syntax.Expression!));
            }
            else if (!returnsVoid && expression is not null)
            {
                expression = ConvertImplicitValue(expression, returnType.Value);
            }
        }

        return new BoundReturnStatement(syntax, function, expression);
    }

    private BoundStatement BindExpressionStatement(ExpressionStatementSyntax syntax)
    {
        if (syntax.Expression is null)
            return new BoundEmptyStatement(syntax);

        return new BoundExpressionStatement(
            syntax,
            ApplyDefaultConversions(BindExpression(syntax.Expression)));
    }

    private BoundAsmStatement BindAsmStatement(AsmStatementSyntax syntax)
    {
        if (syntax.StringLiteralTokens.Length == 0)
            Report("Inline assembly requires a string literal.", syntax.AsmKeyword.Span);

        foreach (var token in syntax.StringLiteralTokens)
        {
            if (token.Kind != SyntaxKind.StringLiteralToken)
                Report("Inline assembly requires ordinary string literals.", token.Span);
        }

        var outputs = ImmutableArray.CreateBuilder<BoundAsmOperand>();
        foreach (var operand in syntax.OutputOperands)
        {
            var constraint = operand.Constraint;
            if (!IsOutputConstraint(constraint))
                Report("Inline assembly output constraints must start with '=' or '+'.", AsmOperandConstraintSpan(operand));

            var expression = BindExpression(operand.Expression);
            if (!IsModifiableLValue(expression))
                Report("Inline assembly output operand must be a modifiable lvalue.", SpanOf(operand.Expression));
            ValidateInlineAsmExplicitRegisterConstraint(constraint, expression.Type, AsmOperandConstraintSpan(operand));

            outputs.Add(new BoundAsmOperand(operand, operand.Name, constraint, expression, IsReadWriteAsmConstraint(constraint)));
        }

        var inputs = ImmutableArray.CreateBuilder<BoundAsmOperand>();
        foreach (var operand in syntax.InputOperands)
        {
            var constraint = operand.Constraint;
            if (IsOutputConstraint(constraint))
                Report("Inline assembly input constraints cannot start with '=' or '+'.", AsmOperandConstraintSpan(operand));

            var expression = ApplyDefaultConversions(BindExpression(operand.Expression));
            ValidateInlineAsmExplicitRegisterConstraint(constraint, expression.Type, AsmOperandConstraintSpan(operand));

            inputs.Add(new BoundAsmOperand(
                operand,
                operand.Name,
                constraint,
                expression,
                isReadWrite: false));
        }

        var clobbers = ImmutableArray.CreateBuilder<string>();
        foreach (var clobber in syntax.Clobbers)
        {
            if (clobber.StringLiteralTokens.Length == 0)
                Report("Inline assembly clobber requires a string literal.", syntax.AsmKeyword.Span);

            foreach (var token in clobber.StringLiteralTokens)
            {
                if (token.Kind != SyntaxKind.StringLiteralToken)
                    Report("Inline assembly clobbers require ordinary string literals.", token.Span);
            }

            clobbers.Add(clobber.Text);
        }

        var labels = ImmutableArray.CreateBuilder<LabelSymbol>();
        foreach (var labelToken in syntax.GotoLabelTokens)
        {
            LabelSymbol? label = null;
            if (_currentLabels is not null)
                _currentLabels.TryGetValue(labelToken.Text, out label);

            if (label is null)
            {
                Report($"Unknown label '{labelToken.Text}'.", labelToken.Span);
                continue;
            }

            labels.Add(label);
        }

        if (syntax.IsGoto && labels.Count == 0)
            Report("Inline assembly 'goto' requires a label list.", syntax.AsmKeyword.Span);

        if (!syntax.IsGoto && labels.Count != 0)
            Report("Inline assembly label lists require the 'goto' qualifier.", syntax.AsmKeyword.Span);

        // Assembly without outputs is implicitly volatile
        return new BoundAsmStatement(
            syntax,
            syntax.Text,
            syntax.IsVolatile || outputs.Count == 0,
            syntax.IsInline,
            syntax.IsGoto,
            outputs.ToImmutable(),
            inputs.ToImmutable(),
            clobbers.ToImmutable(),
            labels.ToImmutable());
    }

    private void ValidateInlineAsmExplicitRegisterConstraint(string constraint, QualifiedType type, TextSpan span)
    {
        var registerName = InlineAsmConstraints.ExplicitRegisterName(constraint);
        if (registerName is null)
            return;

        var registerClass = CAbi.PreferredLirRegisterClass(_compilation.Options.Target, type);
        if (!TargetRegisterInfo.TryParseExplicitRegister(_compilation.Options.Target, registerName, registerClass, out _))
            Report("Invalid or unsupported inline assembly explicit register constraint '" + constraint + "'.", span);
    }

    private static bool IsOutputConstraint(string constraint)
    {
        constraint = StripAsmConstraintPrefixes(constraint);
        return constraint.Length != 0 && (constraint[0] == '=' || constraint[0] == '+');
    }

    private static bool IsReadWriteAsmConstraint(string constraint)
    {
        constraint = StripAsmConstraintPrefixes(constraint);
        return constraint.Length != 0 && constraint[0] == '+';
    }

    private static string StripAsmConstraintPrefixes(string constraint)
    {
        if (string.IsNullOrEmpty(constraint))
            return string.Empty;

        var index = 0;
        while (index < constraint.Length && (constraint[index] == '&' || constraint[index] == '%' || constraint[index] == '!'))
            index++;
        return constraint.Substring(index);
    }

    private static TextSpan AsmOperandConstraintSpan(AsmOperandSyntax operand)
    {
        if (operand.ConstraintLiteralTokens.Length != 0)
            return operand.ConstraintLiteralTokens[0].Span;
        return operand.OpenParenToken.Span;
    }

    private BoundExpression BindScalarCondition(ExpressionSyntax syntax, string constructName)
    {
        var condition = ApplyDefaultConversions(BindExpression(syntax));
        if (!IsScalarType(condition.Type) && !condition.Type.IsError)
        {
            Report(
                $"The controlling expression of '{constructName}' must have scalar type.",
                SpanOf(syntax));
        }

        return condition;
    }

    // Expressions

    private BoundExpression BindExpression(ExpressionSyntax syntax)
    {
        switch (syntax)
        {
            case LiteralExpressionSyntax literal:
                return BindLiteralExpression(literal);

            case NameExpressionSyntax name:
                return BindNameExpression(name);

            case UnaryExpressionSyntax unary:
                return BindUnaryExpression(unary);

            case LabelAddressExpressionSyntax labelAddress:
                return BindLabelAddress(labelAddress, labelAddress.IdentifierToken);

            case BinaryExpressionSyntax binary:
                return BindBinaryExpression(binary);

            case AssignmentExpressionSyntax assignment:
                return BindAssignmentExpression(assignment);

            case ConditionalExpressionSyntax conditional:
                return BindConditionalExpression(conditional);

            case CastExpressionSyntax cast:
                return BindCastExpression(cast);

            case SizeofExpressionSyntax sizeofExpression:
                return BindSizeofExpression(sizeofExpression);

            case OffsetofExpressionSyntax offsetof:
                return BindOffsetofExpression(offsetof);

            case ParenthesizedExpressionSyntax parenthesized:
                return new BoundParenthesizedExpression(
                    parenthesized,
                    BindExpression(parenthesized.Expression));

            case CompoundLiteralExpressionSyntax compoundLiteral:
                return BindCompoundLiteralExpression(compoundLiteral);

            case GenericSelectionExpressionSyntax generic:
                return BindGenericSelectionExpression(generic);

            case StatementExpressionSyntax statementExpression:
                return BindStatementExpression(statementExpression);

            case CallExpressionSyntax call:
                return BindCallExpression(call);

            case ElementAccessExpressionSyntax elementAccess:
                return BindElementAccessExpression(elementAccess);

            case MemberAccessExpressionSyntax memberAccess:
                return BindMemberAccessExpression(memberAccess);

            case PostfixUnaryExpressionSyntax postfix:
                return BindPostfixUnaryExpression(postfix);

            case InvalidExpressionSyntax invalid:
                return new BoundErrorExpression(invalid);

            default:
                Report($"Unsupported expression syntax '{syntax.Kind}'.", SpanOf(syntax));
                return new BoundErrorExpression(syntax);
        }
    }

    private BoundExpression BindLiteralExpression(LiteralExpressionSyntax syntax)
    {
        var token = syntax.LiteralToken;
        QualifiedType type;
        object? constantValue = token.Value;

        switch (token.Kind)
        {
            case SyntaxKind.IntegerLiteralToken:
                type = InferIntegerLiteralType(token.Text, out constantValue);
                break;

            case SyntaxKind.FloatingLiteralToken:
                type = InferFloatingLiteralType(token.Text);
                constantValue = SyntaxFacts.TryParseFloatingLiteral(token.Text, isFloat: token.Text.EndsWith("F", StringComparison.OrdinalIgnoreCase));
                break;

            case SyntaxKind.CharacterLiteralToken:
            case SyntaxKind.WideCharacterLiteralToken:
            case SyntaxKind.Utf8CharacterLiteralToken:
            case SyntaxKind.Utf16CharacterLiteralToken:
            case SyntaxKind.Utf32CharacterLiteralToken:
                type = _types.Builtin(BuiltinTypeKind.Int);
                constantValue = token.Value;
                break;

            case SyntaxKind.StringLiteralToken:
            case SyntaxKind.Utf8StringLiteralToken:
                type = new QualifiedType(_types.ArrayOf(
                    _types.Builtin(BuiltinTypeKind.Char),
                    token.Value is string text ? NarrowStringEncoding.GetByteCount(text) + 1L : null));
                constantValue = token.Value;
                break;

            case SyntaxKind.WideStringLiteralToken:
            case SyntaxKind.Utf16StringLiteralToken:
            case SyntaxKind.Utf32StringLiteralToken:
                type = new QualifiedType(_types.ArrayOf(_types.Builtin(BuiltinTypeKind.Int), null));
                break;

            case SyntaxKind.TrueKeyword:
            case SyntaxKind.FalseKeyword:
                type = _types.Builtin(BuiltinTypeKind.Bool);
                constantValue = token.Kind == SyntaxKind.TrueKeyword;
                break;

            case SyntaxKind.NullptrKeyword:
                type = new QualifiedType(_types.PointerTo(_types.Builtin(BuiltinTypeKind.Void)));
                constantValue = null;
                break;

            default:
                type = ErrorType;
                break;
        }

        return new BoundLiteralExpression(syntax, token, type, constantValue);
    }

    private BoundExpression BindNameExpression(NameExpressionSyntax syntax)
    {
        var symbol = _semanticModel.GetSymbolInfo(syntax);
        symbol ??= ScopeOf(syntax)?.LookupOrdinary(syntax.IdentifierToken.Text);

        if (symbol is null)
        {
            Report($"Undefined identifier '{syntax.IdentifierToken.Text}'.", syntax.IdentifierToken.Span);
            return new BoundNameExpression(syntax, ErrorSymbol.Instance, ErrorType, BoundValueKind.Error);
        }
        if (symbol is EnumConstantSymbol enumConstant)
        {
            return new BoundNameExpression(
                syntax,
                enumConstant,
                enumConstant.Type,
                BoundValueKind.RValue,
                enumConstant.Value);
        }

        if (symbol is TypeAliasSymbol)
        {
            Report($"'{symbol.Name}' names a type, not an expression.", syntax.IdentifierToken.Span);
            return new BoundNameExpression(syntax, symbol, ErrorType, BoundValueKind.Error);
        }

        if (symbol is FunctionSymbol function)
        {
            return new BoundNameExpression(
                syntax,
                function,
                function.Type,
                BoundValueKind.Function);
        }

        if (symbol is TypedSymbol typed)
        {
            return new BoundNameExpression(
                syntax,
                symbol,
                typed.Type,
                BoundValueKind.LValue);
        }

        Report($"'{symbol.Name}' is not an expression symbol.", syntax.IdentifierToken.Span);
        return new BoundNameExpression(syntax, symbol, ErrorType, BoundValueKind.Error);
    }

    private BoundExpression BindUnaryExpression(UnaryExpressionSyntax syntax)
    {
        // '&label' names a label only where no ordinary identifier has that name
        if (syntax.OperatorToken.Kind == SyntaxKind.AmpersandToken && syntax.Operand is NameExpressionSyntax labelName &&
            _currentLabels?.ContainsKey(labelName.IdentifierToken.Text) == true &&
            (_semanticModel.GetSymbolInfo(labelName) ?? ScopeOf(labelName)?.LookupOrdinary(labelName.IdentifierToken.Text)) is null)
            return BindLabelAddress(syntax, labelName.IdentifierToken);

        var operand = BindExpression(syntax.Operand);

        switch (syntax.OperatorToken.Kind)
        {
            case SyntaxKind.AmpersandToken:
                if (operand.Type.IsError)
                    return new BoundUnaryExpression(syntax, syntax.OperatorToken, operand, ErrorType, BoundValueKind.Error);

                // C11 6.5.3.2: a bit-field has no address of its own, it shares one with its neighbours
                if (operand is BoundMemberAccessExpression memberAccess && memberAccess.Field?.IsBitField == true)
                    Report("Cannot take the address of a bit-field.", SpanOf(syntax.Operand));
                else if (!IsAddressable(operand))
                    Report("The operand of unary '&' must be an lvalue or a function designator.", SpanOf(syntax.Operand));
                else if (StripLValueTransparency(operand) is BoundNameExpression name && name.Symbol is VariableSymbol variable &&
                         variable.StorageClass == StorageClass.Register)
                    Report($"Cannot take the address of register variable '{variable.Name}'.", SpanOf(syntax.Operand));
                else if (StripLValueTransparency(operand) is BoundNameExpression named && named.Symbol is TypedSymbol typed)
                    typed.MarkAddressTaken();

                return new BoundUnaryExpression(
                    syntax,
                    syntax.OperatorToken,
                    operand,
                    new QualifiedType(_types.PointerTo(operand.Type)),
                    BoundValueKind.RValue);

            case SyntaxKind.StarToken:
                {
                    var converted = ApplyDefaultConversions(operand);
                    if (TryGetPointeeType(converted.Type, out var pointee))
                    {
                        return new BoundUnaryExpression(
                            syntax,
                            syntax.OperatorToken,
                            converted,
                            pointee,
                            BoundValueKind.LValue);
                    }

                    Report($"Cannot dereference expression of type '{converted.Type.ToDisplayString()}'.", SpanOf(syntax.Operand));
                    return new BoundUnaryExpression(syntax, syntax.OperatorToken, converted, ErrorType, BoundValueKind.Error);
                }

            case SyntaxKind.PlusToken:
            case SyntaxKind.MinusToken:
                {
                    var converted = ApplyDefaultConversions(operand);
                    if (!IsArithmeticType(converted.Type) && !converted.Type.IsError)
                        Report($"Unary operator '{syntax.OperatorToken.Text}' requires an arithmetic operand.", syntax.OperatorToken.Span);

                    return new BoundUnaryExpression(
                        syntax,
                        syntax.OperatorToken,
                        converted,
                        IntegerPromote(converted.Type),
                        BoundValueKind.RValue);
                }

            case SyntaxKind.TildeToken:
                {
                    var converted = ApplyDefaultConversions(operand);
                    if (!IsIntegerType(converted.Type) && !converted.Type.IsError)
                        Report("Unary operator '~' requires an integer operand.", syntax.OperatorToken.Span);

                    return new BoundUnaryExpression(
                        syntax,
                        syntax.OperatorToken,
                        converted,
                        IntegerPromote(converted.Type),
                        BoundValueKind.RValue);
                }

            case SyntaxKind.BangToken:
                {
                    var converted = ApplyDefaultConversions(operand);
                    if (!IsScalarType(converted.Type) && !converted.Type.IsError)
                        Report("Unary operator '!' requires a scalar operand.", syntax.OperatorToken.Span);

                    return new BoundUnaryExpression(
                        syntax,
                        syntax.OperatorToken,
                        converted,
                        _types.Builtin(BuiltinTypeKind.Int),
                        BoundValueKind.RValue);
                }

            case SyntaxKind.PlusPlusToken:
            case SyntaxKind.MinusMinusToken:
                if (!IsModifiableLValue(operand))
                    Report("Increment and decrement require a modifiable lvalue.", syntax.OperatorToken.Span);

                return new BoundUnaryExpression(
                    syntax,
                    syntax.OperatorToken,
                    operand,
                    Unqualified(operand.Type),
                    BoundValueKind.RValue);

            default:
                Report($"Unsupported unary operator '{syntax.OperatorToken.Text}'.", syntax.OperatorToken.Span);
                return new BoundUnaryExpression(syntax, syntax.OperatorToken, operand, ErrorType, BoundValueKind.Error);
        }
    }

    private BoundExpression BindPostfixUnaryExpression(PostfixUnaryExpressionSyntax syntax)
    {
        var operand = BindExpression(syntax.Expression);

        if (!IsModifiableLValue(operand))
            Report("Increment and decrement require a modifiable lvalue.", syntax.OperatorToken.Span);

        return new BoundPostfixUnaryExpression(
            syntax,
            operand,
            syntax.OperatorToken,
            Unqualified(operand.Type));
    }

    private BoundExpression BindBinaryExpression(BinaryExpressionSyntax syntax)
    {
        var left = ApplyDefaultConversions(BindExpression(syntax.Left));
        var right = ApplyDefaultConversions(BindExpression(syntax.Right));

        var resultType = BindBinaryResultType(syntax.OperatorToken, left, right);
        // Operand conversions depend on the resolved result type
        ApplyBinaryOperandConversions(syntax.OperatorToken, ref left, ref right, resultType);
        return new BoundBinaryExpression(
            syntax,
            left,
            syntax.OperatorToken,
            right,
            resultType);
    }

    private void ApplyBinaryOperandConversions(SyntaxToken operatorToken, ref BoundExpression left, ref BoundExpression right, QualifiedType resultType)
    {
        if (resultType.IsError || left.Type.IsError || right.Type.IsError)
            return;

        switch (operatorToken.Kind)
        {
            case SyntaxKind.StarToken:
            case SyntaxKind.SlashToken:
            case SyntaxKind.PercentToken:
            case SyntaxKind.AmpersandToken:
            case SyntaxKind.PipeToken:
            case SyntaxKind.HatToken:
                if (IsArithmeticType(left.Type) && IsArithmeticType(right.Type))
                {
                    var commonType = UsualArithmeticConversion(left.Type, right.Type);
                    left = ConvertImplicitValue(left, commonType);
                    right = ConvertImplicitValue(right, commonType);
                }
                return;

            case SyntaxKind.PlusToken:
            case SyntaxKind.MinusToken:
                if (IsArithmeticType(left.Type) && IsArithmeticType(right.Type))
                {
                    var commonType = UsualArithmeticConversion(left.Type, right.Type);
                    left = ConvertImplicitValue(left, commonType);
                    right = ConvertImplicitValue(right, commonType);
                }
                return;

            case SyntaxKind.EqualsEqualsToken:
            case SyntaxKind.BangEqualsToken:
            case SyntaxKind.LessThanToken:
            case SyntaxKind.LessThanEqualsToken:
            case SyntaxKind.GreaterThanToken:
            case SyntaxKind.GreaterThanEqualsToken:
                if (IsArithmeticType(left.Type) && IsArithmeticType(right.Type))
                {
                    var commonType = UsualArithmeticConversion(left.Type, right.Type);
                    left = ConvertImplicitValue(left, commonType);
                    right = ConvertImplicitValue(right, commonType);
                }
                return;

            case SyntaxKind.LessThanLessThanToken:
            case SyntaxKind.GreaterThanGreaterThanToken:
                if (IsIntegerType(left.Type))
                    left = ConvertImplicitValue(left, IntegerPromote(left.Type));
                if (IsIntegerType(right.Type))
                    right = ConvertImplicitValue(right, IntegerPromote(right.Type));
                return;
        }
    }

    private QualifiedType BindBinaryResultType(
        SyntaxToken operatorToken,
        BoundExpression left,
        BoundExpression right)
    {
        if (left.Type.IsError || right.Type.IsError)
            return ErrorType;

        switch (operatorToken.Kind)
        {
            case SyntaxKind.StarToken:
            case SyntaxKind.SlashToken:
                if (!IsArithmeticType(left.Type) || !IsArithmeticType(right.Type))
                    Report($"Binary operator '{operatorToken.Text}' requires arithmetic operands.", operatorToken.Span);
                return UsualArithmeticConversion(left.Type, right.Type);

            case SyntaxKind.PercentToken:
                if (!IsIntegerType(left.Type) || !IsIntegerType(right.Type))
                    Report("Binary operator '%' requires integer operands.", operatorToken.Span);
                return UsualArithmeticConversion(left.Type, right.Type);

            case SyntaxKind.PlusToken:
                if (IsPointerType(left.Type) && IsIntegerType(right.Type))
                    return left.Type;
                if (IsIntegerType(left.Type) && IsPointerType(right.Type))
                    return right.Type;
                if (!IsArithmeticType(left.Type) || !IsArithmeticType(right.Type))
                    Report("Binary operator '+' requires arithmetic operands or pointer/integer operands.", operatorToken.Span);
                return UsualArithmeticConversion(left.Type, right.Type);

            case SyntaxKind.MinusToken:
                if (IsPointerType(left.Type) && IsIntegerType(right.Type))
                    return left.Type;
                if (IsPointerType(left.Type) && IsPointerType(right.Type))
                    return PointerDifferenceType();
                if (!IsArithmeticType(left.Type) || !IsArithmeticType(right.Type))
                    Report("Binary operator '-' requires arithmetic operands or pointer operands.", operatorToken.Span);
                return UsualArithmeticConversion(left.Type, right.Type);

            case SyntaxKind.LessThanToken:
            case SyntaxKind.LessThanEqualsToken:
            case SyntaxKind.GreaterThanToken:
            case SyntaxKind.GreaterThanEqualsToken:
                if (!CanCompare(left.Type, right.Type))
                    Report($"Relational operator '{operatorToken.Text}' cannot compare '{left.Type}' and '{right.Type}'.", operatorToken.Span);
                return _types.Builtin(BuiltinTypeKind.Int);

            case SyntaxKind.EqualsEqualsToken:
            case SyntaxKind.BangEqualsToken:
                if (!CanCompare(left.Type, right.Type))
                    Report($"Equality operator '{operatorToken.Text}' cannot compare '{left.Type}' and '{right.Type}'.", operatorToken.Span);
                return _types.Builtin(BuiltinTypeKind.Int);

            case SyntaxKind.AmpersandAmpersandToken:
            case SyntaxKind.PipePipeToken:
                if (!IsScalarType(left.Type) || !IsScalarType(right.Type))
                    Report($"Logical operator '{operatorToken.Text}' requires scalar operands.", operatorToken.Span);
                return _types.Builtin(BuiltinTypeKind.Int);

            case SyntaxKind.AmpersandToken:
            case SyntaxKind.PipeToken:
            case SyntaxKind.HatToken:
                if (!IsIntegerType(left.Type) || !IsIntegerType(right.Type))
                    Report($"Bitwise operator '{operatorToken.Text}' requires integer operands.", operatorToken.Span);
                return UsualArithmeticConversion(left.Type, right.Type);

            // A shift has the promoted type of its left operand alone (C11 6.5.7p3)
            case SyntaxKind.LessThanLessThanToken:
            case SyntaxKind.GreaterThanGreaterThanToken:
                if (!IsIntegerType(left.Type) || !IsIntegerType(right.Type))
                    Report($"Bitwise operator '{operatorToken.Text}' requires integer operands.", operatorToken.Span);
                return IsIntegerType(left.Type) ? IntegerPromote(left.Type) : UsualArithmeticConversion(left.Type, right.Type);

            case SyntaxKind.CommaToken:
                return right.Type;

            default:
                Report($"Unsupported binary operator '{operatorToken.Text}'.", operatorToken.Span);
                return ErrorType;
        }
    }

    private BoundExpression BindAssignmentExpression(AssignmentExpressionSyntax syntax)
    {
        var left = BindExpression(syntax.Left);
        var right = ApplyDefaultConversions(BindExpression(syntax.Right));
        QualifiedType? computation = null;

        if (!IsModifiableLValue(left))
        {
            Report("Left side of assignment must be a modifiable lvalue.", SpanOf(syntax.Left));
        }

        if (!left.Type.IsError && !right.Type.IsError && !CanConvert(right.Type, left.Type))
        {
            Report(
                $"Cannot assign expression of type '{right.Type.ToDisplayString()}' to object of type '{left.Type.ToDisplayString()}'.",
                SpanOf(syntax.Right));
        }
        else if (syntax.OperatorToken.Kind == SyntaxKind.EqualsToken)
        {
            right = ConvertImplicitValue(right, left.Type);
        }
        else if (IsArithmeticType(left.Type) && IsArithmeticType(right.Type))
        {
            var shift = syntax.OperatorToken.Kind is SyntaxKind.LessThanLessThanEqualsToken or SyntaxKind.GreaterThanGreaterThanEqualsToken;
            computation = shift ? IntegerPromote(left.Type) : UsualArithmeticConversion(left.Type, right.Type);
            right = ConvertImplicitValue(right, shift ? IntegerPromote(right.Type) : computation.Value);
        }

        return new BoundAssignmentExpression(
            syntax,
            left,
            syntax.OperatorToken,
            right,
            left.Type.IsError ? ErrorType : Unqualified(left.Type),
            computation);
    }

    private BoundExpression BindConditionalExpression(ConditionalExpressionSyntax syntax)
    {
        var condition = ApplyDefaultConversions(BindExpression(syntax.Condition));
        if (!IsScalarType(condition.Type) && !condition.Type.IsError)
            Report("Conditional expression condition must have scalar type.", SpanOf(syntax.Condition));

        var whenTrue = ApplyDefaultConversions(BindExpression(syntax.WhenTrue));
        var whenFalse = ApplyDefaultConversions(BindExpression(syntax.WhenFalse));

        var resultType = CommonConditionalType(whenTrue, whenFalse);
        if (!resultType.IsError)
        {
            whenTrue = ConvertImplicitValue(whenTrue, resultType);
            whenFalse = ConvertImplicitValue(whenFalse, resultType);
        }
        else if (!whenTrue.Type.IsError && !whenFalse.Type.IsError)
        {
            Report($"Conditional expression operands of types '{whenTrue.Type.ToDisplayString()}' and '{whenFalse.Type.ToDisplayString()}' are incompatible.", SpanOf(syntax));
        }

        return new BoundConditionalExpression(
            syntax,
            condition,
            whenTrue,
            whenFalse,
            resultType);
    }

    private BoundExpression BindCastExpression(CastExpressionSyntax syntax)
    {
        var scope = ScopeOf(syntax) ?? _compilation.GlobalScope;
        var targetType = BindTypeName(syntax.TypeNameTokens, scope);
        var expression = ApplyDefaultConversions(BindExpression(syntax.Expression));

        return new BoundCastExpression(syntax, expression, Unqualified(targetType));
    }

    private BoundExpression BindSizeofExpression(SizeofExpressionSyntax syntax)
    {
        QualifiedType operandType;
        BoundExpression? expression = null;
        var scope = ScopeOf(syntax) ?? _compilation.GlobalScope;

        if (syntax.Expression is not null)
        {
            expression = BindExpression(syntax.Expression);
            operandType = expression.Type;
        }
        else
        {
            operandType = BindTypeName(syntax.TypeNameTokens, scope);
        }

        var resultType = SizeType();
        object? constantValue = null;
        if (!operandType.IsError && !ArrayType.HasVariableSize(operandType))
        {
            try
            {
                constantValue = syntax.Keyword.Kind is SyntaxKind.AlignofKeyword or SyntaxKind.UnderscoreAlignofKeyword
                    ? _compilation.Options.Target.AlignOf(operandType)
                    : _compilation.Options.Target.SizeOf(operandType);
            }
            catch (OverflowException)
            {
                Report("The size or alignment of the operand cannot be represented by the target size type.", SpanOf(syntax));
            }
        }

        return new BoundSizeofExpression(
            syntax,
            expression,
            operandType,
            resultType,
            constantValue);
    }

    private BoundExpression BindOffsetofExpression(OffsetofExpressionSyntax syntax)
    {
        var scope = ScopeOf(syntax) ?? _compilation.GlobalScope;
        var type = BindTypeName(syntax.TypeNameTokens, scope);
        object? constantValue = null;
        if (!type.IsError)
        {
            if (OffsetofEvaluator.TryEvaluate(type, syntax.MemberTokens, scope, _compilation.Options.Target, null, out var offset, out var error))
                constantValue = offset;
            else
                Report(error, syntax.Keyword.Span);
        }

        return new BoundOffsetofExpression(syntax, SizeType(), constantValue);
    }

    /// <summary>size_t for the target: the unsigned type as wide as a pointer (C11 6.5.3.4)</summary>
    private QualifiedType SizeType()
        => IntegerTypeOfPointerSize(BuiltinTypeKind.UnsignedInt, BuiltinTypeKind.UnsignedLong, BuiltinTypeKind.UnsignedLongLong);

    /// <summary>ptrdiff_t for the target: the signed type as wide as a pointer (C11 6.5.6p9)</summary>
    private QualifiedType PointerDifferenceType()
        => IntegerTypeOfPointerSize(BuiltinTypeKind.Int, BuiltinTypeKind.Long, BuiltinTypeKind.LongLong);

    private QualifiedType IntegerTypeOfPointerSize(params BuiltinTypeKind[] candidates)
    {
        var target = _compilation.Options.Target;
        foreach (var candidate in candidates)
        {
            var type = _types.Builtin(candidate);
            if (target.SizeOf(type) >= target.PointerSize)
                return type;
        }

        return _types.Builtin(candidates[^1]);
    }

    private BoundExpression BindCompoundLiteralExpression(CompoundLiteralExpressionSyntax syntax)
    {
        var scope = ScopeOf(syntax) ?? _compilation.GlobalScope;
        var type = BindTypeName(syntax.TypeNameTokens, scope);
        if (ArrayType.HasVariableSize(type))
            Report("A compound literal cannot have a variable length array type.", syntax.OpenParenToken.Span);
        bool lengthFromItems = type.Type is ArrayType array && array.Length is null;
        type = DeclarationCollector.CompleteArrayTypeFromInitializer(type, syntax.InitializerList, scope);

        BoundInitializer? initializer = syntax.InitializerList is not null
            ? BindInitializer(syntax.InitializerList, type, lengthFromItems)
            : null;

        return new BoundCompoundLiteralExpression(
            syntax,
            type,
            initializer);
    }

    private BoundExpression BindGenericSelectionExpression(GenericSelectionExpressionSyntax syntax)
    {
        var scope = ScopeOf(syntax) ?? _compilation.GlobalScope;
        var control = ApplyDefaultConversions(BindExpression(syntax.ControlExpression));
        var associationExpressions = ImmutableArray.CreateBuilder<BoundExpression>();
        BoundExpression? matching = null;
        BoundExpression? fallback = null;

        foreach (var association in syntax.Associations)
        {
            var expression = ApplyDefaultConversions(BindExpression(association.Expression));
            associationExpressions.Add(expression);

            if (association.DefaultKeyword.HasValue)
                fallback = expression;
            else if (matching is null && SameType(control.Type, BindTypeName(association.TypeNameTokens, scope)))
                matching = expression;
        }

        var selected = matching ?? fallback;
        if (selected is null && !control.Type.IsError)
            Report($"No generic association matches the controlling type '{control.Type.ToDisplayString()}'.", SpanOf(syntax));

        return new BoundGenericSelectionExpression(
            syntax,
            control,
            associationExpressions.ToImmutable(),
            selected,
            selected?.Type ?? ErrorType);
    }

    private BoundExpression BindStatementExpression(StatementExpressionSyntax syntax)
    {
        var statement = BindCompoundStatement(syntax.Statement);
        var lastExpression = FindLastExpression(statement);

        return new BoundStatementExpression(
            syntax,
            statement,
            lastExpression?.Type ?? _types.Builtin(BuiltinTypeKind.Void),
            lastExpression?.ValueKind ?? BoundValueKind.RValue);
    }

    private BoundExpression? FindLastExpression(BoundCompoundStatement statement)
    {
        if (statement.Members.Length == 0)
            return null;

        var last = statement.Members[statement.Members.Length - 1];
        if (last is BoundExpressionStatement expressionStatement)
            return expressionStatement.Expression;

        return null;
    }

    /// <summary>Binds a call to an <c>__atomic</c> builtin, whose types follow the object that the first argument points to</summary>
    private BoundExpression BindAtomicCall(CallExpressionSyntax syntax, string name, AtomicOperation operation)
    {
        // Without the orders, which come last
        int count = operation switch
        {
            AtomicOperation.ThreadFence or AtomicOperation.SignalFence => 0,
            AtomicOperation.Load or AtomicOperation.TestAndSet or AtomicOperation.Clear => 1,
            AtomicOperation.CompareExchange => 4,
            _ => 2,
        };
        int orders = operation switch
        {
            AtomicOperation.IsLockFree => 0,
            AtomicOperation.CompareExchange => 2,
            _ => 1,
        };
        BoundExpression[] arguments = [.. syntax.Arguments.Select(argument => ApplyDefaultConversions(BindExpression(argument)))];
        var error = new BoundErrorExpression(syntax);
        if (arguments.Length != count + orders)
        {
            Report($"'{name}' expects {count + orders} argument(s), but {arguments.Length} were provided.", SpanOf(syntax));
            return error;
        }
        if (arguments.Any(static argument => argument.Type.IsError))
            return error;

        QualifiedType voidType = _types.Builtin(BuiltinTypeKind.Void);
        QualifiedType boolType = _types.Builtin(BuiltinTypeKind.Bool);
        if (operation == AtomicOperation.IsLockFree)
        {
            arguments[0] = ConvertImplicitValue(arguments[0], SizeType());
            return new BoundAtomicExpression(syntax, operation, voidType, MemoryOrder.Relaxed, [.. arguments], boolType);
        }

        QualifiedType type = voidType;
        if (count > 0)
        {
            bool isFlag = operation is AtomicOperation.TestAndSet or AtomicOperation.Clear;
            bool isObject = TryGetPointeeType(arguments[0].Type, out QualifiedType pointee) &&
                pointee.Type is not (FunctionType or ArrayType) && (isFlag || !IsVoidType(pointee)) && (!TryGetTagSymbol(pointee, out TagSymbol? tag) || tag.IsComplete);
            if (!isObject)
            {
                Report($"The first argument of '{name}' must point to an object.", SpanOf(syntax.Arguments[0]));
                return error;
            }
            if (operation != AtomicOperation.Load && (pointee.Qualifiers & TypeQualifiers.Const) != 0)
                Report($"'{name}' cannot change a const object.", SpanOf(syntax.Arguments[0]));
            type = isFlag ? _types.Builtin(BuiltinTypeKind.UnsignedChar) : Unqualified(pointee);
        }

        bool isArithmetic = operation is AtomicOperation.Add or AtomicOperation.Subtract;
        bool isUpdate = isArithmetic || operation is AtomicOperation.And or AtomicOperation.Or or AtomicOperation.Xor;
        if (isUpdate && !(IsIntegerType(type) && !SameType(type, boolType) || isArithmetic && type.Type is PointerType))
        {
            Report($"'{name}' does not work on an object of type '{type.ToDisplayString()}'.", SpanOf(syntax.Arguments[0]));
            return error;
        }

        MemoryOrder order = MemoryOrder.Relaxed;
        var bound = ImmutableArray.CreateBuilder<BoundExpression>();
        var ignored = new List<BoundExpression>();
        for (int i = 0; i < arguments.Length; i++)
        {
            BoundExpression argument = arguments[i];
            if (i >= count)
            {
                // An order that is only known at run time gets the strongest one, and a weak exchange is as good as a strong one
                bool isConstant = IntegerConstantEvaluator.TryEvaluate(argument, _compilation.Options.Target, out long value) && value is >= 0 and <= (long)MemoryOrder.SequentiallyConsistent;
                order = Strongest(order, isConstant ? (MemoryOrder)value : MemoryOrder.SequentiallyConsistent);
                if (!isConstant)
                    ignored.Add(argument);
                continue;
            }
            if (i == 3)
            {
                ignored.Add(argument);
                continue;
            }

            bool isExpected = operation == AtomicOperation.CompareExchange && i == 1;
            QualifiedType expected = i == 0 ? argument.Type
                : isExpected ? new QualifiedType(_types.PointerTo(type))
                : isUpdate && type.Type is PointerType ? PointerDifferenceType()
                : type;
            if (!CanConvert(argument.Type, expected))
                Report($"Cannot convert argument {i + 1} from '{argument.Type.ToDisplayString()}' to '{expected.ToDisplayString()}'.", SpanOf(syntax.Arguments[i]));
            bound.Add(ConvertImplicitValue(argument, expected));
        }

        bound.AddRange(ignored);
        QualifiedType result = operation switch
        {
            AtomicOperation.Store or AtomicOperation.Clear or AtomicOperation.ThreadFence or AtomicOperation.SignalFence => voidType,
            AtomicOperation.CompareExchange or AtomicOperation.TestAndSet => boolType,
            _ => type,
        };
        return new BoundAtomicExpression(syntax, operation, type, order, bound.ToImmutable(), result);
    }

    private static MemoryOrder Strongest(MemoryOrder first, MemoryOrder second)
        => first is MemoryOrder.Acquire or MemoryOrder.Consume && second == MemoryOrder.Release || first == MemoryOrder.Release && second is MemoryOrder.Acquire or MemoryOrder.Consume
            ? MemoryOrder.AcquireRelease
            : first > second ? first : second;

    private static AtomicOperation? GetAtomicBuiltin(string name)
        => name switch
        {
            "__atomic_load_n" => AtomicOperation.Load,
            "__atomic_store_n" => AtomicOperation.Store,
            "__atomic_exchange_n" => AtomicOperation.Exchange,
            "__atomic_compare_exchange_n" => AtomicOperation.CompareExchange,
            "__atomic_fetch_add" => AtomicOperation.Add,
            "__atomic_fetch_sub" => AtomicOperation.Subtract,
            "__atomic_fetch_and" => AtomicOperation.And,
            "__atomic_fetch_or" => AtomicOperation.Or,
            "__atomic_fetch_xor" => AtomicOperation.Xor,
            "__atomic_test_and_set" => AtomicOperation.TestAndSet,
            "__atomic_clear" => AtomicOperation.Clear,
            "__atomic_thread_fence" => AtomicOperation.ThreadFence,
            "__atomic_signal_fence" => AtomicOperation.SignalFence,
            "__atomic_is_lock_free" => AtomicOperation.IsLockFree,
            _ => null,
        };

    private BoundExpression BindCallExpression(CallExpressionSyntax syntax)
    {
        if (syntax.Expression is NameExpressionSyntax callee && GetAtomicBuiltin(callee.IdentifierToken.Text) is AtomicOperation atomic &&
            ScopeOf(callee)?.LookupOrdinary(callee.IdentifierToken.Text) is null)
        {
            return BindAtomicCall(syntax, callee.IdentifierToken.Text, atomic);
        }

        var expression = ApplyDefaultConversions(BindExpression(syntax.Expression));
        var arguments = ImmutableArray.CreateBuilder<BoundExpression>();

        foreach (var argument in syntax.Arguments)
            arguments.Add(ApplyDefaultConversions(BindExpression(argument)));

        var functionType = GetFunctionType(expression.Type);
        QualifiedType resultType;

        if (functionType is null)
        {
            Report($"Expression of type '{expression.Type.ToDisplayString()}' is not callable.", SpanOf(syntax.Expression));
            resultType = ErrorType;
        }
        else
        {
            resultType = Unqualified(functionType.ReturnType);
            if (functionType.HasPrototype)
                CheckCallArguments(syntax, functionType, arguments);
            else
                ApplyDefaultArgumentPromotions(arguments, startIndex: 0);
        }

        return new BoundCallExpression(
            syntax,
            expression,
            arguments.ToImmutable(),
            functionType,
            resultType);
    }

    private void CheckCallArguments(
        CallExpressionSyntax syntax,
        FunctionType functionType,
        ImmutableArray<BoundExpression>.Builder arguments)
    {
        var fixedCount = functionType.Parameters.Length;

        if (!functionType.IsVariadic && arguments.Count != fixedCount)
        {
            Report(
                $"Function expects {fixedCount.ToString(CultureInfo.InvariantCulture)} argument(s), but {arguments.Count.ToString(CultureInfo.InvariantCulture)} were provided.",
                SpanOf(syntax));
            return;
        }

        if (functionType.IsVariadic && arguments.Count < fixedCount)
        {
            Report(
                $"Function expects at least {fixedCount.ToString(CultureInfo.InvariantCulture)} argument(s), but {arguments.Count.ToString(CultureInfo.InvariantCulture)} were provided.",
                SpanOf(syntax));
            return;
        }

        for (var i = 0; i < fixedCount && i < arguments.Count; i++)
        {
            var parameterType = functionType.Parameters[i].Type;
            var argument = arguments[i];

            if (!argument.Type.IsError && !CanConvert(argument.Type, parameterType))
            {
                Report(
                    $"Cannot convert argument {(i + 1).ToString(CultureInfo.InvariantCulture)} from '{argument.Type.ToDisplayString()}' to '{parameterType.ToDisplayString()}'.",
                    SpanOf(syntax.Arguments[i]));
            }
            else
            {
                arguments[i] = ConvertCallArgument(argument, parameterType);
            }
        }
        // Variadic arguments beyond the fixed list receive default promotions
        if (functionType.IsVariadic)
            ApplyDefaultArgumentPromotions(arguments, fixedCount);
    }
    private void ApplyDefaultArgumentPromotions(ImmutableArray<BoundExpression>.Builder arguments, int startIndex)
    {
        for (var i = startIndex; i < arguments.Count; i++)
            arguments[i] = ApplyDefaultArgumentPromotion(arguments[i]);
    }
    private BoundExpression ApplyDefaultArgumentPromotion(BoundExpression argument)
    {
        if (argument.Type.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.Float)
            return ConvertCallArgument(argument, _types.Builtin(BuiltinTypeKind.Double));
        return ConvertCallArgument(argument, IntegerPromote(argument.Type));
    }
    private BoundExpression ConvertImplicitValue(BoundExpression expression, QualifiedType targetType)
    {
        // Dropping a top-level qualifier reads the same value, so it needs no conversion node
        if (expression.Type.IsError || targetType.IsError ||
            SameType(expression.Type, targetType) ||
            SameType(Unqualified(expression.Type), Unqualified(targetType)))
        {
            return expression;
        }

        return new BoundConversionExpression(
            expression.Syntax as ExpressionSyntax,
            expression,
            targetType,
            BoundValueKind.RValue,
            BoundConversionKind.Implicit);
    }

    private BoundExpression ConvertCallArgument(BoundExpression argument, QualifiedType targetType)
        => ConvertImplicitValue(argument, targetType);
    private BoundExpression BindElementAccessExpression(ElementAccessExpressionSyntax syntax)
    {
        var expression = ApplyDefaultConversions(BindExpression(syntax.Expression));
        var index = syntax.Index is null
            ? null
            : ApplyDefaultConversions(BindExpression(syntax.Index));

        if (index is not null && !IsIntegerType(index.Type) && !index.Type.IsError)
            Report("Array subscript must have integer type.", SpanOf(syntax.Index!));

        if (TryGetPointeeType(expression.Type, out var elementType))
        {
            return new BoundElementAccessExpression(
                syntax,
                expression,
                index,
                elementType);
        }

        Report($"Expression of type '{expression.Type.ToDisplayString()}' is not subscriptable.", SpanOf(syntax.Expression));
        return new BoundElementAccessExpression(syntax, expression, index, ErrorType);
    }

    private BoundExpression BindMemberAccessExpression(MemberAccessExpressionSyntax syntax)
    {
        var expression = BindExpression(syntax.Expression);
        var accessTarget = syntax.OperatorToken.Kind == SyntaxKind.ArrowToken
            ? ApplyDefaultConversions(expression)
            : expression;

        QualifiedType aggregateType = ErrorType;
        var hasAggregateType = false;

        if (syntax.OperatorToken.Kind == SyntaxKind.DotToken)
        {
            if (accessTarget.Type.Type.Kind is TypeKind.Struct or TypeKind.Union)
            {
                aggregateType = accessTarget.Type;
                hasAggregateType = true;
            }
            else if (!accessTarget.Type.IsError)
            {
                Report("Member access '.' requires a struct or union object.", syntax.OperatorToken.Span);
            }
        }
        else if (syntax.OperatorToken.Kind == SyntaxKind.ArrowToken)
        {
            if (TryGetPointeeType(accessTarget.Type, out var pointee) &&
                pointee.Type.Kind is TypeKind.Struct or TypeKind.Union)
            {
                aggregateType = pointee;
                hasAggregateType = true;
            }
            else if (!accessTarget.Type.IsError)
            {
                Report("Member access '->' requires a pointer to struct or union.", syntax.OperatorToken.Span);
            }
        }

        if (hasAggregateType && TryGetTagSymbol(aggregateType, out var tag))
        {
            if (!tag.IsComplete)
            {
                Report(
                    $"Cannot access member '{syntax.NameToken.Text}' of incomplete {tag.TagKind.ToString().ToLowerInvariant()} type '{tag.Name}'.",
                    syntax.NameToken.Span);
            }
            else if (TryLookupField(tag, syntax.NameToken.Text, out var field))
            {
                var fieldType = WithAddedQualifiers(field.Type, aggregateType.Qualifiers);

                return new BoundMemberAccessExpression(
                    syntax,
                    accessTarget,
                    syntax.OperatorToken,
                    syntax.NameToken,
                    field,
                    fieldType,
                    BoundValueKind.LValue);
            }
            else
            {
                Report(
                    $"'{tag.TagKind.ToString().ToLowerInvariant()} {tag.Name}' has no member named '{syntax.NameToken.Text}'.",
                    syntax.NameToken.Span);
            }
        }

        return new BoundMemberAccessExpression(
            syntax,
            accessTarget,
            syntax.OperatorToken,
            syntax.NameToken,
            field: null,
            ErrorType,
            BoundValueKind.Error);
    }

    private static QualifiedType WithAddedQualifiers(QualifiedType type, TypeQualifiers qualifiers)
        => qualifiers == TypeQualifiers.None
            ? type
            : new QualifiedType(type.Type, type.Qualifiers | qualifiers);

    private static bool TryGetTagSymbol(QualifiedType type, out TagSymbol tag)
    {
        if (type.Type is TagType tagType)
        {
            tag = tagType.Symbol;
            return true;
        }

        tag = null!;
        return false;
    }

    private static bool TryLookupField(TagSymbol tag, string name, out FieldSymbol field)
    {
        return TryLookupField(tag, name, new HashSet<TagSymbol>(), out field);
    }

    private static bool TryLookupField(
        TagSymbol tag,
        string name,
        HashSet<TagSymbol> visited,
        out FieldSymbol field)
    {
        if (!visited.Add(tag))
        {
            field = null!;
            return false;
        }

        if (tag.TryGetField(name, out var directField) && directField is not null)
        {
            field = directField;
            return true;
        }

        // Unnamed aggregate fields expose members recursively
        foreach (var anonymousField in tag.Fields)
        {
            if (anonymousField.Name.Length != 0 ||
                anonymousField.Type.Type is not TagType anonymousTagType)
            {
                continue;
            }

            if (anonymousTagType.Symbol.TagKind is not TagKind.Struct and not TagKind.Union)
                continue;

            if (TryLookupField(anonymousTagType.Symbol, name, visited, out field))
                return true;
        }

        field = null!;
        return false;
    }

    // Conversions and type relations

    private BoundExpression ApplyDefaultConversions(BoundExpression expression)
    {
        if (expression.Type.IsError)
            return expression;

        if (expression.Type.Type is ArrayType array)
        {
            return new BoundConversionExpression(
                expression.Syntax as ExpressionSyntax,
                expression,
                new QualifiedType(_types.PointerTo(array.ElementType)),
                BoundValueKind.RValue,
                BoundConversionKind.ArrayToPointer);
        }

        if (expression.Type.Type is FunctionType)
        {
            return new BoundConversionExpression(
                expression.Syntax as ExpressionSyntax,
                expression,
                new QualifiedType(_types.PointerTo(expression.Type)),
                BoundValueKind.RValue,
                BoundConversionKind.FunctionToPointer);
        }

        if (expression.ValueKind == BoundValueKind.LValue)
        {
            return new BoundConversionExpression(
                expression.Syntax as ExpressionSyntax,
                expression,
                Unqualified(expression.Type),
                BoundValueKind.RValue,
                BoundConversionKind.LValueToRValue);
        }

        return expression;
    }

    private QualifiedType BindTypeName(ImmutableArray<SyntaxToken> tokens, Scope scope)
    {
        QualifiedType type = TypeNameParser.Parse(tokens, scope, _types, new DeclarationContext(_compilation.Options.Target, _diagnostics)) ?? ErrorType;
        BindVariableLengths(type);
        return type;
    }

    private Scope? ScopeOf(SyntaxNode syntax)
        => _semanticModel.GetScope(syntax) ?? _lengthScope;

    private void BindVariableLengths(QualifiedType type)
    {
        for (var current = type.Type; current is not null;)
        {
            if (current is VariableArrayType variable && !_variableLengths.ContainsKey(variable))
            {
                var previous = _lengthScope;
                _lengthScope = variable.LengthScope;
                var length = ApplyDefaultConversions(BindExpression(variable.LengthSyntax));
                _lengthScope = previous;
                if (!IsIntegerType(length.Type) && !length.Type.IsError)
                    Report("Array size must have integer type.", SpanOf(variable.LengthSyntax));
                _variableLengths.Add(variable, length);
            }
            current = current switch
            {
                ArrayType array => array.ElementType.Type,
                PointerType pointer => pointer.PointeeType.Type,
                _ => null,
            };
        }
    }

    private FunctionType? GetFunctionType(QualifiedType type)
    {
        if (type.Type is FunctionType functionType)
            return functionType;

        if (type.Type is PointerType pointer && pointer.PointeeType.Type is FunctionType pointedFunctionType)
            return pointedFunctionType;

        return null;
    }

    private bool CanConvert(QualifiedType from, QualifiedType to)
    {
        if (from.IsError || to.IsError)
            return true;

        // C11 6.5.16.1: assignment reads a value, so the source qualifiers play no part
        if (SameType(from, to) || SameType(Unqualified(from), Unqualified(to)))
            return true;

        if (IsArithmeticType(from) && IsArithmeticType(to))
            return true;

        if (IsPointerType(from) && IsPointerType(to))
            return true;

        if (IsIntegerType(from) && IsPointerType(to))
            return true;

        if (IsPointerType(from) && IsIntegerType(to))
            return true;

        return false;
    }

    private bool CanCompare(QualifiedType left, QualifiedType right)
    {
        if (left.IsError || right.IsError)
            return true;

        if (IsArithmeticType(left) && IsArithmeticType(right))
            return true;

        if (IsPointerType(left) && IsPointerType(right))
            return true;

        if (IsPointerType(left) && IsIntegerType(right))
            return true;

        if (IsIntegerType(left) && IsPointerType(right))
            return true;

        return false;
    }

    private QualifiedType CommonConditionalType(BoundExpression whenTrue, BoundExpression whenFalse)
    {
        var left = whenTrue.Type;
        var right = whenFalse.Type;
        if (left.IsError || right.IsError)
            return ErrorType;

        if (SameType(left, right))
            return left;

        if (IsArithmeticType(left) && IsArithmeticType(right))
            return UsualArithmeticConversion(left, right);

        // C11 6.5.15p6: a null pointer constant takes the other side's type, void* absorbs an object pointer, qualifiers merge
        if (IsPointerType(left) && IsNullPointerConstant(whenFalse))
            return left;
        if (IsPointerType(right) && IsNullPointerConstant(whenTrue))
            return right;

        if (left.Type is PointerType leftPointer && right.Type is PointerType rightPointer)
        {
            var pointee = IsVoidType(rightPointer.PointeeType) ? rightPointer.PointeeType : leftPointer.PointeeType;
            var qualifiers = leftPointer.PointeeType.Qualifiers | rightPointer.PointeeType.Qualifiers;
            return new QualifiedType(_types.PointerTo(new QualifiedType(pointee.Type, qualifiers)));
        }

        // gcc accepts a pointer beside a nonzero integer with a warning and keeps the pointer type
        if (IsPointerType(left) && IsIntegerType(right))
            return left;
        if (IsIntegerType(left) && IsPointerType(right))
            return right;

        return ErrorType;
    }

    // C11 6.3.2.3p3
    private bool IsNullPointerConstant(BoundExpression expression)
    {
        expression = StripLValueTransparency(expression);
        if (expression is BoundCastExpression cast && cast.Type.Type is PointerType pointer && IsVoidType(pointer.PointeeType))
            expression = cast.Expression;
        return IsIntegerType(expression.Type) &&
            IntegerConstantEvaluator.TryEvaluate(expression, _compilation.Options.Target, out var value) &&
            value == 0;
    }

    private static bool IsVoidType(QualifiedType type)
        => type.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.Void;

    private QualifiedType UsualArithmeticConversion(QualifiedType left, QualifiedType right)
    {
        if (left.IsError || right.IsError)
            return ErrorType;

        if (!IsArithmeticType(left) || !IsArithmeticType(right))
            return ErrorType;

        left = IntegerPromote(left);
        right = IntegerPromote(right);
        var leftRank = ArithmeticRank(left);
        var rightRank = ArithmeticRank(right);
        if (IsFloatingType(left) || IsFloatingType(right) || !IsIntegerType(left) || !IsIntegerType(right) ||
            IsUnsignedIntegerType(left) == IsUnsignedIntegerType(right))
            return leftRank >= rightRank ? left : right;

        // C11 6.3.1.8: the unsigned side wins unless the signed type can hold all of its values
        var unsigned = IsUnsignedIntegerType(left) ? left : right;
        var signed = ReferenceEquals(unsigned.Type, left.Type) ? right : left;
        if (ArithmeticRank(unsigned) >= ArithmeticRank(signed))
            return unsigned;
        var target = _compilation.Options.Target;
        return target.SizeOf(signed) > target.SizeOf(unsigned) ? signed : ToUnsigned(signed);
    }

    private static bool IsUnsignedIntegerType(QualifiedType type)
        => type.Type is BuiltinType builtin && builtin.BuiltinKind is BuiltinTypeKind.UnsignedInt or BuiltinTypeKind.UnsignedLong or BuiltinTypeKind.UnsignedLongLong or BuiltinTypeKind.UnsignedInt128;

    private QualifiedType ToUnsigned(QualifiedType type)
        => type.Type is BuiltinType builtin
            ? _types.Builtin(builtin.BuiltinKind switch
            {
                BuiltinTypeKind.Long => BuiltinTypeKind.UnsignedLong,
                BuiltinTypeKind.LongLong => BuiltinTypeKind.UnsignedLongLong,
                BuiltinTypeKind.Int128 => BuiltinTypeKind.UnsignedInt128,
                _ => BuiltinTypeKind.UnsignedInt,
            })
            : type;

    private QualifiedType IntegerPromote(QualifiedType type)
    {
        if (!IsIntegerType(type))
            return Unqualified(type);

        if (type.Type is BuiltinType builtin)
        {
            switch (builtin.BuiltinKind)
            {
                case BuiltinTypeKind.Bool:
                case BuiltinTypeKind.Char:
                case BuiltinTypeKind.SignedChar:
                case BuiltinTypeKind.UnsignedChar:
                case BuiltinTypeKind.Short:
                case BuiltinTypeKind.UnsignedShort:
                    return _types.Builtin(BuiltinTypeKind.Int);
            }
        }

        return Unqualified(type);
    }

    private int ArithmeticRank(QualifiedType type)
    {
        if (type.Type is not BuiltinType builtin)
            return 0;

        switch (builtin.BuiltinKind)
        {
            case BuiltinTypeKind.Bool:
                return 1;
            case BuiltinTypeKind.Char:
            case BuiltinTypeKind.SignedChar:
            case BuiltinTypeKind.UnsignedChar:
                return 2;
            case BuiltinTypeKind.Short:
            case BuiltinTypeKind.UnsignedShort:
                return 3;
            case BuiltinTypeKind.Int:
            case BuiltinTypeKind.UnsignedInt:
                return 4;
            case BuiltinTypeKind.Long:
            case BuiltinTypeKind.UnsignedLong:
                return 5;
            case BuiltinTypeKind.LongLong:
            case BuiltinTypeKind.UnsignedLongLong:
                return 6;
            case BuiltinTypeKind.Int128:
            case BuiltinTypeKind.UnsignedInt128:
                return 7;
            case BuiltinTypeKind.Float:
                return 8;
            case BuiltinTypeKind.Double:
                return 9;
            case BuiltinTypeKind.LongDouble:
                return 10;
            default:
                return 0;
        }
    }

    private bool IsModifiableLValue(BoundExpression expression)
    {
        expression = StripLValueTransparency(expression);
        if (!IsLValueExpression(expression))
            return false;

        if (expression.Type.IsError)
            return false;

        if (expression.Type.Type is ArrayType or FunctionType)
            return false;

        return !expression.Type.Qualifiers.HasFlag(TypeQualifiers.Const);
    }

    private static BoundExpression StripLValueTransparency(BoundExpression expression)
    {
        while (true)
        {
            switch (expression)
            {
                case BoundParenthesizedExpression parenthesized:
                    expression = parenthesized.Expression;
                    continue;
                case BoundConversionExpression conversion when conversion.ConversionKind == BoundConversionKind.Identity:
                    expression = conversion.Expression;
                    continue;
                default:
                    return expression;
            }
        }
    }

    private static bool IsAddressable(BoundExpression expression)
    {
        expression = StripLValueTransparency(expression);
        return expression.ValueKind == BoundValueKind.Function || IsLValueExpression(expression) ||
               expression is BoundLiteralExpression && expression.Type.Type is ArrayType;
    }

    private static bool IsLValueExpression(BoundExpression expression)
    {
        // A member of a structure is an lvalue only when the structure is one
        if (expression is BoundMemberAccessExpression member && member.OperatorToken.Kind == SyntaxKind.DotToken)
            return IsLValueExpression(StripLValueTransparency(member.Expression));
        if (expression.ValueKind == BoundValueKind.LValue)
            return true;

        switch (expression)
        {
            case BoundNameExpression ne when ne.Symbol is VariableSymbol or ParameterSymbol:
            case BoundUnaryExpression ue when ue.OperatorToken.Kind == SyntaxKind.StarToken:
            case BoundMemberAccessExpression ma when ma.Field != null:
            case BoundElementAccessExpression:
            case BoundCompoundLiteralExpression:
                return true;
            default:
                return false;
        }
    }
    private bool IsScalarType(QualifiedType type)
        => IsArithmeticType(type) || IsPointerType(type);
    private static bool IsAggregateType(QualifiedType type)
        => type.Type.Kind is TypeKind.Struct or TypeKind.Union or TypeKind.Array;
    private static bool IsPointerType(QualifiedType type)
        => type.Type is PointerType;

    private bool TryGetPointeeType(QualifiedType type, out QualifiedType pointeeType)
    {
        if (type.Type is PointerType pointer)
        {
            pointeeType = pointer.PointeeType;
            return true;
        }

        if (type.Type is ArrayType array)
        {
            pointeeType = array.ElementType;
            return true;
        }

        pointeeType = ErrorType;
        return false;
    }

    private bool IsArithmeticType(QualifiedType type)
        => IsIntegerType(type) || IsFloatingType(type);

    private static bool IsFloatingType(QualifiedType type)
    {
        if (type.Type is not BuiltinType builtin)
            return false;

        return builtin.BuiltinKind is BuiltinTypeKind.Float
            or BuiltinTypeKind.Double
            or BuiltinTypeKind.LongDouble;
    }

    private static bool IsIntegerType(QualifiedType type)
    {
        if (type.Type is BuiltinType builtin)
        {
            return builtin.BuiltinKind is BuiltinTypeKind.Bool
                or BuiltinTypeKind.Char
                or BuiltinTypeKind.SignedChar
                or BuiltinTypeKind.UnsignedChar
                or BuiltinTypeKind.Short
                or BuiltinTypeKind.UnsignedShort
                or BuiltinTypeKind.Int
                or BuiltinTypeKind.UnsignedInt
                or BuiltinTypeKind.Long
                or BuiltinTypeKind.UnsignedLong
                or BuiltinTypeKind.LongLong
                or BuiltinTypeKind.UnsignedLongLong
                or BuiltinTypeKind.Int128
                or BuiltinTypeKind.UnsignedInt128;
        }

        return type.Type is EnumType;
    }

    private static QualifiedType Unqualified(QualifiedType type)
        => type.Qualifiers == TypeQualifiers.None ? type : new QualifiedType(type.Type);

    private bool SameType(QualifiedType left, QualifiedType right)
    {
        if (left.Qualifiers != right.Qualifiers)
            return false;

        if (ReferenceEquals(left.Type, right.Type))
            return true;

        return left.ToDisplayString() == right.ToDisplayString();
    }

    // Literal typing and parsing

    // C11 6.4.4.1: a suffix names where the search starts, not the type on its own
    private QualifiedType InferIntegerLiteralType(string text, out object? value)
    {
        var parsed = SyntaxFacts.TryParseIntegerLiteral(text, out var bits);
        value = parsed ? bits : null;

        var candidates = IntegerLiteralTypeCandidates(text);
        if (parsed)
        {
            var magnitude = unchecked((ulong)bits);
            foreach (var candidate in candidates)
            {
                if (IntegerTypeRepresents(candidate, magnitude))
                    return _types.Builtin(candidate);
            }
        }

        return _types.Builtin(candidates[candidates.Length - 1]);
    }

    private static readonly BuiltinTypeKind[] UnsignedCandidates =
        { BuiltinTypeKind.UnsignedInt, BuiltinTypeKind.UnsignedLong, BuiltinTypeKind.UnsignedLongLong };
    private static readonly BuiltinTypeKind[] UnsignedLongCandidates =
        { BuiltinTypeKind.UnsignedLong, BuiltinTypeKind.UnsignedLongLong };
    private static readonly BuiltinTypeKind[] UnsignedLongLongCandidates =
        { BuiltinTypeKind.UnsignedLongLong };
    private static readonly BuiltinTypeKind[] DecimalCandidates =
        { BuiltinTypeKind.Int, BuiltinTypeKind.Long, BuiltinTypeKind.LongLong };
    private static readonly BuiltinTypeKind[] DecimalLongCandidates =
        { BuiltinTypeKind.Long, BuiltinTypeKind.LongLong };
    private static readonly BuiltinTypeKind[] DecimalLongLongCandidates =
        { BuiltinTypeKind.LongLong };
    private static readonly BuiltinTypeKind[] RadixCandidates =
    {
        BuiltinTypeKind.Int, BuiltinTypeKind.UnsignedInt,
        BuiltinTypeKind.Long, BuiltinTypeKind.UnsignedLong,
        BuiltinTypeKind.LongLong, BuiltinTypeKind.UnsignedLongLong,
    };
    private static readonly BuiltinTypeKind[] RadixLongCandidates =
    {
        BuiltinTypeKind.Long, BuiltinTypeKind.UnsignedLong,
        BuiltinTypeKind.LongLong, BuiltinTypeKind.UnsignedLongLong,
    };
    private static readonly BuiltinTypeKind[] RadixLongLongCandidates =
        { BuiltinTypeKind.LongLong, BuiltinTypeKind.UnsignedLongLong };

    private static BuiltinTypeKind[] IntegerLiteralTypeCandidates(string text)
    {
        var longCount = CountLongSuffixLetters(text);
        if (text.IndexOf('u') >= 0 || text.IndexOf('U') >= 0)
            return longCount switch
            {
                0 => UnsignedCandidates,
                1 => UnsignedLongCandidates,
                _ => UnsignedLongLongCandidates,
            };

        // A decimal constant without a u suffix never becomes an unsigned type
        if (!text.StartsWith("0", StringComparison.Ordinal))
            return longCount switch
            {
                0 => DecimalCandidates,
                1 => DecimalLongCandidates,
                _ => DecimalLongLongCandidates,
            };

        return longCount switch
        {
            0 => RadixCandidates,
            1 => RadixLongCandidates,
            _ => RadixLongLongCandidates,
        };
    }

    private static int CountLongSuffixLetters(string text)
    {
        var count = 0;
        for (var i = text.Length - 1; i >= 0; i--)
        {
            var ch = text[i];
            if (ch is 'l' or 'L')
                count++;
            else if (ch is not ('u' or 'U'))
                break;
        }

        return count;
    }

    private bool IntegerTypeRepresents(BuiltinTypeKind kind, ulong magnitude)
    {
        var bits = _compilation.Options.Target.SizeOf(_types.Builtin(kind)) * 8;
        if (bits <= 0 || bits >= 64)
            return kind is BuiltinTypeKind.UnsignedLong or BuiltinTypeKind.UnsignedLongLong || magnitude <= long.MaxValue;

        var isUnsigned = kind is BuiltinTypeKind.UnsignedInt or BuiltinTypeKind.UnsignedLong or BuiltinTypeKind.UnsignedLongLong;
        return magnitude <= (isUnsigned ? (1UL << bits) - 1 : (1UL << (bits - 1)) - 1);
    }

    private QualifiedType InferFloatingLiteralType(string text)
    {
        if (text.EndsWith("F", StringComparison.OrdinalIgnoreCase))
            return _types.Builtin(BuiltinTypeKind.Float);

        if (text.EndsWith("L", StringComparison.OrdinalIgnoreCase))
            return _types.Builtin(BuiltinTypeKind.LongDouble);

        return _types.Builtin(BuiltinTypeKind.Double);
    }

    // Function control flow

    private void AnalyzeFunctionControlFlow(FunctionSymbol? function, BoundCompoundStatement body, IReadOnlySet<LabelSymbol> addressTakenLabels)
    {
        ControlFlowAnalyzer.Analyze(function, body, addressTakenLabels, _compilation.Options.Target, Report, ReportWarning);
    }

    /// <summary>Tracks case values and the default label for one switch</summary>
    private sealed class SwitchContext
    {
        private readonly Dictionary<UInt128, CaseStatementSyntax> _caseLabels = new();
        private DefaultStatementSyntax? _defaultLabel;

        public SwitchContext(QualifiedType type)
        {
            Type = type;
        }

        public QualifiedType Type { get; }

        public bool TryDeclareCase(UInt128 value, CaseStatementSyntax syntax, out CaseStatementSyntax? existing)
        {
            if (_caseLabels.TryGetValue(value, out existing))
                return false;

            _caseLabels.Add(value, syntax);
            return true;
        }

        public bool TryDeclareDefault(DefaultStatementSyntax syntax, out DefaultStatementSyntax? existing)
        {
            existing = _defaultLabel;
            if (_defaultLabel is not null)
                return false;

            _defaultLabel = syntax;
            return true;
        }
    }

    /// <summary>Summarizes fallthrough break and continue paths</summary>
    private readonly struct FlowResult
    {
        public bool CanFallThrough { get; }
        public bool HasBreak { get; }
        public bool HasContinue { get; }

        public FlowResult(bool canFallThrough, bool hasBreak, bool hasContinue)
        {
            CanFallThrough = canFallThrough;
            HasBreak = hasBreak;
            HasContinue = hasContinue;
        }

        public static FlowResult FallThrough => new FlowResult(true, false, false);
        public static FlowResult NoFallThrough => new FlowResult(false, false, false);
        public static FlowResult Break => new FlowResult(false, true, false);
        public static FlowResult Continue => new FlowResult(false, false, true);

        public static FlowResult Merge(FlowResult left, FlowResult right)
            => new FlowResult(
                left.CanFallThrough || right.CanFallThrough,
                left.HasBreak || right.HasBreak,
                left.HasContinue || right.HasContinue);
    }

    /// <summary>Reports unreachable code and missing function returns</summary>
    private sealed class ControlFlowAnalyzer
    {
        private readonly Action<string, TextSpan> _reportError;
        private readonly Action<string, TextSpan> _reportWarning;
        private readonly TargetInfo _target;
        private readonly IReadOnlySet<LabelSymbol> _addressTakenLabels;
        private readonly HashSet<LabelSymbol> _reachableGotoTargets = new();
        private readonly Stack<bool> _switchEntryReachable = new();
        private bool _collectGotoTargets;
        private bool _reportUnreachable;
        private bool _gotoTargetSetChanged;

        private ControlFlowAnalyzer(
            IReadOnlySet<LabelSymbol> addressTakenLabels,
            TargetInfo target,
            Action<string, TextSpan> reportError,
            Action<string, TextSpan> reportWarning)
        {
            _addressTakenLabels = addressTakenLabels;
            _target = target;
            _reportError = reportError ?? throw new ArgumentNullException(nameof(reportError));
            _reportWarning = reportWarning ?? throw new ArgumentNullException(nameof(reportWarning));
        }

        public static void Analyze(
            FunctionSymbol? function,
            BoundCompoundStatement body,
            IReadOnlySet<LabelSymbol> addressTakenLabels,
            TargetInfo target,
            Action<string, TextSpan> reportError,
            Action<string, TextSpan> reportWarning)
        {
            new ControlFlowAnalyzer(addressTakenLabels, target, reportError, reportWarning).AnalyzeFunction(function, body);
        }

        private void AnalyzeFunction(FunctionSymbol? function, BoundCompoundStatement body)
        {
            // Reachable goto targets form a fixed point
            do
            {
                _gotoTargetSetChanged = false;
                _collectGotoTargets = true;
                _reportUnreachable = false;
                AnalyzeCompound(body, isReachable: true);
            }
            while (_gotoTargetSetChanged);

            // Diagnostics are emitted only after the target set stabilizes
            _collectGotoTargets = false;
            _reportUnreachable = true;
            var result = AnalyzeCompound(body, isReachable: true);

            if (RequiresExplicitReturn(function) && result.CanFallThrough)
            {
                _reportError(
                    "Not all control paths return a value.",
                    SpanOf(function?.DeclaringSyntax ?? body.Syntax));
            }
        }

        private static bool RequiresExplicitReturn(FunctionSymbol? function)
        {
            var returnType = function?.FunctionType?.ReturnType;
            if (!returnType.HasValue || returnType.Value.IsError)
                return false;

            if (returnType.Value.Type is BuiltinType builtin)
            {
                if (builtin.BuiltinKind == BuiltinTypeKind.Void)
                    return false;

                if (builtin.BuiltinKind == BuiltinTypeKind.Int &&
                    function?.Name == "main")
                {
                    return false;
                }
            }

            return true;
        }

        private FlowResult AnalyzeNode(BoundNode node, bool isReachable)
        {
            switch (node)
            {
                case BoundStatement statement:
                    return AnalyzeStatement(statement, isReachable);

                case BoundDeclaration:
                case BoundStaticAssertDeclaration:
                    if (!isReachable)
                        ReportUnreachable(node);
                    return isReachable ? FlowResult.FallThrough : FlowResult.NoFallThrough;

                default:
                    return isReachable ? FlowResult.FallThrough : FlowResult.NoFallThrough;
            }
        }

        private FlowResult AnalyzeStatement(BoundStatement statement, bool isReachable)
        {
            var targetReachable = IsReachableBranchTarget(statement);
            var effectiveReachable = isReachable || targetReachable;

            if (!effectiveReachable &&
                statement is not BoundCompoundStatement &&
                !ContainsReachableBranchTarget(statement))
            {
                ReportUnreachable(statement);
                return FlowResult.NoFallThrough;
            }

            switch (statement)
            {
                case BoundCompoundStatement compound:
                    return AnalyzeCompound(compound, effectiveReachable);

                case BoundIfStatement ifStatement:
                    return AnalyzeIfStatement(ifStatement, effectiveReachable);

                case BoundSwitchStatement switchStatement:
                    return AnalyzeSwitchStatement(switchStatement, effectiveReachable);

                case BoundWhileStatement whileStatement:
                    return AnalyzeWhileStatement(whileStatement, effectiveReachable);

                case BoundDoStatement doStatement:
                    return AnalyzeDoStatement(doStatement, effectiveReachable);

                case BoundForStatement forStatement:
                    return AnalyzeForStatement(forStatement, effectiveReachable);

                case BoundLabelStatement labelStatement:
                    return AnalyzeStatement(labelStatement.Statement, effectiveReachable);

                case BoundCaseStatement caseStatement:
                    return AnalyzeStatement(caseStatement.Statement, effectiveReachable);

                case BoundDefaultStatement defaultStatement:
                    return AnalyzeStatement(defaultStatement.Statement, effectiveReachable);

                case BoundReturnStatement:
                    return FlowResult.NoFallThrough;

                case BoundGotoStatement gotoStatement:
                    if (effectiveReachable && _collectGotoTargets && gotoStatement.Label is not null)
                    {
                        if (_reachableGotoTargets.Add(gotoStatement.Label))
                            _gotoTargetSetChanged = true;
                    }
                    return FlowResult.NoFallThrough;

                case BoundIndirectGotoStatement:
                    if (effectiveReachable && _collectGotoTargets)
                    {
                        foreach (LabelSymbol label in _addressTakenLabels)
                            _gotoTargetSetChanged |= _reachableGotoTargets.Add(label);
                    }
                    return FlowResult.NoFallThrough;

                case BoundBreakStatement:
                    return effectiveReachable ? FlowResult.Break : FlowResult.NoFallThrough;

                case BoundContinueStatement:
                    return effectiveReachable ? FlowResult.Continue : FlowResult.NoFallThrough;

                case BoundExpressionStatement:
                case BoundEmptyStatement:
                case BoundErrorStatement:
                default:
                    return effectiveReachable ? FlowResult.FallThrough : FlowResult.NoFallThrough;
            }
        }

        private FlowResult AnalyzeCompound(BoundCompoundStatement compound, bool isReachable)
        {
            var reachable = isReachable;
            var hasBreak = false;
            var hasContinue = false;

            foreach (var member in compound.Members)
            {
                var memberIsTarget = member is BoundStatement statement && IsReachableBranchTarget(statement);
                var memberContainsTarget = member is BoundStatement statementWithTarget &&
                                           ContainsReachableBranchTarget(statementWithTarget);
                var memberReachable = reachable || memberIsTarget || memberContainsTarget;
                var result = AnalyzeNode(member, memberReachable);

                hasBreak |= result.HasBreak;
                hasContinue |= result.HasContinue;
                reachable = result.CanFallThrough;
            }

            return new FlowResult(reachable, hasBreak, hasContinue);
        }

        private FlowResult AnalyzeIfStatement(BoundIfStatement ifStatement, bool isReachable)
        {
            var condition = IntegerConstantEvaluator.TryGetTruth(ifStatement.Condition, _target);

            var thenReachable = isReachable && condition != false;
            var thenResult = AnalyzeStatement(ifStatement.ThenStatement, thenReachable);

            FlowResult elseResult;
            if (ifStatement.ElseStatement is not null)
            {
                var elseReachable = isReachable && condition != true;
                elseResult = AnalyzeStatement(ifStatement.ElseStatement, elseReachable);
            }
            else
            {
                elseResult = isReachable && condition != true
                    ? FlowResult.FallThrough
                    : FlowResult.NoFallThrough;
            }

            return FlowResult.Merge(thenResult, elseResult);
        }

        private FlowResult AnalyzeSwitchStatement(BoundSwitchStatement switchStatement, bool isReachable)
        {
            var hasDefault = ContainsDefaultLabel(switchStatement.Statement);

            _switchEntryReachable.Push(isReachable);
            FlowResult bodyResult;
            try
            {
                // Case and default labels reintroduce reachability into the body
                bodyResult = AnalyzeStatement(switchStatement.Statement, isReachable: false);
            }
            finally
            {
                _switchEntryReachable.Pop();
            }

            var canSkipSwitchBody = isReachable && !hasDefault;
            return new FlowResult(
                canSkipSwitchBody || bodyResult.CanFallThrough || bodyResult.HasBreak,
                hasBreak: false,
                hasContinue: bodyResult.HasContinue);
        }

        private FlowResult AnalyzeWhileStatement(BoundWhileStatement whileStatement, bool isReachable)
        {
            var condition = IntegerConstantEvaluator.TryGetTruth(whileStatement.Condition, _target);
            var bodyReachable = isReachable && condition != false;
            var bodyResult = AnalyzeStatement(whileStatement.Statement, bodyReachable);
            var canExitByCondition = isReachable && condition != true;

            return new FlowResult(
                canExitByCondition || bodyResult.HasBreak,
                hasBreak: false,
                hasContinue: false);
        }

        private FlowResult AnalyzeDoStatement(BoundDoStatement doStatement, bool isReachable)
        {
            var bodyResult = AnalyzeStatement(doStatement.Statement, isReachable);
            var condition = IntegerConstantEvaluator.TryGetTruth(doStatement.Condition, _target);
            var canReachCondition = bodyResult.CanFallThrough || bodyResult.HasContinue;
            var canExitByCondition = canReachCondition && condition != true;

            return new FlowResult(
                bodyResult.HasBreak || canExitByCondition,
                hasBreak: false,
                hasContinue: false);
        }

        private FlowResult AnalyzeForStatement(BoundForStatement forStatement, bool isReachable)
        {
            if (forStatement.Initializer is BoundNode initializer)
                AnalyzeNode(initializer, isReachable);

            var condition = forStatement.Condition is null
                ? true
                : IntegerConstantEvaluator.TryGetTruth(forStatement.Condition, _target);

            var bodyReachable = isReachable && condition != false;
            var bodyResult = AnalyzeStatement(forStatement.Statement, bodyReachable);
            var canExitByCondition = isReachable && condition != true;

            return new FlowResult(
                canExitByCondition || bodyResult.HasBreak,
                hasBreak: false,
                hasContinue: false);
        }

        private bool IsReachableBranchTarget(BoundStatement statement)
        {
            switch (statement)
            {
                case BoundLabelStatement labelStatement:
                    return labelStatement.Label is not null &&
                           _reachableGotoTargets.Contains(labelStatement.Label);

                case BoundCaseStatement:
                case BoundDefaultStatement:
                    return _switchEntryReachable.Count != 0 && _switchEntryReachable.Peek();

                default:
                    return false;
            }
        }

        private bool ContainsReachableBranchTarget(BoundStatement statement)
        {
            if (IsReachableBranchTarget(statement))
                return true;

            switch (statement)
            {
                case BoundCompoundStatement compound:
                    foreach (var member in compound.Members)
                    {
                        if (member is BoundStatement child && ContainsReachableBranchTarget(child))
                            return true;
                    }
                    return false;

                case BoundIfStatement ifStatement:
                    return ContainsReachableBranchTarget(ifStatement.ThenStatement) ||
                           (ifStatement.ElseStatement is not null &&
                            ContainsReachableBranchTarget(ifStatement.ElseStatement));

                case BoundSwitchStatement switchStatement:
                    return ContainsReachableBranchTarget(switchStatement.Statement);

                case BoundWhileStatement whileStatement:
                    return ContainsReachableBranchTarget(whileStatement.Statement);

                case BoundDoStatement doStatement:
                    return ContainsReachableBranchTarget(doStatement.Statement);

                case BoundForStatement forStatement:
                    return ContainsReachableBranchTarget(forStatement.Statement);

                case BoundLabelStatement labelStatement:
                    return ContainsReachableBranchTarget(labelStatement.Statement);

                case BoundCaseStatement caseStatement:
                    return ContainsReachableBranchTarget(caseStatement.Statement);

                case BoundDefaultStatement defaultStatement:
                    return ContainsReachableBranchTarget(defaultStatement.Statement);

                default:
                    return false;
            }
        }

        private static bool ContainsDefaultLabel(BoundStatement statement)
        {
            switch (statement)
            {
                case BoundDefaultStatement:
                    return true;

                case BoundCompoundStatement compound:
                    foreach (var member in compound.Members)
                    {
                        if (member is BoundStatement child && ContainsDefaultLabel(child))
                            return true;
                    }
                    return false;

                case BoundIfStatement ifStatement:
                    return ContainsDefaultLabel(ifStatement.ThenStatement) ||
                           (ifStatement.ElseStatement is not null &&
                            ContainsDefaultLabel(ifStatement.ElseStatement));

                case BoundWhileStatement whileStatement:
                    return ContainsDefaultLabel(whileStatement.Statement);

                case BoundDoStatement doStatement:
                    return ContainsDefaultLabel(doStatement.Statement);

                case BoundForStatement forStatement:
                    return ContainsDefaultLabel(forStatement.Statement);

                case BoundLabelStatement labelStatement:
                    return ContainsDefaultLabel(labelStatement.Statement);

                case BoundCaseStatement caseStatement:
                    return ContainsDefaultLabel(caseStatement.Statement);

                case BoundSwitchStatement:
                    return false;

                default:
                    return false;
            }
        }

        private void ReportUnreachable(BoundNode node)
        {
            if (_reportUnreachable)
                _reportWarning("Unreachable code.", SpanOf(node.Syntax));
        }
    }

    // Diagnostics

    private void Report(string message, TextSpan span)
        => _diagnostics.Add(SemanticDiagnostic.Error(message, span));

    private void ReportWarning(string message, TextSpan span)
        => _diagnostics.Add(SemanticDiagnostic.Warning(message, span));

    private QualifiedType ErrorType => new QualifiedType(CErrorType.Instance);

    private static TextSpan SpanOf(SyntaxNode? node)
    {
        switch (node)
        {
            case TranslationUnitSyntax translationUnit:
                return translationUnit.EndOfFileToken.Span;

            case DeclarationSyntax declaration:
                if (declaration.Declarators.Length > 0)
                    return SpanOf(declaration.Declarators[0]);
                if (declaration.Specifiers.Length > 0)
                    return declaration.Specifiers[0].Span;
                return declaration.SemicolonToken.Span;

            case FunctionDefinitionSyntax functionDefinition:
                return functionDefinition.Declarator.Identifier?.Span ?? SpanOf(functionDefinition.Declarator);

            case StaticAssertDeclarationSyntax staticAssert:
                return staticAssert.StaticAssertKeyword.Span;

            case InitDeclaratorSyntax initDeclarator:
                return initDeclarator.Declarator.Identifier?.Span ?? SpanOf(initDeclarator.Declarator);

            case DeclaratorSyntax declarator:
                if (declarator.Identifier.HasValue)
                    return declarator.Identifier.Value.Span;
                if (declarator.Tokens.Length > 0)
                    return declarator.Tokens[0].Span;
                return new TextSpan(0, 0);

            case CompoundStatementSyntax compound:
                return compound.OpenBraceToken.Span;

            case IfStatementSyntax ifStatement:
                return ifStatement.IfKeyword.Span;

            case SwitchStatementSyntax switchStatement:
                return switchStatement.SwitchKeyword.Span;

            case WhileStatementSyntax whileStatement:
                return whileStatement.WhileKeyword.Span;

            case DoStatementSyntax doStatement:
                return doStatement.DoKeyword.Span;

            case ForStatementSyntax forStatement:
                return forStatement.ForKeyword.Span;

            case BreakStatementSyntax breakStatement:
                return breakStatement.BreakKeyword.Span;

            case ContinueStatementSyntax continueStatement:
                return continueStatement.ContinueKeyword.Span;

            case GotoStatementSyntax gotoStatement:
                return gotoStatement.GotoKeyword.Span;

            case IndirectGotoStatementSyntax indirectGoto:
                return indirectGoto.GotoKeyword.Span;

            case LabelStatementSyntax labelStatement:
                return labelStatement.IdentifierToken.Span;

            case CaseStatementSyntax caseStatement:
                return caseStatement.CaseKeyword.Span;

            case DefaultStatementSyntax defaultStatement:
                return defaultStatement.DefaultKeyword.Span;

            case ReturnStatementSyntax returnStatement:
                return returnStatement.ReturnKeyword.Span;

            case ExpressionStatementSyntax expressionStatement:
                return expressionStatement.Expression is null
                    ? expressionStatement.SemicolonToken.Span
                    : SpanOf(expressionStatement.Expression);

            case AsmStatementSyntax asmStatement:
                return asmStatement.AsmKeyword.Span;

            case LiteralExpressionSyntax literal:
                return literal.LiteralToken.Span;

            case NameExpressionSyntax name:
                return name.IdentifierToken.Span;

            case UnaryExpressionSyntax unary:
                return unary.OperatorToken.Span;

            case LabelAddressExpressionSyntax labelAddress:
                return labelAddress.OperatorToken.Span;

            case BinaryExpressionSyntax binary:
                return SpanOf(binary.Left);

            case AssignmentExpressionSyntax assignment:
                return SpanOf(assignment.Left);

            case ConditionalExpressionSyntax conditional:
                return SpanOf(conditional.Condition);

            case CastExpressionSyntax cast:
                return cast.OpenParenToken.Span;

            case SizeofExpressionSyntax sizeofExpression:
                return sizeofExpression.Keyword.Span;

            case OffsetofExpressionSyntax offsetof:
                return offsetof.Keyword.Span;

            case ParenthesizedExpressionSyntax parenthesized:
                return parenthesized.OpenParenToken.Span;

            case CompoundLiteralExpressionSyntax compoundLiteral:
                return compoundLiteral.OpenParenToken.Span;

            case GenericSelectionExpressionSyntax generic:
                return generic.GenericKeyword.Span;

            case GenericAssociationSyntax genericAssociation:
                return genericAssociation.DefaultKeyword?.Span ??
                       (genericAssociation.TypeNameTokens.Length > 0
                           ? genericAssociation.TypeNameTokens[0].Span
                           : genericAssociation.ColonToken.Span);

            case StatementExpressionSyntax statementExpression:
                return statementExpression.OpenParenToken.Span;

            case CallExpressionSyntax call:
                return SpanOf(call.Expression);

            case ElementAccessExpressionSyntax elementAccess:
                return SpanOf(elementAccess.Expression);

            case MemberAccessExpressionSyntax memberAccess:
                return SpanOf(memberAccess.Expression);

            case PostfixUnaryExpressionSyntax postfix:
                return SpanOf(postfix.Expression);

            case InvalidExpressionSyntax invalid:
                return invalid.Token.Span;

            default:
                return new TextSpan(0, 0);
        }
    }
}
