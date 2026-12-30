using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cpp;

internal sealed partial class Gimplifier
{
    // A switch tests longer ranges with comparisons instead of listing their values
    private const int MaxListedRange = 64;

    private void LowerStatement(BoundStatement statement)
    {
        switch (statement)
        {
            case BoundCompoundStatement compound:
                LowerScope(compound, () =>
                {
                    foreach (BoundStatement item in compound.Statements)
                        LowerStatement(item);
                });
                break;

            case BoundDeclarationStatement declarations:
                foreach (BoundVariableDeclaration declaration in declarations.Declarations)
                    LowerDeclaration(declaration);
                break;

            case BoundExpressionStatement expression:
                LowerFullExpression(() => LowerEffect(expression.Expression));
                break;

            case BoundIfStatement @if:
                LowerScope(@if, () => LowerIf(@if));
                break;

            case BoundSwitchStatement @switch:
                LowerScope(@switch, () => LowerSwitch(@switch));
                break;

            case BoundWhileStatement @while:
                LowerLoop(@while, @while.Condition, null, [], @while.Body);
                break;

            case BoundForStatement @for:
                LowerScope(@for, () =>
                {
                    if (@for.Initializer is not null)
                        LowerStatement(@for.Initializer);
                    LowerLoop(@for, @for.Condition, @for.Increment, [], @for.Body);
                });
                break;

            case BoundRangeForStatement range:
                LowerScope(range, () =>
                {
                    if (range.Initializer is not null)
                        LowerStatement(range.Initializer);
                    LowerDeclaration(range.Range);
                    LowerDeclaration(range.Begin);
                    LowerDeclaration(range.End);
                    LowerLoop(range, new BoundCondition(range.Syntax, null, range.Condition), range.Increment, range.Variables, range.Body);
                });
                break;

            case BoundDoStatement @do:
                LowerDo(@do);
                break;

            case BoundBreakStatement:
                LowerJump(_state.Breaks.Peek());
                break;

            case BoundContinueStatement:
                LowerJump(_state.Continues.Peek());
                break;

            case BoundGotoStatement @goto:
                LowerJump(new JumpTarget(GetLabel(@goto.Label), GetLabelDepth(@goto.Label)));
                break;

            case BoundLabelStatement label:
                StartBlock(GetLabel(label.Label));
                _state.LabelDepths[label.Label] = _state.Cleanups.Count;
                LowerStatement(label.Statement);
                break;

            case BoundCaseStatement @case:
                StartBlock(_state.CaseLabels[@case]);
                LowerStatement(@case.Statement);
                break;

            case BoundDefaultStatement @default:
                StartBlock(_state.CaseLabels[@default]);
                LowerStatement(@default.Statement);
                break;

            case BoundReturnStatement @return:
                LowerReturn(@return);
                break;

            case BoundTryStatement @try:
                _state.Scopes.Add(new OpenScope(@try, _state.Cleanups.Count));
                LowerTry(@try.Handlers, () => LowerStatement(@try.Block), isSubobject: false);
                _state.Scopes.RemoveAt(_state.Scopes.Count - 1);
                break;

            case BoundAsmStatement asm:
                LowerFullExpression(() => LowerAsm(asm));
                break;

            case BoundEmptyStatement:
                break;

            default:
                throw new LoweringException($"A statement of the kind '{statement.Kind}' cannot be lowered.", statement.Syntax);
        }
    }

    /// <summary>Lowers what lies in a scope and destroys its variables at the end</summary>
    private void LowerScope(BoundStatement owner, Action lower)
    {
        int depth = _state.Cleanups.Count;
        _state.Scopes.Add(new OpenScope(owner, depth));
        lower();
        _state.Scopes.RemoveAt(_state.Scopes.Count - 1);
        CloseCleanups(depth);
    }

    private void LowerJump(JumpTarget target)
    {
        EmitCleanups(target.Depth);
        Jump(target.Label);
    }

    // Labels

    private C.GimpleLabel GetLabel(LabelSymbol symbol)
    {
        if (!_state.Labels.TryGetValue(symbol, out C.GimpleLabel? label))
            _state.Labels.Add(symbol, label = new C.GimpleLabel(CreateLabel(symbol.Name).Name, new C.LabelSymbol(symbol.Name, null)));
        return label;
    }

    /// <summary>Gets how many cleanups stay open after a jump to a label</summary>
    private int GetLabelDepth(LabelSymbol label)
    {
        if (_state.LabelDepths.TryGetValue(label, out int depth))
            return depth;

        // A jump forward cannot pass the initialization of a variable, so all the target keeps is what its scopes hold now
        ImmutableHashSet<BoundStatement> scopes = _state.LabelScopes[label];
        int open = 0;
        while (open < _state.Scopes.Count && scopes.Contains(_state.Scopes[open].Owner))
            open++;
        return open == _state.Scopes.Count ? _state.Cleanups.Count : _state.Scopes[open].Depth;
    }

    private void CollectLabelScopes(BoundStatement statement, ImmutableHashSet<BoundStatement> scopes)
    {
        if (statement is BoundLabelStatement label)
            _state.LabelScopes[label.Label] = scopes;
        else if (statement is not (BoundCaseStatement or BoundDefaultStatement))
            scopes = scopes.Add(statement);
        foreach (BoundStatement child in GetChildren(statement))
            CollectLabelScopes(child, scopes);
    }

    internal static ImmutableArray<BoundStatement> GetChildren(BoundStatement statement) => statement switch
    {
        BoundCompoundStatement compound => compound.Statements,
        BoundIfStatement @if => @if.ElseStatement is BoundStatement other ? [@if.ThenStatement, other] : [@if.ThenStatement],
        BoundSwitchStatement @switch => [@switch.Body],
        BoundWhileStatement @while => [@while.Body],
        BoundDoStatement @do => [@do.Body],
        BoundForStatement @for => [@for.Body],
        BoundRangeForStatement range => [range.Body],
        BoundLabelStatement label => [label.Statement],
        BoundTryStatement @try => [@try.Block, .. @try.Handlers.Select(static handler => handler.Block)],
        BoundCaseStatement @case => [@case.Statement],
        BoundDefaultStatement @default => [@default.Statement],
        _ => [],
    };

    // Declarations

    private void LowerDeclaration(BoundVariableDeclaration declaration)
    {
        VariableSymbol variable = declaration.Variable;
        if (variable.StorageClass == StorageClass.Extern)
            return;
        if (!variable.IsAutomatic)
        {
            LowerStaticLocal(declaration);
            return;
        }

        var type = new C.QualifiedType(Translate(variable.Type.Type), variable.Type.IsVolatile ? C.TypeQualifiers.Volatile : C.TypeQualifiers.None);
        C.GimplePlace place = ReferenceEquals(variable, _state.ResultVariable)
            ? Dereference(_state.ResultAddress!, type)
            : CreateLocal(variable.Name, type, variable.Alignment);
        _state.Locals[variable] = place;
        if (declaration.Initializer is BoundExpression initializer)
        {
            int first = _state.Cleanups.Count;
            LowerFullExpression(() => InitializeObject(place, variable.Type, initializer));
            foreach (Cleanup extended in _state.Cleanups.Skip(first))
                extended.IsExtended = false;
        }

        AddDestruction(place, variable.Type.Type);
    }

    // Control flow

    private (C.GimpleLabel WhenTrue, C.GimpleLabel WhenFalse) LowerCondition(BoundCondition condition)
    {
        if (condition.Declaration is not null)
            LowerDeclaration(condition.Declaration);
        return LowerCondition(condition.Expression);
    }

    private void LowerIf(BoundIfStatement statement)
    {
        if (statement.Initializer is not null)
            LowerStatement(statement.Initializer);
        (C.GimpleLabel whenTrue, C.GimpleLabel whenFalse) = LowerCondition(statement.Condition);
        StartBlock(whenTrue);
        LowerSubstatement(statement.ThenStatement);
        if (statement.ElseStatement is null)
        {
            StartBlock(whenFalse);
            return;
        }

        C.GimpleLabel end = CreateLabel("if_end");
        Jump(end);
        StartBlock(whenFalse);
        LowerSubstatement(statement.ElseStatement);
        StartBlock(end);
    }

    // A substatement is a scope even without braces
    private void LowerSubstatement(BoundStatement statement)
    {
        if (statement is BoundCompoundStatement)
            LowerStatement(statement);
        else
            LowerScope(statement, () => LowerStatement(statement));
    }

    private void LowerLoop(BoundStatement owner, BoundCondition? condition, BoundExpression? increment, ImmutableArray<BoundVariableDeclaration> variables, BoundStatement body)
    {
        C.GimpleLabel head = CreateLabel("loop"), next = CreateLabel("loop_next"), end = CreateLabel("loop_end");
        int depth = _state.Cleanups.Count;
        StartBlock(head);

        // The variable of a condition is a new one in every round
        C.GimpleLabel? whenFalse = null;
        if (condition is not null)
        {
            (C.GimpleLabel whenTrue, whenFalse) = LowerCondition(condition);
            StartBlock(whenTrue);
        }

        int conditionDepth = _state.Cleanups.Count;
        _state.Breaks.Push(new JumpTarget(end, depth));
        _state.Continues.Push(new JumpTarget(next, conditionDepth));
        LowerScope(owner, () =>
        {
            foreach (BoundVariableDeclaration variable in variables)
                LowerDeclaration(variable);
            LowerSubstatement(body);
        });
        _state.Continues.Pop();
        _state.Breaks.Pop();

        StartBlock(next);
        if (increment is not null)
            LowerFullExpression(() => LowerEffect(increment));
        EmitCleanups(depth);
        Jump(head);
        if (whenFalse is not null)
        {
            StartBlock(whenFalse);
            EmitCleanups(depth);
        }

        _state.Cleanups.RemoveRange(depth, _state.Cleanups.Count - depth);
        StartBlock(end);
    }

    private void LowerDo(BoundDoStatement statement)
    {
        C.GimpleLabel head = CreateLabel("loop"), next = CreateLabel("loop_next"), end = CreateLabel("loop_end");
        int depth = _state.Cleanups.Count;
        StartBlock(head);
        _state.Breaks.Push(new JumpTarget(end, depth));
        _state.Continues.Push(new JumpTarget(next, depth));
        LowerScope(statement, () => LowerSubstatement(statement.Body));
        _state.Continues.Pop();
        _state.Breaks.Pop();
        StartBlock(next);
        (C.GimpleLabel whenTrue, C.GimpleLabel whenFalse) = LowerCondition(statement.Condition);
        StartBlock(whenTrue);
        Jump(head);
        StartBlock(whenFalse);
        StartBlock(end);
    }

    private void LowerSwitch(BoundSwitchStatement statement)
    {
        if (statement.Initializer is not null)
            LowerStatement(statement.Initializer);
        if (statement.Condition.Declaration is not null)
            LowerDeclaration(statement.Condition.Declaration);
        C.GimpleValue value = null!;
        LowerFullExpression(() => value = LowerValue(statement.Condition.Expression));

        C.GimpleLabel end = CreateLabel("switch_end");
        C.GimpleLabel defaultLabel = end;
        var cases = ImmutableArray.CreateBuilder<C.GimpleSwitchCase>();
        foreach (BoundStatement label in FindCases(statement.Body))
        {
            C.GimpleLabel target = CreateLabel(label is BoundCaseStatement ? "case" : "default");
            _state.CaseLabels.Add(label, target);
            if (label is not BoundCaseStatement @case)
                defaultLabel = target;
            else if (@case.UpperBound - @case.LowerBound >= MaxListedRange)
                LowerCaseRange(value, @case, target);
            else
                for (Int128 item = @case.LowerBound; item <= @case.UpperBound; item++)
                    cases.Add(new C.GimpleSwitchCase(CreateInteger(item, value.Type), target));
        }

        Emit(new C.GimpleSwitchStatement(value, cases.ToImmutable(), defaultLabel));
        _state.Breaks.Push(new JumpTarget(end, _state.Cleanups.Count));
        LowerSubstatement(statement.Body);
        _state.Breaks.Pop();
        StartBlock(end);
    }

    private void LowerCaseRange(C.GimpleValue value, BoundCaseStatement range, C.GimpleLabel target)
    {
        C.GimpleLabel upper = CreateLabel("case_upper"), end = CreateLabel("case_next");
        Emit(new C.GimpleCondStatement(C.GimpleTreeCode.GeExpr, value, CreateInteger(range.LowerBound, value.Type), upper, end));
        StartBlock(upper);
        Emit(new C.GimpleCondStatement(C.GimpleTreeCode.LeExpr, value, CreateInteger(range.UpperBound, value.Type), target, end));
        StartBlock(end);
    }

    /// <summary>Finds the labels that belong to a switch and not to one inside it</summary>
    private static IEnumerable<BoundStatement> FindCases(BoundStatement statement)
    {
        if (statement is BoundCaseStatement or BoundDefaultStatement)
            yield return statement;
        foreach (BoundStatement child in GetChildren(statement))
        {
            if (child is BoundSwitchStatement)
                continue;
            foreach (BoundStatement label in FindCases(child))
                yield return label;
        }
    }

    private void LowerReturn(BoundReturnStatement statement)
    {
        if (_state.ResultVariable is VariableSymbol variable)
        {
            // The variable is the result, so it outlives the function
            EmitCleanups(0, kept: _state.Locals[variable]);
            Emit(new C.GimpleReturnStatement(_state.Symbol, null));
            return;
        }

        C.GimpleValue? result = null;
        if (statement.Expression is BoundExpression expression)
            LowerFullExpression(() => result = LowerResult(expression));
        EmitCleanups(_state.Epilogue is null ? 0 : _state.EpilogueDepth);
        if (_state.Epilogue is null)
        {
            Emit(new C.GimpleReturnStatement(_state.Symbol, result));
            return;
        }

        Jump(_state.Epilogue);
    }

    private C.GimpleValue? LowerResult(BoundExpression expression)
    {
        QualifiedType type = _state.Function!.FunctionType.ReturnType;
        if (type.Type.IsVoid)
        {
            LowerEffect(expression);
            return null;
        }

        if (type.Type is ReferenceTypeSymbol)
            return AddressOf(LowerPlace(expression), WithoutQualifiers(Translate(type)));
        if (_state.ResultAddress is not null)
        {
            Initialize(Dereference(_state.ResultAddress, WithoutQualifiers(Translate(type))), expression);
            return null;
        }

        if (type.Type is not ClassSymbol)
            return Convert(LowerValue(expression), WithoutQualifiers(Translate(type)));

        C.GimplePlace result = CreateObject(type, "result");
        Initialize(result, expression);
        return result;
    }

    // Assembly

    private void LowerAsm(BoundAsmStatement statement)
    {
        var outputs = ImmutableArray.CreateBuilder<C.GimpleAsmOperand>(statement.Outputs.Length);
        var results = new List<(C.GimplePlace Target, C.GimpleTemporaryValue Value)>();
        foreach (BoundAsmOperand operand in statement.Outputs)
        {
            C.GimplePlace target = LowerPlace(operand.Expression);

            // A register output is stored by the frontend, which knows about bit-fields
            if (!IsInMemory(operand))
            {
                C.GimpleTemporaryValue value = CreateTemporary(target.Type);
                if (operand.IsReadWrite)
                    Store(value, Load(target));
                results.Add((target, value));
                target = value;
            }
            else
            {
                MarkAddressTaken(target);
            }

            outputs.Add(new C.GimpleAsmOperand(operand.Name, operand.Constraint, target, operand.IsReadWrite ? target : null, isOutput: true, operand.IsReadWrite, null));
        }

        var inputs = ImmutableArray.CreateBuilder<C.GimpleAsmOperand>(statement.Inputs.Length);
        foreach (BoundAsmOperand operand in statement.Inputs)
        {
            C.GimpleValue value = IsInMemory(operand) ? LowerPlace(operand.Expression) : LowerValue(operand.Expression);
            if (IsInMemory(operand))
                MarkAddressTaken(value);
            inputs.Add(new C.GimpleAsmOperand(operand.Name, operand.Constraint, null, value, isOutput: false, isReadWrite: false, null));
        }

        foreach (LabelSymbol label in statement.Labels)
        {
            if (GetLabelDepth(label) != _state.Cleanups.Count)
                throw new LoweringException($"Assembly jumps to '{label.Name}' out of the scope of objects that need destruction.", statement.Syntax);
        }

        bool isGoto = !statement.Labels.IsEmpty;
        Emit(new C.GimpleAsmStatement(
            statement.Text,
            statement.IsVolatile,
            statement.IsInline,
            isGoto,
            outputs.MoveToImmutable(),
            inputs.MoveToImmutable(),
            statement.Clobbers,
            [.. statement.Labels.Select(GetLabel)]));
        if (isGoto)
            StartBlock(CreateLabel("asm_fallthrough"));
        foreach ((C.GimplePlace target, C.GimpleTemporaryValue value) in results)
            Store(target, value);

        static bool IsInMemory(BoundAsmOperand operand)
            => C.InlineAsmConstraints.PreferredStorage(operand.Constraint, default) == C.InlineAsmOperandStorage.Memory;
    }
}
