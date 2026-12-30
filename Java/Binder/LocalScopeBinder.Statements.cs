using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

internal sealed partial class LocalScopeBinder
{
    ///<summary>Describes a statement that 'break', 'continue' or 'yield' can leave</summary>
    private sealed class JumpTarget
    {
        public ImmutableArray<string> Names { get; init; } = [];
        public required LabelSymbol BreakLabel { get; init; }
        ///<summary>Present for a loop</summary>
        public LabelSymbol? ContinueLabel { get; init; }
        ///<summary>'break' without a name leaves a loop or a switch, but not any other labeled statement</summary>
        public bool IsLoopOrSwitch { get; init; }
        ///<summary>Present for a switch expression, which only 'yield' can leave</summary>
        public List<BoundYieldStatement>? Yields { get; init; }
        ///<summary>The type that the context of the switch expression needs</summary>
        public TypeSymbol? ResultTarget { get; set; }
    }

    private List<JumpTarget> _jumpTargets = [];
    // The names in front of the statement that is bound next
    private ImmutableArray<string> _pendingNames = [];

    private BoundStatement BindStatement(StatementSyntax syntax) => Record(syntax, BindStatementCore(syntax));

    private BoundStatement BindStatementCore(StatementSyntax syntax)
    {
        ImmutableArray<string> names = _pendingNames;
        _pendingNames = [];
        switch (syntax)
        {
            case BlockSyntax block:
                return BindBlock(block);
            case LocalDeclarationStatementSyntax declaration:
                return BindLocalDeclaration(syntax, declaration.Annotations, declaration.Modifiers, declaration.Declaration);
            case EmptyStatementSyntax:
                return new BoundEmptyStatement(syntax);
            case ExpressionStatementSyntax expression:
                return new BoundExpressionStatement(syntax, BindExpressionStatement(expression.Expression));
            case LabeledStatementSyntax labeled:
                return BindLabeled(labeled, names);
            case IfStatementSyntax ifStatement:
                {
                    BoundExpression condition = BindCondition(ifStatement.Condition);
                    PatternScope scope = GetPatternScope(ifStatement.Condition);
                    return new BoundIfStatement(
                        syntax,
                        condition,
                        BindEmbedded(ifStatement.Statement, scope.WhenTrue),
                        ifStatement.Else is null ? null : BindEmbedded(ifStatement.Else.Statement, scope.WhenFalse));
                }

            case WhileStatementSyntax whileStatement:
                {
                    BoundExpression condition = BindCondition(whileStatement.Condition);
                    BoundStatement body = BindLoopBody(whileStatement.Statement, GetPatternScope(whileStatement.Condition).WhenTrue, names, out JumpTarget target);
                    return new BoundWhileStatement(syntax, condition, body, target.BreakLabel, target.ContinueLabel!);
                }

            case DoStatementSyntax doStatement:
                {
                    BoundStatement body = BindLoopBody(doStatement.Statement, [], names, out JumpTarget target);
                    return new BoundDoStatement(syntax, body, BindCondition(doStatement.Condition), target.BreakLabel, target.ContinueLabel!);
                }

            case ForStatementSyntax forStatement:
                return BindFor(forStatement, names);
            case ForEachStatementSyntax forEach:
                return BindForEach(forEach, names);
            case SwitchStatementSyntax switchStatement:
                return BindSwitchStatement(switchStatement, names);
            case YieldStatementSyntax yield:
                return BindYield(yield);
            case ReturnStatementSyntax returnStatement:
                return BindReturn(returnStatement);
            case BreakStatementSyntax breakStatement:
                return BindJump(syntax, breakStatement.Label, isContinue: false);
            case ContinueStatementSyntax continueStatement:
                return BindJump(syntax, continueStatement.Label, isContinue: true);
            case ThrowStatementSyntax throwStatement:
                return new BoundThrowStatement(syntax, BindConverted(throwStatement.Expression, KnownTypes.Throwable));
            case TryStatementSyntax tryStatement:
                return BindTry(tryStatement);
            case LocalTypeDeclarationStatementSyntax localType:
                return BindLocalType(localType);
            case AssertStatementSyntax:
                ReportUnsupported("Assert statements", syntax.Span);
                return new BoundBadStatement(syntax);
            case SynchronizedStatementSyntax:
                ReportUnsupported("Synchronized statements", syntax.Span);
                return new BoundBadStatement(syntax);
            default:
                throw new InvalidOperationException($"Unexpected statement: {syntax.Kind}");
        }
    }

    private BoundBlockStatement BindBlock(BlockSyntax syntax)
    {
        int scope = _variables.Count;
        int typeScope = _localTypes.Count;
        ImmutableArray<BoundStatement> statements = BindStatements(syntax.Statements);
        _variables.RemoveRange(scope, _variables.Count - scope);
        _localTypes.RemoveRange(typeScope, _localTypes.Count - typeScope);
        return Record(syntax, new BoundBlockStatement(syntax, statements));
    }

    private ImmutableArray<BoundStatement> BindStatements(SyntaxList<StatementSyntax> syntax)
    {
        ImmutableArray<BoundStatement>.Builder statements = ImmutableArray.CreateBuilder<BoundStatement>(syntax.Count);
        foreach (StatementSyntax statement in syntax)
        {
            BoundStatement bound = BindStatement(statement);
            statements.Add(bound);
            _variables.AddRange(GetIntroducedVariables(bound));
        }

        return statements.MoveToImmutable();
    }

    private BoundStatement BindEmbedded(StatementSyntax syntax, ImmutableArray<LocalVariableSymbol> patternVariables)
    {
        int scope = _variables.Count;
        _variables.AddRange(patternVariables);
        BoundStatement statement = BindStatement(syntax);
        _variables.RemoveRange(scope, _variables.Count - scope);
        return statement;
    }

    // The only place where a call without a result can stand
    private BoundExpression BindExpressionStatement(ExpressionSyntax syntax)
    {
        BoundExpression expression = BindExpression(syntax);
        if (ReferenceEquals(syntax, _constructorCall))
            _isInPrologue = false;

        return expression;
    }

    // Local variables

    private BoundLocalDeclarationStatement BindLocalDeclaration(
        SyntaxNode syntax, SyntaxList<AnnotationSyntax> annotations, SyntaxTokenList modifiers, VariableDeclarationSyntax declaration)
    {
        bool isFinal = BindVariableModifiers(annotations, modifiers);
        TypeSymbol? type = BindVariableType(declaration.Type);
        if (type is null && declaration.Variables.Count > 1)
            Report("CNJ_LOCAL002", "'var' can only declare one variable.", declaration.Variables[1].Span);

        ImmutableArray<BoundLocalDeclaration>.Builder declarations = ImmutableArray.CreateBuilder<BoundLocalDeclaration>(declaration.Variables.Count);
        foreach (VariableDeclaratorSyntax variable in declaration.Variables)
            declarations.Add(BindVariable(variable, type, isFinal));

        return new BoundLocalDeclarationStatement(syntax, declarations.MoveToImmutable());
    }

    private bool BindVariableModifiers(SyntaxList<AnnotationSyntax> annotations, SyntaxTokenList modifiers)
    {
        BindAnnotations(annotations);
        bool isFinal = false;
        foreach (SyntaxToken modifier in modifiers)
        {
            if (modifier.Kind != SyntaxKind.FinalKeyword)
                Report("CNJ_MODIFIER001", $"The modifier '{modifier.GetText(File.SyntaxTree.Text)}' is not allowed here.", modifier.Span);
            else if (isFinal)
                Report("CNJ_MODIFIER002", "The modifier 'final' is repeated.", modifier.Span);

            isFinal |= modifier.Kind == SyntaxKind.FinalKeyword;
        }

        return isFinal;
    }

    ///<returns>Null for 'var'</returns>
    private TypeSymbol? BindVariableType(TypeSyntax syntax)
        => syntax is IdentifierNameSyntax name && name.Identifier.ContextualKind == SyntaxKind.VarKeyword ? null : BindType(syntax);

    private BoundLocalDeclaration BindVariable(VariableDeclaratorSyntax syntax, TypeSymbol? declaredType, bool isFinal)
    {
        SyntaxToken identifier = syntax.Identifier;
        TypeSymbol type = declaredType is null ? BoundBadExpression.ErrorType : CreateArrayType(declaredType, syntax.RankSpecifiers.Count);
        var local = new LocalVariableSymbol(identifier.ValueText ?? "", _owner, type, isFinal, syntax) { StartsUnassigned = syntax.Initializer is null };
        DeclareVariable(local, identifier);
        if (syntax.Initializer is null)
        {
            if (declaredType is null)
                Report("CNJ_LOCAL003", $"The type of '{local.Name}' cannot be inferred without an initializer.", identifier.Span);
            else if (identifier.Kind == SyntaxKind.UnderscoreKeyword)
                Report("CNJ_LOCAL004", "A variable without a name must have an initializer.", identifier.Span);

            return new BoundLocalDeclaration(syntax, local, initializer: null);
        }

        ExpressionSyntax initializer = syntax.Initializer.Value;
        BoundExpression value;
        if (declaredType is not null)
            value = BindInitializerValue(initializer, type);
        else if (syntax.RankSpecifiers.Count != 0 || initializer is ArrayInitializerExpressionSyntax)
        {
            Report("CNJ_LOCAL003", $"The type of the array '{local.Name}' must be written.", identifier.Span);
            value = Bad(initializer);
        }
        else
        {
            LocalVariableSymbol? outer = _localWithoutType;
            _localWithoutType = local;
            value = BindValue(initializer);
            _localWithoutType = outer;
            if (TypeFacts.IsNull(value.Type))
            {
                Report("CNJ_LOCAL003", $"The type of '{local.Name}' cannot be inferred from 'null'.", initializer.Span);
                value = Bad(initializer);
            }

            local.Type = Relations.ProjectUpwards(value.Type);
        }

        if (isFinal && (TypeFacts.IsPrimitive(local.Type) || TypeFacts.IsString(local.Type)))
            local.ConstantValueOpt = value.ConstantValueOpt;

        return new BoundLocalDeclaration(syntax, local, value);
    }

    // Loops and jumps

    private LabelSymbol CreateLabel(string name) => new(name, _owner);

    private BoundStatement BindLoopBody(
        StatementSyntax syntax, ImmutableArray<LocalVariableSymbol> patternVariables, ImmutableArray<string> names, out JumpTarget target)
    {
        target = new JumpTarget { Names = names, BreakLabel = CreateLabel("break"), ContinueLabel = CreateLabel("continue"), IsLoopOrSwitch = true };
        _jumpTargets.Add(target);
        BoundStatement body = BindEmbedded(syntax, patternVariables);
        _jumpTargets.RemoveAt(_jumpTargets.Count - 1);
        return body;
    }

    private BoundForStatement BindFor(ForStatementSyntax syntax, ImmutableArray<string> names)
    {
        int scope = _variables.Count;
        ImmutableArray<BoundStatement> initializers = syntax.Declaration is null
            ? BindExpressionStatements(syntax.Initializers)
            : [BindLocalDeclaration(syntax.Declaration, syntax.Annotations, syntax.Modifiers, syntax.Declaration)];
        BoundExpression? condition = syntax.Condition is null ? null : BindCondition(syntax.Condition);
        ImmutableArray<LocalVariableSymbol> patternVariables = syntax.Condition is null ? [] : GetPatternScope(syntax.Condition).WhenTrue;
        int bodyScope = _variables.Count;
        _variables.AddRange(patternVariables);
        ImmutableArray<BoundStatement> incrementors = BindExpressionStatements(syntax.Incrementors);
        _variables.RemoveRange(bodyScope, _variables.Count - bodyScope);
        BoundStatement body = BindLoopBody(syntax.Statement, patternVariables, names, out JumpTarget target);
        _variables.RemoveRange(scope, _variables.Count - scope);
        return new BoundForStatement(syntax, initializers, condition, incrementors, body, target.BreakLabel, target.ContinueLabel!);
    }

    private ImmutableArray<BoundStatement> BindExpressionStatements(SeparatedSyntaxList<ExpressionSyntax> syntax)
        => [.. syntax.Select(e => new BoundExpressionStatement(e, BindExpressionStatement(e)))];

    private BoundStatement BindForEach(ForEachStatementSyntax syntax, ImmutableArray<string> names)
    {
        bool isFinal = BindVariableModifiers(syntax.Annotations, syntax.Modifiers);
        TypeSymbol? type = BindVariableType(syntax.Type);
        BoundExpression collection = BindValue(syntax.Expression);
        TypeSymbol elementType = BoundBadExpression.ErrorType;
        IterationMethods? iteration = null;
        if (collection.Type is ArrayTypeSymbol arrayType)
            elementType = arrayType.ElementType;
        else if (!collection.HasErrors)
        {
            iteration = TypeFacts.IsNull(collection.Type) ? null : FindIteration(collection.Type);
            if (iteration is null)
                Report("CNJ_STMT001", $"A for loop cannot iterate over '{TypeFacts.Display(collection.Type)}'.", syntax.Expression.Span);
            else
                elementType = Relations.ProjectUpwards(iteration.Next.ReturnType);
        }

        type = type is null ? elementType : CreateArrayType(type, syntax.Variable.RankSpecifiers.Count);
        var elementConversion = new Conversion(ConversionKind.Identity);
        if (!TypeFacts.IsError(elementType) && !TypeFacts.IsError(type))
        {
            elementConversion = Conversions.Classify(elementType, type, allowBoxing: true);
            if (!elementConversion.Exists)
                ReportNoConversion(elementType, type, syntax.Expression.Span);
        }

        int scope = _variables.Count;
        SyntaxToken identifier = syntax.Variable.Identifier;
        var variable = new LocalVariableSymbol(identifier.ValueText ?? "", _owner, type, isFinal, syntax.Variable);
        DeclareVariable(variable, identifier);
        BoundStatement body = BindLoopBody(syntax.Statement, [], names, out JumpTarget target);
        _variables.RemoveRange(scope, _variables.Count - scope);
        return new BoundForEachStatement(syntax, variable, collection, iteration, elementConversion, body, target.BreakLabel, target.ContinueLabel!);
    }

    private IterationMethods? FindIteration(TypeSymbol type)
    {
        if (Relations.AsSuper(Relations.Capture(type), KnownTypes.Iterable) is not NamedTypeSymbol iterable)
            return null;

        MethodSymbol iterator = FindMethod(iterable, "iterator");
        return new IterationMethods(iterator, FindMethod(iterator.ReturnType, "hasNext"), FindMethod(iterator.ReturnType, "next"));

        MethodSymbol FindMethod(TypeSymbol owner, string name) => MemberLookup.GetMembers((NamedTypeSymbol)owner, name).OfType<MethodSymbol>().First();
    }

    private BoundStatement BindLabeled(LabeledStatementSyntax syntax, ImmutableArray<string> names)
    {
        string name = syntax.Identifier.ValueText ?? "";
        if (names.Contains(name) || _jumpTargets.Any(t => t.Names.Contains(name)))
            Report("CNJ_STMT002", $"The label '{name}' is already declared.", syntax.Identifier.Span);

        names = names.Add(name);
        // A loop needs the names itself, because 'continue' can use them
        if (syntax.Statement is WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax or ForEachStatementSyntax or SwitchStatementSyntax or LabeledStatementSyntax)
        {
            _pendingNames = names;
            return BindStatement(syntax.Statement);
        }

        var target = new JumpTarget { Names = names, BreakLabel = CreateLabel(name) };
        _jumpTargets.Add(target);
        BoundStatement statement = BindEmbedded(syntax.Statement, []);
        _jumpTargets.RemoveAt(_jumpTargets.Count - 1);
        return new BoundLabeledStatement(syntax, statement, target.BreakLabel);
    }

    private BoundStatement BindJump(StatementSyntax syntax, SyntaxToken name, bool isContinue)
    {
        bool hasName = name.Kind != SyntaxKind.None;
        string keyword = isContinue ? "continue" : "break";
        for (int i = _jumpTargets.Count - 1; i >= 0; i--)
        {
            JumpTarget target = _jumpTargets[i];
            if (target.Yields is not null)
            {
                Report("CNJ_STMT003", $"'{keyword}' cannot leave a switch expression.", syntax.Span);
                return new BoundBadStatement(syntax);
            }

            if (hasName ? !target.Names.Contains(name.ValueText ?? "") : isContinue ? target.ContinueLabel is null : !target.IsLoopOrSwitch)
                continue;
            if (!isContinue)
                return new BoundJumpStatement(syntax, target.BreakLabel);
            if (target.ContinueLabel is not null)
                return new BoundJumpStatement(syntax, target.ContinueLabel);

            Report("CNJ_STMT004", $"'{name.ValueText}' is not the label of a loop.", name.Span);
            return new BoundBadStatement(syntax);
        }

        if (hasName)
            Report("CNJ_STMT005", $"The label '{name.ValueText}' does not exist here.", name.Span);
        else
            Report("CNJ_STMT006", isContinue ? "'continue' is only allowed in a loop." : "'break' is only allowed in a loop or a switch.", syntax.Span);

        return new BoundBadStatement(syntax);
    }

    private BoundStatement BindYield(YieldStatementSyntax syntax)
    {
        JumpTarget? target = _jumpTargets.FindLast(static t => t.Yields is not null);
        if (target is null)
        {
            Report("CNJ_STMT007", "'yield' is only allowed in a switch expression.", syntax.Span);
            BindValue(syntax.Expression);
            return new BoundBadStatement(syntax);
        }

        return AddYield(syntax, syntax.Expression, target);
    }

    private BoundReturnStatement BindReturn(ReturnStatementSyntax syntax)
    {
        if (_jumpTargets.Exists(static t => t.Yields is not null))
            Report("CNJ_STMT003", "'return' cannot leave a switch expression.", syntax.Span);

        if (_owner is not MethodSymbol method)
        {
            Report("CNJ_STMT008", "'return' is only allowed in a method.", syntax.Span);
            return new BoundReturnStatement(syntax, syntax.Expression is null ? null : BindValue(syntax.Expression));
        }

        if (_lambda is not null && _lambda.ReturnType is null)
        {
            if (syntax.Expression is null)
                return new BoundReturnStatement(syntax, value: null);

            BoundExpression result = BindArgument(syntax.Expression);
            _lambda.Results.Add(result);
            return new BoundReturnStatement(syntax, result);
        }

        if (method is SourceMethodSymbol source && source.AssignsComponents)
            Report("CNJ_CTOR008", "'return' is not allowed in a compact constructor.", syntax.Span);
        else if (_isInPrologue && _lambda is null)
            Report("CNJ_CTOR002", _constructorCall is null ? "'return' is not allowed here without a call of 'super()' before it." : "'return' is not allowed before the constructor call.", syntax.Span);
        if (syntax.Expression is null)
        {
            if (!TypeFacts.IsVoid(method.ReturnType) && !TypeFacts.IsError(method.ReturnType))
                Report("CNJ_STMT009", $"A value of type '{TypeFacts.Display(method.ReturnType)}' must be returned.", syntax.Span);

            return new BoundReturnStatement(syntax, value: null);
        }

        if (TypeFacts.IsVoid(method.ReturnType))
        {
            Report("CNJ_STMT010", "A method without a result cannot return a value.", syntax.Expression.Span);
            return new BoundReturnStatement(syntax, BindValue(syntax.Expression));
        }

        return new BoundReturnStatement(syntax, BindConverted(syntax.Expression, method.ReturnType));
    }

    // Exceptions

    private BoundStatement BindTry(TryStatementSyntax syntax)
    {
        if (syntax.ResourceList is not null)
        {
            ReportUnsupported("Try statements with resources", syntax.ResourceList.Span);
            return new BoundBadStatement(syntax);
        }

        BoundBlockStatement body = BindBlock(syntax.Block);
        List<TypeSymbol> caughtTypes = [];
        ImmutableArray<BoundCatchClause>.Builder catches = ImmutableArray.CreateBuilder<BoundCatchClause>(syntax.Catches.Count);
        foreach (CatchClauseSyntax catchSyntax in syntax.Catches)
            catches.Add(BindCatch(catchSyntax, caughtTypes));

        return new BoundTryStatement(syntax, body, catches.MoveToImmutable(), syntax.Finally is null ? null : BindBlock(syntax.Finally.Block));
    }

    private BoundCatchClause BindCatch(CatchClauseSyntax syntax, List<TypeSymbol> caughtTypes)
    {
        CatchDeclarationSyntax declaration = syntax.Declaration;
        bool isFinal = BindVariableModifiers(declaration.Annotations, declaration.Modifiers);
        TypeSyntax[] typeSyntaxes = declaration.Type is UnionTypeSyntax union ? [.. union.Types] : [declaration.Type];
        ImmutableArray<TypeSymbol>.Builder types = ImmutableArray.CreateBuilder<TypeSymbol>(typeSyntaxes.Length);
        foreach (TypeSyntax typeSyntax in typeSyntaxes)
        {
            TypeSymbol type = BindType(typeSyntax);
            if (TypeFacts.IsError(type))
                continue;
            if (!Conversions.IsSubtype(type, KnownTypes.Throwable))
                Report("CNJ_CONV001", $"'{TypeFacts.Display(type)}' cannot be converted to 'Throwable'.", typeSyntax.Span);
            else if (type is TypeParameterSymbol)
                Report("CNJ_STMT013", $"The type parameter '{TypeFacts.Display(type)}' cannot be caught, because it does not exist at run time.", typeSyntax.Span);
            else if (types.Any(t => Conversions.IsSubtype(t, type) || Conversions.IsSubtype(type, t)))
                Report("CNJ_STMT011", $"'{TypeFacts.Display(type)}' is related to another type of the same catch clause.", typeSyntax.Span);
            else if (caughtTypes.Any(t => Conversions.IsSubtype(type, t)))
                Report("CNJ_STMT012", $"'{TypeFacts.Display(type)}' has already been caught.", typeSyntax.Span);
            else
                types.Add(type);
        }

        caughtTypes.AddRange(types);
        TypeSymbol variableType = types.Count == 0 ? BoundBadExpression.ErrorType : Relations.GetLeastUpperBound(types);
        int scope = _variables.Count;
        var variable = new LocalVariableSymbol(declaration.Identifier.ValueText ?? "", _owner, variableType, isFinal || typeSyntaxes.Length > 1, declaration);
        DeclareVariable(variable, declaration.Identifier);
        BoundBlockStatement body = BindBlock(syntax.Block);
        _variables.RemoveRange(scope, _variables.Count - scope);
        return new BoundCatchClause(syntax, types.ToImmutable(), variable, body);
    }
}
