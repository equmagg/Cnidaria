using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Checks reachability and definite assignment, as in JLS 14.22 and chapter 16</summary>
///<remarks>Expects bound trees without errors</remarks>
internal sealed class FlowAnalysis
{
    ///<summary>Stores a set of variable numbers, variables without a number yet all share one answer</summary>
    private struct VariableSet
    {
        private ulong[] _words;
        private ulong _rest;

        public static VariableSet Empty => new() { _words = [] };
        public static VariableSet All => new() { _words = [], _rest = ulong.MaxValue };

        private readonly ulong GetWord(int index) => index < _words.Length ? _words[index] : _rest;
        public readonly bool Contains(int variable) => (GetWord(variable >> 6) >> (variable & 63) & 1) != 0;
        public readonly VariableSet Clone() => new() { _words = [.. _words], _rest = _rest };

        public void Add(int variable) => GetWritable(variable >> 6) |= 1UL << (variable & 63);
        public void Remove(int variable) => GetWritable(variable >> 6) &= ~(1UL << (variable & 63));

        private ref ulong GetWritable(int index)
        {
            Grow(index + 1);
            return ref _words[index];
        }

        private void Grow(int length)
        {
            int oldLength = _words.Length;
            if (length <= oldLength)
                return;

            Array.Resize(ref _words, length);
            Array.Fill(_words, _rest, oldLength, length - oldLength);
        }

        public void IntersectWith(VariableSet other)
        {
            Grow(other._words.Length);
            for (int i = 0; i < _words.Length; i++)
                _words[i] &= other.GetWord(i);
            _rest &= other._rest;
        }

        public void UnionWith(VariableSet other)
        {
            Grow(other._words.Length);
            for (int i = 0; i < _words.Length; i++)
                _words[i] |= other.GetWord(i);
            _rest |= other._rest;
        }

        public void ExceptWith(VariableSet other)
        {
            Grow(other._words.Length);
            for (int i = 0; i < _words.Length; i++)
                _words[i] &= ~other.GetWord(i);
            _rest &= ~other._rest;
        }

        public readonly bool SetEquals(VariableSet other)
        {
            for (int i = Math.Max(_words.Length, other._words.Length) - 1; i >= 0; i--)
            {
                if (GetWord(i) != other.GetWord(i))
                    return false;
            }

            return _rest == other._rest;
        }
    }

    ///<summary>Describes what is known at one point of the program</summary>
    private struct State
    {
        public bool IsAlive;
        ///<summary>The variables that every path has assigned, everything holds where no path leads</summary>
        public VariableSet Assigned;
        ///<summary>The variables that no path has assigned</summary>
        public VariableSet Unassigned;

        public readonly State Clone() => new() { IsAlive = IsAlive, Assigned = Assigned.Clone(), Unassigned = Unassigned.Clone() };

        public void MarkDead()
        {
            IsAlive = false;
            Assigned = VariableSet.All;
            Unassigned = VariableSet.All;
        }

        public void Merge(State other)
        {
            IsAlive |= other.IsAlive;
            Assigned.IntersectWith(other.Assigned);
            Unassigned.IntersectWith(other.Unassigned);
        }
    }

    private readonly BoundTypeBody _body;
    private readonly List<SemanticDiagnostic> _diagnostics;
    private readonly Dictionary<Symbol, int> _variables = new(ReferenceEqualityComparer.Instance);
    private int _variableCount;
    private int _blankFinalCount;
    private bool _isSilent;
    private State _state;
    // The states at jumps whose target is not reached yet, a return has no label
    private List<(LabelSymbol? Label, State State)> _pendingJumps = [];
    // Everything assigned since the start of the innermost try statement
    private VariableSet _assignedInTry = VariableSet.Empty;
    private ImmutableArray<SourceFieldSymbol> _fields = [];
    private VariableSet _assignedByInitializers = VariableSet.Empty;
    // The variables that lambda expressions and inner classes use, and the ones that change after they got their first value
    private readonly Dictionary<Symbol, SyntaxNode> _capturedVariables = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Symbol> _changedVariables = new(ReferenceEqualityComparer.Instance);
    private LambdaSymbol? _lambda;
    private SourceMethodSymbol? _method;

    private FlowAnalysis(BoundTypeBody body, List<SemanticDiagnostic> diagnostics)
    {
        _body = body;
        _diagnostics = diagnostics;
    }

    public static void Analyze(BoundTypeBody body, List<SemanticDiagnostic> diagnostics)
    {
        var analysis = new FlowAnalysis(body, diagnostics);
        analysis.AnalyzeStaticInitializers();
        analysis.AnalyzeInstanceInitializers();
        foreach (BoundMethodBody method in body.Methods)
            analysis.AnalyzeMethod(method);
    }

    private void Report(string id, string message, TextSpan position)
    {
        if (!_isSilent)
            _diagnostics.Add(new SemanticDiagnostic(id, message, _body.Type.SyntaxTree, position));
    }

    // Bodies

    private void Start(bool? staticFields)
    {
        _variables.Clear();
        _variableCount = 0;
        _blankFinalCount = 0;
        _pendingJumps = [];
        _assignedInTry = VariableSet.Empty;
        _state = new State { IsAlive = true, Assigned = VariableSet.Empty, Unassigned = VariableSet.Empty };
        _fields = staticFields is null
            ? []
            : [.. _body.Type.GetMembers().OfType<SourceFieldSymbol>().Where(f => f.IsBlankFinal && f.IsStatic == staticFields)];
        foreach (SourceFieldSymbol field in _fields)
            Declare(field, isBlankFinal: true);
    }

    private void AnalyzeStaticInitializers()
    {
        Start(staticFields: true);
        VisitInitializers(_body.StaticInitializers);
        foreach (SourceFieldSymbol field in _fields)
        {
            if (!_state.Assigned.Contains(_variables[field]))
                ReportUnassignedField(field, field.Identifier.Span);
        }
    }

    // The fields have the same numbers in every constructor, which uses the result
    private void AnalyzeInstanceInitializers()
    {
        Start(staticFields: false);
        bool isEarly = _body.Type.IsInitializedEarly;
        VisitInitializers(isEarly ? [.. _body.InstanceInitializers.Where(static i => i.BlockOpt is null)] : _body.InstanceInitializers);
        _assignedByInitializers = VariableSet.Empty;
        foreach (SourceFieldSymbol field in _fields)
        {
            if (_state.Assigned.Contains(_variables[field]))
                _assignedByInitializers.Add(_variables[field]);
            else if (_body.Type.IsEnumConstantBody)
                ReportUnassignedField(field, field.Identifier.Span);
        }

        if (!isEarly)
            return;

        // The blocks run after the constructor has assigned all fields
        AssignFields(_body.Type.Syntax, static _ => true);
        VisitInitializers([.. _body.InstanceInitializers.Where(static i => i.BlockOpt is not null)]);
    }

    private void AssignFields(SyntaxNode syntax, Func<int, bool> isAssigned)
    {
        foreach (SourceFieldSymbol field in _fields)
        {
            if (isAssigned(_variables[field]))
                Assign(field, isBlankFinal: true, syntax);
        }
    }

    private void VisitInitializers(ImmutableArray<BoundInitializer> initializers)
    {
        foreach (BoundInitializer initializer in initializers)
        {
            if (initializer.ValueOpt is not null)
                VisitExpression(initializer.ValueOpt);
            if (initializer.BlockOpt is null)
                continue;

            VisitBlock(initializer.BlockOpt);
            if (_state.IsAlive)
                continue;

            Report("CNJ_FLOW001", "An initializer must be able to complete normally.", new TextSpan(initializer.Syntax.Span.Start, 1));
            _state.IsAlive = true;
        }

        CheckCapturedVariables();
    }

    private void CheckCapturedVariables()
    {
        foreach ((Symbol variable, SyntaxNode use) in _capturedVariables)
        {
            if (_changedVariables.Contains(variable))
                ReportChangedVariable(variable, use.Span);
        }

        _capturedVariables.Clear();
        _changedVariables.Clear();
    }

    private void ReportChangedVariable(Symbol variable, TextSpan position)
        => Report("CNJ_LOCAL006", $"The variable '{variable.Name}' is used in a lambda expression or an inner class, so it can only be assigned once.", position);

    private void AnalyzeMethod(BoundMethodBody method)
    {
        _method = method.Method;
        bool isConstructor = method.Method.IsConstructor;
        Start(isConstructor ? false : null);
        if (isConstructor && _body.Type.IsInitializedEarly && !method.CallsOwnConstructor)
            AssignFields(method.Syntax, _assignedByInitializers.Contains);
        VisitBlock(method.Body);
        CheckCapturedVariables();

        TextSpan end = GetEnd(method.Method);
        if (!isConstructor)
        {
            if (_state.IsAlive && !TypeFacts.IsVoid(method.Method.ReturnType))
                Report("CNJ_FLOW002", $"'{method.Method.Name}' must return a value on all paths.", end);

            return;
        }

        foreach ((LabelSymbol? _, State state) in _pendingJumps)
            _state.Merge(state);
        if (!_state.IsAlive || method.Method.AssignsComponents)
            return;

        CheckAssignedFields(method.Method, end);
    }

    private static TextSpan GetEnd(SourceMethodSymbol method) => method.Body?.CloseBraceToken.Span ?? method.NameSpan;

    private void CheckAssignedFields(SourceMethodSymbol constructor, TextSpan position)
    {
        foreach (SourceFieldSymbol field in _fields)
        {
            if (!_state.Assigned.Contains(_variables[field]))
                ReportUnassignedField(field, constructor.Syntax is null ? field.Identifier.Span : position);
        }
    }

    private void ReportUnassignedField(SourceFieldSymbol field, TextSpan position)
        => Report("CNJ_FLOW003", $"The final field '{field.Name}' might not have been assigned.", position);

    // Variables

    // A repeated pass over a loop finds the variables of the first one
    private void Declare(Symbol variable, bool isBlankFinal)
    {
        if (!_variables.TryGetValue(variable, out int index))
        {
            index = _variableCount++;
            _variables.Add(variable, index);
            if (isBlankFinal)
                _blankFinalCount++;
        }

        _state.Assigned.Remove(index);
        _state.Unassigned.Add(index);
    }

    private void Read(Symbol variable, SyntaxNode syntax)
    {
        if (!_variables.TryGetValue(variable, out int index) || _state.Assigned.Contains(index))
            return;

        Report("CNJ_FLOW004", $"The variable '{variable.Name}' might not have been assigned.", syntax.Span);
        _state.Assigned.Add(index);
    }

    private void Assign(Symbol variable, bool isBlankFinal, SyntaxNode syntax)
    {
        if (!_variables.TryGetValue(variable, out int index))
            return;
        if (isBlankFinal && !_state.Unassigned.Contains(index))
        {
            if (variable is LocalVariableSymbol local && !local.IsFinal)
                ReportChangedVariable(variable, syntax.Span);
            else
                Report("CNJ_FLOW005", $"The final variable '{variable.Name}' might already have been assigned.", syntax.Span);
        }

        _state.Assigned.Add(index);
        _state.Unassigned.Remove(index);
        _assignedInTry.Add(index);
    }

    // Statements

    private void VisitStatements(ImmutableArray<BoundStatement> statements)
    {
        foreach (BoundStatement statement in statements)
            VisitStatement(statement);
    }

    private void VisitBlock(BoundBlockStatement block) => VisitStatements(block.Statements);

    private void VisitStatement(BoundStatement statement)
    {
        if (!_state.IsAlive)
        {
            // Nobody wrote the implicit constructor call at the end
            if (statement.Syntax is MemberDeclarationSyntax)
                return;

            Report("CNJ_FLOW006", "The statement cannot be reached.", statement.Syntax.Span);
            _state.IsAlive = true;
        }

        switch (statement)
        {
            case BoundEmptyStatement:
                break;
            case BoundLocalTypeStatement localType:
                ReadCapturedVariables(localType.Type);
                break;
            case BoundBlockStatement block:
                VisitBlock(block);
                break;
            case BoundLocalDeclarationStatement declaration:
                foreach (BoundLocalDeclaration local in declaration.Declarations)
                    VisitLocalDeclaration(local);
                break;
            case BoundExpressionStatement expression:
                VisitExpression(expression.Expression);
                break;
            case BoundIfStatement ifStatement:
                VisitIf(ifStatement);
                break;
            case BoundLoopStatement loop:
                VisitLoop(loop);
                break;
            case BoundLabeledStatement labeled:
                VisitStatement(labeled.Statement);
                ResolveJumps(labeled.BreakLabel);
                break;
            case BoundJumpStatement jump:
                Jump(jump.Label);
                break;
            case BoundYieldStatement yield:
                VisitExpression(yield.Value);
                Jump(yield.Label);
                break;
            case BoundReturnStatement returnStatement:
                if (returnStatement.ValueOpt is not null)
                    VisitExpression(returnStatement.ValueOpt);
                Jump(label: null);
                break;
            case BoundThrowStatement throwStatement:
                VisitExpression(throwStatement.Exception);
                _state.MarkDead();
                break;
            case BoundTryStatement tryStatement:
                VisitTry(tryStatement);
                break;
            case BoundSwitchStatement switchStatement:
                VisitSwitch(switchStatement.Selector, switchStatement.Sections, switchStatement.IsExhaustive, switchStatement.BreakLabel, expressionSyntax: null);
                break;
            default:
                throw new InvalidOperationException($"Unexpected statement: {statement.GetType().Name}");
        }
    }

    private static bool IsAssignedOnce(LocalVariableSymbol local) => local.StartsUnassigned && (local.IsFinal || local.IsCaptured);

    private void ReadCapturedVariables(SourceTypeSymbol type)
    {
        foreach ((Symbol variable, SyntaxNode use) in type.CapturedVariables)
        {
            Read(variable, use);
            _capturedVariables.TryAdd(variable, use);
        }
    }

    private void VisitLambda(BoundLambdaExpression lambda)
    {
        VisitExpression(lambda.ReceiverOpt);
        (State state, List<(LabelSymbol? Label, State State)> pendingJumps, LambdaSymbol? outer) = (_state.Clone(), _pendingJumps, _lambda);
        _pendingJumps = [];
        _lambda = lambda.Symbol;
        VisitBlock(lambda.Body);
        if (_state.IsAlive && !TypeFacts.IsVoid(lambda.Symbol.ReturnType))
            Report("CNJ_FLOW002", "The lambda expression must return a value on all paths.", (lambda.Body.Syntax as BlockSyntax)?.CloseBraceToken.Span ?? lambda.Syntax.Span);

        (_state, _pendingJumps, _lambda) = (state, pendingJumps, outer);
    }

    private void Capture(Symbol variable, SyntaxNode syntax)
    {
        if (_lambda is not null && variable.ContainingSymbol != _lambda)
            _capturedVariables.TryAdd(variable, syntax);
    }

    // The variable is in scope in its own initializer
    private void VisitLocalDeclaration(BoundLocalDeclaration declaration)
    {
        Declare(declaration.Local, IsAssignedOnce(declaration.Local));
        if (declaration.InitializerOpt is null)
            return;

        VisitExpression(declaration.InitializerOpt);
        Assign(declaration.Local, isBlankFinal: false, declaration.Syntax);
    }

    // Constant conditions do not make a branch unreachable
    private void VisitIf(BoundIfStatement statement)
    {
        VisitCondition(statement.Condition, out State whenTrue, out State whenFalse);
        _state = whenTrue;
        VisitStatement(statement.WhenTrue);
        if (statement.WhenFalseOpt is null)
        {
            _state.Merge(whenFalse);
            return;
        }

        State afterTrue = _state;
        _state = whenFalse;
        VisitStatement(statement.WhenFalseOpt);
        _state.Merge(afterTrue);
    }

    private void Jump(LabelSymbol? label)
    {
        _pendingJumps.Add((label, _state));
        _state.MarkDead();
    }

    private void ResolveJumps(LabelSymbol label)
    {
        for (int i = _pendingJumps.Count - 1; i >= 0; i--)
        {
            if (_pendingJumps[i].Label != label)
                continue;

            _state.Merge(_pendingJumps[i].State);
            _pendingJumps.RemoveAt(i);
        }
    }

    // A final variable must not be assigned again in the next iteration, so what the body assigns has to be known at its start
    private void VisitLoop(BoundLoopStatement loop)
    {
        if (loop is BoundForStatement forStatement)
            VisitStatements(forStatement.Initializers);
        else if (loop is BoundForEachStatement forEach)
            VisitExpression(forEach.Collection);

        State entry = _state;
        while (_blankFinalCount != 0)
        {
            bool wasSilent = _isSilent;
            int jumpCount = _pendingJumps.Count;
            _isSilent = true;
            _state = entry.Clone();
            State next = VisitIteration(loop);
            _isSilent = wasSilent;
            _pendingJumps.RemoveRange(jumpCount, _pendingJumps.Count - jumpCount);

            next.Unassigned.IntersectWith(entry.Unassigned);
            if (next.Unassigned.SetEquals(entry.Unassigned))
                break;

            entry.Unassigned = next.Unassigned;
        }

        _state = entry;
        VisitIteration(loop);
        ResolveJumps(loop.BreakLabel);
    }

    ///<summary>Visits the parts that a loop repeats and leaves the state at its regular end behind</summary>
    ///<returns>The state in which the next iteration starts</returns>
    private State VisitIteration(BoundLoopStatement loop)
    {
        BoundExpression? condition = loop switch
        {
            BoundWhileStatement whileStatement => whileStatement.Condition,
            BoundDoStatement doStatement => doStatement.Condition,
            BoundForStatement forStatement => forStatement.ConditionOpt,
            _ => null,
        };
        bool isAlwaysTrue = condition is null ? loop is BoundForStatement : IsConstant(condition, true);
        State end;
        if (loop is BoundDoStatement)
        {
            VisitStatement(loop.Body);
            ResolveJumps(loop.ContinueLabel);
            VisitCondition(condition!, out State repeat, out end);
            end.IsAlive &= !isAlwaysTrue;
            _state = end;
            return repeat;
        }

        if (condition is not null)
        {
            VisitCondition(condition, out State whenTrue, out end);
            _state = whenTrue;
            _state.IsAlive = !IsConstant(condition, false);
        }
        else
        {
            end = _state.Clone();
            if (isAlwaysTrue)
                end.MarkDead();
        }

        end.IsAlive = !isAlwaysTrue;
        VisitStatement(loop.Body);
        ResolveJumps(loop.ContinueLabel);
        if (loop is BoundForStatement incrementing)
        {
            foreach (BoundStatement incrementor in incrementing.Incrementors)
                VisitExpression(((BoundExpressionStatement)incrementor).Expression);
        }

        State next = _state;
        _state = end;
        return next;
    }

    internal static bool IsConstant(BoundExpression expression, bool value)
        => expression.ConstantValueOpt.HasValue && expression.ConstantValueOpt.Value is bool constant && constant == value;

    private void VisitTry(BoundTryStatement statement)
    {
        State entry = _state.Clone();
        VariableSet outerAssigned = _assignedInTry;
        List<(LabelSymbol? Label, State State)> outerJumps = _pendingJumps;
        _assignedInTry = VariableSet.Empty;
        _pendingJumps = [];
        VisitStatement(statement.Body);
        State end = _state;

        // An exception can come from any point of the body
        State afterException = entry.Clone();
        afterException.Unassigned.ExceptWith(_assignedInTry);
        foreach (BoundCatchClause clause in statement.Catches)
        {
            _state = afterException.Clone();
            VisitStatement(clause.Body);
            end.Merge(_state);
        }

        List<(LabelSymbol? Label, State State)> jumps = _pendingJumps;
        _pendingJumps = outerJumps;
        if (statement.FinallyOpt is null)
        {
            _state = end;
            _pendingJumps.AddRange(jumps);
        }
        else
        {
            _state = entry;
            _state.Unassigned.ExceptWith(_assignedInTry);
            VisitStatement(statement.FinallyOpt);
            // Otherwise the finally block replaces every other way out
            if (_state.IsAlive)
            {
                State afterFinally = _state;
                _state = AddFinally(end);
                foreach ((LabelSymbol? label, State state) in jumps)
                    _pendingJumps.Add((label, AddFinally(state)));

                State AddFinally(State state)
                {
                    state.Assigned.UnionWith(afterFinally.Assigned);
                    state.Unassigned.IntersectWith(afterFinally.Unassigned);
                    return state;
                }
            }
        }

        outerAssigned.UnionWith(_assignedInTry);
        _assignedInTry = outerAssigned;
    }

    ///<param name="expressionSyntax">Present for a switch expression, whose sections must all end with a result</param>
    private void VisitSwitch(
        BoundExpression selector, ImmutableArray<BoundSwitchSection> sections, bool isExhaustive, LabelSymbol endLabel, SwitchExpressionSyntax? expressionSyntax)
    {
        VisitExpression(selector);
        // A guard runs only after the tests before it, so it can assign nothing for sure
        foreach (BoundPatternCase patternCase in sections.SelectMany(static s => s.Cases).OfType<BoundPatternCase>())
        {
            State beforeGuard = _state.Clone();
            VisitExpression(patternCase.GuardOpt);
            _state = beforeGuard;
        }

        State entry = _state.Clone();
        int firstVariable = _variableCount;
        _state.MarkDead();
        foreach (BoundSwitchSection section in sections)
        {
            State start = entry.Clone();
            // The variables of earlier sections are in scope, but a jump to this section skips their initializers
            for (int variable = firstVariable; variable < _variableCount; variable++)
                start.Unassigned.Add(variable);

            start.Merge(_state);
            _state = start;
            VisitStatements(section.Statements);
            if (!section.IsRule)
                continue;

            if (expressionSyntax is null)
                Jump(endLabel);
            else if (_state.IsAlive)
            {
                Report("CNJ_FLOW007", "A rule of a switch expression must end with a result.", section.Statements[^1].Syntax.Span);
                _state.MarkDead();
            }
        }

        if (expressionSyntax is not null)
        {
            if (_state.IsAlive)
                Report("CNJ_FLOW007", "The last section of a switch expression must end with a result.", expressionSyntax.CloseBraceToken.Span);

            _state.MarkDead();
        }
        else if (!isExhaustive || sections.IsEmpty)
            _state.Merge(entry);

        ResolveJumps(endLabel);
    }

    // Expressions

    ///<summary>Visits a boolean expression and splits the state by its value</summary>
    private void VisitCondition(BoundExpression condition, out State whenTrue, out State whenFalse)
    {
        if (condition.ConstantValueOpt.HasValue)
        {
            // No path leads to the other value
            whenTrue = _state.Clone();
            whenFalse = _state.Clone();
            if (IsConstant(condition, true))
                whenFalse.MarkDead();
            else
                whenTrue.MarkDead();

            whenTrue.IsAlive = whenFalse.IsAlive = _state.IsAlive;
            return;
        }

        switch (condition)
        {
            case BoundUnaryExpression unary when unary.OperatorKind == BoundUnaryOperatorKind.LogicalNot:
                VisitCondition(unary.Operand, out whenFalse, out whenTrue);
                return;

            case BoundBinaryExpression binary when binary.OperatorKind == BoundBinaryOperatorKind.LogicalAnd:
                {
                    VisitCondition(binary.Left, out State leftTrue, out State leftFalse);
                    _state = leftTrue;
                    VisitCondition(binary.Right, out whenTrue, out whenFalse);
                    whenFalse.Merge(leftFalse);
                    return;
                }

            case BoundBinaryExpression binary when binary.OperatorKind == BoundBinaryOperatorKind.LogicalOr:
                {
                    VisitCondition(binary.Left, out State leftTrue, out State leftFalse);
                    _state = leftFalse;
                    VisitCondition(binary.Right, out whenTrue, out whenFalse);
                    whenTrue.Merge(leftTrue);
                    return;
                }

            case BoundConditionalExpression conditional when TypeFacts.IsBoolean(conditional.Type):
                {
                    VisitCondition(conditional.Condition, out State first, out State second);
                    _state = first;
                    VisitCondition(conditional.WhenTrue, out whenTrue, out whenFalse);
                    _state = second;
                    VisitCondition(conditional.WhenFalse, out State secondTrue, out State secondFalse);
                    whenTrue.Merge(secondTrue);
                    whenFalse.Merge(secondFalse);
                    return;
                }

            default:
                VisitExpression(condition);
                whenTrue = _state;
                whenFalse = _state.Clone();
                return;
        }
    }

    private void VisitExpression(BoundExpression? expression)
    {
        // A constant only uses variables with constant values
        if (expression is null || expression.ConstantValueOpt.HasValue)
            return;

        switch (expression)
        {
            case BoundLocalExpression local:
                Read(local.Local, local.Syntax);
                Capture(local.Local, local.Syntax);
                break;
            case BoundParameterExpression parameter:
                Capture(parameter.Parameter, parameter.Syntax);
                break;
            case BoundLambdaExpression lambda:
                VisitLambda(lambda);
                break;
            case BoundFieldExpression field:
                VisitExpression(field.ReceiverOpt);
                if (IsOwnField(field))
                    Read(field.Field, field.Syntax);
                break;
            case BoundPropertyExpression property:
                VisitExpression(property.ReceiverOpt);
                VisitExpressions(property.Arguments);
                break;
            case BoundAssignmentExpression assignment:
                VisitTargetParts(assignment.Target);
                VisitExpression(assignment.Value);
                AssignTarget(assignment.Target);
                break;
            case BoundCompoundAssignmentExpression compound:
                VisitExpression(compound.Target);
                VisitExpression(compound.Value);
                AssignTarget(compound.Target);
                break;
            case BoundIncrementExpression increment:
                VisitExpression(increment.Target);
                AssignTarget(increment.Target);
                break;
            case BoundUnaryExpression unary when unary.OperatorKind != BoundUnaryOperatorKind.LogicalNot:
                VisitExpression(unary.Operand);
                break;
            case BoundBinaryExpression binary when binary.OperatorKind is not (BoundBinaryOperatorKind.LogicalAnd or BoundBinaryOperatorKind.LogicalOr):
                VisitBinary(binary);
                break;
            case BoundUnaryExpression or BoundBinaryExpression:
                {
                    VisitCondition(expression, out State whenTrue, out State whenFalse);
                    _state = whenTrue;
                    _state.Merge(whenFalse);
                    break;
                }

            case BoundConditionalExpression conditional:
                {
                    VisitCondition(conditional.Condition, out State whenTrue, out State whenFalse);
                    _state = whenTrue;
                    VisitExpression(conditional.WhenTrue);
                    State afterTrue = _state;
                    _state = whenFalse;
                    VisitExpression(conditional.WhenFalse);
                    _state.Merge(afterTrue);
                    break;
                }

            case BoundSwitchExpression switchExpression:
                VisitSwitch(switchExpression.Selector, switchExpression.Sections, isExhaustive: true, switchExpression.YieldLabel, (SwitchExpressionSyntax)switchExpression.Syntax);
                // The code behind it is reported only if the statement itself cannot be reached
                _state.IsAlive = true;
                break;
            case BoundConversionExpression conversion:
                VisitExpression(conversion.Operand);
                break;
            case BoundInstanceOfExpression instanceOf:
                VisitExpression(instanceOf.Operand);
                break;
            case BoundArrayLengthExpression length:
                VisitExpression(length.Array);
                break;
            case BoundArrayAccessExpression access:
                VisitExpression(access.Array);
                VisitExpression(access.Index);
                break;
            case BoundArrayCreationExpression creation:
                VisitExpressions(creation.Sizes);
                if (!creation.Elements.IsDefault)
                    VisitExpressions(creation.Elements);
                break;
            case BoundObjectCreationExpression creation:
                VisitExpression(creation.OuterInstanceOpt);
                VisitExpressions(creation.Arguments);
                if (((NamedTypeSymbol)creation.Type).OriginalDefinition is SourceTypeSymbol anonymous && anonymous.IsAnonymous)
                    ReadCapturedVariables(anonymous);
                break;
            case BoundCallExpression call:
                VisitExpression(call.OuterInstanceOpt);
                VisitExpression(call.ReceiverOpt);
                VisitExpressions(call.Arguments);
                if (call.Method.IsConstructor)
                    VisitConstructorCall(call);
                break;
            case BoundLiteralExpression or BoundCapturedVariableExpression or BoundThisExpression or BoundSuperExpression:
                break;
            default:
                throw new InvalidOperationException($"Unexpected expression: {expression.GetType().Name}");
        }
    }

    private void VisitExpressions(ImmutableArray<BoundExpression> expressions)
    {
        foreach (BoundExpression expression in expressions)
            VisitExpression(expression);
    }

    // Long chains of operators nest on the left
    private void VisitBinary(BoundBinaryExpression binary)
    {
        Stack<BoundExpression> rightOperands = new();
        BoundExpression left = binary;
        while (left is BoundBinaryExpression nested && !nested.ConstantValueOpt.HasValue &&
            nested.OperatorKind is not (BoundBinaryOperatorKind.LogicalAnd or BoundBinaryOperatorKind.LogicalOr))
        {
            rightOperands.Push(nested.Right);
            left = nested.Left;
        }

        VisitExpression(left);
        while (rightOperands.TryPop(out BoundExpression? right))
            VisitExpression(right);
    }

    // Writing a variable does not read it, but an array and an object in front of it are read
    private void VisitTargetParts(BoundExpression target)
    {
        if (target is BoundArrayAccessExpression or BoundPropertyExpression)
            VisitExpression(target);
        else if (target is BoundFieldExpression field)
            VisitExpression(field.ReceiverOpt);
    }

    private void AssignTarget(BoundExpression target)
    {
        if (target is BoundParameterExpression parameter)
            _changedVariables.Add(parameter.Parameter);
        else if (target is BoundLocalExpression local)
        {
            if (!local.Local.StartsUnassigned)
                _changedVariables.Add(local.Local);

            Assign(local.Local, IsAssignedOnce(local.Local), target.Syntax);
        }
        else if (target is BoundFieldExpression field && IsOwnField(field))
            Assign(field.Field, isBlankFinal: true, target.Syntax);
        else if (((target as BoundFieldExpression)?.ReceiverOpt ?? (target as BoundPropertyExpression)?.ReceiverOpt) is BoundExpression receiver && receiver.Type.IsValueType)
            AssignTarget(receiver);
    }

    private bool IsOwnField(BoundFieldExpression field) => field.ReceiverOpt is null || field.ReceiverOpt is BoundThisExpression receiver && receiver.Definition == _body.Type;

    // The initializers run right after the constructor of the superclass, the other constructor of this class assigns all fields
    private void VisitConstructorCall(BoundCallExpression call)
    {
        if (call.ReceiverOpt is BoundThisExpression)
            AssignFields(call.Syntax, static _ => true);
        else if (!_body.Type.IsInitializedEarly)
            AssignFields(call.Syntax, _assignedByInitializers.Contains);
        else if (!_method!.AssignsComponents)
        {
            CheckAssignedFields(_method, call.Syntax is MemberDeclarationSyntax ? GetEnd(_method) : call.Syntax.Span);
            foreach (SourceFieldSymbol field in _fields)
                _state.Assigned.Add(_variables[field]);
        }
    }
}
