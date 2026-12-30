using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cpp;

internal sealed partial class Binder
{
    private Scope OpenBlock(SyntaxNode syntax, bool isHead = false)
    {
        _scope = new Scope(ScopeKind.Block, _scope) { IsHead = isHead };
        _data.Scopes[syntax] = _scope;
        return _scope;
    }

    private BoundCompoundStatement BindCompoundStatement(CompoundStatementSyntax syntax)
    {
        Scope previous = _scope;
        OpenBlock(syntax);
        var statements = ImmutableArray.CreateBuilder<BoundStatement>(syntax.Statements.Length);
        foreach (StatementSyntax statement in syntax.Statements)
            statements.Add(BindStatement(statement));
        _scope = previous;
        return new BoundCompoundStatement(syntax, statements.MoveToImmutable());
    }

    /// <summary>Binds a statement that is controlled by another one and so has a scope of its own</summary>
    private BoundStatement BindSubstatement(StatementSyntax syntax)
    {
        if (syntax is CompoundStatementSyntax compound)
            return BindCompoundStatement(compound);

        Scope previous = _scope;
        OpenBlock(syntax);
        BoundStatement statement = BindStatement(syntax);
        _scope = previous;
        return statement;
    }

    private BoundStatement BindLoopBody(StatementSyntax syntax)
    {
        _function!.LoopDepth++;
        BoundStatement body = BindSubstatement(syntax);
        _function.LoopDepth--;
        return body;
    }

    private BoundStatement BindStatement(StatementSyntax syntax)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        switch (syntax)
        {
            case CompoundStatementSyntax statement: return BindCompoundStatement(statement);
            case DeclarationStatementSyntax statement: return BindDeclarationStatement(statement, statement.Declaration);
            case AttributedStatementSyntax statement: return BindStatement(statement.Statement);
            case ExpressionStatementSyntax expression when expression.Expression is null: return new BoundEmptyStatement(syntax);
            case ExpressionStatementSyntax statement: return new BoundExpressionStatement(syntax, BindDiscardedExpression(statement.Expression!));
            case IfStatementSyntax statement: return BindIfStatement(statement);
            case IfConstevalStatementSyntax statement: return BindIfConstevalStatement(statement);
            case SwitchStatementSyntax statement: return BindSwitchStatement(statement);
            case WhileStatementSyntax statement: return BindWhileStatement(statement);
            case DoStatementSyntax statement: return new BoundDoStatement(syntax, BindLoopBody(statement.Statement), ConvertToCondition(BindExpression(statement.Condition), statement.Condition));
            case ForStatementSyntax statement: return BindForStatement(statement);
            case RangeForStatementSyntax statement: return BindRangeForStatement(statement);
            case BreakStatementSyntax: return BindBreakStatement(syntax);
            case ContinueStatementSyntax: return BindContinueStatement(syntax);
            case GotoStatementSyntax statement: return BindGotoStatement(statement);
            case ReturnStatementSyntax statement: return BindReturnStatement(statement);
            case LabelStatementSyntax statement: return BindLabelStatement(statement);
            case CaseStatementSyntax statement: return BindCaseStatement(statement);
            case DefaultStatementSyntax statement: return BindDefaultStatement(statement);
            case TryStatementSyntax statement: return new BoundTryStatement(syntax, BindTryBlock(statement.Block), BindHandlers(statement.Handlers));

            case IndirectGotoStatementSyntax:
                ReportUnsupported(syntax, "Label addresses are");
                break;
        }

        return new BoundErrorStatement(syntax);
    }

    private BoundStatement BindDeclarationStatement(StatementSyntax syntax, DeclarationSyntax declaration)
    {
        switch (declaration)
        {
            case SimpleDeclarationSyntax simple:
                return new BoundDeclarationStatement(syntax, BindSimpleDeclaration(simple));

            case AttributedDeclarationSyntax attributed:
                return BindDeclarationStatement(syntax, attributed.Declaration);

            case ExtensionDeclarationSyntax extension:
                return BindDeclarationStatement(syntax, extension.Declaration);

            case AsmDeclarationSyntax assembly:
                return BindAsm(assembly);

            default:
                BindCommonDeclaration(declaration);
                return new BoundEmptyStatement(syntax);
        }
    }

    // Assembly

    private BoundStatement BindAsm(AsmDeclarationSyntax syntax)
    {
        int errorCount = _diagnostics.Count;
        string text = GetAsmString(syntax.StringLiteralTokens, syntax);
        ImmutableArray<BoundAsmOperand> outputs = [.. syntax.OutputOperands.Select(operand => BindAsmOperand(operand, isOutput: true))];
        ImmutableArray<BoundAsmOperand> inputs = [.. syntax.InputOperands.Select(operand => BindAsmOperand(operand, isOutput: false))];
        ImmutableArray<string> clobbers = [.. syntax.Clobbers.Select(clobber => GetAsmString(clobber.StringLiteralTokens, syntax))];

        var labels = ImmutableArray.CreateBuilder<LabelSymbol>(syntax.GotoLabelTokens.Length);
        foreach (SyntaxToken token in syntax.GotoLabelTokens)
        {
            LabelSymbol label = GetLabel(token.Text);
            _function!.Gotos.Add((label, syntax, _function.Region));
            labels.Add(label);
        }

        bool isGoto = syntax.Qualifiers.Any(static token => token.Kind == SyntaxKind.GotoKeyword);
        if (isGoto && labels.Count == 0)
            Report(syntax, "Inline assembly 'goto' requires a label list.");
        else if (!isGoto && labels.Count != 0)
            Report(syntax, "Inline assembly label lists require the 'goto' qualifier.");
        if (_diagnostics.Count != errorCount)
            return new BoundErrorStatement(syntax);

        // Assembly without outputs is implicitly volatile
        return new BoundAsmStatement(
            syntax,
            text,
            outputs.IsEmpty || syntax.Qualifiers.Any(static token => token.Kind == SyntaxKind.VolatileKeyword),
            syntax.Qualifiers.Any(static token => token.Kind == SyntaxKind.InlineKeyword),
            outputs,
            inputs,
            clobbers,
            labels.ToImmutable());
    }

    private string GetAsmString(ImmutableArray<SyntaxToken> tokens, SyntaxNode syntax)
    {
        if (tokens.IsEmpty || tokens.Any(static token => token.Kind != SyntaxKind.StringLiteralToken || token.IsUserDefinedLiteral))
            Report(syntax, "Inline assembly requires ordinary string literals.");
        return GetStringValue(tokens);
    }

    private BoundAsmOperand BindAsmOperand(AsmOperandSyntax syntax, bool isOutput)
    {
        string constraint = GetAsmString(syntax.ConstraintLiteralTokens, syntax);
        BoundExpression expression = ResolveGroup(BindExpression(syntax.Expression));
        if (C.InlineAsmConstraints.IsOutput(constraint) != isOutput)
        {
            Report(syntax, isOutput
                ? "Inline assembly output constraints must start with '=' or '+'."
                : "Inline assembly input constraints cannot start with '=' or '+'.");
        }

        bool isInMemory = C.InlineAsmConstraints.PreferredStorage(constraint, default) == C.InlineAsmOperandStorage.Memory;
        if (isOutput)
        {
            if (!expression.HasErrors)
                CheckModifiable(syntax.Expression, expression);
        }
        else if (!isInMemory)
        {
            expression = ToRValue(expression);
        }
        else if (!expression.HasErrors && !expression.IsLValue)
        {
            Report(syntax.Expression, "An inline assembly operand in memory must be an lvalue.");
        }

        if (!expression.HasErrors)
            CheckAsmOperand(syntax, constraint, expression, isInMemory);
        return new BoundAsmOperand(syntax.NameToken?.Text, constraint, expression, C.InlineAsmConstraints.IsReadWrite(constraint));
    }

    private void CheckAsmOperand(AsmOperandSyntax syntax, string constraint, BoundExpression expression, bool isInMemory)
    {
        if (expression.IsBitField && isInMemory)
            Report(syntax.Expression, "A bit-field has no address.");
        if (expression.Type.Type.IsVoid || (!isInMemory && !expression.Type.Type.IsScalar))
            Report(syntax.Expression, $"A value of type '{expression.Type}' cannot be an inline assembly operand.");

        if (C.InlineAsmConstraints.ExplicitRegisterName(constraint) is not string name)
            return;

        C.BuiltinTypeKind kind = expression.Type.Type is BuiltinTypeSymbol builtin ? _facts.GetBackendKind(builtin.BuiltinKind) : C.BuiltinTypeKind.Long;
        C.LirRegisterClass registerClass = C.CAbi.PreferredLirRegisterClass(_facts.Target, C.TypeCatalog.Instance.Builtin(kind));
        if (!C.TargetRegisterInfo.TryParseExplicitRegister(_facts.Target, name, registerClass, out _))
            Report(syntax, $"Invalid or unsupported inline assembly explicit register constraint '{constraint}'.");
    }

    private BoundExpression BindDiscardedExpression(ExpressionSyntax syntax) => Discard(BindExpression(syntax));

    // A discarded object is still created and destroyed
    private BoundExpression Discard(BoundExpression expression)
    {
        expression = ResolveGroup(expression);
        return !expression.IsGLValue && !expression.HasErrors && GetElementType(expression.Type.Type) is ClassSymbol ? MakeTemporary(expression) : expression;
    }

    private BoundExpression ConvertToCondition(BoundExpression expression, SyntaxNode syntax) => ConvertToBool(expression, syntax);

    private BoundCondition BindCondition(SyntaxNode syntax, bool isSwitch)
    {
        BoundVariableDeclaration? declaration = null;
        BoundExpression value;
        if (syntax is ConditionDeclarationSyntax condition)
        {
            declaration = BindInitDeclarator(condition.Declarator, BindSpecifiers(condition.Specifiers));
            value = declaration is null ? new BoundErrorExpression(syntax) : MakeVariableExpression(null, declaration.Variable);
            if (declaration is not null && declaration.Initializer is null && !declaration.Variable.Type.Type.IsError && condition.Declarator.Initializer is null)
                Report(syntax, "The variable of a condition needs an initializer.");
        }
        else
        {
            value = BindExpression((ExpressionSyntax)syntax);
        }

        return new BoundCondition(syntax, declaration, isSwitch ? ConvertToSwitchValue(value, syntax) : ConvertToCondition(value, syntax));
    }

    private BoundExpression ConvertToSwitchValue(BoundExpression value, SyntaxNode syntax)
    {
        value = ToRValue(ConvertClassOperand(value, static type => type.IsInteger || type is EnumSymbol));
        if (value.HasErrors)
            return value;
        if (value.Type.Type is EnumSymbol enumeration && enumeration.IsScoped)
            return value;
        return value.Type.Type.IsIntegerOrUnscopedEnum
            ? Promote(value)
            : Error(syntax, $"A switch needs an integer or enumeration, not '{value.Type}'.");
    }

    private BoundIfStatement BindIfConstevalStatement(IfConstevalStatementSyntax syntax)
    {
        FunctionContext function = _function!;
        BoundExpression test = MakeConstantEvaluatedTest(syntax);
        if (syntax.BangToken is not null)
            test = new BoundUnaryExpression(syntax, UnaryOperatorKind.Not, test, TypeCatalog.Bool);
        BoundStatement thenStatement = BindBranch(syntax.ThenStatement, isImmediate: syntax.BangToken is null);
        BoundStatement? elseStatement = syntax.ElseStatement is null ? null : BindBranch(syntax.ElseStatement, isImmediate: syntax.BangToken is not null);
        return new BoundIfStatement(syntax, null, new BoundCondition(syntax, null, test), thenStatement, elseStatement);

        BoundStatement BindBranch(StatementSyntax branch, bool isImmediate)
        {
            bool wasImmediate = function.IsImmediate;
            function.IsImmediate |= isImmediate;
            BoundStatement statement = BindSubstatement(branch);
            function.IsImmediate = wasImmediate;
            return statement;
        }
    }

    private BoundIfStatement BindIfStatement(IfStatementSyntax syntax)
    {
        Scope previous = _scope;
        OpenBlock(syntax, isHead: true);
        BoundStatement? initializer = syntax.Initializer is null ? null : BindStatement(syntax.Initializer);
        BoundCondition condition = BindCondition(syntax.Condition, isSwitch: false);
        if (syntax.ConstexprKeyword is not null)
        {
            condition = new BoundCondition(condition.Syntax, condition.Declaration, EvaluateConstant(condition.Expression));
            if (!condition.Expression.HasErrors && condition.Expression.ConstantValue is null)
                Report(syntax.Condition, "Expected a constant expression.");
        }

        // The branch that is not taken need not make sense for the arguments of a template
        bool? isTaken = syntax.ConstexprKeyword is not null && _instantiated is not null && condition.Expression.ConstantValue is ConstantValue constant ? !constant.IsZero : null;
        BoundStatement thenStatement = isTaken == false ? new BoundEmptyStatement(syntax.ThenStatement) : BindSubstatement(syntax.ThenStatement);
        BoundStatement? elseStatement = syntax.ElseStatement is null || isTaken == true ? null : BindSubstatement(syntax.ElseStatement);
        _scope = previous;
        return new BoundIfStatement(syntax, initializer, condition, thenStatement, elseStatement);
    }

    private BoundWhileStatement BindWhileStatement(WhileStatementSyntax syntax)
    {
        Scope previous = _scope;
        OpenBlock(syntax, isHead: true);
        BoundCondition condition = BindCondition(syntax.Condition, isSwitch: false);
        BoundStatement body = BindLoopBody(syntax.Statement);
        _scope = previous;
        return new BoundWhileStatement(syntax, condition, body);
    }

    private BoundForStatement BindForStatement(ForStatementSyntax syntax)
    {
        Scope previous = _scope;
        OpenBlock(syntax, isHead: true);
        BoundStatement initializer = BindStatement(syntax.Initializer);
        BoundCondition? condition = syntax.Condition is null ? null : BindCondition(syntax.Condition, isSwitch: false);
        BoundExpression? increment = syntax.Increment is null ? null : BindDiscardedExpression(syntax.Increment);
        BoundStatement body = BindLoopBody(syntax.Statement);
        _scope = previous;
        return new BoundForStatement(syntax, initializer, condition, increment, body);
    }

    private BoundStatement BindRangeForStatement(RangeForStatementSyntax syntax)
    {
        Scope previous = _scope;
        OpenBlock(syntax, isHead: true);
        BoundStatement? initializer = syntax.Initializer is null ? null : BindStatement(syntax.Initializer);
        BoundStatement? loop = BindRangeFor(syntax, initializer);
        if (loop is null)
        {
            // The body is still worth looking at, though the variable has no type
            if (FindName(syntax.Declaration.Declarator.Declarator) is NameSyntax name)
                DeclareError(name);
            BindLoopBody(syntax.Statement);
        }

        _scope = previous;
        return loop ?? new BoundErrorStatement(syntax);
    }

    private BoundRangeForStatement? BindRangeFor(RangeForStatementSyntax syntax, BoundStatement? initializer)
    {
        BoundExpression value = ResolveGroup(BindInitializerValue(syntax.Range));
        if (value.HasErrors)
            return null;
        if (value is BoundList list)
        {
            if (DeduceInitializerList(syntax.Range, new QualifiedType(PlaceholderTypeSymbol.Auto), list) is not QualifiedType listType)
                return null;
            value = Initialize(listType, list, syntax.Range);
            if (value.HasErrors)
                return null;
        }

        BoundVariableDeclaration range = MakeHiddenVariable("__range", _types.ReferenceTo(value.Type, isRValue: !value.IsLValue), value);
        if (value is BoundConstruction)
            ExtendListLifetime(value, range.Variable);
        BoundExpression begin, end;
        if (value.Type.Type is ArrayTypeSymbol array)
        {
            if (array.Length is not long length)
            {
                Report(syntax.Range, "The array has no size.");
                return null;
            }

            begin = ToRValue(MakeVariableExpression(null, range.Variable));
            var count = new BoundLiteral(null, _facts.DifferenceType, ConstantValue.FromInteger(length));
            end = new BoundBinaryExpression(null, BinaryOperatorKind.PointerAdd, ToRValue(MakeVariableExpression(null, range.Variable)), count, begin.Type);
        }
        else
        {
            begin = BindRangeCall(syntax.Range, range.Variable, "begin");
            end = BindRangeCall(syntax.Range, range.Variable, "end");
        }

        if (begin.HasErrors || end.HasErrors)
            return null;

        BoundVariableDeclaration beginVariable = MakeIterator("__begin", begin);
        BoundVariableDeclaration endVariable = MakeIterator("__end", end);
        BoundExpression condition = BindBinary(syntax.Range, SyntaxKind.BangEqualsToken, MakeVariableExpression(null, beginVariable.Variable), MakeVariableExpression(null, endVariable.Variable));
        BoundExpression increment = Discard(BindIncrement(syntax.Range, MakeVariableExpression(null, beginVariable.Variable), isDecrement: false, isPostfix: false));
        BoundExpression element = BindDereference(syntax.Range, MakeVariableExpression(null, beginVariable.Variable));
        if (condition.HasErrors || increment.HasErrors || element.HasErrors)
            return null;

        SpecifierInfo specifiers = BindSpecifiers(syntax.Declaration.Specifiers);
        if (FindBinding(syntax.Declaration.Declarator.Declarator) is StructuredBindingDeclaratorSyntax binding)
            return MakeLoop(BindStructuredBinding(syntax.Declaration.Declarator, binding, specifiers, element));

        DeclaratorInfo info = BindDeclarator(syntax.Declaration.Declarator.Declarator, specifiers);
        if (info.HasErrors || info.Name is not IdentifierNameSyntax name)
            return null;

        QualifiedType? type = ContainsPlaceholder(info.Type) ? DeducePlaceholder(syntax.Declaration, info.Type, element, null) : info.Type;
        if (type is not QualifiedType variableType)
            return null;

        VariableSymbol variable = DeclareVariable(syntax.Declaration.Declarator, name.IdentifierToken.Text, variableType, specifiers);
        variable.IsDefined = true;
        BoundExpression? initial = FinishVariable(syntax.Declaration, variable, Initialize(variableType, element, syntax.Range));
        return MakeLoop([new BoundVariableDeclaration(syntax.Declaration, variable, initial)]);

        BoundRangeForStatement MakeLoop(ImmutableArray<BoundVariableDeclaration> variables) => new(
            syntax,
            initializer,
            range,
            beginVariable,
            endVariable,
            ConvertToCondition(condition, syntax.Range),
            increment,
            variables,
            BindLoopBody(syntax.Statement));

        BoundVariableDeclaration MakeIterator(string variableName, BoundExpression iterator)
        {
            QualifiedType iteratorType = _types.Unqualify(_types.Decay(iterator.Type));
            return MakeHiddenVariable(variableName, iteratorType, Initialize(iteratorType, iterator, syntax.Range));
        }
    }

    // The names a loop is defined with cannot be written in a program, so they stay out of the scope
    private BoundVariableDeclaration MakeHiddenVariable(string name, QualifiedType type, BoundExpression value)
    {
        var variable = new VariableSymbol(name, type) { ContainingSymbol = _function?.Function, IsDefined = true };
        BoundExpression initializer = type.Type.IsReference && !value.IsGLValue ? MakeTemporary(value) : value;
        return new BoundVariableDeclaration(null, variable, FinishVariable(value.Syntax!, variable, initializer));
    }

    private BoundExpression BindRangeCall(ExpressionSyntax syntax, VariableSymbol range, string name)
    {
        BoundExpression value = MakeVariableExpression(syntax, range);
        if (value.Type.Type is ClassSymbol @class)
        {
            EnsureComplete(@class, syntax);
            ImmutableArray<FunctionSymbol> members = [.. NameLookup.LookupMember(@class, name).OfType<FunctionSymbol>()];
            if (!members.IsEmpty)
                return BindGroupCall(syntax, new BoundOverloadGroup(syntax, name, members, value, isQualified: false), []);
        }

        ImmutableArray<BoundExpression> arguments = [value];
        return BindOverloadedCall(syntax, name, FindArgumentDependent(name, arguments), null, arguments);
    }

    private BoundStatement BindSwitchStatement(SwitchStatementSyntax syntax)
    {
        Scope previous = _scope;
        OpenBlock(syntax, isHead: true);
        BoundStatement? initializer = syntax.Initializer is null ? null : BindStatement(syntax.Initializer);
        BoundCondition condition = BindCondition(syntax.Condition, isSwitch: true);

        FunctionContext function = _function!;
        function.Switch = new SwitchContext(condition.Expression.Type.Type, function.Switch, function.Region);
        BoundStatement body = BindSubstatement(syntax.Statement);
        function.Switch = function.Switch.Parent;
        _scope = previous;
        return new BoundSwitchStatement(syntax, initializer, condition, body);
    }

    private BoundStatement BindCaseStatement(CaseStatementSyntax syntax)
    {
        SwitchContext? context = _function!.Switch;
        BoundExpression lower = BindConstantOperand(syntax.Expression);
        BoundExpression? upper = syntax.UpperBound is null ? null : BindConstantOperand(syntax.UpperBound);
        Int128? lowerBound = null, upperBound = null;
        if (context is null)
        {
            Report(syntax, "A case label belongs in a switch.");
        }
        else if (!ReferenceEquals(context.Region, _function.Region))
        {
            Report(syntax, JumpIntoRegion);
        }
        else if (!context.Type.IsError)
        {
            lowerBound = GetCaseValue(lower, syntax.Expression);
            upperBound = upper is null ? lowerBound : GetCaseValue(upper, syntax.UpperBound!);
        }

        if (lowerBound is Int128 first && upperBound is Int128 last)
        {
            if (first > last)
                Report(syntax, "The range is empty.");
            else if (context!.Cases.Exists(other => first <= other.Upper && other.Lower <= last))
                Report(syntax, "The value has a case label already.");
            context!.Cases.Add((first, last));
        }

        BoundStatement statement = syntax.Statement is null ? new BoundEmptyStatement(null) : BindStatement(syntax.Statement);
        return lowerBound is null || upperBound is null
            ? new BoundErrorStatement(syntax)
            : new BoundCaseStatement(syntax, lowerBound.Value, upperBound.Value, statement);

        Int128? GetCaseValue(BoundExpression value, ExpressionSyntax place)
        {
            if (value.HasErrors)
                return null;

            // The value tells whether the conversion narrows, and an object only has one after it
            value = EvaluateConstant(ConvertNarrowing(EvaluateConstant(value), new QualifiedType(context.Type), place));
            if (value.HasErrors)
                return null;
            if (value.ConstantValue is ConstantValue constant)
                return constant.Integer;

            Report(place, "Expected a constant expression.");
            return null;
        }
    }

    private BoundDefaultStatement BindDefaultStatement(DefaultStatementSyntax syntax)
    {
        SwitchContext? context = _function!.Switch;
        if (context is null)
            Report(syntax, "A default label belongs in a switch.");
        else if (!ReferenceEquals(context.Region, _function.Region))
            Report(syntax, JumpIntoRegion);
        else if (context.HasDefault)
            Report(syntax, "The switch has a default label already.");
        else
            context.HasDefault = true;
        return new BoundDefaultStatement(syntax, syntax.Statement is null ? new BoundEmptyStatement(null) : BindStatement(syntax.Statement));
    }

    private BoundBreakStatement BindBreakStatement(StatementSyntax syntax)
    {
        if (_function!.LoopDepth == 0 && _function.Switch is null)
            Report(syntax, "There is no loop or switch to leave.");
        return new BoundBreakStatement(syntax);
    }

    private BoundContinueStatement BindContinueStatement(StatementSyntax syntax)
    {
        if (_function!.LoopDepth == 0)
            Report(syntax, "There is no loop to continue.");
        return new BoundContinueStatement(syntax);
    }

    private LabelSymbol GetLabel(string name)
    {
        if (!_function!.Labels.TryGetValue(name, out LabelSymbol? label))
            _function.Labels.Add(name, label = new LabelSymbol(name) { ContainingSymbol = _function.Function });
        return label;
    }

    private BoundGotoStatement BindGotoStatement(GotoStatementSyntax syntax)
    {
        LabelSymbol label = GetLabel(syntax.IdentifierToken.Text);
        _function!.Gotos.Add((label, syntax, _function.Region));
        _data.References[syntax] = label;
        return new BoundGotoStatement(syntax, label);
    }

    private BoundLabelStatement BindLabelStatement(LabelStatementSyntax syntax)
    {
        LabelSymbol label = GetLabel(syntax.IdentifierToken.Text);
        if (label.IsDefined)
            Report(syntax, $"The label '{label.Name}' is already defined.");
        label.IsDefined = true;
        _function!.LabelRegions[label] = _function.Region;
        label.DeclaringSyntax ??= syntax;
        _data.Declarations[syntax] = label;
        return new BoundLabelStatement(syntax, label, syntax.Statement is null ? new BoundEmptyStatement(null) : BindStatement(syntax.Statement));
    }

    private BoundStatement BindReturnStatement(ReturnStatementSyntax syntax)
    {
        if (syntax.Keyword.Kind != SyntaxKind.ReturnKeyword)
        {
            ReportUnsupported(syntax, "Coroutines are");
            return new BoundErrorStatement(syntax);
        }

        FunctionContext context = _function!;
        QualifiedType type = context.Function.FunctionType.ReturnType;
        BoundExpression? value = syntax.Expression is null ? null : BindInitializerValue(syntax.Expression);
        if (ContainsPlaceholder(type))
        {
            if (value is not null)
                value = ResolveGroup(value);
            if (value?.HasErrors == true)
            {
                context.DeducedReturnType ??= TypeCatalog.Error;
                return new BoundErrorStatement(syntax);
            }

            QualifiedType? deduced = value switch
            {
                null => type.Type is PlaceholderTypeSymbol ? TypeCatalog.Void : null,
                BoundList => null,
                _ when value.Type.Type.IsVoid => type.Type is PlaceholderTypeSymbol ? TypeCatalog.Void : null,
                _ => DeducePlaceholder(syntax, type, value, syntax.Expression),
            };
            if (deduced is null)
            {
                if (value is null or BoundList || value.Type.Type.IsVoid)
                    Report(syntax, $"'{type}' cannot be deduced from this return statement.");
                context.DeducedReturnType ??= TypeCatalog.Error;
                return new BoundErrorStatement(syntax);
            }

            if (context.DeducedReturnType is QualifiedType previous && previous != deduced && !previous.Type.IsError)
                Report(syntax, $"The function returns '{previous}' elsewhere, not '{deduced}'.");
            context.DeducedReturnType ??= deduced;
            type = deduced.Value;
        }

        if (type.Type.IsError || value?.HasErrors == true)
            return new BoundErrorStatement(syntax);

        if (type.Type.IsVoid)
        {
            if (value is null || (value is not (BoundList or BoundOverloadGroup) && value.Type.Type.IsVoid))
                return new BoundReturnStatement(syntax, value);

            Report(syntax, "The function does not return a value.");
            return new BoundErrorStatement(syntax);
        }

        if (value is null)
        {
            Report(syntax, $"The function has to return a value of type '{type}'.");
            return new BoundErrorStatement(syntax);
        }

        // A local variable that is about to go away can be moved from
        if (value is BoundSymbolExpression name && IsMovableLocal(name))
            value = ToXValue(name);

        BoundExpression result = Initialize(type, value, syntax.Expression);
        if (type.Type.IsReference && FindTemporary(result) is not null)
            _diagnostics.Add(C.SemanticDiagnostic.Warning("The function returns a reference to a temporary object.", GetSpan(syntax.Expression)));
        return new BoundReturnStatement(syntax, result);
    }

    private static bool IsMovableLocal(BoundSymbolExpression name)
        => name.IsLValue && !name.Type.IsVolatile
            && (name.Symbol is ParameterSymbol || (name.Symbol is VariableSymbol variable && variable.IsAutomatic))
            && (name.Symbol.Type.Type is not ReferenceTypeSymbol reference || (reference.IsRValue && !reference.ReferredType.Type.IsFunction));

    // Exceptions

    private const string JumpIntoRegion = "A jump cannot enter a try block or a handler.";

    private BoundCompoundStatement BindTryBlock(CompoundStatementSyntax syntax)
    {
        Scope? outer = _function!.TryScope;
        _function.TryScope = _scope;
        BoundCompoundStatement block = BindProtectedBlock(syntax);
        _function.TryScope = outer;
        return block;
    }

    private BoundCompoundStatement BindProtectedBlock(CompoundStatementSyntax syntax)
    {
        ProtectedRegion? outer = _function!.Region;
        _function.Region = new ProtectedRegion(outer);
        BoundCompoundStatement block = BindCompoundStatement(syntax);
        _function.Region = outer;
        return block;
    }

    private static bool EntersRegion(ProtectedRegion? source, ProtectedRegion? target)
    {
        while (source is not null && !ReferenceEquals(source, target))
            source = source.Parent;
        return !ReferenceEquals(source, target);
    }

    private ImmutableArray<BoundCatchClause> BindHandlers(ImmutableArray<CatchClauseSyntax> syntax)
    {
        var handlers = ImmutableArray.CreateBuilder<BoundCatchClause>(syntax.Length);
        foreach (CatchClauseSyntax clause in syntax)
        {
            Scope previous = _scope;
            OpenBlock(clause, isHead: true);
            VariableSymbol? variable = null;
            BoundExpression? initializer = null;
            bool hasErrors = false;
            if (clause.Parameter is not null)
            {
                (variable, initializer) = BindHandlerVariable(clause.Parameter);
                hasErrors = variable is null;
            }
            else if (!ReferenceEquals(clause, syntax[^1]))
            {
                Report(clause, "The handler of every exception has to be the last one.");
            }

            BoundCompoundStatement block = BindProtectedBlock(clause.Block);
            _scope = previous;
            if (!hasErrors)
                handlers.Add(new BoundCatchClause(clause, variable, initializer, block));
        }

        return handlers.ToImmutable();
    }

    private (VariableSymbol? Variable, BoundExpression? Initializer) BindHandlerVariable(ParameterSyntax syntax)
    {
        ParameterSymbol? parameter = BindParameter(syntax, 0, out bool isVoid);
        if (isVoid)
            Report(syntax, "A handler cannot catch the type void.");
        if (parameter is null)
        {
            DeclareError(FindName(syntax.Declarator));
            return default;
        }

        var variable = new VariableSymbol(parameter.Name, parameter.Type) { ContainingSymbol = _function!.Function, DeclaringSyntax = syntax, IsDefined = true };
        Declare(syntax, variable);
        QualifiedType type = parameter.Type.Type is ReferenceTypeSymbol reference ? reference.ReferredType : parameter.Type;
        if (parameter.Type.Type is ReferenceTypeSymbol caught && caught.IsRValue)
            Report(syntax, "A handler cannot catch by rvalue reference.");
        if (!RequireThrowable(syntax, type))
            return default;

        BoundExpression initializer = Initialize(parameter.Type, new BoundExceptionObject(syntax, type), syntax);
        UseDestructor(syntax, parameter.Type);
        return initializer.HasErrors ? default : (variable, initializer);
    }

    // What a pointer points to has to be known too, since a handler can catch it as a pointer to a base class
    private bool RequireThrowable(SyntaxNode syntax, QualifiedType type)
        => RequireComplete(syntax, type)
            && (type.Type is not PointerTypeSymbol pointer || pointer.PointeeType.Type is not ClassSymbol || RequireDefined(syntax, pointer.PointeeType));

    private BoundExpression BindThrow(ThrowExpressionSyntax syntax)
    {
        _canThrow = true;
        if (syntax.Expression is null)
            return new BoundThrowExpression(syntax, null);

        BoundExpression value = ResolveGroup(BindExpression(syntax.Expression));
        if (value.HasErrors)
            return new BoundErrorExpression(syntax);

        QualifiedType type = _types.Unqualify(_types.Decay(value.Type));
        if (type.Type.IsVoid)
            return Error(syntax, "An exception cannot have the type void.");
        if (!RequireThrowable(syntax, type))
            return new BoundErrorExpression(syntax);

        if (value is BoundSymbolExpression name && IsMovableLocal(name) && IsLeftByThrow(name.Symbol))
            value = ToXValue(name);
        BoundExpression initializer = Initialize(type, value, syntax);
        UseDestructor(syntax, type);
        return initializer.HasErrors ? new BoundErrorExpression(syntax) : new BoundThrowExpression(syntax, initializer);
    }

    // The handlers of a try block can still use a variable declared in front of it
    private bool IsLeftByThrow(Symbol variable)
    {
        if (_function?.TryScope is not Scope end)
            return true;
        for (Scope? scope = _scope; scope is not null && !ReferenceEquals(scope, end); scope = scope.Parent)
        {
            if (scope.LookupLocal(variable.Name).Contains(variable))
                return true;
        }

        return false;
    }

    private static BoundTemporary? FindTemporary(BoundExpression expression)
    {
        while (true)
        {
            switch (expression)
            {
                case BoundTemporary temporary: return temporary;
                case BoundFieldAccess access when !access.Field.Type.Type.IsReference: expression = access.Receiver; break;
                case BoundMemberPointerAccess access: expression = access.Receiver; break;
                case BoundConversion conversion when conversion.Conversion == ConversionKind.DerivedToBase && conversion.IsGLValue: expression = conversion.Operand; break;
                default: return null;
            }
        }
    }
}
