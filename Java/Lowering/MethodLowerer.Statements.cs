using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

internal sealed partial class MethodLowerer
{
    ///<summary>Describes a try statement whose finally block can leave by a jump, which IL does not allow in a finally handler</summary>
    ///<remarks>The block becomes ordinary code, and everything that leaves the try statement goes through it</remarks>
    private sealed class InlinedFinally(LabelSymbol start, LocalSymbol exit)
    {
        public LabelSymbol Start { get; } = start;
        ///<summary>Holds the number of the exit to continue with, zero continues behind the statement</summary>
        public LocalSymbol Exit { get; } = exit;
        ///<summary>The targets of the exits, a return has none</summary>
        public List<LabelSymbol?> Targets { get; } = [];
    }

    private readonly List<InlinedFinally> _inlinedFinallies = [];
    // The number of inlined finally blocks around each label
    private readonly Dictionary<LabelSymbol, int> _labelDepths = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LabelSymbol, LocalSymbol> _switchResults = new(ReferenceEqualityComparer.Instance);
    private LocalSymbol? _returnValue;
    private int _switchExpressionDepth;

    private Cs.BoundBlockStatement LowerBlock(BoundStatement statement)
    {
        var statements = new List<Cs.BoundStatement>();
        LowerStatement(statement, statements);
        return _factory.Block([.. statements]);
    }

    private void LowerStatement(BoundStatement statement, List<Cs.BoundStatement> output)
    {
        switch (statement)
        {
            case BoundEmptyStatement or BoundLocalTypeStatement:
                break;
            case BoundBlockStatement block:
                foreach (BoundStatement child in block.Statements)
                    LowerStatement(child, output);
                break;
            case BoundLocalDeclarationStatement declaration:
                foreach (BoundLocalDeclaration local in declaration.Declarations)
                {
                    if (local.InitializerOpt is not null)
                        output.Add(_factory.Store(GetLocal(local.Local), LowerExpression(local.InitializerOpt)));
                }
                break;
            case BoundExpressionStatement expression:
                output.Add(_factory.Evaluate(expression.Expression switch
                {
                    BoundAssignmentExpression assignment => LowerAssignment(assignment, isValueUsed: false),
                    BoundCompoundAssignmentExpression assignment => LowerCompoundAssignment(assignment, isValueUsed: false),
                    BoundIncrementExpression increment => LowerIncrement(increment, isValueUsed: false),
                    _ => LowerUnchecked(expression.Expression),
                }));
                break;
            case BoundIfStatement ifStatement:
                LowerIf(ifStatement, output);
                break;
            case BoundWhileStatement loop:
                DeclareLabels(loop);
                output.Add(_factory.Label(loop.ContinueLabel));
                AddBranch(loop.Condition, loop.BreakLabel, jumpIfTrue: false, output);
                LowerStatement(loop.Body, output);
                output.Add(_factory.Goto(loop.ContinueLabel));
                output.Add(_factory.Label(loop.BreakLabel));
                break;
            case BoundDoStatement loop:
                DeclareLabels(loop);
                LabelSymbol start = NewLabel("do_start");
                output.Add(_factory.Label(start));
                LowerStatement(loop.Body, output);
                output.Add(_factory.Label(loop.ContinueLabel));
                AddBranch(loop.Condition, start, jumpIfTrue: true, output);
                output.Add(_factory.Label(loop.BreakLabel));
                break;
            case BoundForStatement loop:
                LowerFor(loop, output);
                break;
            case BoundForEachStatement loop:
                LowerForEach(loop, output);
                break;
            case BoundLabeledStatement labeled:
                _labelDepths[labeled.BreakLabel] = _inlinedFinallies.Count;
                LowerStatement(labeled.Statement, output);
                output.Add(_factory.Label(labeled.BreakLabel));
                break;
            case BoundJumpStatement jump:
                AddJump(jump.Label, output);
                break;
            case BoundYieldStatement yield:
                output.Add(_factory.Store(_switchResults[yield.Label], LowerExpression(yield.Value)));
                AddJump(yield.Label, output);
                break;
            case BoundReturnStatement returnStatement:
                AddReturn(returnStatement.ValueOpt is null ? null : _factory.Coerce(LowerExpression(returnStatement.ValueOpt), _method.ReturnType), output);
                break;
            case BoundThrowStatement throwStatement:
                output.Add(_factory.Throw(LowerExpression(throwStatement.Exception)));
                break;
            case BoundSwitchStatement switchStatement:
                _labelDepths[switchStatement.BreakLabel] = _inlinedFinallies.Count;
                LowerSwitch(switchStatement.Selector, switchStatement.Sections, switchStatement.IsExhaustive, switchStatement.BreakLabel, output);
                output.Add(_factory.Label(switchStatement.BreakLabel));
                break;
            case BoundTryStatement tryStatement:
                LowerTry(tryStatement, output);
                break;
            default:
                throw new InvalidOperationException($"Unexpected statement: {statement.GetType().Name}");
        }
    }

    // Conditions and jumps

    ///<summary>Jumps when a condition has the given value, and falls through otherwise</summary>
    private void AddBranch(BoundExpression condition, LabelSymbol target, bool jumpIfTrue, List<Cs.BoundStatement> output)
    {
        if (condition.ConstantValueOpt.HasValue)
        {
            if ((bool)condition.ConstantValueOpt.Value == jumpIfTrue)
                output.Add(_factory.Goto(target));

            return;
        }

        switch (condition)
        {
            case BoundUnaryExpression unary when unary.OperatorKind == BoundUnaryOperatorKind.LogicalNot:
                AddBranch(unary.Operand, target, !jumpIfTrue, output);
                break;
            case BoundBinaryExpression binary when binary.OperatorKind is BoundBinaryOperatorKind.LogicalAnd or BoundBinaryOperatorKind.LogicalOr:
                // One operand is enough to decide 'a || b' as true and 'a && b' as false
                if (binary.OperatorKind == BoundBinaryOperatorKind.LogicalOr == jumpIfTrue)
                {
                    AddBranch(binary.Left, target, jumpIfTrue, output);
                    AddBranch(binary.Right, target, jumpIfTrue, output);
                    break;
                }

                LabelSymbol skip = NewLabel("skip");
                AddBranch(binary.Left, skip, !jumpIfTrue, output);
                AddBranch(binary.Right, target, jumpIfTrue, output);
                output.Add(_factory.Label(skip));
                break;
            default:
                output.Add(_factory.GotoIf(LowerExpression(condition), target, jumpIfTrue));
                break;
        }
    }

    private void AddJump(LabelSymbol target, List<Cs.BoundStatement> output)
    {
        if (_labelDepths[target] == _inlinedFinallies.Count)
            output.Add(_factory.Goto(target));
        else
            AddExit(target, output);
    }

    private void AddReturn(Cs.BoundExpression? value, List<Cs.BoundStatement> output)
    {
        if (_inlinedFinallies.Count == 0)
        {
            output.Add(_factory.Return(value));
            return;
        }

        if (value is not null)
            output.Add(_factory.Store(_returnValue ??= NewLocal("result", _method.ReturnType), value));

        AddExit(target: null, output);
    }

    private void AddExit(LabelSymbol? target, List<Cs.BoundStatement> output)
    {
        InlinedFinally innermost = _inlinedFinallies[^1];
        int exit = innermost.Targets.IndexOf(target);
        if (exit < 0)
        {
            exit = innermost.Targets.Count;
            innermost.Targets.Add(target);
        }

        output.Add(_factory.Store(innermost.Exit, _factory.Int(exit + 1)));
        output.Add(_factory.Goto(innermost.Start));
    }

    private void LowerIf(BoundIfStatement statement, List<Cs.BoundStatement> output)
    {
        LabelSymbol end = NewLabel("if_end");
        LabelSymbol whenFalse = statement.WhenFalseOpt is null ? end : NewLabel("else");
        AddBranch(statement.Condition, whenFalse, jumpIfTrue: false, output);
        LowerStatement(statement.WhenTrue, output);
        if (statement.WhenFalseOpt is not null)
        {
            output.Add(_factory.Goto(end));
            output.Add(_factory.Label(whenFalse));
            LowerStatement(statement.WhenFalseOpt, output);
        }

        output.Add(_factory.Label(end));
    }

    // Loops

    private void DeclareLabels(BoundLoopStatement loop)
    {
        _labelDepths[loop.BreakLabel] = _inlinedFinallies.Count;
        _labelDepths[loop.ContinueLabel] = _inlinedFinallies.Count;
    }

    private void LowerFor(BoundForStatement loop, List<Cs.BoundStatement> output)
    {
        DeclareLabels(loop);
        foreach (BoundStatement initializer in loop.Initializers)
            LowerStatement(initializer, output);

        LabelSymbol check = NewLabel("for_check");
        output.Add(_factory.Label(check));
        if (loop.ConditionOpt is not null)
            AddBranch(loop.ConditionOpt, loop.BreakLabel, jumpIfTrue: false, output);
        LowerStatement(loop.Body, output);
        output.Add(_factory.Label(loop.ContinueLabel));
        foreach (BoundStatement incrementor in loop.Incrementors)
            LowerStatement(incrementor, output);
        output.Add(_factory.Goto(check));
        output.Add(_factory.Label(loop.BreakLabel));
    }

    private void LowerForEach(BoundForEachStatement loop, List<Cs.BoundStatement> output)
    {
        DeclareLabels(loop);
        if (loop.IterationOpt is not null)
        {
            LowerIteration(loop, loop.IterationOpt, output);
            return;
        }

        LocalSymbol array = NewLocal("array", Erase(loop.Collection.Type));
        LocalSymbol index = NewLocal("index", KnownTypes.Int);
        output.Add(_factory.Store(array, LowerExpression(loop.Collection)));
        output.Add(_factory.Store(index, _factory.Int(0)));

        LabelSymbol check = NewLabel("for_check");
        output.Add(_factory.Label(check));
        output.Add(_factory.GotoIf(
            _factory.Compare(BoundBinaryOperatorKind.LessThan, _factory.Local(index), _factory.ArrayLength(_factory.Local(array))), loop.BreakLabel, jumpIfTrue: false));
        Cs.BoundExpression element = _factory.Element(_factory.Local(array), _factory.Local(index));
        AddLoopVariable(loop, element, ((ArrayTypeSymbol)loop.Collection.Type).ElementType, output);
        LowerStatement(loop.Body, output);
        output.Add(_factory.Label(loop.ContinueLabel));
        output.Add(_factory.Store(index, _factory.Binary(BoundBinaryOperatorKind.Add, KnownTypes.Int, _factory.Local(index), _factory.Int(1))));
        output.Add(_factory.Goto(check));
        output.Add(_factory.Label(loop.BreakLabel));
    }

    private void AddLoopVariable(BoundForEachStatement loop, Cs.BoundExpression element, TypeSymbol elementType, List<Cs.BoundStatement> output)
    {
        LocalSymbol variable = GetLocal(loop.Variable);
        Cs.BoundExpression value = ApplyConversion(_factory.Coerce(element, Erase(elementType)), elementType, loop.ElementConversion, loop.Variable.Type);
        output.Add(_factory.Store(variable, _factory.Coerce(value, variable.Type)));
    }

    private void LowerIteration(BoundForEachStatement loop, IterationMethods methods, List<Cs.BoundStatement> output)
    {
        MethodSymbol iteratorMethod = Erasure.GetMethod(methods.Iterator);
        LocalSymbol iterator = NewLocal("iterator", iteratorMethod.ReturnType);
        Cs.BoundExpression collection = LowerUnchecked(loop.Collection);
        if (collection.Type is not TypeParameterSymbol)
            collection = _factory.Coerce(collection, (TypeSymbol)iteratorMethod.ContainingSymbol!);

        output.Add(_factory.Store(iterator, _factory.Call(collection, iteratorMethod)));
        output.Add(_factory.Label(loop.ContinueLabel));
        output.Add(_factory.GotoIf(_factory.Call(_factory.Local(iterator), Erasure.GetMethod(methods.HasNext)), loop.BreakLabel, jumpIfTrue: false));
        AddLoopVariable(loop, _factory.Call(_factory.Local(iterator), Erasure.GetMethod(methods.Next)), KnownTypes.Relations.ProjectUpwards(methods.Next.ReturnType), output);
        LowerStatement(loop.Body, output);
        output.Add(_factory.Goto(loop.ContinueLabel));
        output.Add(_factory.Label(loop.BreakLabel));
    }

    // Exceptions

    private static readonly string[] s_translatedExceptions =
    [
        "NullPointerException", "ArrayIndexOutOfBoundsException", "ArithmeticException", "ClassCastException", "ArrayStoreException",
        "NegativeArraySizeException",
    ];

    private void LowerTry(BoundTryStatement statement, List<Cs.BoundStatement> output)
    {
        _needsSpilling |= _switchExpressionDepth != 0;
        if (statement.FinallyOpt is null)
        {
            output.Add(_factory.Try(LowerBlock(statement.Body), LowerCatches(statement), finallyBody: null));
            return;
        }

        if (!JumpFinder.CanLeave(statement.FinallyOpt))
        {
            Cs.BoundBlockStatement finallyBody = LowerBlock(statement.FinallyOpt);
            output.Add(_factory.Try(LowerBlock(statement.Body), LowerCatches(statement), finallyBody));
            return;
        }

        var inlined = new InlinedFinally(NewLabel("finally"), NewLocal("exit", KnownTypes.Int));
        LocalSymbol pending = NewLocal("pending", KnownTypes.Throwable);
        LocalSymbol caught = NewLocal("caught", KnownTypes.Throwable);
        output.Add(_factory.Store(inlined.Exit, _factory.Int(0)));
        output.Add(_factory.Store(pending, _factory.Literal(KnownTypes.Throwable, null)));

        _inlinedFinallies.Add(inlined);
        Cs.BoundBlockStatement body = LowerBlock(statement.Body);
        if (!statement.Catches.IsEmpty)
            body = _factory.Block([_factory.Try(body, LowerCatches(statement), finallyBody: null)]);
        _inlinedFinallies.RemoveAt(_inlinedFinallies.Count - 1);

        Cs.BoundCatchBlock catchAll = _factory.Catch(KnownTypes.Throwable, caught, filter: null, _factory.Block([_factory.Store(pending, _factory.Local(caught))]));
        output.Add(_factory.Try(body, [catchAll], finallyBody: null));
        output.Add(_factory.Label(inlined.Start));
        LowerStatement(statement.FinallyOpt, output);

        LabelSymbol noException = NewLabel("no_exception");
        output.Add(_factory.GotoIf(_factory.IsNull(_factory.Local(pending)), noException, jumpIfTrue: true));
        output.Add(_factory.Throw(_factory.Local(pending)));
        output.Add(_factory.Label(noException));
        for (int i = 0; i < inlined.Targets.Count; i++)
        {
            LabelSymbol next = NewLabel("next_exit");
            output.Add(_factory.GotoIf(_factory.Compare(BoundBinaryOperatorKind.Equals, _factory.Local(inlined.Exit), _factory.Int(i + 1)), next, jumpIfTrue: false));
            if (inlined.Targets[i] is LabelSymbol target)
                AddJump(target, output);
            else
                AddReturn(_returnValue is null ? null : _factory.Local(_returnValue), output);
            output.Add(_factory.Label(next));
        }
    }

    private ImmutableArray<Cs.BoundCatchBlock> LowerCatches(BoundTryStatement statement) => [.. statement.Catches.Select(LowerCatch)];

    // The runtime throws its own exceptions, a handler for their Java counterparts tests the translated exception
    private Cs.BoundCatchBlock LowerCatch(BoundCatchClause clause)
    {
        LocalSymbol variable = GetLocal(clause.Variable);
        if (clause.ExceptionTypes.Length == 1 && !CanCatchTranslated(clause.ExceptionTypes[0]))
            return _factory.Catch(Erase(clause.ExceptionTypes[0]), variable, filter: null, LowerBlock(clause.Body));

        LocalSymbol caught = NewLocal("caught", KnownTypes.Throwable);
        Cs.BoundExpression translated = _factory.CallRuntime("Translate", _factory.Local(caught));
        Cs.BoundExpression? filter = null;
        if (!clause.ExceptionTypes.Contains(KnownTypes.Throwable))
        {
            foreach (TypeSymbol type in clause.ExceptionTypes)
            {
                Cs.BoundExpression test = _factory.IsType(translated, Erase(type));
                filter = filter is null ? test : _factory.Binary(BoundBinaryOperatorKind.LogicalOr, KnownTypes.Boolean, filter, test);
            }
        }

        var body = new List<Cs.BoundStatement> { _factory.Store(variable, _factory.Convert(translated, variable.Type, Cs.ConversionKind.ExplicitReference)) };
        LowerStatement(clause.Body, body);
        return _factory.Catch(KnownTypes.Throwable, caught, filter, _factory.Block([.. body]));
    }

    // A failed static initializer passes on any error
    private bool CanCatchTranslated(TypeSymbol type)
    {
        NamespaceSymbol javaLang = _compilation.FindNamespace("java.lang")!;
        TypeSymbol error = javaLang.GetTypeMembers("Error", 0)[0];
        return _compilation.Conversions.IsSubtype(type, error) || _compilation.Conversions.IsSubtype(error, type) ||
            s_translatedExceptions.Any(name => _compilation.Conversions.IsSubtype(javaLang.GetTypeMembers(name, 0)[0], type));
    }
}
