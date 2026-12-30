using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.C;

internal static class InductionVariables
{
    private const int MaxPointerWalkGroups = 4;
    private const int MaxIndexedGroups = 2;

    public static GimpleFunctionAnnotations Optimize(GimpleFunctionAnnotations function, TargetInfo target,
        SsaOptimizationOptions options, ValueNumberingOptions valueNumberingOptions, ValueRangeTable? ranges = null)
    {
        if (!options.EnableInductionVariables || options.MaxLoopAnalysisWork <= 0 || function.Problems.Length != 0)
            return function;
        var analysis = new NaturalLoopAnalysis(function.ControlFlowFunction, options.MaxLoopAnalysisWork);
        if (analysis.Remaining <= 0 || analysis.Loops.Count == 0)
            return function;
        return new Rewriter(function, target, valueNumberingOptions, analysis, ranges).Run();
    }

    private sealed class Shape
    {
        public NaturalLoop Loop = null!;
        public ControlFlowBlock Preheader = null!;
        public ControlFlowBlock Latch = null!;
        public ControlFlowEdge EntryEdge = null!;
        public ControlFlowEdge BackEdge = null!;
        public GimpleStatementAnnotations? ExitTest;
        public bool ExitWhenTrue;
        public bool ExitAtLatch;
    }

    private sealed class Access
    {
        public GimpleStatementAnnotations Instruction = null!;
        public GimpleOperandInfo Node = null!;
        public GimplePlace Original = null!;
        // Counted in elements from the base of the place, or in bytes from the root
        public Scev Index = null!;
        public GimpleName? Root;
        public Scev? StartRest;
        public long StartOffset;
        public bool NarrowIndex;
        public bool IsFixed => Index.Step.TryGetConstant(out long step) && step == 0;
    }

    private sealed class Group
    {
        public readonly List<Access> Members = new();
        public Access First => Members[0];
        public GimpleName? Start;
        public GimpleName? Pointer;
        public GimpleName? Next;
    }

    private sealed class Rewriter
    {
        private readonly GimpleFunctionAnnotations _function;
        private readonly TargetInfo _target;
        private readonly ValueNumberingOptions _valueNumberingOptions;
        private readonly NaturalLoopAnalysis _analysis;
        private readonly ValueRangeTable? _ranges;
        private readonly bool _pointerWalk;
        private readonly int _pointerBits;
        private readonly QualifiedType _indexType;
        private readonly Dictionary<GimpleName, GimpleStatementAnnotations> _definitions = new();
        private readonly Dictionary<GimpleStatement, GimpleStatementAnnotations> _instructions = new();
        private readonly Dictionary<ControlFlowBlock, GimpleBlockAnnotations> _blocks = new();
        private readonly Dictionary<GimpleStatementAnnotations, GimpleStatementAnnotations> _replacements = new();
        private readonly Dictionary<ControlFlowBlock, List<GimpleStatementAnnotations>> _appended = new();
        private readonly Dictionary<ControlFlowBlock, List<GimplePhi>> _phis = new();
        private readonly Dictionary<GimpleDefinition, GimpleDefinition> _redefinitions = new();
        private readonly List<GimpleVariable> _variables = new();
        private readonly List<GimpleDefinition> _newDefinitions = new();
        private readonly Dictionary<GimpleVariable, GimpleName> _undefined = new();
        private int _nextVariable;
        private int _nextTemporary;
        private int _nextStatement;
        private int _nextPhi;

        public Rewriter(GimpleFunctionAnnotations function, TargetInfo target, ValueNumberingOptions valueNumberingOptions,
            NaturalLoopAnalysis analysis, ValueRangeTable? ranges)
        {
            _function = function;
            _ranges = ranges;
            _target = target;
            _valueNumberingOptions = valueNumberingOptions;
            _analysis = analysis;
            _pointerWalk = target.IsRiscV || target.IsArm;
            _pointerBits = target.PointerSize * 8;
            _indexType = TypeCatalog.Instance.Builtin(
                _pointerBits == 32 ? BuiltinTypeKind.Int
                : target.SizeOf(TypeCatalog.Instance.Builtin(BuiltinTypeKind.Long)) == 8 ? BuiltinTypeKind.Long
                : BuiltinTypeKind.LongLong);

            foreach (var variable in function.Variables)
            {
                _nextVariable = Math.Max(_nextVariable, variable.Ordinal + 1);
                if (variable.Temporary is not null)
                    _nextTemporary = Math.Max(_nextTemporary, variable.Temporary.Ordinal + 1);
            }
            foreach (var temporary in function.InputFunction.Temporaries)
                _nextTemporary = Math.Max(_nextTemporary, temporary.Ordinal + 1);
            foreach (var block in function.Blocks)
            {
                _blocks[block.ControlFlowBlock] = block;
                foreach (var phi in block.Phis)
                    _nextPhi = Math.Max(_nextPhi, phi.Ordinal + 1);
                foreach (var instruction in block.Statements)
                {
                    _nextStatement = Math.Max(_nextStatement, instruction.Ordinal + 1);
                    _instructions[instruction.Statement] = instruction;
                    foreach (var definition in instruction.Definitions)
                        _definitions[definition.Name] = instruction;
                }
            }
        }

        public GimpleFunctionAnnotations Run()
        {
            foreach (var loop in _analysis.Loops)
            {
                if (_analysis.Remaining <= 0)
                    break;
                if (IsInnermost(loop) && TryGetShape(loop, out var shape) && !TryDeleteDeadLoop(shape))
                {
                    OptimizeLoop(shape);
                    SinkSteps(shape);
                }
            }

            return _replacements.Count == 0 && _phis.Count == 0 ? _function : Rebuild();
        }

        private bool IsInnermost(NaturalLoop loop)
        {
            foreach (var other in _analysis.Loops)
            {
                if (!ReferenceEquals(other, loop) && loop.Blocks.Contains(other.Header))
                    return false;
            }
            return true;
        }

        private bool TryGetShape(NaturalLoop loop, out Shape shape)
        {
            shape = new Shape { Loop = loop };
            if (loop.Preheader is not ControlFlowBlock preheader || !_blocks.ContainsKey(preheader) || !_blocks.TryGetValue(loop.Header, out var header))
                return false;
            if (loop.Header.UniquePredecessors.Length != 2 || loop.Header.Predecessors.Length != 2)
                return false;
            foreach (var edge in loop.Header.Predecessors)
            {
                if (ReferenceEquals(edge.Source, preheader))
                    shape.EntryEdge = edge;
                else if (loop.Blocks.Contains(edge.Source))
                    shape.BackEdge = edge;
            }
            if (shape.EntryEdge is null || shape.BackEdge is null)
                return false;
            shape.Preheader = preheader;
            shape.Latch = shape.BackEdge.Source;

            if (Terminator(preheader) is not GimpleGotoStatement entry || !Targets(entry.Target, loop.Header))
                return false;
            switch (Terminator(shape.Latch))
            {
                case GimpleGotoStatement jump when Targets(jump.Target, loop.Header):
                case GimpleCondStatement branch when Targets(branch.WhenTrue, loop.Header) != Targets(branch.WhenFalse, loop.Header):
                    break;
                default:
                    return false;
            }

            foreach (var block in loop.Blocks)
            {
                if (!_blocks.TryGetValue(block, out var annotations))
                    return false;
                foreach (var instruction in annotations.Statements)
                {
                    if (instruction.Statement is GimpleAsmStatement)
                        return false;
                }
            }

            if (header.Statements.Length != 0 && header.Statements[^1] is GimpleStatementAnnotations exitTest && exitTest.Statement is GimpleCondStatement test)
            {
                var trueInside = TargetsLoop(test.WhenTrue, loop);
                if (trueInside != TargetsLoop(test.WhenFalse, loop))
                {
                    shape.ExitTest = exitTest;
                    shape.ExitWhenTrue = !trueInside;
                }
            }

            // An inverted loop tests at its latch, between the back edge and the exit
            if (shape.ExitTest is null && _blocks.TryGetValue(shape.Latch, out GimpleBlockAnnotations? latch) && latch.Statements.Length != 0 &&
                latch.Statements[^1].Statement is GimpleCondStatement bottom)
            {
                bool trueToHeader = Targets(bottom.WhenTrue, loop.Header);
                if (trueToHeader != Targets(bottom.WhenFalse, loop.Header) && !TargetsLoop(trueToHeader ? bottom.WhenFalse : bottom.WhenTrue, loop))
                {
                    shape.ExitTest = latch.Statements[^1];
                    shape.ExitWhenTrue = !trueToHeader;
                    shape.ExitAtLatch = true;
                }
            }
            return true;
        }

        private (GimpleName Phi, GimpleValue Start)? EntryOf(Shape shape, GimpleValue counter)
        {
            foreach (GimplePhi phi in _blocks[shape.Loop.Header].Phis)
            {
                if (!ReferenceEquals(phi.Result, counter) && !ReferenceEquals(BackEdgeValue(phi, shape), counter))
                    continue;
                foreach (GimplePhiOperand operand in phi.Operands)
                {
                    if (ReferenceEquals(operand.Edge, shape.EntryEdge))
                        return (phi.Result, operand.Value);
                }
            }
            return null;
        }

        // A latch test sees a counter only after the body ran, so it bounds the counter only from an entry already inside the range
        private bool EntersRange(Shape shape, GimpleValue counter, GimpleTreeCode continueCode, GimpleValue bound)
            => _ranges is not null && EntryOf(shape, counter) is (GimpleName, GimpleValue) entry &&
               _ranges.Proves(shape.Preheader, entry.Start, continueCode, bound);

        // A counter that starts below the bound and goes around only while its next value is still below it never reaches the bound
        private GimpleName? GuardedPhi(Shape shape)
        {
            if (!shape.ExitAtLatch || shape.ExitTest?.Statement is not GimpleCondStatement test)
                return null;
            GimpleTreeCode continueCode = shape.ExitWhenTrue ? ScalarEvolution.Invert(test.Code) : test.Code;
            GimpleValue counter = continueCode == GimpleTreeCode.GtExpr ? test.Rhs : test.Lhs;
            GimpleValue bound = continueCode == GimpleTreeCode.GtExpr ? test.Lhs : test.Rhs;
            if (continueCode is not (GimpleTreeCode.LtExpr or GimpleTreeCode.GtExpr) ||
                bound is GimpleName name && name.Definition?.Block is ControlFlowBlock block && shape.Loop.Blocks.Contains(block) ||
                EntryOf(shape, counter) is not (GimpleName phi, GimpleValue) || ReferenceEquals(phi, counter) ||
                !EntersRange(shape, counter, GimpleTreeCode.LtExpr, bound))
            {
                return null;
            }
            return phi;
        }

        private GimpleStatement? Terminator(ControlFlowBlock block)
            => _blocks.TryGetValue(block, out var annotations) && annotations.Statements.Length != 0
                ? annotations.Statements[^1].Statement
                : null;

        private bool Targets(GimpleLabel label, ControlFlowBlock block)
            => _function.ControlFlowFunction.TryGetBlock(label, out var target) && ReferenceEquals(target, block);

        private bool TargetsLoop(GimpleLabel label, NaturalLoop loop)
            => _function.ControlFlowFunction.TryGetBlock(label, out var target) && target is not null && loop.Blocks.Contains(target);

        // Deciding the exit test leaves the body, the counter and their phis to dead code elimination
        private bool TryDeleteDeadLoop(Shape shape)
        {
            if (shape.ExitTest?.Statement is not GimpleCondStatement test ||
                !_function.ControlFlowFunction.TryGetBlock(shape.ExitWhenTrue ? test.WhenTrue : test.WhenFalse, out var exit) || exit is null)
                return false;
            foreach (var block in shape.Loop.Blocks)
            {
                foreach (var successor in block.UniqueSuccessors)
                {
                    if (!shape.Loop.Blocks.Contains(successor) && !ReferenceEquals(successor, exit))
                        return false;
                }
                foreach (var instruction in _blocks[block].Statements)
                {
                    if (!_analysis.Spend() || !IsSideEffectFree(instruction))
                        return false;
                }
            }
            foreach (var use in _function.Uses)
            {
                if (use.Kind != GimpleUseKind.Memory && use.Name.Definition?.Block is ControlFlowBlock block &&
                    shape.Loop.Blocks.Contains(block) && !shape.Loop.Blocks.Contains(use.Block))
                    return false;
            }
            foreach (var block in _function.Blocks)
            {
                if (shape.Loop.Blocks.Contains(block.ControlFlowBlock))
                    continue;
                foreach (var phi in block.Phis)
                {
                    foreach (var operand in phi.Operands)
                    {
                        if (operand.Name?.Definition?.Block is ControlFlowBlock definitionBlock && shape.Loop.Blocks.Contains(definitionBlock))
                            return false;
                    }
                }
            }

            var evolution = new ScalarEvolution(shape.Loop, shape.Preheader, shape.Latch, _target, _definitions, test, shape.ExitWhenTrue, GuardedPhi(shape));
            var ivOnLeft = IsRecurrence(test.Lhs, evolution) && IsInvariantOperand(test.Rhs, evolution);
            if (!ivOnLeft && !(IsRecurrence(test.Rhs, evolution) && IsInvariantOperand(test.Lhs, evolution)))
                return false;
            var recurrence = evolution.Analyze((GimpleName)(ivOnLeft ? test.Lhs : test.Rhs))!;
            if (!recurrence.Step.TryGetConstant(out var stride) || stride == 0)
                return false;
            var code = ivOnLeft ? test.Code : Swap(test.Code);
            var continueCode = shape.ExitWhenTrue ? ScalarEvolution.Invert(code) : code;
            var finite = recurrence.NoSignedWrap
                ? continueCode switch
                {
                    GimpleTreeCode.LtExpr or GimpleTreeCode.LeExpr => stride > 0,
                    GimpleTreeCode.GtExpr or GimpleTreeCode.GeExpr => stride < 0,
                    GimpleTreeCode.NeExpr => stride is 1 or -1,
                    _ => false,
                }
                : continueCode switch
                {
                    GimpleTreeCode.LtExpr => stride == 1,
                    GimpleTreeCode.GtExpr => stride == -1,
                    GimpleTreeCode.NeExpr => stride is 1 or -1,
                    _ => false,
                };
            if (!finite)
                return false;

            var jump = new GimpleGotoStatement(shape.ExitWhenTrue ? test.WhenTrue : test.WhenFalse, test.Syntax);
            _replacements[shape.ExitTest] = new GimpleStatementAnnotations(shape.ExitTest.Ordinal, shape.ExitTest.Block, jump, jump,
                ImmutableArray<GimpleOperandInfo>.Empty, ImmutableArray<GimpleUse>.Empty, ImmutableArray<GimpleDefinition>.Empty, null, null, GimpleStatementFlags.None);
            return true;
        }

        private static bool IsSideEffectFree(GimpleStatementAnnotations instruction)
        {
            switch (instruction.Statement)
            {
                case GimpleGotoStatement or GimpleCondStatement or GimpleDeclarationStatement or GimpleNopStatement:
                    return true;
                case GimpleAssignStatement:
                    if ((instruction.Flags & (GimpleStatementFlags.ReadsMemory | GimpleStatementFlags.WritesMemory | GimpleStatementFlags.ContainsCall)) != 0 ||
                        instruction.MemoryInput is not null || instruction.MemoryOutput is not null)
                        return false;
                    foreach (var definition in instruction.Definitions)
                    {
                        if (definition.Name.Variable.Kind == GimpleVariableKind.Memory)
                            return false;
                    }
                    return true;
                default:
                    return false;
            }
        }

        private void OptimizeLoop(Shape shape)
        {
            var test = shape.ExitTest?.Statement as GimpleCondStatement;
            var evolution = new ScalarEvolution(shape.Loop, shape.Preheader, shape.Latch, _target, _definitions, test, shape.ExitWhenTrue, GuardedPhi(shape));
            CarryStoredValue(shape, evolution);
            var accesses = new List<Access>();
            bool containsCall = false;
            foreach (var block in shape.Loop.Blocks)
            {
                foreach (var instruction in _blocks[block].Statements)
                {
                    if (instruction.Statement is not (GimpleAssignStatement or GimpleCallStatement) || _replacements.ContainsKey(instruction))
                        continue;
                    containsCall |= (instruction.Flags & GimpleStatementFlags.ContainsCall) != 0;
                    foreach (var operand in instruction.Operands)
                        CollectAccesses(instruction, operand, evolution, accesses);
                }
            }
            if (containsCall)
                accesses.RemoveAll(static access => access.IsFixed);
            if (accesses.Count == 0)
                return;

            var groups = new List<Group>();
            foreach (var access in accesses)
            {
                var group = groups.FirstOrDefault(candidate => SameGroup(candidate.First, access));
                if (group is null)
                {
                    group = new Group();
                    groups.Add(group);
                }
                group.Members.Add(access);
            }

            var replacements = new Dictionary<GimpleOperandInfo, GimpleOperandInfo>();
            var preheader = new List<GimpleStatementAnnotations>();
            var latch = new List<GimpleStatementAnnotations>();
            var reduced = new List<Group>();
            var widened = new Dictionary<long, (GimpleName Counter, GimpleName Next)>();
            foreach (Group group in groups.OrderBy(static group => group.First.IsFixed).ThenByDescending(static group => group.Members.Count))
            {
                bool plain = group.First.Root is null && !group.First.IsFixed;
                if (reduced.Count < (plain && !_pointerWalk ? MaxIndexedGroups : MaxPointerWalkGroups) &&
                    (_pointerWalk || group.First.IsFixed || !IsIndexable(group)))
                {
                    StrengthReduce(shape, group, preheader, latch, replacements);
                    reduced.Add(group);
                }
                else if (plain && !_pointerWalk && _pointerBits == 64)
                {
                    Widen(shape, group, preheader, latch, replacements, widened);
                }
            }
            if (replacements.Count == 0)
                return;

            var rewritten = new Dictionary<GimpleStatementAnnotations, GimpleStatementAnnotations>();
            foreach (var access in accesses)
            {
                if (replacements.ContainsKey(access.Node) && !rewritten.ContainsKey(access.Instruction))
                    rewritten.Add(access.Instruction, Rewrite(access.Instruction, replacements));
            }

            var exit = RewriteExitTest(shape, evolution, reduced, widened, preheader, rewritten);
            foreach (var pair in rewritten)
                _replacements[pair.Key] = pair.Value;
            if (exit is not null)
                _replacements[shape.ExitTest!] = exit;
            Append(shape.Preheader, preheader);
            Append(shape.Latch, latch);
        }

        // When the only store of a loop goes back to the place an iteration first read, the next iteration finds the value in a register
        private void CarryStoredValue(Shape shape, ScalarEvolution evolution)
        {
            GimpleStatementAnnotations? store = null;
            foreach (ControlFlowBlock block in shape.Loop.Blocks)
            {
                foreach (GimpleStatementAnnotations instruction in _blocks[block].Statements)
                {
                    if (!_analysis.Spend())
                        return;
                    if ((instruction.Flags & (GimpleStatementFlags.WritesMemory | GimpleStatementFlags.ContainsCall)) == 0)
                        continue;
                    if (store is not null)
                        return;
                    store = instruction;
                }
            }
            if (store?.Statement is not GimpleAssignStatement assign || assign.Operands.Length != 1 || assign.Operands[0] is not GimpleName stored ||
                assign.Lhs is GimpleName || !ReferenceEquals(stored.Type.Type, assign.Lhs.Type.Type) || GimpleTypes.IsVolatileOrAtomic(assign.Lhs.Type) ||
                assign.Lhs is GimpleMemberAccessExpression member && (member.Field is null || member.Field.IsBitField) ||
                !IsInvariantPlace(store.Operands[0], evolution) || !_analysis.Dominates(store.Block, shape.Latch) || EntryMemory(shape) is not GimpleName memory)
                return;

            GimpleName? carried = null;
            foreach (ControlFlowBlock block in shape.Loop.Blocks)
            {
                foreach (GimpleStatementAnnotations instruction in _blocks[block].Statements)
                {
                    if (ReferenceEquals(instruction, store))
                        break;
                    if (instruction.Statement is not GimpleAssignStatement load || load.Lhs is not GimpleName result || instruction.Definitions.Length != 1 ||
                        (instruction.Flags & GimpleStatementFlags.ReadsMemory) == 0 || load.Operands.Length != 1 ||
                        !SameType(load.Operands[0].Type, assign.Lhs.Type) || !ReferenceEquals(result.Type.Type, stored.Type.Type) ||
                        !SameOperand(instruction.Operands[0], store.Operands[0]) || !_analysis.Dominates(block, store.Block))
                        continue;
                    if (carried is null)
                    {
                        if (!RunsFirstIteration(shape, evolution))
                            return;
                        GimpleVariable variable = NewVariable(new QualifiedType(stored.Type.Type));
                        carried = NewName(variable);
                        GimpleName initial = NewName(variable);
                        GimpleAssignStatement read = GimpleAssignStatement.Single(initial, load.Operands[0]);
                        var definition = new GimpleDefinition(initial, GimpleDefinitionKind.Statement, shape.Preheader, read, initial, null);
                        _newDefinitions.Add(definition);
                        Append(shape.Preheader, [new GimpleStatementAnnotations(_nextStatement++, shape.Preheader, read, read, instruction.Operands,
                            SsaRewriting.CollectUses(instruction.Operands, shape.Preheader, read)
                                .Add(new GimpleUse(memory, GimpleUseKind.Memory, shape.Preheader, read, null)),
                            [definition], memory, null, GimpleStatementFlags.ReadsMemory)]);
                        AddPhi(shape, variable, carried, initial, stored);
                    }

                    GimpleDefinition original = instruction.Definitions[0];
                    GimpleAssignStatement copy = GimpleAssignStatement.Single(result, carried);
                    var redefined = new GimpleDefinition(result, original.Kind, block, copy, original.Target, original.Parameter);
                    _redefinitions[original] = redefined;
                    ImmutableArray<GimpleOperandInfo> operands = [SsaRewriting.Build(carried, GimpleOperandRole.Value, readsMemory: false)];
                    _replacements[instruction] = new GimpleStatementAnnotations(instruction.Ordinal, block, copy, copy, operands,
                        SsaRewriting.CollectUses(operands, block, copy), [redefined], null, null, GimpleStatementFlags.None);
                }
            }
        }

        private GimpleName? EntryMemory(Shape shape)
        {
            foreach (GimplePhi phi in _blocks[shape.Loop.Header].Phis)
            {
                if (phi.Variable.Kind != GimpleVariableKind.Memory)
                    continue;
                foreach (GimplePhiOperand operand in phi.Operands)
                {
                    if (ReferenceEquals(operand.Edge, shape.EntryEdge))
                        return operand.Name;
                }
            }
            return null;
        }

        private bool RunsFirstIteration(Shape shape, ScalarEvolution evolution)
        {
            if (shape.ExitTest?.Statement is not GimpleCondStatement test)
                return false;
            foreach (ControlFlowBlock block in shape.Loop.Blocks)
            {
                if (ReferenceEquals(block, shape.ExitTest.Block))
                    continue;
                foreach (ControlFlowBlock successor in block.UniqueSuccessors)
                {
                    if (!shape.Loop.Blocks.Contains(successor))
                        return false;
                }
            }
            if (shape.ExitAtLatch)
                return true;

            bool counterOnLeft = IsRecurrence(test.Lhs, evolution);
            GimpleValue counter = counterOnLeft ? test.Lhs : test.Rhs;
            GimpleValue bound = counterOnLeft ? test.Rhs : test.Lhs;
            GimpleTreeCode code = counterOnLeft ? test.Code : Swap(test.Code);
            GimpleTreeCode continueCode = shape.ExitWhenTrue ? ScalarEvolution.Invert(code) : code;
            if (EntryOf(shape, counter) is not (GimpleName phi, GimpleValue start) || !ReferenceEquals(phi, counter))
                return false;
            // The ranges are gone once a loop of the function has been vectorized, constants still decide the test
            if (continueCode == GimpleTreeCode.LtExpr && evolution.Analyze(start) is Scev first && evolution.Analyze(bound) is Scev last &&
                first.TryGetConstant(out long from) && last.TryGetConstant(out long to) && from >= 0 && from < to)
                return true;
            return _ranges is not null && _ranges.Proves(shape.Preheader, start, continueCode, bound);
        }

        // A step computed before the last read of its variable keeps the old and new value apart for the rest of the iteration
        private void SinkSteps(Shape shape)
        {
            GimpleBlockAnnotations header = _blocks[shape.Loop.Header];
            GimpleBlockAnnotations latch = _blocks[shape.Latch];
            bool exitsThroughLatch = ExitsOnlyThroughLatch(shape);
            foreach (GimplePhi phi in header.Phis)
            {
                if (!_analysis.Spend())
                    return;
                if (BackEdgeValue(phi, shape) is not GimpleName next ||
                    !_definitions.TryGetValue(next, out GimpleStatementAnnotations? step) ||
                    _replacements.ContainsKey(step) ||
                    !shape.Loop.Blocks.Contains(step.Block) ||
                    !IsSinkableStep(step, phi.Result, shape.Loop) ||
                    IsLastBeforeTerminator(step, latch) ||
                    !UsesFollowLatch(next, shape, latch, ReferenceEquals(step.Block, shape.Latch) || exitsThroughLatch))
                {
                    continue;
                }

                MoveToLatch(shape, step);
            }
        }

        private static GimpleValue? BackEdgeValue(GimplePhi phi, Shape shape)
        {
            foreach (GimplePhiOperand operand in phi.Operands)
            {
                if (ReferenceEquals(operand.Edge, shape.BackEdge))
                    return operand.Value;
            }

            return null;
        }

        private bool IsSinkableStep(GimpleStatementAnnotations step, GimpleName variable, NaturalLoop loop)
        {
            if (step.Statement is not GimpleAssignStatement assign ||
                step.Definitions.Length != 1 ||
                step.MemoryInput is not null || step.MemoryOutput is not null ||
                (step.Flags & (GimpleStatementFlags.ReadsMemory | GimpleStatementFlags.WritesMemory | GimpleStatementFlags.ContainsCall)) != 0 ||
                assign.Subcode is not (GimpleTreeCode.PlusExpr or GimpleTreeCode.MinusExpr or GimpleTreeCode.PointerPlusExpr or GimpleTreeCode.MultExpr or
                    GimpleTreeCode.BitAndExpr or GimpleTreeCode.BitIorExpr or GimpleTreeCode.BitXorExpr or GimpleTreeCode.LshiftExpr or
                    GimpleTreeCode.RshiftExpr or GimpleTreeCode.NegateExpr or GimpleTreeCode.BitNotExpr or GimpleTreeCode.NopExpr or
                    GimpleTreeCode.ConvertExpr))
            {
                return false;
            }

            bool readsVariable = false;
            foreach (GimpleValue operand in assign.Operands)
            {
                if (operand is GimpleConstantValue)
                    continue;
                if (operand is not GimpleName name)
                    return false;
                if (ReferenceEquals(name, variable))
                {
                    readsVariable = true;
                    continue;
                }
                if (name.Definition?.Block is ControlFlowBlock block && loop.Blocks.Contains(block))
                    return false;
            }

            return readsVariable;
        }

        private static bool IsLastBeforeTerminator(GimpleStatementAnnotations step, GimpleBlockAnnotations latch)
        {
            ImmutableArray<GimpleStatementAnnotations> statements = latch.Statements;
            int last = statements.Length != 0 && statements[^1].Statement.IsTerminator ? statements.Length - 2 : statements.Length - 1;
            return last >= 0 && ReferenceEquals(statements[last], step);
        }

        private bool ExitsOnlyThroughLatch(Shape shape)
        {
            foreach (ControlFlowBlock block in shape.Loop.Blocks)
            {
                if (ReferenceEquals(block, shape.Latch))
                    continue;
                foreach (ControlFlowBlock successor in block.UniqueSuccessors)
                {
                    if (!shape.Loop.Blocks.Contains(successor))
                        return false;
                }
            }

            return true;
        }

        // The latch end dominates the back edge and the latch terminator, and every exit only when the loop is left through the latch
        private bool UsesFollowLatch(GimpleName next, Shape shape, GimpleBlockAnnotations latch, bool outsideFollowsLatch)
        {
            GimpleStatement? terminator = latch.Statements.Length != 0 && latch.Statements[^1].Statement.IsTerminator
                ? latch.Statements[^1].Statement
                : null;
            foreach (GimpleUse use in _function.GetImmediateUses(next))
            {
                if (!_analysis.Spend())
                    return false;
                if (use.Kind == GimpleUseKind.Phi)
                {
                    if (use.Edge is null || !ReferenceEquals(use.Edge.Source, shape.Latch))
                        return false;
                    continue;
                }
                if (!shape.Loop.Blocks.Contains(use.Block))
                {
                    if (!outsideFollowsLatch)
                        return false;
                    continue;
                }
                if (terminator is null || !ReferenceEquals(use.Statement, terminator))
                    return false;
            }

            return true;
        }

        private void MoveToLatch(Shape shape, GimpleStatementAnnotations step)
        {
            GimpleDefinition original = step.Definitions[0];
            var definition = new GimpleDefinition(original.Name, original.Kind, shape.Latch, original.Statement, original.Target, original.Parameter);
            _redefinitions[original] = definition;
            var moved = new GimpleStatementAnnotations(_nextStatement++, shape.Latch, step.Statement, step.InputStatement, step.Operands,
                SsaRewriting.CollectUses(step.Operands, shape.Latch, step.Statement), ImmutableArray.Create(definition), null, null, step.Flags);
            var nop = new GimpleNopStatement(step.Statement.Syntax);
            _replacements[step] = new GimpleStatementAnnotations(step.Ordinal, step.Block, nop, nop, ImmutableArray<GimpleOperandInfo>.Empty,
                ImmutableArray<GimpleUse>.Empty, ImmutableArray<GimpleDefinition>.Empty, null, null, GimpleStatementFlags.None);
            Append(shape.Latch, [moved]);
        }

        private void CollectAccesses(GimpleStatementAnnotations instruction, GimpleOperandInfo node, ScalarEvolution evolution, List<Access> accesses)
        {
            if (!_analysis.Spend())
                return;
            if (node.Original is GimpleElementAccessExpression original && original.Index is not null && node.Children.Length == 2 &&
                TryDescribe(instruction, node, original, evolution, out Access access) ||
                TryDescribeThroughPointer(instruction, node, evolution, out access))
                accesses.Add(access);
            foreach (var child in node.Children)
                CollectAccesses(instruction, child, evolution, accesses);
        }

        private bool TryDescribeThroughPointer(GimpleStatementAnnotations instruction, GimpleOperandInfo node, ScalarEvolution evolution, out Access access)
        {
            access = null!;
            if (node.Name is not null || node.Children.Length == 0 || node.Original is not GimplePlace place || _target.SizeOf(place.Type) <= 0 ||
                GimpleTypes.IsVolatileOrAtomic(place.Type) || node.Children[0].IsAddress || node.Children[0].Name is not GimpleName pointer ||
                pointer.Type.Type is not PointerType || evolution.IsLoopInvariant(pointer))
                return false;

            GimpleValue? index = null;
            if (place is GimpleElementAccessExpression && node.Children.Length == 2)
            {
                index = node.Children[1].Name ?? node.Children[1].Original;
                if (index is not (GimpleName or GimpleConstantValue))
                    return false;
            }
            else if (place is not GimpleIndirectExpression)
                return false;

            if (!evolution.TryDescribePointer(pointer, out GimpleValue root, out Scev offset) || root is not GimpleName rootName ||
                rootName.Type.Type is not PointerType || index is not null && !evolution.TryAddElements(ref offset, index, place.Type) ||
                offset.Kind != ScevKind.AddRecurrence || offset.Step.TryGetConstant(out long step) && step == 0)
                return false;

            access = NewAccess(instruction, node, place, offset);
            access.Root = rootName;
            return true;
        }

        private static Access NewAccess(GimpleStatementAnnotations instruction, GimpleOperandInfo node, GimplePlace original, Scev index)
        {
            index.Start.SplitConstant(out Scev? rest, out long offset);
            return new Access
            {
                Instruction = instruction,
                Node = node,
                Original = original,
                Index = index,
                StartRest = rest,
                StartOffset = offset,
            };
        }

        private bool RepeatsAddress(int size, int indexBits)
            => _target.IsRiscV || size is not (1 or 2 or 4 or 8) || indexBits < _pointerBits && !_target.IsArm;

        private bool TryDescribe(GimpleStatementAnnotations instruction, GimpleOperandInfo node, GimpleElementAccessExpression original,
            ScalarEvolution evolution, out Access access)
        {
            access = null!;
            var size = _target.SizeOf(original.Type);
            if (size <= 0 || GimpleTypes.IsVolatileOrAtomic(original.Type))
                return false;

            var baseNode = node.Children[0];
            var invariantBase = original.Expression.Type.Type is PointerType
                ? baseNode.Name is GimpleName pointer && !baseNode.IsAddress && evolution.IsLoopInvariant(pointer)
                : IsInvariantPlace(baseNode, evolution);
            if (!invariantBase)
                return false;

            var indexNode = node.Children[1];
            if (indexNode.Name is not GimpleName indexName || evolution.Analyze(indexName) is not Scev evolved)
                return false;
            int indexBits = evolution.IntegerBits(indexName.Type);
            if (indexBits > _pointerBits || Scev.Extend(evolved, _pointerBits, GimpleTypes.IsSigned(indexName.Type, _target)) is not Scev index)
                return false;
            if (index.Kind != ScevKind.AddRecurrence)
            {
                if (index.Kind == ScevKind.Constant || !index.IsInvariant || !RepeatsAddress(size, indexBits))
                    return false;
                index = Scev.AddRecurrence(index, Scev.Constant(0, _pointerBits), false, false);
            }
            else if (index.Step.TryGetConstant(out long step) && step == 0)
                return false;

            access = NewAccess(instruction, node, original, index);
            access.NarrowIndex = indexBits < _pointerBits;
            return true;
        }

        private static bool IsInvariantPlace(GimpleOperandInfo node, ScalarEvolution evolution)
        {
            if (node.Name is not null)
                return false;
            switch (node.Original)
            {
                case GimpleSymbolValue:
                case GimpleTemporaryValue:
                    return node.Children.Length == 0;
                case GimpleElementAccessExpression access when node.Children.Length == 2:
                    return IsInvariantValue(node.Children[1], evolution) &&
                        (access.Expression.Type.Type is PointerType
                            ? IsInvariantValue(node.Children[0], evolution)
                            : IsInvariantPlace(node.Children[0], evolution));
                case GimpleMemberAccessExpression member when node.Children.Length == 1:
                    return member.ThroughPointer ? IsInvariantValue(node.Children[0], evolution) : IsInvariantPlace(node.Children[0], evolution);
                case GimpleIndirectExpression when node.Children.Length == 1:
                    return IsInvariantValue(node.Children[0], evolution);
                default:
                    return false;
            }
        }

        private static bool IsInvariantValue(GimpleOperandInfo node, ScalarEvolution evolution)
            => node.Original is GimpleConstantValue && node.Children.Length == 0 ||
               node.Name is GimpleName name && !node.IsAddress && evolution.IsLoopInvariant(name);

        private bool SameGroup(Access left, Access right)
            => ReferenceEquals(left.Root, right.Root) && SameType(left.Original.Type, right.Original.Type) &&
               left.Index.Step.IsEquivalentTo(right.Index.Step) &&
               (left.StartRest is null ? right.StartRest is null : right.StartRest is not null && left.StartRest.IsEquivalentTo(right.StartRest)) &&
               (left.Root is null ? SameOperand(left.Node.Children[0], right.Node.Children[0])
                   : (left.StartOffset - right.StartOffset) % _target.SizeOf(left.Original.Type) == 0);

        private static bool SameType(QualifiedType left, QualifiedType right)
            => ReferenceEquals(left.Type, right.Type) && left.Qualifiers == right.Qualifiers;

        private static bool SameOperand(GimpleOperandInfo left, GimpleOperandInfo right)
        {
            if (left.Name is not null || right.Name is not null)
                return ReferenceEquals(left.Name, right.Name) && left.Role == right.Role;
            if (left.Children.Length != right.Children.Length)
                return false;
            var same = (left.Original, right.Original) switch
            {
                (GimpleConstantValue a, GimpleConstantValue b) => Equals(a.Value, b.Value) && SameType(a.Type, b.Type),
                (GimpleSymbolValue a, GimpleSymbolValue b) => ReferenceEquals(a.Symbol, b.Symbol),
                (GimpleTemporaryValue a, GimpleTemporaryValue b) => a.Ordinal == b.Ordinal,
                (GimpleMemberAccessExpression a, GimpleMemberAccessExpression b) => ReferenceEquals(a.Field, b.Field) && a.ThroughPointer == b.ThroughPointer,
                (GimpleElementAccessExpression, GimpleElementAccessExpression) => true,
                (GimpleIndirectExpression, GimpleIndirectExpression) => true,
                _ => false,
            };
            if (!same)
                return false;
            for (var i = 0; i < left.Children.Length; i++)
            {
                if (!SameOperand(left.Children[i], right.Children[i]))
                    return false;
            }
            return true;
        }

        // x86 and the bytecode address base + index * 1, 2, 4 or 8 directly
        private bool IsIndexable(Group group)
        {
            if (group.First.Root is not null)
                return group.First.Index.Step.TryGetConstant(out long step) && step is 1 or 2 or 4 or 8;
            var size = _target.SizeOf(group.First.Original.Type);
            return size is 1 or 2 or 4 or 8 && group.First.Index.Step.TryGetConstant(out _);
        }

        private void StrengthReduce(Shape shape, Group group, List<GimpleStatementAnnotations> preheader,
            List<GimpleStatementAnnotations> latch, Dictionary<GimpleOperandInfo, GimpleOperandInfo> replacements)
        {
            var first = group.First;
            var elementType = first.Original.Type;
            var pointerType = new QualifiedType(TypeCatalog.Instance.PointerTo(elementType));
            var bytePointer = new QualifiedType(TypeCatalog.Instance.PointerTo(TypeCatalog.Instance.Builtin(BuiltinTypeKind.UnsignedChar)));
            int size = _target.SizeOf(elementType);
            int unit = first.Root is null ? 1 : size;
            var origin = first.StartOffset;
            var startIndex = first.StartRest is null
                ? Constant(origin)
                : Materialize(Scev.Add(first.StartRest, Scev.Constant(origin, _pointerBits), false)!, shape.Preheader, preheader);
            GimpleName start;
            if (first.Root is GimpleName root)
            {
                GimpleName raw = Emit(shape.Preheader, preheader, GimpleTreeCode.NopExpr, bytePointer, root);
                start = Emit(shape.Preheader, preheader, GimpleTreeCode.NopExpr, pointerType,
                    Emit(shape.Preheader, preheader, GimpleTreeCode.PointerPlusExpr, bytePointer, raw, startIndex));
            }
            else
            {
                start = EmitAddressOf(shape.Preheader, preheader, pointerType, new GimpleElementAccessExpression(
                    GimpleNameMaterializer.MaterializeValue(first.Node.Children[0]), startIndex, elementType, first.Original.Syntax));
            }
            if (first.IsFixed)
            {
                ReplaceMembers(group, start, unit, replacements);
                return;
            }
            var step = Materialize(first.Index.Step, shape.Preheader, preheader);

            var variable = NewVariable(pointerType);
            var current = NewName(variable);
            var next = NewName(variable);
            AddPhi(shape, variable, current, start, next);
            if (first.Index.Step.TryGetConstant(out long stride) && stride % unit == 0)
            {
                latch.Add(NewAssign(shape.Latch, next, GimpleTreeCode.PointerPlusExpr, current, Constant(stride / unit)));
            }
            else
            {
                GimpleValue bytes = size == unit ? step : Emit(shape.Preheader, preheader, GimpleTreeCode.MultExpr, _indexType, step, Constant(size));
                var raw = Emit(shape.Latch, latch, GimpleTreeCode.NopExpr, bytePointer, current);
                var advanced = Emit(shape.Latch, latch, GimpleTreeCode.PointerPlusExpr, bytePointer, raw, bytes);
                latch.Add(NewAssign(shape.Latch, next, GimpleTreeCode.NopExpr, advanced));
            }
            group.Start = start;
            group.Pointer = current;
            group.Next = next;
            ReplaceMembers(group, current, unit, replacements);
        }

        private void ReplaceMembers(Group group, GimpleName pointer, int unit, Dictionary<GimpleOperandInfo, GimpleOperandInfo> replacements)
        {
            QualifiedType elementType = group.First.Original.Type;
            foreach (Access member in group.Members)
            {
                long displacement = (member.StartOffset - group.First.StartOffset) / unit;
                GimpleValue replacement = displacement == 0
                    ? new GimpleIndirectExpression(pointer, elementType, member.Original.Syntax)
                    : new GimpleElementAccessExpression(pointer, Constant(displacement), elementType, member.Original.Syntax);
                replacements[member.Node] = SsaRewriting.Build(replacement, member.Node.Role, member.Node.ReadsMemory);
            }
        }

        private void Widen(Shape shape, Group group, List<GimpleStatementAnnotations> preheader,
            List<GimpleStatementAnnotations> latch, Dictionary<GimpleOperandInfo, GimpleOperandInfo> replacements,
            Dictionary<long, (GimpleName Counter, GimpleName Next)> widened)
        {
            var first = group.First;
            if (!first.NarrowIndex || !first.Index.Step.TryGetConstant(out var stride))
                return;
            GimpleName counter;
            if (widened.TryGetValue(stride, out (GimpleName Counter, GimpleName Next) existing))
            {
                counter = existing.Counter;
            }
            else
            {
                var variable = NewVariable(_indexType);
                counter = NewName(variable);
                var next = NewName(variable);
                AddPhi(shape, variable, counter, Emit(shape.Preheader, preheader, GimpleTreeCode.IntegerCst, _indexType, Constant(0)), next);
                latch.Add(NewAssign(shape.Latch, next, GimpleTreeCode.PlusExpr, counter, Constant(stride)));
                widened.Add(stride, (counter, next));
            }

            // The members start a constant number of elements apart, which their addresses carry off one base
            QualifiedType elementType = first.Original.Type;
            var pointerType = new QualifiedType(TypeCatalog.Instance.PointerTo(elementType));
            long origin = first.StartOffset;
            GimpleValue baseValue = GimpleNameMaterializer.MaterializeValue(first.Node.Children[0]);
            if (first.StartRest is not null || origin != 0)
            {
                GimpleValue start = first.StartRest is null
                    ? Constant(origin)
                    : Materialize(Scev.Add(first.StartRest, Scev.Constant(origin, _pointerBits), false)!, shape.Preheader, preheader);
                baseValue = EmitAddressOf(shape.Preheader, preheader, pointerType,
                    new GimpleElementAccessExpression(baseValue, start, elementType, first.Original.Syntax));
            }

            foreach (var member in group.Members)
            {
                var element = new GimpleElementAccessExpression(baseValue, counter, elementType, member.Original.Syntax);
                long displacement = member.StartOffset - origin;
                GimpleValue access = displacement == 0
                    ? element
                    : new GimpleElementAccessExpression(new GimpleAddressOfExpression(element, pointerType, member.Original.Syntax),
                        Constant(displacement), elementType, member.Original.Syntax);
                replacements[member.Node] = SsaRewriting.Build(access, member.Node.Role, member.Node.ReadsMemory);
            }
        }

        private GimpleStatementAnnotations? RewriteExitTest(Shape shape, ScalarEvolution evolution, List<Group> reduced,
            Dictionary<long, (GimpleName Counter, GimpleName Next)> widened, List<GimpleStatementAnnotations> preheader,
            Dictionary<GimpleStatementAnnotations, GimpleStatementAnnotations> rewritten)
        {
            if (shape.ExitTest?.Statement is not GimpleCondStatement test || _pointerBits != 64)
                return null;
            var ivOnLeft = IsRecurrence(test.Lhs, evolution) && IsInvariantOperand(test.Rhs, evolution);
            if (!ivOnLeft && !(IsRecurrence(test.Rhs, evolution) && IsInvariantOperand(test.Lhs, evolution)))
                return null;
            var variable = (GimpleName)(ivOnLeft ? test.Lhs : test.Rhs);
            var bound = ivOnLeft ? test.Rhs : test.Lhs;
            var signed = GimpleTypes.IsSigned(variable.Type, _target);
            var bits = evolution.IntegerBits(variable.Type);
            // A full-width counter has no wider type to absorb a wrap, so it must not wrap at all
            if (bits == 0 || evolution.IntegerBits(bound.Type) != bits || bits == 64 && !_pointerWalk ||
                evolution.Analyze(variable) is not Scev recurrence || recurrence.Kind != ScevKind.AddRecurrence ||
                bits == 64 && !(signed ? recurrence.NoSignedWrap : recurrence.NoUnsignedWrap) ||
                !recurrence.Step.TryGetConstant(out var stride) ||
                Scev.Extend(recurrence, 64, signed) is not Scev wide || wide.Kind != ScevKind.AddRecurrence ||
                evolution.Analyze(bound) is not Scev boundValue ||
                Scev.Extend(boundValue, 64, signed) is not Scev wideBound ||
                !IsDeadAfterRewrite(variable, shape.ExitTest, rewritten, new HashSet<GimpleName>()))
                return null;

            var code = ivOnLeft ? test.Code : Swap(test.Code);
            var continueCode = shape.ExitWhenTrue ? ScalarEvolution.Invert(code) : code;

            if (!_pointerWalk)
            {
                if (!widened.TryGetValue(stride, out (GimpleName Counter, GimpleName Next) widenedCounter))
                    return null;
                GimpleValue limit = Difference(wideBound, wide.Start, shape.Preheader, preheader);
                GimpleName counter = widenedCounter.Counter;
                // The latch compares the counter that has already stepped
                if (shape.ExitAtLatch)
                {
                    counter = widenedCounter.Next;
                    limit = Emit(shape.Preheader, preheader, GimpleTreeCode.PlusExpr, _indexType, limit, Constant(stride));
                }
                var widenedTest = ivOnLeft ? test.WithOperands(test.Code, counter, limit) : test.WithOperands(test.Code, limit, counter);
                return NewCondition(shape.ExitTest, widenedTest);
            }

            Group? group = reduced.FirstOrDefault(candidate => candidate.First.Root is null && candidate.First.Index.Step.TryGetConstant(out long step) && step == stride);
            if (group?.Start is null || group.Pointer is null || group.Next is null || stride is not (1 or -1))
                return null;
            var extra = continueCode switch
            {
                GimpleTreeCode.LtExpr when stride == 1 => 0,
                GimpleTreeCode.LeExpr when stride == 1 => 1,
                GimpleTreeCode.GtExpr when stride == -1 => 0,
                GimpleTreeCode.GeExpr when stride == -1 => 1,
                GimpleTreeCode.NeExpr when signed => 0,
                _ => -1,
            };
            if (extra < 0)
                return null;
            // A test at the latch sees the range only after one trip, so it may not start empty, where the pointer would run past the end
            GimpleTreeCode entryCode = continueCode == GimpleTreeCode.NeExpr ? stride == 1 ? GimpleTreeCode.LtExpr : GimpleTreeCode.GtExpr : continueCode;
            if (shape.ExitAtLatch && !EntersRange(shape, variable, entryCode, bound))
                return null;
            // The latch compares the pointer that has already stepped, one element past the one the counter belongs to
            if (shape.ExitAtLatch)
                extra++;

            // != stops only on the exact trip count, which a reversed range would step past
            GimpleValue distance;
            if (wide.Start.TryGetConstant(out var first) && wideBound.TryGetConstant(out var last))
            {
                Int128 from = signed ? (Int128)first : (ulong)first;
                Int128 to = signed ? (Int128)last : (ulong)last;
                var trips = Int128.Max(0, (stride == 1 ? to - from : from - to) + extra);
                if (trips > long.MaxValue)
                    return null;
                distance = Constant(stride == 1 ? (long)trips : -(long)trips);
            }
            else if (shape.ExitAtLatch)
            {
                distance = stride == 1
                    ? Difference(wideBound, wide.Start, shape.Preheader, preheader)
                    : Difference(wide.Start, wideBound, shape.Preheader, preheader);
                distance = Emit(shape.Preheader, preheader, GimpleTreeCode.PlusExpr, _indexType, distance, Constant(extra));
                if (stride == -1)
                    distance = Emit(shape.Preheader, preheader, GimpleTreeCode.NegateExpr, _indexType, distance);
            }
            else
            {
                var forward = continueCode == GimpleTreeCode.NeExpr ||
                    stride == 1 && wide.Start.TryGetConstant(out first) && first == 0 && !GimpleTypes.IsSigned(bound.Type, _target) ||
                    IsKnownForward(shape, recurrence.Start, variable.Type, bound, stride);
                // A full-width difference can overflow, and its sign then no longer tells an empty range
                if (!forward && bits == 64 && !((stride == 1 ? wide.Start : wideBound).TryGetConstant(out var subtracted) && subtracted == 0))
                    return null;
                distance = stride == 1
                    ? Difference(wideBound, wide.Start, shape.Preheader, preheader)
                    : Difference(wide.Start, wideBound, shape.Preheader, preheader);
                if (extra != 0)
                    distance = Emit(shape.Preheader, preheader, GimpleTreeCode.PlusExpr, _indexType, distance, Constant(1));
                if (!forward)
                {
                    // A range that is empty from the start has to leave on the first test
                    var sign = Emit(shape.Preheader, preheader, GimpleTreeCode.RshiftExpr, _indexType, distance, Constant(63));
                    var negative = Emit(shape.Preheader, preheader, GimpleTreeCode.BitAndExpr, _indexType, distance, sign);
                    distance = Emit(shape.Preheader, preheader, GimpleTreeCode.MinusExpr, _indexType, distance, negative);
                }
                if (stride == -1)
                    distance = Emit(shape.Preheader, preheader, GimpleTreeCode.NegateExpr, _indexType, distance);
            }
            var end = Emit(shape.Preheader, preheader, GimpleTreeCode.PointerPlusExpr, group.Start.Type, group.Start, distance);
            var inside = shape.ExitWhenTrue ? test.WhenFalse : test.WhenTrue;
            var outside = shape.ExitWhenTrue ? test.WhenTrue : test.WhenFalse;
            GimpleName pointer = shape.ExitAtLatch ? group.Next : group.Pointer;
            return NewCondition(shape.ExitTest, new GimpleCondStatement(GimpleTreeCode.NeExpr, pointer, end, inside, outside, test.Syntax));
        }

        private bool IsKnownForward(Shape shape, Scev start, QualifiedType type, GimpleValue bound, long stride)
        {
            GimpleValue? first = start.Kind switch
            {
                ScevKind.Invariant => start.Name,
                ScevKind.Constant => new GimpleConstantValue(start.Bits == 64
                    ? GimpleTypes.IsSigned(type, _target) ? (object)start.Value : (ulong)start.Value
                    : GimpleTypes.IsSigned(type, _target) ? (object)(int)start.Value : (uint)start.Value, type),
                _ => null,
            };
            if (_ranges is null || first is null)
                return false;
            return stride == 1
                ? _ranges.Proves(shape.Preheader, bound, GimpleTreeCode.GeExpr, first)
                : _ranges.Proves(shape.Preheader, first, GimpleTreeCode.GeExpr, bound);
        }

        private static bool IsRecurrence(GimpleValue value, ScalarEvolution evolution)
            => value is GimpleName name && evolution.Analyze(name)?.Kind == ScevKind.AddRecurrence;

        private static bool IsInvariantOperand(GimpleValue value, ScalarEvolution evolution)
            => value is GimpleConstantValue || value is GimpleName name && (evolution.IsLoopInvariant(name) || evolution.Analyze(name)?.IsInvariant == true);

        private static GimpleTreeCode Swap(GimpleTreeCode code) => code switch
        {
            GimpleTreeCode.LtExpr => GimpleTreeCode.GtExpr,
            GimpleTreeCode.LeExpr => GimpleTreeCode.GeExpr,
            GimpleTreeCode.GtExpr => GimpleTreeCode.LtExpr,
            GimpleTreeCode.GeExpr => GimpleTreeCode.LeExpr,
            _ => code,
        };

        private bool IsDeadAfterRewrite(GimpleName name, GimpleStatementAnnotations? test,
            Dictionary<GimpleStatementAnnotations, GimpleStatementAnnotations> rewritten, HashSet<GimpleName> visiting)
        {
            if (!visiting.Add(name))
                return true;
            foreach (var use in _function.GetImmediateUses(name))
            {
                if (!_analysis.Spend())
                    return false;
                if (use.Kind == GimpleUseKind.Phi)
                {
                    if (use.Statement is not GimplePhi phi || !IsDeadAfterRewrite(phi.Result, test, rewritten, visiting))
                        return false;
                    continue;
                }
                if (use.Statement is null || !_instructions.TryGetValue(use.Statement, out var instruction))
                    return false;
                if (ReferenceEquals(instruction, test))
                    continue;
                if (rewritten.TryGetValue(instruction, out var replacement))
                {
                    if (replacement.Uses.Any(other => ReferenceEquals(other.Name, name)))
                        return false;
                    continue;
                }
                if (instruction.Statement is not GimpleAssignStatement ||
                    (instruction.Flags & (GimpleStatementFlags.ReadsMemory | GimpleStatementFlags.WritesMemory | GimpleStatementFlags.ContainsCall)) != 0 ||
                    instruction.Definitions.Length != 1 ||
                    !IsDeadAfterRewrite(instruction.Definitions[0].Name, test, rewritten, visiting))
                    return false;
            }
            return true;
        }

        private GimpleValue Difference(Scev minuend, Scev subtrahend, ControlFlowBlock block, List<GimpleStatementAnnotations> sink)
            => subtrahend.TryGetConstant(out var constant)
                ? Materialize(Scev.Add(minuend, Scev.Constant(-constant, minuend.Bits), false)!, block, sink)
                : Emit(block, sink, GimpleTreeCode.MinusExpr, _indexType, Materialize(minuend, block, sink), Materialize(subtrahend, block, sink));

        private GimpleValue Materialize(Scev value, ControlFlowBlock block, List<GimpleStatementAnnotations> sink)
        {
            var type = value.Bits == _pointerBits ? _indexType : TypeCatalog.Instance.Builtin(BuiltinTypeKind.Int);
            switch (value.Kind)
            {
                case ScevKind.Constant:
                    return new GimpleConstantValue(value.Bits == 64 ? value.Value : (object)(int)value.Value, type);
                case ScevKind.Invariant:
                    return value.Name!;
                case ScevKind.Extend:
                    {
                        var operand = Materialize(value.Left!, block, sink);
                        if (GimpleTypes.IsSigned(operand.Type, _target) != value.SignExtend)
                        {
                            var sameWidth = TypeCatalog.Instance.Builtin(value.SignExtend ? BuiltinTypeKind.Int : BuiltinTypeKind.UnsignedInt);
                            operand = Emit(block, sink, GimpleTreeCode.NopExpr, sameWidth, operand);
                        }
                        return Emit(block, sink, GimpleTreeCode.NopExpr, type, operand);
                    }
                case ScevKind.Add:
                    return Emit(block, sink, GimpleTreeCode.PlusExpr, type, Materialize(value.Left!, block, sink), Materialize(value.Right!, block, sink));
                case ScevKind.Multiply:
                    return Emit(block, sink, GimpleTreeCode.MultExpr, type, Materialize(value.Left!, block, sink), Materialize(value.Right!, block, sink));
                default:
                    throw new InvalidOperationException("A recurrence has no value outside its loop.");
            }
        }

        private GimpleConstantValue Constant(long value)
            => new(_pointerBits == 64 ? value : (object)(int)value, _indexType);

        private GimpleName EmitAddressOf(ControlFlowBlock block, List<GimpleStatementAnnotations> sink, QualifiedType type, GimplePlace place)
            => Emit(block, sink, GimpleTreeCode.AddrExpr, type, new GimpleAddressOfExpression(place, type, place.Syntax));

        private GimpleName Emit(ControlFlowBlock block, List<GimpleStatementAnnotations> sink, GimpleTreeCode code, QualifiedType type, params GimpleValue[] operands)
        {
            var name = NewName(NewVariable(type));
            sink.Add(NewAssign(block, name, code, operands));
            return name;
        }

        private GimpleStatementAnnotations NewAssign(ControlFlowBlock block, GimpleName result, GimpleTreeCode code, params GimpleValue[] operands)
        {
            var statement = operands.Length == 1 && code is GimpleTreeCode.AddrExpr or GimpleTreeCode.IntegerCst or GimpleTreeCode.SsaName
                ? GimpleAssignStatement.Single(result, operands[0])
                : new GimpleAssignStatement(result, code, operands.ToImmutableArray());
            var expressions = operands.Select(operand => SsaRewriting.Build(operand, GimpleOperandRole.Value, readsMemory: false)).ToImmutableArray();
            var definition = new GimpleDefinition(result, GimpleDefinitionKind.Statement, block, statement, result, parameter: null);
            _newDefinitions.Add(definition);
            return new GimpleStatementAnnotations(_nextStatement++, block, statement, statement, expressions,
                SsaRewriting.CollectUses(expressions, block, statement), ImmutableArray.Create(definition), null, null, GimpleStatementFlags.None);
        }

        private GimpleStatementAnnotations NewCondition(GimpleStatementAnnotations previous, GimpleCondStatement statement)
        {
            var expressions = ImmutableArray.Create(
                SsaRewriting.Build(statement.Lhs, GimpleOperandRole.Value, readsMemory: false),
                SsaRewriting.Build(statement.Rhs, GimpleOperandRole.Value, readsMemory: false));
            return new GimpleStatementAnnotations(previous.Ordinal, previous.Block, statement, statement, expressions,
                SsaRewriting.CollectUses(expressions, previous.Block, statement), ImmutableArray<GimpleDefinition>.Empty, null, null, GimpleStatementFlags.None);
        }

        private GimpleStatementAnnotations Rewrite(GimpleStatementAnnotations instruction, Dictionary<GimpleOperandInfo, GimpleOperandInfo> replacements)
            => SsaRewriting.Rewrite(instruction, node => replacements.TryGetValue(node, out var replacement) ? replacement : null, _redefinitions);

        private GimpleVariable NewVariable(QualifiedType type)
        {
            var temporary = new GimpleTemporaryValue(_nextTemporary++, type);
            var variable = new GimpleVariable(_nextVariable++, GimpleVariableKind.Temporary, null, temporary, type, temporary.Name);
            _variables.Add(variable);
            var undefined = new GimpleName(variable, 0, isUndefined: true);
            _undefined.Add(variable, undefined);
            _newDefinitions.Add(new GimpleDefinition(undefined, GimpleDefinitionKind.Undefined, block: null, statement: null, target: null, parameter: null));
            return variable;
        }

        private readonly Dictionary<GimpleVariable, int> _versions = new();

        private GimpleName NewName(GimpleVariable variable)
        {
            _versions.TryGetValue(variable, out var version);
            _versions[variable] = ++version;
            return new GimpleName(variable, version, isUndefined: false);
        }

        private void AddPhi(Shape shape, GimpleVariable variable, GimpleName result, GimpleName initial, GimpleName next)
        {
            var definition = new GimpleDefinition(result, GimpleDefinitionKind.Phi, shape.Loop.Header, statement: null, target: result, parameter: null);
            _newDefinitions.Add(definition);
            var phi = new GimplePhi(_nextPhi++, shape.Loop.Header, variable, result,
                ImmutableArray.Create(new GimplePhiOperand(shape.EntryEdge, initial), new GimplePhiOperand(shape.BackEdge, next)));
            if (!_phis.TryGetValue(shape.Loop.Header, out var list))
                _phis.Add(shape.Loop.Header, list = new List<GimplePhi>());
            list.Add(phi);
        }

        private void Append(ControlFlowBlock block, List<GimpleStatementAnnotations> statements)
        {
            if (statements.Count == 0)
                return;
            if (!_appended.TryGetValue(block, out var list))
                _appended.Add(block, list = new List<GimpleStatementAnnotations>());
            list.AddRange(statements);
        }

        private GimpleFunctionAnnotations Rebuild()
        {
            var blocks = ImmutableArray.CreateBuilder<GimpleBlockAnnotations>(_function.Blocks.Length);
            var uses = ImmutableArray.CreateBuilder<GimpleUse>();
            foreach (var block in _function.Blocks)
            {
                var statements = new List<GimpleStatementAnnotations>(block.Statements.Length);
                foreach (var instruction in block.Statements)
                    statements.Add(_replacements.TryGetValue(instruction, out var replacement) ? replacement : instruction);
                if (_appended.TryGetValue(block.ControlFlowBlock, out var appended))
                {
                    var at = statements.Count != 0 && statements[^1].Statement.IsTerminator ? statements.Count - 1 : statements.Count;
                    statements.InsertRange(at, appended);
                }
                foreach (var instruction in statements)
                    uses.AddRange(instruction.Uses);
                var phis = _phis.TryGetValue(block.ControlFlowBlock, out var added) ? block.Phis.AddRange(added) : block.Phis;
                blocks.Add(new GimpleBlockAnnotations(block.ControlFlowBlock, phis, statements.ToImmutableArray()));
            }

            var definitions = ImmutableArray.CreateBuilder<GimpleDefinition>(_function.Definitions.Length + _newDefinitions.Count);
            foreach (var definition in _function.Definitions)
                definitions.Add(_redefinitions.TryGetValue(definition, out var redefined) ? redefined : definition);
            definitions.AddRange(_newDefinitions);

            var undefined = new Dictionary<GimpleVariable, GimpleName>(_undefined);
            foreach (var variable in _function.Variables)
                undefined.Add(variable, _function.GetUndefinedName(variable));

            return new GimpleFunctionAnnotations(_function.ControlFlowFunction, _function.MemoryVariable,
                _function.Variables.AddRange(_variables), blocks.ToImmutable(), definitions.ToImmutable(), uses.ToImmutable(),
                _function.Problems, undefined, _valueNumberingOptions, _function.Target);
        }
    }
}
