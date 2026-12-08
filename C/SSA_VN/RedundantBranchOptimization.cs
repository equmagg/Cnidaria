using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Cnidaria.C;

internal static class RedundantBranchOptimization
{
    private const int MaxDominatingCompares = 128;
    private const int MaxDominatingMatches = 4;
    private const int MaxJoinJumps = 4;

    public static GimpleFunctionAnnotations Optimize(GimpleFunctionAnnotations function, TargetInfo target, SsaOptimizationOptions options,
        ValueNumberingOptions valueNumberingOptions)
    {
        if (!options.EnableBranchFolding || function.Problems.Length != 0)
            return function;

        var optimizer = new Optimizer(function, target, valueNumberingOptions);
        if (optimizer.HasStaleEdges())
            function = optimizer.Rebuild();

        for (var round = 0; round < options.MaxIterations; round++)
        {
            optimizer = new Optimizer(function, target, valueNumberingOptions);
            if (!optimizer.Run())
                break;
            function = optimizer.Rebuild();
        }

        return function;
    }

    private sealed class Optimizer
    {
        private readonly GimpleFunctionAnnotations _function;
        private readonly TargetInfo _target;
        private readonly ValueNumberingOptions _valueNumberingOptions;
        private readonly ValueRangeTable _constants;
        private readonly Dictionary<ControlFlowBlock, GimpleBlockAnnotations> _blocks = new();
        private readonly Dictionary<ControlFlowBlock, GimpleStatementAnnotations> _terminators = new();
        private readonly Dictionary<GimplePhi, Dictionary<ControlFlowBlock, GimpleValue>> _addedInputs = new();
        private readonly HashSet<ControlFlowBlock> _gainedPredecessors = new();
        private readonly HashSet<ControlFlowBlock> _bypassed = new();

        public Optimizer(GimpleFunctionAnnotations function, TargetInfo target, ValueNumberingOptions valueNumberingOptions)
        {
            _function = function;
            _target = target;
            _valueNumberingOptions = valueNumberingOptions;
            _constants = new ValueRangeTable(target, assertions: null);
            foreach (GimpleBlockAnnotations block in function.Blocks)
                _blocks[block.ControlFlowBlock] = block;
        }

        public bool Run()
        {
            foreach (ControlFlowBlock block in DominatorPostOrder())
            {
                if (TryGetBranch(block, out GimpleCondStatement branch) && !TryFormSwitch(block, branch) && !TryResolveFromDominators(block, branch))
                    ThreadThroughPhis(block, branch);
            }

            return _terminators.Count != 0;
        }

        private const int MinimumSwitchTests = 3;
        private const int MaximumRangeCases = 64;

        private readonly record struct CaseTest(GimpleName Subject, GimpleConstantValue? Value, long Low, ulong Width, GimpleLabel Target, GimpleLabel Next);

        // A target reached from several links takes one phi input from the switch, so the links have to agree on it
        private bool TryFormSwitch(ControlFlowBlock head, GimpleCondStatement branch)
        {
            if (!TryReadCaseTest(branch, out CaseTest first) || IsContinuedTest(head, first.Subject))
                return false;

            GimpleName subject = first.Subject;
            var links = new List<ControlFlowBlock> { head };
            var linked = new HashSet<ControlFlowBlock> { head };
            var tests = new List<CaseTest> { first };
            ControlFlowBlock current = head;
            GimpleLabel next = first.Next;
            while (TryGetSuccessor(next, out ControlFlowBlock link) && link.Predecessors.Length == 1 && ReferenceEquals(link.Predecessors[0].Source, current) &&
                   !IsLoopHeader(link) && _blocks[link].Phis.Length == 0 && !_terminators.ContainsKey(link) && !_bypassed.Contains(link) &&
                   !_gainedPredecessors.Contains(link) && TryGetBranch(link, out GimpleCondStatement condition) &&
                   TryReadCaseTest(condition, out CaseTest test) && ReferenceEquals(test.Subject, subject) && ComputesOnlyItsTest(_blocks[link]))
            {
                links.Add(link);
                linked.Add(link);
                tests.Add(test);
                current = link;
                next = test.Next;
            }
            if (links.Count < MinimumSwitchTests || !TryGetSuccessor(next, out ControlFlowBlock fallback) || linked.Contains(fallback))
                return false;

            var cases = ImmutableArray.CreateBuilder<GimpleSwitchCase>();
            var values = new List<long>();
            var taken = new HashSet<long>();
            var targets = new List<ControlFlowBlock>();
            var inputs = new Dictionary<GimplePhi, GimpleValue>();
            for (int i = 0; i < tests.Count; i++)
            {
                if (!TryGetSuccessor(tests[i].Target, out ControlFlowBlock target) || linked.Contains(target) || !TryMergeInputs(target, links[i], inputs))
                    return false;
                for (ulong offset = 0; offset <= tests[i].Width; offset++)
                {
                    GimpleConstantValue value = tests[i].Value ?? new GimpleConstantValue(Box(unchecked(tests[i].Low + (long)offset), subject.Type), subject.Type);
                    if (!ScalarEvolution.TryGetInteger(value.Value, out long raw) || !ScalarEvolution.TryGetInteger(Box(raw, subject.Type), out long number))
                        return false;
                    // A value an earlier link already took never reaches this one
                    if (!taken.Add(number))
                        continue;
                    values.Add(number);
                    cases.Add(new GimpleSwitchCase(value, tests[i].Target));
                }
                if (!targets.Contains(target))
                    targets.Add(target);
            }
            if (!TryMergeInputs(fallback, links[^1], inputs) ||
                !LirSwitchLowering.AvoidsCompareChain(_target, values, targets.Count, _target.SizeOf(subject.Type), GimpleTypes.IsSigned(subject.Type, _target)))
                return false;

            GimpleStatementAnnotations replaced = CurrentTerminator(head)!;
            var formed = new GimpleSwitchStatement(subject, cases.ToImmutable(), next, branch.Syntax);
            ImmutableArray<GimpleOperandInfo> operands = ImmutableArray.Create(new GimpleOperandInfo(subject, subject, ImmutableArray<GimpleOperandInfo>.Empty,
                readsMemory: false, writesMemory: false, containsCall: false, GimpleOperandRole.Value));
            _terminators[head] = new GimpleStatementAnnotations(replaced.Ordinal, head, formed, replaced.InputStatement, operands,
                SsaRewriting.CollectUses(operands, head, formed), ImmutableArray<GimpleDefinition>.Empty, null, null, GimpleStatementFlags.None);
            foreach ((GimplePhi phi, GimpleValue input) in inputs)
            {
                if (!_addedInputs.TryGetValue(phi, out Dictionary<ControlFlowBlock, GimpleValue>? added))
                    _addedInputs.Add(phi, added = new Dictionary<ControlFlowBlock, GimpleValue>());
                added[head] = input;
            }
            foreach (ControlFlowBlock target in targets)
                _gainedPredecessors.Add(target);
            _gainedPredecessors.Add(fallback);
            for (int i = 1; i < links.Count; i++)
                _bypassed.Add(links[i]);
            return true;
        }

        // An equality, or the unsigned (x - low) <= width the gimplifier makes of a range or of two adjacent equalities
        private bool TryReadCaseTest(GimpleCondStatement branch, out CaseTest test)
        {
            test = default;
            if (branch.Lhs is not GimpleName name || branch.Rhs is not GimpleConstantValue constant || !GimpleTypes.IsIntegerLike(name.Type) ||
                ReferenceEquals(branch.WhenTrue, branch.WhenFalse))
                return false;

            bool inside = branch.Code is GimpleTreeCode.EqExpr or GimpleTreeCode.LeExpr or GimpleTreeCode.LtExpr;
            GimpleLabel target = inside ? branch.WhenTrue : branch.WhenFalse;
            GimpleLabel next = inside ? branch.WhenFalse : branch.WhenTrue;
            if (branch.Code is GimpleTreeCode.EqExpr or GimpleTreeCode.NeExpr)
            {
                test = new CaseTest(name, constant, 0, 0, target, next);
                return true;
            }

            if (branch.Code is not (GimpleTreeCode.LeExpr or GimpleTreeCode.LtExpr or GimpleTreeCode.GtExpr or GimpleTreeCode.GeExpr) ||
                GimpleTypes.IsSigned(name.Type, _target) || !ScalarEvolution.TryGetInteger(constant.Value, out long bound))
                return false;
            bool exclusive = branch.Code is GimpleTreeCode.LtExpr or GimpleTreeCode.GeExpr;
            if (bound < (exclusive ? 1 : 0) || bound >= MaximumRangeCases)
                return false;

            long low = 0;
            GimpleName shifted = name;
            if (TryGetDefinition(name, out GimpleAssignStatement? offset) && offset.Subcode is GimpleTreeCode.MinusExpr or GimpleTreeCode.PlusExpr &&
                offset.Op1 is GimpleName offsetBase && offset.Op2 is GimpleConstantValue amount && ScalarEvolution.TryGetInteger(amount.Value, out long delta))
            {
                low = offset.Subcode == GimpleTreeCode.MinusExpr ? delta : unchecked(-delta);
                shifted = offsetBase;
            }
            GimpleName subject = shifted;
            if (TryGetDefinition(shifted, out GimpleAssignStatement? conversion) && conversion.Subcode is GimpleTreeCode.NopExpr or GimpleTreeCode.ConvertExpr &&
                conversion.Op1 is GimpleName converted && GimpleTypes.IsIntegerLike(converted.Type) && _target.SizeOf(converted.Type) == _target.SizeOf(shifted.Type))
                subject = converted;

            test = new CaseTest(subject, null, low, (ulong)(exclusive ? bound - 1 : bound), target, next);
            return true;
        }

        private bool TryGetDefinition(GimpleName name, [NotNullWhen(true)] out GimpleAssignStatement? assign)
        {
            assign = null;
            if (!_function.TryGetDefinition(name, out GimpleDefinition? definition) || definition is null ||
                definition.Statement is not GimpleAssignStatement statement || !ReferenceEquals(statement.Lhs, name))
                return false;

            assign = statement;
            return true;
        }

        private bool IsContinuedTest(ControlFlowBlock block, GimpleName subject)
            => block.Predecessors.Length == 1 && TryGetBranch(block.Predecessors[0].Source, out GimpleCondStatement previous) &&
               TryReadCaseTest(previous, out CaseTest test) && ReferenceEquals(test.Subject, subject) && Targets(test.Next, block);

        // A bypassed link takes its statements along, so they may feed nothing but its own test
        private bool ComputesOnlyItsTest(GimpleBlockAnnotations link)
        {
            for (int i = 0; i < link.Statements.Length - 1; i++)
            {
                GimpleStatementAnnotations statement = link.Statements[i];
                if (statement.Statement is GimpleNopStatement || DeclaresRegister(statement.Statement))
                    continue;
                if (statement.Statement is not GimpleAssignStatement || statement.Definitions.Length != 1 ||
                    (statement.Flags & (GimpleStatementFlags.ReadsMemory | GimpleStatementFlags.WritesMemory | GimpleStatementFlags.ContainsCall)) != 0)
                    return false;
                foreach (GimpleUse use in _function.GetImmediateUses(statement.Definitions[0].Name))
                {
                    if (use.Kind == GimpleUseKind.Phi || !ReferenceEquals(use.Block, link.ControlFlowBlock))
                        return false;
                }
            }

            return true;
        }

        private object Box(long value, QualifiedType type)
        {
            bool signed = GimpleTypes.IsSigned(type, _target);
            return _target.SizeOf(type) switch
            {
                1 => signed ? (object)unchecked((sbyte)value) : unchecked((byte)value),
                2 => signed ? (object)unchecked((short)value) : unchecked((ushort)value),
                4 => signed ? (object)unchecked((int)value) : unchecked((uint)value),
                _ => signed ? (object)value : unchecked((ulong)value),
            };
        }

        private bool TryMergeInputs(ControlFlowBlock target, ControlFlowBlock link, Dictionary<GimplePhi, GimpleValue> inputs)
        {
            foreach (GimplePhi phi in _blocks[target].Phis)
            {
                GimpleValue input = Input(phi, link);
                if (inputs.TryGetValue(phi, out GimpleValue? merged) && !GimplePhiOperand.SameValue(merged, input))
                    return false;
                inputs[phi] = input;
            }

            return true;
        }

        public bool HasStaleEdges()
        {
            foreach (GimpleBlockAnnotations block in _function.Blocks)
            {
                if (!block.IsReachable || block.Statements.Length == 0 || block.Statements[^1].Statement is not GimpleGotoStatement jump)
                    continue;
                ImmutableArray<ControlFlowBlock> successors = block.ControlFlowBlock.UniqueSuccessors;
                if (successors.Length != 1 || !Targets(jump.Target, successors[0]))
                    return true;
            }

            return false;
        }

        private List<ControlFlowBlock> DominatorPostOrder()
        {
            var order = new List<ControlFlowBlock>();
            var pending = new Stack<(ControlFlowBlock Block, bool Visited)>();
            pending.Push((_function.ControlFlowFunction.Entry, false));
            while (pending.Count != 0)
            {
                (ControlFlowBlock block, bool visited) = pending.Pop();
                if (visited)
                {
                    order.Add(block);
                    continue;
                }

                pending.Push((block, true));
                foreach (ControlFlowBlock child in block.DominatorChildren)
                    pending.Push((child, false));
            }

            return order;
        }

        private bool TryResolveFromDominators(ControlFlowBlock block, GimpleCondStatement branch)
        {
            var compares = 0;
            var matches = 0;
            for (ControlFlowBlock? dominator = block.ImmediateDominator; dominator is not null; dominator = dominator.ImmediateDominator)
            {
                if (_terminators.ContainsKey(dominator) || _bypassed.Contains(dominator) || !TryGetBranch(dominator, out GimpleCondStatement dominating))
                    continue;
                if (++compares > MaxDominatingCompares)
                    return false;

                bool? whenTrue = Implied(dominating, onTrue: true, branch);
                bool? whenFalse = Implied(dominating, onTrue: false, branch);
                if (whenTrue is null && whenFalse is null)
                    continue;
                if (++matches > MaxDominatingMatches || !TryGetSuccessor(dominating.WhenTrue, out ControlFlowBlock trueSuccessor) ||
                    !TryGetSuccessor(dominating.WhenFalse, out ControlFlowBlock falseSuccessor))
                    return false;

                bool trueReaches = Reaches(trueSuccessor, block, dominator);
                bool falseReaches = Reaches(falseSuccessor, block, dominator);
                if (!trueReaches && !falseReaches)
                    return false;
                if (trueReaches && falseReaches)
                {
                    if (whenTrue is bool takenOnTrue && whenFalse is bool takenOnFalse &&
                        ThreadThroughDominator(block, branch, dominator, trueSuccessor, falseSuccessor, takenOnTrue, takenOnFalse))
                        return true;
                }
                else if ((trueReaches ? whenTrue : whenFalse) is bool truth && CurrentTerminator(block) is GimpleStatementAnnotations test)
                {
                    Replace(block, test, new GimpleGotoStatement(truth ? branch.WhenTrue : branch.WhenFalse, branch.Syntax));
                    return true;
                }
            }

            return false;
        }

        private static bool? Implied(GimpleCondStatement dominating, bool onTrue, GimpleCondStatement branch)
        {
            GimpleTreeCode code = onTrue ? dominating.Code : ScalarEvolution.Invert(dominating.Code);
            var scope = new AssertionScope(new Assertion(dominating.Lhs, code, dominating.Rhs), null);
            return AssertionTable.Implication(scope, branch.Lhs, branch.Code, branch.Rhs);
        }

        private bool ThreadThroughDominator(ControlFlowBlock block, GimpleCondStatement branch, ControlFlowBlock dominator,
            ControlFlowBlock trueSuccessor, ControlFlowBlock falseSuccessor, bool takenOnTrue, bool takenOnFalse)
        {
            // A branch between them would need its side of the flow duplicated
            for (ControlFlowBlock? between = block.ImmediateDominator; !ReferenceEquals(between, dominator); between = between.ImmediateDominator)
            {
                if (between is null || CurrentTerminator(between)?.Statement is GimpleCondStatement)
                    return false;
            }

            List<ControlFlowBlock> chain = ChainOf(block);
            if (!IsBareBranch(block, branch, chain))
                return false;

            ControlFlowBlock join = chain[^1];
            var threaded = false;
            foreach (ControlFlowBlock predecessor in join.UniquePredecessors)
            {
                if (!predecessor.IsReachable)
                    continue;
                bool isTrue = ReferenceEquals(predecessor, dominator) ? ReferenceEquals(trueSuccessor, join) : Reaches(trueSuccessor, predecessor, dominator);
                bool isFalse = ReferenceEquals(predecessor, dominator) ? ReferenceEquals(falseSuccessor, join) : Reaches(falseSuccessor, predecessor, dominator);
                if (isTrue != isFalse)
                    threaded |= Redirect(predecessor, join, block, (isTrue ? takenOnTrue : takenOnFalse) ? branch.WhenTrue : branch.WhenFalse);
            }

            if (threaded)
                _bypassed.Add(block);
            return threaded;
        }

        private void ThreadThroughPhis(ControlFlowBlock block, GimpleCondStatement branch)
        {
            List<ControlFlowBlock> chain = ChainOf(block);
            ControlFlowBlock join = chain[^1];
            if (_blocks[join].Phis.Length == 0 || !IsBareBranch(block, branch, chain))
                return;

            foreach (ControlFlowBlock predecessor in join.UniquePredecessors)
            {
                if (predecessor.IsReachable && !ReferenceEquals(predecessor, join) && TryDecide(chain, branch, predecessor, out bool taken) &&
                    Redirect(predecessor, join, block, taken ? branch.WhenTrue : branch.WhenFalse))
                    _bypassed.Add(block);
            }
        }

        // Inlining leaves the phis a branch tests a few jumps above it, each block on the way entered from the one before
        private List<ControlFlowBlock> ChainOf(ControlFlowBlock block)
        {
            var chain = new List<ControlFlowBlock> { block };
            ControlFlowBlock join = block;
            while (chain.Count <= MaxJoinJumps && join.Predecessors.Length == 1)
            {
                ControlFlowBlock predecessor = join.Predecessors[0].Source;
                if (!predecessor.IsReachable || _terminators.ContainsKey(predecessor) || _gainedPredecessors.Contains(predecessor) ||
                    !_blocks.TryGetValue(predecessor, out GimpleBlockAnnotations? jump) || !IsBare(jump) ||
                    jump.Statements[^1].Statement is not GimpleGotoStatement)
                    break;
                join = predecessor;
                chain.Add(join);
            }

            return chain;
        }

        // Flow that bypasses the chain skips its phis, they may feed nothing but the branch and the phis below them
        private bool IsBareBranch(ControlFlowBlock block, GimpleCondStatement branch, List<ControlFlowBlock> chain)
        {
            ControlFlowBlock join = chain[^1];
            if (_terminators.ContainsKey(block) || _gainedPredecessors.Contains(block) || !IsBare(_blocks[block]) || IsLoopHeader(join))
                return false;

            foreach (ControlFlowBlock link in chain)
            {
                foreach (GimplePhi phi in _blocks[link].Phis)
                {
                    foreach (GimpleUse use in _function.GetImmediateUses(phi.Result))
                    {
                        if (use.Kind == GimpleUseKind.Phi
                                ? ReferenceEquals(use.Block, join) || !chain.Contains(use.Block)
                                : !ReferenceEquals(use.Statement, branch))
                            return false;
                    }
                }
            }

            return true;
        }

        private static bool IsBare(GimpleBlockAnnotations block)
        {
            if (block.Statements.Length == 0)
                return false;
            for (var i = 0; i < block.Statements.Length - 1; i++)
            {
                if (block.Statements[i].Statement is not GimpleNopStatement && !DeclaresRegister(block.Statements[i].Statement))
                    return false;
            }

            return true;
        }

        // A variable kept in registers takes no code to declare, while a stack slot is laid out from its declaration
        private static bool DeclaresRegister(GimpleStatement statement)
            => statement is GimpleDeclarationStatement declaration && declaration.Symbol is VariableSymbol variable && !variable.IsAddressTaken &&
               declaration.StorageClass is StorageClass.None or StorageClass.Auto or StorageClass.Register &&
               !GimpleTypes.IsAggregate(variable.Type) && !GimpleTypes.IsVolatileOrAtomic(variable.Type);

        private static bool IsLoopHeader(ControlFlowBlock block)
        {
            foreach (ControlFlowBlock predecessor in block.UniquePredecessors)
            {
                if (predecessor.IsReachable && block.Dominates(predecessor))
                    return true;
            }

            return false;
        }

        private bool TryDecide(List<ControlFlowBlock> chain, GimpleCondStatement branch, ControlFlowBlock predecessor, out bool taken)
        {
            taken = false;
            if (!TryGetConstant(Incoming(chain, branch.Lhs, predecessor), out GimpleConstantValue left) ||
                !TryGetConstant(Incoming(chain, branch.Rhs, predecessor), out GimpleConstantValue right) ||
                _constants.Evaluate(null, left, branch.Code, right) is not bool truth)
                return false;

            taken = truth;
            return true;
        }

        private GimpleValue Incoming(List<ControlFlowBlock> chain, GimpleValue value, ControlFlowBlock predecessor)
        {
            for (var i = 0; i < chain.Count; i++)
            {
                ControlFlowBlock from = i + 1 < chain.Count ? chain[i + 1] : predecessor;
                foreach (GimplePhi phi in _blocks[chain[i]].Phis)
                {
                    if (!ReferenceEquals(phi.Result, value))
                        continue;
                    foreach (GimplePhiOperand operand in phi.Operands)
                    {
                        if (ReferenceEquals(operand.Predecessor, from))
                            value = operand.Value;
                    }
                }
            }

            return value;
        }

        private bool TryGetConstant(GimpleValue value, out GimpleConstantValue constant)
        {
            switch (value)
            {
                case GimpleConstantValue known:
                    constant = known;
                    return true;
                case GimpleName name when _function.ValueNumbering.TryGetConstantValue(name, out object? number):
                    constant = new GimpleConstantValue(number, name.Type);
                    return true;
                default:
                    constant = null!;
                    return false;
            }
        }

        private bool Redirect(ControlFlowBlock predecessor, ControlFlowBlock join, ControlFlowBlock branching, GimpleLabel label)
        {
            if (!TryGetSuccessor(label, out ControlFlowBlock target) || ReferenceEquals(target, join) ||
                CurrentTerminator(predecessor) is not GimpleStatementAnnotations current)
                return false;

            GimpleStatement? redirected = current.Statement switch
            {
                GimpleGotoStatement jump when Targets(jump.Target, join) => new GimpleGotoStatement(label, jump.Syntax),
                GimpleCondStatement condition when Targets(condition.WhenTrue, join) || Targets(condition.WhenFalse, join) =>
                    new GimpleCondStatement(condition.Code, condition.Lhs, condition.Rhs,
                        Targets(condition.WhenTrue, join) ? label : condition.WhenTrue,
                        Targets(condition.WhenFalse, join) ? label : condition.WhenFalse, condition.Syntax),
                _ => null,
            };
            if (redirected is null)
                return false;

            // A second edge from the same block could not give the phis a value of its own
            ImmutableArray<GimplePhi> phis = _blocks[target].Phis;
            if (phis.Length != 0 && current.Statement is GimpleCondStatement other && (Targets(other.WhenTrue, target) || Targets(other.WhenFalse, target)))
                return false;

            foreach (GimplePhi phi in phis)
            {
                if (!_addedInputs.TryGetValue(phi, out Dictionary<ControlFlowBlock, GimpleValue>? inputs))
                    _addedInputs.Add(phi, inputs = new Dictionary<ControlFlowBlock, GimpleValue>());
                inputs[predecessor] = Input(phi, branching);
            }

            Replace(predecessor, current, redirected);
            _gainedPredecessors.Add(target);
            _bypassed.Add(join);
            return true;
        }

        private void Replace(ControlFlowBlock block, GimpleStatementAnnotations current, GimpleStatement statement)
        {
            ImmutableArray<GimpleOperandInfo> operands = statement is GimpleCondStatement ? current.Operands : ImmutableArray<GimpleOperandInfo>.Empty;
            _terminators[block] = new GimpleStatementAnnotations(current.Ordinal, block, statement, current.InputStatement, operands,
                SsaRewriting.CollectUses(operands, block, statement), ImmutableArray<GimpleDefinition>.Empty, null, null, GimpleStatementFlags.None);
        }

        private GimpleStatementAnnotations? CurrentTerminator(ControlFlowBlock block)
        {
            if (_terminators.TryGetValue(block, out GimpleStatementAnnotations? replaced))
                return replaced;

            return _blocks.TryGetValue(block, out GimpleBlockAnnotations? annotations) && annotations.Statements.Length != 0 &&
                   annotations.Statements[^1].Statement.IsTerminator
                ? annotations.Statements[^1]
                : null;
        }

        private bool TryGetBranch(ControlFlowBlock block, out GimpleCondStatement branch)
        {
            branch = null!;
            if (CurrentTerminator(block)?.Statement is not GimpleCondStatement condition ||
                condition.Code is not (GimpleTreeCode.LtExpr or GimpleTreeCode.LeExpr or GimpleTreeCode.GtExpr or GimpleTreeCode.GeExpr or
                    GimpleTreeCode.EqExpr or GimpleTreeCode.NeExpr) ||
                !AssertionTable.IsTracked(condition.Lhs.Type) || !AssertionTable.IsTracked(condition.Rhs.Type))
                return false;

            branch = condition;
            return true;
        }

        private bool TryGetSuccessor(GimpleLabel label, out ControlFlowBlock successor)
        {
            successor = null!;
            if (!_function.ControlFlowFunction.TryGetBlock(label, out ControlFlowBlock? block) || block is null)
                return false;

            successor = block;
            return true;
        }

        private bool Targets(GimpleLabel label, ControlFlowBlock block)
            => _function.ControlFlowFunction.TryGetBlock(label, out ControlFlowBlock? target) && ReferenceEquals(target, block);

        private static bool Reaches(ControlFlowBlock from, ControlFlowBlock to, ControlFlowBlock excluded)
        {
            if (ReferenceEquals(from, to))
                return true;

            var visited = new HashSet<ControlFlowBlock> { from };
            var pending = new Stack<ControlFlowBlock>();
            pending.Push(from);
            while (pending.Count != 0)
            {
                ControlFlowBlock current = pending.Pop();
                if (ReferenceEquals(current, excluded))
                    continue;
                foreach (ControlFlowBlock successor in current.UniqueSuccessors)
                {
                    if (ReferenceEquals(successor, to))
                        return true;
                    if (visited.Add(successor))
                        pending.Push(successor);
                }
            }

            return false;
        }

        private GimpleValue Input(GimplePhi phi, ControlFlowBlock predecessor)
        {
            if (_addedInputs.TryGetValue(phi, out Dictionary<ControlFlowBlock, GimpleValue>? inputs) && inputs.TryGetValue(predecessor, out GimpleValue? added))
                return added;

            foreach (GimplePhiOperand operand in phi.Operands)
            {
                if (ReferenceEquals(operand.Predecessor, predecessor))
                    return operand.Value;
            }

            throw new InvalidOperationException($"Phi '{phi.Result}' has no input from '{predecessor}'.");
        }

        public GimpleFunctionAnnotations Rebuild()
        {
            ControlFlowFunction previous = _function.ControlFlowFunction;
            var basicBlocks = ImmutableArray.CreateBuilder<GimpleBasicBlock>(previous.RealBlocks.Length);
            foreach (ControlFlowBlock block in previous.RealBlocks)
                basicBlocks.Add(Synchronize(block));
            ControlFlowFunction flow = previous.Rebuild(basicBlocks.MoveToImmutable());

            var redefinitions = new Dictionary<GimpleName, GimpleDefinition?>();
            var blocks = ImmutableArray.CreateBuilder<GimpleBlockAnnotations>(_function.Blocks.Length);
            var uses = ImmutableArray.CreateBuilder<GimpleUse>();
            foreach (GimpleBlockAnnotations block in _function.Blocks)
            {
                ControlFlowBlock moved = flow.Blocks[block.ControlFlowBlock.Ordinal];
                if (!moved.IsReachable)
                {
                    foreach (GimplePhi phi in block.Phis)
                        redefinitions[phi.Result] = null;
                    foreach (GimpleStatementAnnotations instruction in block.Statements)
                    {
                        foreach (GimpleDefinition definition in instruction.Definitions)
                            redefinitions[definition.Name] = null;
                    }

                    blocks.Add(new GimpleBlockAnnotations(moved, ImmutableArray<GimplePhi>.Empty, ImmutableArray<GimpleStatementAnnotations>.Empty));
                    continue;
                }

                var phis = ImmutableArray.CreateBuilder<GimplePhi>(block.Phis.Length);
                foreach (GimplePhi phi in block.Phis)
                {
                    var operands = ImmutableArray.CreateBuilder<GimplePhiOperand>(moved.Predecessors.Length);
                    foreach (ControlFlowEdge edge in moved.Predecessors)
                    {
                        if (edge.Source.IsReachable)
                            operands.Add(new GimplePhiOperand(edge, Input(phi, previous.Blocks[edge.Source.Ordinal])));
                    }

                    redefinitions[phi.Result] = new GimpleDefinition(phi.Result, GimpleDefinitionKind.Phi, moved, statement: null, phi.Result, parameter: null);
                    phis.Add(new GimplePhi(phi.Ordinal, moved, phi.Variable, phi.Result, operands.ToImmutable()));
                }

                var statements = ImmutableArray.CreateBuilder<GimpleStatementAnnotations>(block.Statements.Length);
                for (var i = 0; i < block.Statements.Length; i++)
                {
                    GimpleStatementAnnotations instruction = i == block.Statements.Length - 1 &&
                        _terminators.TryGetValue(block.ControlFlowBlock, out GimpleStatementAnnotations? replaced)
                        ? replaced
                        : block.Statements[i];
                    GimpleStatementAnnotations relocated = SsaRewriting.Relocate(instruction, moved);
                    foreach (GimpleDefinition definition in relocated.Definitions)
                        redefinitions[definition.Name] = definition;
                    statements.Add(relocated);
                    uses.AddRange(relocated.Uses);
                }

                blocks.Add(new GimpleBlockAnnotations(moved, phis.MoveToImmutable(), statements.MoveToImmutable()));
            }

            var definitions = ImmutableArray.CreateBuilder<GimpleDefinition>(_function.Definitions.Length);
            foreach (GimpleDefinition definition in _function.Definitions)
            {
                if (redefinitions.TryGetValue(definition.Name, out GimpleDefinition? redefined))
                {
                    if (redefined is not null)
                        definitions.Add(redefined);
                }
                else
                {
                    definitions.Add(definition.Block is null
                        ? definition
                        : new GimpleDefinition(definition.Name, definition.Kind, flow.Blocks[definition.Block.Ordinal], definition.Statement,
                            definition.Target, definition.Parameter));
                }
            }

            var undefined = new Dictionary<GimpleVariable, GimpleName>();
            foreach (GimpleVariable variable in _function.Variables)
                undefined.Add(variable, _function.GetUndefinedName(variable));

            return new GimpleFunctionAnnotations(flow, _function.MemoryVariable, _function.Variables, blocks.MoveToImmutable(),
                definitions.ToImmutable(), uses.ToImmutable(), _function.Problems, undefined, _valueNumberingOptions, _function.Target);
        }

        // The edges follow the terminators the optimizer left, the statements stay those the function was built from
        private GimpleBasicBlock Synchronize(ControlFlowBlock block)
        {
            GimpleBasicBlock basic = block.GimpleBlock!;
            if (!block.IsReachable || !basic.HasTerminator || CurrentTerminator(block)?.Statement is not GimpleStatement current)
                return basic;

            GimpleStatement original = basic.Statements[^1];
            GimpleStatement? synchronized = (current, original) switch
            {
                (GimpleGotoStatement jump, GimpleGotoStatement before) when ReferenceEquals(jump.Target, before.Target) => null,
                (GimpleGotoStatement jump, _) => new GimpleGotoStatement(jump.Target, original.Syntax),
                (GimpleCondStatement branch, GimpleCondStatement before)
                    when !ReferenceEquals(branch.WhenTrue, before.WhenTrue) || !ReferenceEquals(branch.WhenFalse, before.WhenFalse) =>
                    new GimpleCondStatement(before.Code, before.Lhs, before.Rhs, branch.WhenTrue, branch.WhenFalse, before.Syntax),
                (GimpleSwitchStatement formed, GimpleCondStatement before) => new GimpleSwitchStatement(
                    before.Lhs is GimpleConstantValue ? before.Rhs : before.Lhs, formed.Cases, formed.DefaultLabel, before.Syntax),
                _ => null,
            };

            return synchronized is null
                ? basic
                : new GimpleBasicBlock(basic.Label, basic.Statements.SetItem(basic.Statements.Length - 1, synchronized));
        }
    }
}
