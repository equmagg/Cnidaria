using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.C;

internal static class AutoVectorization
{
    public static GimpleFunctionAnnotations Optimize(GimpleFunctionAnnotations function, TargetInfo target,
        SsaOptimizationOptions options, ValueNumberingOptions valueNumberingOptions)
    {
        if (!options.EnableAutoVectorization || options.MaxLoopAnalysisWork <= 0 || function.Problems.Length != 0 || !VectorCapabilities.Supported(target))
            return function;
        var loops = new NaturalLoopAnalysis(function.ControlFlowFunction, options.MaxLoopAnalysisWork);
        if (loops.Remaining <= 0 || loops.Loops.Count == 0)
            return function;
        var definitions = new Dictionary<GimpleName, GimpleStatementAnnotations>();
        var blocks = new Dictionary<ControlFlowBlock, GimpleBlockAnnotations>();
        foreach (GimpleBlockAnnotations block in function.Blocks)
        {
            blocks.Add(block.ControlFlowBlock, block);
            foreach (GimpleStatementAnnotations instruction in block.Statements)
            {
                foreach (GimpleDefinition definition in instruction.Definitions)
                    definitions[definition.Name] = instruction;
            }
        }
        SsaRewriting.GraphEditor? editor = null;
        foreach (NaturalLoop loop in loops.Loops)
        {
            if (!loops.Spend())
                break;
            var analysis = new Analysis(function, target, loops, definitions, blocks, loop);
            if (analysis.Analyze())
            {
                editor ??= new SsaRewriting.GraphEditor(function, valueNumberingOptions);
                new Transform(analysis, editor).Run();
            }
        }

        return editor is null ? function : editor.Finish();
    }

    private sealed record Access(GimplePlace Place, GimpleValue Base, Scev Index, bool Writes);
    private sealed record Reduction(GimplePhi Phi, GimpleName Next, GimpleAssignStatement Update);

    private sealed class Analysis
    {
        public readonly GimpleFunctionAnnotations Function;
        public readonly TargetInfo Target;
        public readonly NaturalLoopAnalysis Loops;
        public readonly Dictionary<GimpleName, GimpleStatementAnnotations> Definitions;
        public readonly Dictionary<ControlFlowBlock, GimpleBlockAnnotations> Blocks;
        public readonly NaturalLoop Loop;
        public readonly List<GimpleStatementAnnotations> Body = new();
        public readonly List<Access> Accesses = new();
        public readonly List<(Access Left, Access Right)> Checks = new();
        public readonly List<Reduction> Reductions = new();
        public readonly HashSet<GimpleName> VectorValues = new();
        public readonly HashSet<GimpleName> ScalarValues = new();
        public readonly HashSet<GimpleName> LiveOuts = new();
        public readonly Dictionary<GimpleName, GimplePhi> Selections = new();
        public readonly List<GimpleCondStatement> Conditions = new();
        public GimplePhi Induction { get; private set; } = null!;
        public GimpleValue Limit { get; private set; } = null!;
        public ControlFlowBlock Latch { get; private set; } = null!;
        public ControlFlowBlock Exiting { get; private set; } = null!;
        public ControlFlowBlock Exit { get; private set; } = null!;
        public ScalarEvolution Evolution { get; private set; } = null!;
        public int ElementSize { get; private set; }
        public QualifiedType ElementType { get; private set; }
        public bool ExitAtLatch { get; private set; }
        public GimpleCondStatement ExitTest { get; private set; } = null!;
        public bool Scalable => Target.IsRiscV;
        public int FixedSize => Target.IsX86 && Target.HasFeature(TargetArchitectureFeatures.X86Avx512) ? 64 : Target.IsX86 && (Target.HasFeature(TargetArchitectureFeatures.X86Avx2) ||
            Target.HasFeature(TargetArchitectureFeatures.X86Avx) && !_integerElements) ? 32 : 16;
        private bool _integerElements;
        private readonly HashSet<GimpleName> _pending = new();

        public Analysis(GimpleFunctionAnnotations function, TargetInfo target, NaturalLoopAnalysis loops,
            Dictionary<GimpleName, GimpleStatementAnnotations> definitions, Dictionary<ControlFlowBlock, GimpleBlockAnnotations> blocks, NaturalLoop loop)
        {
            Function = function;
            Target = target;
            Loops = loops;
            Definitions = definitions;
            Blocks = blocks;
            Loop = loop;
        }

        public bool Analyze()
        {
            if (!Shape() || !FindReductions())
                return false;
            foreach (GimpleCondStatement condition in Conditions)
            {
                if (!VectorCapabilities.Comparison(Target, condition.Code, condition.Lhs.Type) ||
                    !SameRepresentation(condition.Lhs.Type, condition.Rhs.Type) || !Vector(condition.Lhs) || !Vector(condition.Rhs))
                    return false;
            }
            foreach (GimpleStatementAnnotations instruction in Body)
            {
                if (!Loops.Spend())
                    return false;
                if (instruction.Statement is GimpleNopStatement or GimpleDeclarationStatement)
                    continue;
                if (instruction.Statement is not GimpleAssignStatement assign ||
                    GimpleTypes.IsVolatileOrAtomic(assign.Lhs.Type) || assign.Operands.Any(static operand => GimpleTypes.IsVolatileOrAtomic(operand.Type)))
                    return false;
                if ((instruction.Flags & GimpleStatementFlags.WritesMemory) != 0 &&
                    (assign.Operands.Length != 1 || !Unconditional(instruction.Block) || !Access(assign.Lhs, true) || !Vector(assign.Operands[0])))
                    return false;
            }
            foreach (Reduction reduction in Reductions)
            {
                if (!SetElement(reduction.Phi.Result.Type) || !Vector(reduction.Next))
                    return false;
            }
            if (Accesses.Count == 0 || ElementSize == 0)
                return false;

            if (Input(Induction, Latch) is not GimpleName step)
                return false;
            foreach (GimpleUse use in Function.GetImmediateUses(step))
            {
                if (Loop.Blocks.Contains(use.Block) && !ReferenceEquals(use.Statement, Induction) && !ReferenceEquals(use.Statement, ExitTest))
                    return false;
            }
            foreach (GimpleStatementAnnotations instruction in Body)
            {
                if (instruction.Statement is not GimpleAssignStatement assign)
                    continue;
                if (assign.Lhs is GimpleName result)
                {
                    if (!VectorValues.Contains(result) && !ScalarValues.Contains(result) && !PureScalar(assign))
                        return false;
                    foreach (GimpleUse use in Function.GetImmediateUses(result))
                    {
                        if (!Loops.Spend() || !ExitAtLatch && !Loop.Blocks.Contains(use.Block))
                            return false;
                    }
                }
                if ((instruction.Flags & GimpleStatementFlags.ReadsMemory) != 0 &&
                    (assign.Lhs is not GimpleName loaded || !VectorValues.Contains(loaded)))
                    return false;
            }
            foreach (GimplePhi phi in Selections.Values)
            {
                if (!FindLiveOut(phi.Result) || LiveOuts.Contains(phi.Result) && (!ExitAtLatch || !Vector(phi.Result)))
                    return false;
            }
            if (Scalable)
            {
                // A latch exit observes the updated reduction, its header value would require the preceding scalar prefix
                foreach (GimplePhi phi in Blocks[Loop.Header].Phis)
                {
                    if (!FindLiveOut(phi.Result) || ExitAtLatch && LiveOuts.Contains(phi.Result) &&
                        phi != Induction && phi.Variable.Kind != GimpleVariableKind.Memory)
                        return false;
                }
                foreach (GimpleStatementAnnotations instruction in Body)
                {
                    foreach (GimpleDefinition definition in instruction.Definitions)
                    {
                        GimpleName name = definition.Name;
                        if (!FindLiveOut(name) || LiveOuts.Contains(name) && name.Variable.Kind != GimpleVariableKind.Memory &&
                            !VectorValues.Contains(name) && !Scalar(name))
                            return false;
                    }
                }
            }
            for (int i = 0; i < Accesses.Count; i++)
            {
                for (int j = 0; j < i; j++)
                {
                    if (!Loops.Spend())
                        return false;
                    Access left = Accesses[i];
                    Access right = Accesses[j];
                    if ((!left.Writes && !right.Writes) || SameBase(left.Base, right.Base) && left.Index.IsEquivalentTo(right.Index))
                        continue;
                    // Versioning cost is quadratic in the distinct references, keep it below a small loop body
                    if (Checks.Count == 8)
                        return false;
                    Checks.Add((left, right));
                }
            }

            return true;
        }

        private bool FindLiveOut(GimpleName name)
        {
            foreach (GimpleUse use in Function.GetImmediateUses(name))
            {
                if (!Loops.Spend())
                    return false;
                if (!Loop.Blocks.Contains(use.Block))
                    LiveOuts.Add(name);
            }

            return true;
        }

        private static bool SameBase(GimpleValue left, GimpleValue right)
            => ReferenceEquals(left, right) || left is GimpleSymbolValue a && right is GimpleSymbolValue b && ReferenceEquals(a.Symbol, b.Symbol);

        private bool Shape()
        {
            if (Loop.Preheader is not ControlFlowBlock preheader || !Blocks.TryGetValue(Loop.Header, out GimpleBlockAnnotations? header) ||
                Loop.Header.Predecessors.Length != 2 || !Blocks.TryGetValue(preheader, out GimpleBlockAnnotations? entry) ||
                entry.Statements.Length == 0 || entry.Statements[^1].Statement is not GimpleGotoStatement)
                return false;
            ControlFlowBlock[] latches = Loop.Header.UniquePredecessors.Where(Loop.Blocks.Contains).ToArray();
            if (latches.Length != 1)
                return false;
            Latch = latches[0];
            var incoming = new Dictionary<ControlFlowBlock, int>();
            var ready = new Queue<ControlFlowBlock>();
            foreach (ControlFlowBlock block in Loop.Blocks)
            {
                int count = block == Loop.Header ? 0 : block.UniquePredecessors.Length;
                incoming.Add(block, count);
                if (count == 0)
                    ready.Enqueue(block);
            }
            GimpleCondStatement? test = null;
            bool trueInside = false;
            int visited = 0;
            while (ready.TryDequeue(out ControlFlowBlock? current))
            {
                if (!Loops.Spend() || !Blocks.TryGetValue(current, out GimpleBlockAnnotations? block) || block.Statements.Length == 0)
                    return false;
                visited++;
                GimpleStatement terminator = block.Statements[^1].Statement;
                if (terminator is GimpleCondStatement condition)
                {
                    if (!Function.ControlFlowFunction.TryGetBlock(condition.WhenTrue, out ControlFlowBlock? whenTrue) || whenTrue is null ||
                        !Function.ControlFlowFunction.TryGetBlock(condition.WhenFalse, out ControlFlowBlock? whenFalse) || whenFalse is null)
                        return false;
                    bool containsTrue = Loop.Blocks.Contains(whenTrue);
                    bool containsFalse = Loop.Blocks.Contains(whenFalse);
                    if (containsTrue && containsFalse)
                    {
                        if (!Unconditional(current) && GimpleTypes.IsFloating(condition.Lhs.Type))
                            return false;
                        Conditions.Add(condition);
                    }
                    else
                    {
                        if (test is not null || containsTrue == containsFalse)
                            return false;
                        test = condition;
                        Exiting = current;
                        Exit = containsTrue ? whenFalse : whenTrue;
                        trueInside = containsTrue;
                        ExitAtLatch = (containsTrue ? whenTrue : whenFalse) == Loop.Header;
                        if (ExitAtLatch ? current != Latch : current != Loop.Header)
                            return false;
                        if (!ExitAtLatch && block.Statements.Take(block.Statements.Length - 1).Any(static instruction =>
                            instruction.Statement is not (GimpleNopStatement or GimpleDeclarationStatement)))
                            return false;
                    }
                }
                else if (terminator is not GimpleGotoStatement || current.UniqueSuccessors.Any(successor => !Loop.Blocks.Contains(successor)))
                    return false;
                if (current != Loop.Header)
                {
                    foreach (GimplePhi selection in block.Phis)
                    {
                        if (selection.Variable.Kind != GimpleVariableKind.Memory)
                            Selections.Add(selection.Result, selection);
                    }
                }
                Body.AddRange(block.Statements.Take(block.Statements.Length - 1));
                foreach (ControlFlowBlock successor in current.UniqueSuccessors)
                {
                    if (successor != Loop.Header && incoming.TryGetValue(successor, out int count) && --count == 0)
                        ready.Enqueue(successor);
                    if (successor != Loop.Header && incoming.ContainsKey(successor))
                        incoming[successor]--;
                }
            }
            // Removing the one backedge must leave an acyclic iteration with no side exit
            if (visited != Loop.Blocks.Count || test is null)
                return false;
            ExitTest = test;
            GimpleTreeCode code = trueInside ? test.Code : ScalarEvolution.Invert(test.Code);
            GimpleValue counter = test.Lhs;
            Limit = test.Rhs;
            if (code == GimpleTreeCode.GtExpr)
            {
                (counter, Limit) = (Limit, counter);
                code = GimpleTreeCode.LtExpr;
            }
            if (code != GimpleTreeCode.LtExpr || counter is not GimpleName iv || !GimpleTypes.IsIntegerLike(iv.Type) ||
                Target.SizeOf(iv.Type) > Target.PointerSize || !SameRepresentation(iv.Type, Limit.Type))
                return false;
            GimplePhi? phi = header.Phis.FirstOrDefault(candidate =>
                ReferenceEquals(ExitAtLatch ? Input(candidate, Latch) : candidate.Result, counter));
            if (phi is null)
                return false;
            Induction = phi;
            Evolution = new ScalarEvolution(Loop, preheader, Latch, Target, Definitions, test, !trueInside, phi.Result);
            if (!Invariant(Limit) || Evolution.Analyze(phi.Result) is not Scev recurrence || recurrence.Kind != ScevKind.AddRecurrence ||
                !recurrence.Step.TryGetConstant(out long step) || step != 1)
                return false;

            return true;
        }

        private bool FindReductions()
        {
            foreach (GimplePhi phi in Blocks[Loop.Header].Phis)
            {
                if (phi == Induction || phi.Variable.Kind == GimpleVariableKind.Memory)
                    continue;
                if (Input(phi, Latch) is not GimpleName next || !Definitions.TryGetValue(next, out GimpleStatementAnnotations? definition) ||
                    definition.Statement is not GimpleAssignStatement update || update.Operands.Length != 2 ||
                    !VectorCapabilities.Reduction(update.Subcode, phi.Result.Type) ||
                    ReferenceEquals(update.Operands[0], phi.Result) == ReferenceEquals(update.Operands[1], phi.Result))
                    return false;
                foreach (GimpleUse use in Function.GetImmediateUses(phi.Result))
                {
                    if (!Loops.Spend() || Loop.Blocks.Contains(use.Block) && !ReferenceEquals(use.Statement, update))
                        return false;
                }
                // Lane accumulators represent partial reductions, neither their incoming nor updated value is a scalar prefix
                foreach (GimpleUse use in Function.GetImmediateUses(next))
                {
                    if (!Loops.Spend() || Loop.Blocks.Contains(use.Block) && !ReferenceEquals(use.Statement, phi))
                        return false;
                }
                Reductions.Add(new Reduction(phi, next, update));
            }

            return true;
        }

        public bool Invariant(GimpleValue value) => Evolution.IsLoopInvariant(value);

        // One lane value read ahead of the loop, which the overlap checks against every store keep true
        public bool InvariantPlace(GimplePlace place)
            => place switch
            {
                GimpleElementAccessExpression element => element.Index is GimpleValue index && Invariant(element.Expression) && Invariant(index),
                GimpleIndirectExpression indirect => Invariant(indirect.Address),
                _ => false,
            };

        public bool Unconditional(ControlFlowBlock block) => Loops.Dominates(block, Latch);

        private bool SetElement(QualifiedType type)
        {
            if (!VectorCapabilities.Element(Target, type))
                return false;
            int size = Target.SizeOf(type);
            _integerElements |= GimpleTypes.IsIntegerLike(type);
            if (size >= ElementSize)
            {
                ElementSize = size;
                ElementType = type;
            }

            return true;
        }

        private bool Vector(GimpleValue value)
        {
            if (!Loops.Spend() || !SetElement(value.Type))
                return false;
            if (Invariant(value))
                return true;
            if (value is not GimpleName name || ReferenceEquals(name, Induction.Result))
                return false;
            if (VectorValues.Contains(name) || Reductions.Any(reduction => ReferenceEquals(reduction.Phi.Result, name)))
                return true;
            if (!_pending.Add(name))
                return false;
            if (Selections.TryGetValue(name, out GimplePhi? phi))
            {
                bool selected = phi.Operands.All(operand => (operand.Value is not GimpleName gimpleName || !gimpleName.IsUndefined) && Vector(operand.Value));
                _pending.Remove(name);
                if (selected)
                    VectorValues.Add(name);
                return selected;
            }
            if (!Definitions.TryGetValue(name, out GimpleStatementAnnotations? definition) ||
                definition.Statement is not GimpleAssignStatement assign)
                return false;
            bool valid;
            if ((definition.Flags & GimpleStatementFlags.ReadsMemory) != 0)
                valid = assign.Operands.Length == 1 && assign.Operands[0] is GimplePlace place &&
                    (!InvariantPlace(place) || Unconditional(definition.Block)) && Access(place, false);
            else if (assign.Subcode is GimpleTreeCode.SsaName or GimpleTreeCode.IntegerCst or GimpleTreeCode.RealCst or GimpleTreeCode.NopExpr or GimpleTreeCode.ConvertExpr)
                valid = assign.Operands.Length == 1 &&
                    (SameRepresentation(assign.Lhs.Type, assign.Operands[0].Type) ||
                        VectorCapabilities.Conversion(Target, assign.Lhs.Type, assign.Operands[0].Type)) && Vector(assign.Operands[0]);
            else
                valid = VectorCapabilities.Operation(Target, assign.Subcode, assign.Lhs.Type) &&
                    (Unconditional(definition.Block) || !GimpleTypes.IsFloating(assign.Lhs.Type)) && assign.Operands.All(Vector);
            _pending.Remove(name);
            if (valid)
                VectorValues.Add(name);

            return valid;
        }

        private bool Access(GimplePlace place, bool writes)
        {
            if (!SetElement(place.Type))
                return false;
            GimpleValue baseValue;
            Scev index;
            if (InvariantPlace(place))
            {
                if (writes)
                    return false;
                index = Scev.Constant(0, Target.PointerSize * 8);
                if (place is GimpleElementAccessExpression fixedElement)
                {
                    baseValue = fixedElement.Expression;
                    if (!Evolution.TryAddElements(ref index, fixedElement.Index!, place.Type))
                        return false;
                }
                else
                    baseValue = ((GimpleIndirectExpression)place).Address;
            }
            else if (place is GimpleElementAccessExpression element && element.Index is GimpleValue elementIndex)
            {
                if (!Invariant(element.Expression) || Evolution.Analyze(elementIndex) is not Scev recurrence || recurrence.Kind != ScevKind.AddRecurrence ||
                    !recurrence.Step.TryGetConstant(out long stride) || stride != 1 || !(recurrence.NoSignedWrap || recurrence.NoUnsignedWrap) || !Scalar(elementIndex))
                    return false;
                baseValue = element.Expression;
                Scev? extended = Scev.Extend(recurrence, Target.PointerSize * 8, GimpleTypes.IsSigned(elementIndex.Type, Target));
                Scev? bytes = extended is null ? null : Scev.Multiply(extended, Scev.Constant(Target.SizeOf(place.Type), extended.Bits), false);
                if (bytes is null)
                    return false;
                index = bytes;
            }
            else if (place is GimpleIndirectExpression indirect)
            {
                // A pointer-width byte recurrence is contiguous modulo the address space, valid object accesses cannot wrap it
                if (!Evolution.TryDescribePointer(indirect.Address, out baseValue, out index) || index.Kind != ScevKind.AddRecurrence ||
                    !index.Step.TryGetConstant(out long stride) || stride != Target.SizeOf(place.Type) || index.Bits != Target.PointerSize * 8 || !Scalar(indirect.Address))
                    return false;
            }
            else
                return false;
            Accesses.Add(new Access(place, baseValue, index, writes));

            return true;
        }

        private bool Scalar(GimpleValue value)
        {
            if (!Loops.Spend())
                return false;
            if (Invariant(value) || ReferenceEquals(value, Induction.Result))
                return true;
            if (value is not GimpleName name || !Definitions.TryGetValue(name, out GimpleStatementAnnotations? instruction) ||
                instruction.Flags != GimpleStatementFlags.None || instruction.Statement is not GimpleAssignStatement assign || !PureScalar(assign))
                return false;
            if (ScalarValues.Contains(name))
                return true;
            if (!_pending.Add(name))
                return false;
            bool valid = assign.Operands.All(Scalar);
            _pending.Remove(name);
            if (valid)
                ScalarValues.Add(name);

            return valid;
        }

        public bool SameRepresentation(QualifiedType left, QualifiedType right)
            => Target.SizeOf(left) == Target.SizeOf(right) && GimpleTypes.IsFloating(left) == GimpleTypes.IsFloating(right) &&
                GimpleTypes.IsSigned(left, Target) == GimpleTypes.IsSigned(right, Target);

        private static bool PureScalar(GimpleAssignStatement assign)
            => (GimpleTypes.IsIntegerLike(assign.Lhs.Type) || assign.Lhs.Type.Type is PointerType) && assign.Subcode is GimpleTreeCode.SsaName or GimpleTreeCode.IntegerCst or
                GimpleTreeCode.NopExpr or GimpleTreeCode.ConvertExpr or GimpleTreeCode.PlusExpr or GimpleTreeCode.MinusExpr or
                GimpleTreeCode.MultExpr or GimpleTreeCode.LshiftExpr or GimpleTreeCode.PointerPlusExpr;

        public static GimpleValue Input(GimplePhi phi, ControlFlowBlock predecessor)
            => phi.Operands.Single(operand => ReferenceEquals(operand.Predecessor, predecessor)).Value;
    }

    private sealed class Transform
    {
        private readonly Analysis _plan;
        private readonly SsaRewriting.GraphEditor _editor;
        private readonly QualifiedType _countType;
        private readonly Dictionary<GimpleValue, GimpleValue> _vectors = new();
        private readonly Dictionary<GimpleValue, GimpleValue> _scalars = new();
        private readonly HashSet<GimpleValue> _uniform = new();
        private readonly Dictionary<GimpleName, SsaRewriting.GraphEditor.Phi> _reductionPhis = new();
        private readonly Dictionary<GimpleName, GimpleName> _reduced = new();
        private readonly Dictionary<QualifiedType, VectorType> _types = new();
        private readonly Dictionary<ControlFlowBlock, GimpleValue?> _blockMasks = new();
        private readonly Dictionary<ControlFlowEdge, GimpleValue?> _edgeMasks = new();
        private readonly Dictionary<GimpleCondStatement, GimpleValue> _comparisons = new();
        private VectorType _maskType = null!;
        private readonly SsaRewriting.GraphEditor.Block _init;
        private readonly SsaRewriting.GraphEditor.Block _header;
        private readonly SsaRewriting.GraphEditor.Block _body;
        private readonly SsaRewriting.GraphEditor.Block _exit;
        private readonly SsaRewriting.GraphEditor.Block _scalarEntry;
        private GimpleValue _maximum = null!;
        private GimpleValue _length = null!;
        private bool _singlePass;
        private GimpleName? _memory;
        private GimpleName? _entryMemory;

        public Transform(Analysis plan, SsaRewriting.GraphEditor editor)
        {
            _plan = plan;
            _editor = editor;
            _countType = TypeCatalog.Instance.Builtin(plan.Target.PointerSize == 4 ? BuiltinTypeKind.UnsignedInt
                : plan.Target.SizeOf(TypeCatalog.Instance.Builtin(BuiltinTypeKind.UnsignedLong)) == 8 ? BuiltinTypeKind.UnsignedLong : BuiltinTypeKind.UnsignedLongLong);
            _init = editor.NewBlock("vector_init");
            _header = editor.NewBlock("vector_header");
            _body = editor.NewBlock("vector_body");
            _exit = editor.NewBlock("vector_exit");
            _scalarEntry = editor.NewBlock("vector_scalar_entry");
        }

        public void Run()
        {
            ControlFlowBlock preheader = _plan.Loop.Preheader!;
            SsaRewriting.GraphEditor.Block entry = _editor.Get(preheader);
            GimpleValue initial = Analysis.Input(_plan.Induction, preheader);
            var failures = new List<SsaRewriting.GraphEditor.Block> { entry };
            SsaRewriting.GraphEditor.Block guard = _editor.NewBlock("vector_guard");
            entry.Statements.RemoveAt(entry.Statements.Count - 1);
            _editor.Branch(entry, GimpleTreeCode.LtExpr, initial, _plan.Limit, guard, _scalarEntry);
            GimpleValue count = Remaining(guard, initial);
            SsaRewriting.GraphEditor.Block checks = _editor.NewBlock("vector_alias");
            _editor.Branch(guard, GimpleTreeCode.GeExpr, count, Constant(_plan.Scalable ? 2 : _plan.FixedSize / _plan.ElementSize + (_plan.ExitAtLatch ? 1 : 0)), checks, _scalarEntry);
            failures.Add(guard);
            if (_plan.Checks.Count != 0 && _plan.ElementSize > 1)
            {
                SsaRewriting.GraphEditor.Block extent = _editor.NewBlock("vector_extent");
                ulong maximum = _plan.Target.PointerSize == 4 ? uint.MaxValue : ulong.MaxValue;
                _editor.Branch(checks, GimpleTreeCode.LeExpr, count, new GimpleConstantValue(maximum / (uint)_plan.ElementSize, _countType), extent, _scalarEntry);
                failures.Add(checks);
                checks = extent;
            }
            _scalars[_plan.Induction.Result] = initial;
            GimpleValue bytes = _plan.ElementSize == 1 ? count : _editor.Assign(checks, _countType, GimpleTreeCode.MultExpr, count, Constant(_plan.ElementSize));
            foreach (var pair in _plan.Checks)
            {
                GimpleValue left = _editor.Assign(checks, _countType, GimpleTreeCode.NopExpr, Address(checks, pair.Left.Place));
                GimpleValue right = _editor.Assign(checks, _countType, GimpleTreeCode.NopExpr, Address(checks, pair.Right.Place));
                // Both unsigned distances must cover the range, so neither direction can overlap
                foreach (var operands in new[] { (left, right), (right, left) })
                {
                    GimpleValue distance = _editor.Assign(checks, _countType, GimpleTreeCode.MinusExpr, operands.Item1, operands.Item2);
                    SsaRewriting.GraphEditor.Block next = _editor.NewBlock("vector_alias");
                    _editor.Branch(checks, GimpleTreeCode.GeExpr, distance, bytes, next, _scalarEntry);
                    failures.Add(checks);
                    checks = next;
                }
            }
            _editor.Jump(checks, _init);
            _scalars.Clear();

            VectorType shape = Type(_plan.ElementType);
            _maskType = MaskType(shape);
            _maximum = _plan.Scalable ? Emit(_init, VectorOperation.Length, shape, _countType, GimpleTreeCode.None,
                new GimpleConstantValue(ulong.MaxValue, _countType)) : Constant(_plan.FixedSize / _plan.ElementSize);
            // A trip count no larger than the lanes every implementation of the target has runs as one pass, with vl the trip count itself
            _singlePass = _plan.Scalable && TryGetTripCount(initial, out long trips) &&
                trips <= VectorCapabilities.MinimumScalableBytes(_plan.Target) / _plan.ElementSize;
            GimpleName induction = _editor.Name(initial.Type);
            SsaRewriting.GraphEditor.Phi inductionPhi = _editor.AddPhi(_header, induction, (_init, initial));
            _scalars.Add(_plan.Induction.Result, induction);
            foreach (Reduction reduction in _plan.Reductions)
            {
                VectorType type = Type(reduction.Phi.Result.Type);
                GimpleValue identity = new GimpleConstantValue(reduction.Update.Subcode == GimpleTreeCode.BitAndExpr ? -1L : 0L, type.ElementType);
                GimpleName seed = Emit(_init, VectorOperation.Broadcast, type, new QualifiedType(type), GimpleTreeCode.None, identity, _maximum);
                GimpleName accumulator = _editor.Name(new QualifiedType(type));
                SsaRewriting.GraphEditor.Phi phi = _editor.AddPhi(_header, accumulator, (_init, seed));
                _vectors.Add(reduction.Phi.Result, accumulator);
                _reductionPhis.Add(reduction.Phi.Result, phi);
            }
            GimplePhi? memoryPhi = _plan.Blocks[_plan.Loop.Header].Phis.FirstOrDefault(static phi => phi.Variable.Kind == GimpleVariableKind.Memory);
            SsaRewriting.GraphEditor.Phi? vectorMemory = null;
            if (memoryPhi is not null)
            {
                _entryMemory = Analysis.Input(memoryPhi, preheader) as GimpleName;
                _memory = _editor.Memory();
                if (_memory is not null)
                    vectorMemory = _editor.AddPhi(_header, _memory, (_init, Analysis.Input(memoryPhi, preheader)));
            }
            else
                _memory = _plan.Body.Select(static instruction => instruction.MemoryInput).FirstOrDefault(static name => name is not null);
            _entryMemory ??= _memory;
            if (_plan.Scalable)
            {
                GimpleValue remaining = Remaining(_header, induction);
                _editor.Jump(_header, _body);
                _length = Emit(_body, VectorOperation.Length, shape, _countType, GimpleTreeCode.None, remaining);
            }
            else
            {
                int lanes = _plan.FixedSize / _plan.ElementSize;
                GimpleValue available = _plan.ExitAtLatch ? _editor.Assign(_init, _countType, GimpleTreeCode.MinusExpr, count, Constant(1)) : count;
                GimpleValue covered = _editor.Assign(_init, _countType, GimpleTreeCode.BitAndExpr, available, Constant(-lanes));
                // Unsigned addition also handles a signed IV whose span exceeds its signed range
                GimpleValue start = _editor.Assign(_init, _countType, GimpleTreeCode.NopExpr, initial);
                GimpleValue end = _editor.Assign(_init, _countType, GimpleTreeCode.PlusExpr, start, covered);
                end = _editor.Assign(_init, induction.Type, GimpleTreeCode.NopExpr, end);
                _editor.Branch(_header, GimpleTreeCode.LtExpr, induction, end, _body, _exit);
                _length = _maximum;
            }
            foreach (GimpleStatementAnnotations instruction in _plan.Body)
            {
                if (instruction.Statement is not GimpleAssignStatement assign)
                    continue;
                if (assign.Lhs is GimpleName name && _plan.VectorValues.Contains(name))
                    Vector(name);
                else if ((instruction.Flags & GimpleStatementFlags.WritesMemory) != 0)
                {
                    GimpleValue value = Vector(assign.Operands[0]);
                    GimpleValue address = Address(_body, assign.Lhs);
                    GimpleName? output = _editor.Memory();
                    _editor.Emit(_body, new GimpleVectorStatement(VectorOperation.Store, GimpleTreeCode.None, Type(assign.Lhs.Type), null,
                        ImmutableArray.Create(address, value, _length)), _memory, output);
                    _memory = output;
                }
            }
            foreach (Reduction reduction in _plan.Reductions)
            {
                GimpleName next = (GimpleName)Vector(reduction.Next);
                if (!_singlePass)
                    _reductionPhis[reduction.Phi.Result].Inputs.Add(_body.Label, next);
            }
            if (vectorMemory is not null && _memory is not null && !_singlePass)
                vectorMemory.Inputs.Add(_body.Label, _memory);
            GimpleName advanced = _singlePass ? _editor.Assign(_body, induction.Type, GimpleTreeCode.NopExpr, _plan.Limit)
                : _editor.Assign(_body, induction.Type, GimpleTreeCode.PlusExpr, induction, _editor.Assign(_body, induction.Type, GimpleTreeCode.NopExpr, _length));
            if (_singlePass)
                _editor.Jump(_body, _exit);
            else if (_plan.Scalable)
            {
                inductionPhi.Inputs.Add(_body.Label, advanced);
                _editor.Branch(_body, GimpleTreeCode.LtExpr, advanced, _plan.Limit, _header, _exit);
            }
            else
            {
                inductionPhi.Inputs.Add(_body.Label, advanced);
                _editor.Jump(_body, _header);
            }
            _editor.Jump(_init, _header);
            foreach (Reduction reduction in _plan.Reductions)
            {
                GimpleName reduced = Emit(_exit, VectorOperation.Reduce, Type(reduction.Phi.Result.Type), reduction.Phi.Result.Type,
                    reduction.Update.Subcode, _plan.Scalable ? Vector(reduction.Next) : _vectors[reduction.Phi.Result],
                    Analysis.Input(reduction.Phi, preheader), _maximum);
                _reduced.Add(reduction.Phi.Result, reduced);
            }
            if (_plan.Scalable)
                FinishScalable(advanced);
            else
                _editor.Jump(_exit, _scalarEntry);

            SsaRewriting.GraphEditor.Block scalarHeader = _editor.Get(_plan.Loop.Header);
            foreach (SsaRewriting.GraphEditor.Phi phi in scalarHeader.Phis)
            {
                GimpleValue before = phi.Inputs[entry.Label];
                if (_plan.Scalable)
                {
                    phi.Inputs.Remove(entry.Label);
                    phi.Inputs.Add(_scalarEntry.Label, before);
                    continue;
                }
                GimpleName after = ReferenceEquals(phi.Result, _plan.Induction.Result) ? induction
                    : phi.Result.Variable.Kind == GimpleVariableKind.Memory ? vectorMemory!.Result : _reduced[phi.Result];
                GimpleName merged = phi.Result.Variable.Kind == GimpleVariableKind.Memory ? _editor.Memory()! : _editor.Name(phi.Result.Type);
                SsaRewriting.GraphEditor.Phi join = _editor.AddPhi(_scalarEntry, merged, (_exit, after));
                foreach (SsaRewriting.GraphEditor.Block failure in failures)
                    join.Inputs.Add(failure.Label, before);
                phi.Inputs.Remove(entry.Label);
                phi.Inputs.Add(_scalarEntry.Label, merged);
            }
            _editor.Jump(_scalarEntry, scalarHeader);
        }

        private void FinishScalable(GimpleName advanced)
        {
            var replacements = new Dictionary<GimpleName, GimpleName>();
            var values = new Dictionary<GimpleName, GimpleName>();
            _scalars.Clear();
            // Body definitions belong to the final scalar iteration, whose index precedes the advanced IV
            _scalars.Add(_plan.Induction.Result, _plan.ExitAtLatch
                ? _editor.Assign(_exit, advanced.Type, GimpleTreeCode.MinusExpr, advanced, new GimpleConstantValue(1, advanced.Type)) : advanced);
            GimpleName? lastLane = null;
            foreach (GimpleName name in _plan.LiveOuts)
            {
                GimpleName value;
                if (name.Variable.Kind == GimpleVariableKind.Memory)
                    value = _memory!;
                else if (ReferenceEquals(name, Analysis.Input(_plan.Induction, _plan.Latch)))
                    value = advanced;
                else if (_plan.Reductions.FirstOrDefault(reduction => ReferenceEquals(name, reduction.Next) || ReferenceEquals(name, reduction.Phi.Result)) is Reduction reduction)
                    value = _reduced[reduction.Phi.Result];
                else if (_plan.VectorValues.Contains(name))
                {
                    lastLane ??= _editor.Assign(_exit, _countType, GimpleTreeCode.MinusExpr, _length, Constant(1));
                    value = Emit(_exit, VectorOperation.Extract, Type(name.Type), name.Type, GimpleTreeCode.None, Vector(name), lastLane, _length);
                }
                else
                    value = (GimpleName)Scalar(_exit, name);
                values.Add(name, value);
                replacements.Add(name, name.Variable.Kind == GimpleVariableKind.Memory ? _editor.Memory()! : _editor.Name(name.Type));
            }
            // Keep the original live-out names at the join so downstream statements and sibling loops retain their SSA inputs
            foreach (ControlFlowBlock block in _plan.Loop.Blocks)
                _editor.Rename(_editor.Get(block), replacements);
            SsaRewriting.GraphEditor.Block join = _editor.NewBlock("vector_merge");
            SsaRewriting.GraphEditor.Block exiting = _editor.Get(_plan.Exiting);
            SsaRewriting.GraphEditor.Block exit = _editor.Get(_plan.Exit);
            foreach (var pair in values)
                _editor.AddPhi(join, pair.Key, (exiting, replacements[pair.Key]), (_exit, pair.Value));
            var test = (GimpleCondStatement)exiting.Statements[^1].Statement;
            exiting.Statements.RemoveAt(exiting.Statements.Count - 1);
            _editor.Emit(exiting, new GimpleCondStatement(test.Code, test.Lhs, test.Rhs,
                test.WhenTrue == exit.Label ? join.Label : test.WhenTrue, test.WhenFalse == exit.Label ? join.Label : test.WhenFalse));
            foreach (SsaRewriting.GraphEditor.Phi phi in exit.Phis)
            {
                GimpleValue input = phi.Inputs[exiting.Label];
                phi.Inputs.Remove(exiting.Label);
                phi.Inputs.Add(join.Label, input);
            }
            _editor.Jump(_exit, join);
            _editor.Jump(join, exit);
        }

        private bool TryGetTripCount(GimpleValue initial, out long trips)
        {
            trips = 0;
            if (!TryGetInteger(initial, out long start) || !TryGetInteger(_plan.Limit, out long limit) || limit <= start)
                return false;

            trips = limit - start;
            return true;
        }

        private bool TryGetInteger(GimpleValue value, out long number)
        {
            number = 0;
            object? constant = value is GimpleConstantValue known ? known.Value
                : value is GimpleName name && _plan.Function.ValueNumbering.TryGetConstantValue(name, out object? numbered) ? numbered : null;
            return ScalarEvolution.TryGetInteger(constant, out number);
        }

        private GimpleValue Remaining(SsaRewriting.GraphEditor.Block block, GimpleValue counter)
        {
            QualifiedType unsigned = TypeCatalog.Instance.Builtin(_plan.Target.SizeOf(counter.Type) == 4 ? BuiltinTypeKind.UnsignedInt : BuiltinTypeKind.UnsignedLongLong);
            GimpleValue start = _editor.Assign(block, unsigned, GimpleTreeCode.NopExpr, counter);
            GimpleValue limit = _editor.Assign(block, unsigned, GimpleTreeCode.NopExpr, _plan.Limit);
            GimpleValue difference = _editor.Assign(block, unsigned, GimpleTreeCode.MinusExpr, limit, start);

            return _editor.Assign(block, _countType, GimpleTreeCode.NopExpr, difference);
        }

        private VectorType Type(QualifiedType type)
        {
            if (!_types.TryGetValue(type, out VectorType? vector))
            {
                int size = _plan.Target.SizeOf(type);
                int scale = 0;
                for (int width = size; width < _plan.ElementSize; width *= 2)
                    scale--;
                _types.Add(type, vector = new VectorType(type, size, _plan.Scalable ? 0 : _plan.FixedSize, registerScaleLog2: scale,
                    keepsTail: _plan.Scalable && _plan.Reductions.Count != 0));
            }

            return vector;
        }

        private GimpleConstantValue Constant(long value) => new(value, _countType);

        private GimpleName Emit(SsaRewriting.GraphEditor.Block block, VectorOperation operation, VectorType type, QualifiedType resultType,
            GimpleTreeCode code, params GimpleValue[] operands)
        {
            GimpleName result = _editor.Name(resultType);
            _editor.Emit(block, new GimpleVectorStatement(operation, code, type, result, operands.ToImmutableArray()),
                operation is VectorOperation.Load or VectorOperation.MaskedLoad ? _memory : null);

            return result;
        }

        private GimpleValue Scalar(SsaRewriting.GraphEditor.Block block, GimpleValue value)
        {
            if (_scalars.TryGetValue(value, out GimpleValue? scalar))
                return scalar;
            if (_plan.Invariant(value))
                return value;
            var assign = (GimpleAssignStatement)_plan.Definitions[(GimpleName)value].Statement;
            GimpleValue[] operands = assign.Operands.Select(operand => Scalar(block, operand)).ToArray();
            GimpleName result = _editor.Assign(block, value.Type, assign.Subcode, operands);
            _scalars.Add(value, result);

            return result;
        }

        private GimpleName Address(SsaRewriting.GraphEditor.Block block, GimplePlace place)
        {
            if (place is GimpleIndirectExpression indirect)
                return _editor.Copy(block, indirect.Address.Type, Scalar(block, indirect.Address));
            var element = (GimpleElementAccessExpression)place;
            var access = new GimpleElementAccessExpression(element.Expression, Scalar(block, element.Index!), element.Type, element.Syntax);
            var type = new QualifiedType(new PointerType(element.Type));

            return _editor.Copy(block, type, new GimpleAddressOfExpression(access, type));
        }

        private static VectorType MaskType(VectorType shape)
            => new(shape.ElementType, shape.ElementSize, shape.FixedSize, isMask: true, registerScaleLog2: shape.RegisterScaleLog2, keepsTail: shape.KeepsTail);

        private GimpleValue ResizeMask(GimpleValue value, VectorType shape)
        {
            var source = (VectorType)value.Type.Type;
            if (source.ElementSize == shape.ElementSize)
                return value;
            VectorType mask = shape.IsMask ? shape : MaskType(shape);

            return Emit(_body, VectorOperation.Convert, mask, new QualifiedType(mask), GimpleTreeCode.ConvertExpr, value, _length);
        }

        private GimpleValue? BlockMask(ControlFlowBlock block)
        {
            if (_plan.Unconditional(block))
                return null;
            if (_blockMasks.TryGetValue(block, out GimpleValue? mask))
                return mask;
            foreach (ControlFlowEdge edge in block.Predecessors)
            {
                GimpleValue? incoming = EdgeMask(edge);
                if (incoming is null)
                {
                    mask = null;
                    break;
                }
                mask = mask is null ? incoming : Emit(_body, VectorOperation.Binary, _maskType, new QualifiedType(_maskType),
                    GimpleTreeCode.BitIorExpr, mask, incoming, _length);
            }
            _blockMasks.Add(block, mask);

            return mask;
        }

        private GimpleValue? EdgeMask(ControlFlowEdge edge)
        {
            if (_edgeMasks.TryGetValue(edge, out GimpleValue? mask))
                return mask;
            mask = BlockMask(edge.Source);
            if (_plan.Blocks[edge.Source].Statements[^1].Statement is GimpleCondStatement condition && !ReferenceEquals(condition, _plan.ExitTest))
            {
                if (!_comparisons.TryGetValue(condition, out GimpleValue? comparison))
                {
                    VectorType shape = Type(condition.Lhs.Type);
                    VectorType maskType = MaskType(shape);
                    comparison = Emit(_body, VectorOperation.Compare, shape, new QualifiedType(maskType),
                        condition.Code, Vector(condition.Lhs), Vector(condition.Rhs), _length);
                    comparison = ResizeMask(comparison, _maskType);
                    _comparisons.Add(condition, comparison);
                }
                if (edge.Kind == ControlFlowEdgeKind.ConditionalFalse)
                    comparison = Emit(_body, VectorOperation.Unary, _maskType, new QualifiedType(_maskType),
                        GimpleTreeCode.BitNotExpr, comparison, _length);
                mask = mask is null ? comparison : Emit(_body, VectorOperation.Binary, _maskType, new QualifiedType(_maskType),
                    GimpleTreeCode.BitAndExpr, mask, comparison, _length);
            }
            _edgeMasks.Add(edge, mask);

            return mask;
        }

        private GimpleValue Broadcast(VectorType type, GimpleValue value)
        {
            if (_singlePass)
                return Emit(_body, VectorOperation.Broadcast, type, new QualifiedType(type), GimpleTreeCode.None, value, _length);
            GimpleName vector = Emit(_init, VectorOperation.Broadcast, type, new QualifiedType(type), GimpleTreeCode.None, value, _maximum);
            _uniform.Add(vector);

            return vector;
        }

        private GimpleValue Vector(GimpleValue value)
        {
            if (_vectors.TryGetValue(value, out GimpleValue? vector))
                return vector;
            VectorType type = Type(value.Type);
            if (_plan.Invariant(value))
                vector = Broadcast(type, value);
            else if (_plan.Selections.TryGetValue((GimpleName)value, out GimplePhi? phi))
            {
                vector = Vector(phi.Operands[0].Value);
                for (int i = 1; i < phi.Operands.Length; i++)
                {
                    GimplePhiOperand input = phi.Operands[i];
                    GimpleValue selected = Vector(input.Value);
                    GimpleValue? mask = EdgeMask(input.Edge);
                    vector = mask is null ? selected : Emit(_body, VectorOperation.Select, type, new QualifiedType(type),
                        GimpleTreeCode.None, ResizeMask(mask, type), selected, vector, _length);
                }
            }
            else
            {
                var name = (GimpleName)value;
                GimpleStatementAnnotations instruction = _plan.Definitions[name];
                var assign = (GimpleAssignStatement)instruction.Statement;
                if ((instruction.Flags & GimpleStatementFlags.ReadsMemory) != 0 && _plan.InvariantPlace((GimplePlace)assign.Operands[0]))
                {
                    GimpleName loaded = _editor.Load(_init, (GimplePlace)assign.Operands[0], _entryMemory);
                    vector = Broadcast(type, loaded);
                }
                else if ((instruction.Flags & GimpleStatementFlags.ReadsMemory) != 0)
                {
                    GimpleValue? mask = BlockMask(instruction.Block);
                    GimpleValue address = Address(_body, (GimplePlace)assign.Operands[0]);
                    vector = mask is null
                        ? Emit(_body, VectorOperation.Load, type, new QualifiedType(type), GimpleTreeCode.None, address, _length)
                        : Emit(_body, VectorOperation.MaskedLoad, type, new QualifiedType(type), GimpleTreeCode.None, address, ResizeMask(mask, type), _length);
                }
                else if (assign.Subcode is GimpleTreeCode.SsaName or GimpleTreeCode.IntegerCst or GimpleTreeCode.RealCst or GimpleTreeCode.NopExpr or GimpleTreeCode.ConvertExpr)
                {
                    vector = Vector(assign.Operands[0]);
                    if (!_plan.SameRepresentation(value.Type, ((VectorType)vector.Type.Type).ElementType))
                        vector = Emit(_body, VectorOperation.Convert, type, new QualifiedType(type), GimpleTreeCode.ConvertExpr, vector, _length);
                }
                else
                {
                    var operands = assign.Operands.Select(Vector).ToList();
                    bool uniform = operands.All(_uniform.Contains);
                    operands.Add(uniform ? _maximum : _length);
                    Reduction? reduction = _plan.Reductions.FirstOrDefault(reduction => ReferenceEquals(reduction.Next, name));
                    if (reduction is not null && _plan.Scalable)
                        operands.Add(_vectors[reduction.Phi.Result]);
                    vector = Emit(uniform ? _init : _body, assign.Operands.Length == 1 ? VectorOperation.Unary : VectorOperation.Binary,
                        type, new QualifiedType(type), assign.Subcode, operands.ToArray());
                    if (uniform)
                        _uniform.Add(vector);
                }
            }
            _vectors.Add(value, vector);

            return vector;
        }
    }
}

internal static class VectorCapabilities
{
    // The V extension implies Zvl128b, a register of at least 16 bytes, and no other target promises a scalable minimum here
    public static int MinimumScalableBytes(TargetInfo target)
        => target.IsRiscV && target.HasFeature(TargetArchitectureFeatures.RiscVV) ? 16 : 0;

    public static bool Supported(TargetInfo target)
        => target.Architecture switch
        {
            TargetArchitectureKind.I386 or TargetArchitectureKind.X86_64 =>
                target.HasFeature(TargetArchitectureFeatures.X86Sse42) || target.HasFeature(TargetArchitectureFeatures.X86Avx) || target.HasFeature(TargetArchitectureFeatures.X86Avx2) || target.HasFeature(TargetArchitectureFeatures.X86Avx512),
            TargetArchitectureKind.Arm64 => target.HasFeature(TargetArchitectureFeatures.ArmNeon),
            TargetArchitectureKind.RiscV32 or TargetArchitectureKind.RiscV64 => target.HasFeature(TargetArchitectureFeatures.RiscVV),
            _ => false,
        };

    public static bool Element(TargetInfo target, QualifiedType type)
        => !GimpleTypes.IsVolatileOrAtomic(type) &&
            (GimpleTypes.IsIntegerLike(type) && (type.Type is not BuiltinType builtin || builtin.BuiltinKind != BuiltinTypeKind.Bool) || GimpleTypes.IsFloating(type)) &&
            target.SizeOf(type) is 1 or 2 or 4 or 8 &&
            (GimpleTypes.IsFloating(type) || target.SizeOf(type) <= target.RegisterSize) &&
            (!GimpleTypes.IsFloating(type) || target.SizeOf(type) is 4 or 8 &&
                (!target.IsRiscV || target.HasFeature(target.SizeOf(type) == 4 ? TargetArchitectureFeatures.RiscVF : TargetArchitectureFeatures.RiscVD)));

    public static bool Operation(TargetInfo target, GimpleTreeCode code, QualifiedType type)
    {
        if (!Element(target, type))
            return false;
        if (GimpleTypes.IsFloating(type))
            return code is GimpleTreeCode.PlusExpr or GimpleTreeCode.MinusExpr or GimpleTreeCode.MultExpr;
        if (code is GimpleTreeCode.PlusExpr or GimpleTreeCode.MinusExpr or GimpleTreeCode.BitAndExpr or GimpleTreeCode.BitIorExpr or
            GimpleTreeCode.BitXorExpr or GimpleTreeCode.BitNotExpr or GimpleTreeCode.NegateExpr)
            return true;

        return code == GimpleTreeCode.MultExpr && (target.IsRiscV || target.SizeOf(type) == 2 ||
            target.IsX86 && target.SizeOf(type) == 8 && target.HasFeature(TargetArchitectureFeatures.X86Avx512) ||
            target.SizeOf(type) == 4 && (!target.IsX86 || target.HasFeature(TargetArchitectureFeatures.X86Sse41) || target.HasFeature(TargetArchitectureFeatures.X86Sse42) || target.HasFeature(TargetArchitectureFeatures.X86Avx) || target.HasFeature(TargetArchitectureFeatures.X86Avx2) || target.HasFeature(TargetArchitectureFeatures.X86Avx512)));
    }

    public static bool Conversion(TargetInfo target, QualifiedType destination, QualifiedType source)
        => Element(target, destination) && Element(target, source) && GimpleTypes.IsIntegerLike(destination) && GimpleTypes.IsIntegerLike(source) &&
            (!target.IsX86 || target.SizeOf(destination) <= target.SizeOf(source) || target.HasFeature(TargetArchitectureFeatures.X86Sse41) || target.HasFeature(TargetArchitectureFeatures.X86Sse42) ||
                target.HasFeature(TargetArchitectureFeatures.X86Avx) || target.HasFeature(TargetArchitectureFeatures.X86Avx2) || target.HasFeature(TargetArchitectureFeatures.X86Avx512));

    public static bool Comparison(TargetInfo target, GimpleTreeCode code, QualifiedType type)
        => Element(target, type) && code is GimpleTreeCode.EqExpr or GimpleTreeCode.NeExpr or GimpleTreeCode.LtExpr or
            GimpleTreeCode.LeExpr or GimpleTreeCode.GtExpr or GimpleTreeCode.GeExpr;

    public static bool Reduction(GimpleTreeCode code, QualifiedType type)
        => GimpleTypes.IsIntegerLike(type) && code is GimpleTreeCode.PlusExpr or GimpleTreeCode.BitAndExpr or GimpleTreeCode.BitIorExpr or GimpleTreeCode.BitXorExpr;
}
