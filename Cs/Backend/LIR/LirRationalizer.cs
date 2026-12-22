using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Numerics;
using System.Text;

namespace Cnidaria.Cs
{
    internal static class LinearBlockOrder
    {
        public static ImmutableArray<int> Compute(ControlFlowGraph cfg)
        {
            if (cfg is null)
                throw new ArgumentNullException(nameof(cfg));

            if (cfg.ExceptionRegions.Length != 0)
                return EhFuncletLayout.ComputeLinearBlockOrder(cfg);

            var result = ImmutableArray.CreateBuilder<int>(cfg.Blocks.Length);
            var seen = new bool[cfg.Blocks.Length];
            var loopDepth = BuildLoopDepthMap(cfg);

            void AddTrace(int blockId)
            {
                if ((uint)blockId >= (uint)cfg.Blocks.Length)
                    throw new InvalidOperationException($"CFG block order contains invalid block id B{blockId}.");
                if (seen[blockId])
                    return;

                seen[blockId] = true;
                result.Add(blockId);

                var successors = OrderSuccessorsForLayout(cfg, blockId, loopDepth);
                for (int i = 0; i < successors.Length; i++)
                    AddTrace(successors[i]);
            }

            if (cfg.Blocks.Length != 0)
                AddTrace(0);

            for (int i = 0; i < cfg.ReversePostOrder.Length; i++)
                AddTrace(cfg.ReversePostOrder[i]);

            for (int blockId = 0; blockId < cfg.Blocks.Length; blockId++)
                AddTrace(blockId);

            return result.ToImmutable();
        }

        private static int[] BuildLoopDepthMap(ControlFlowGraph cfg)
        {
            var depth = new int[cfg.Blocks.Length];
            for (int i = 0; i < cfg.NaturalLoops.Length; i++)
            {
                var loop = cfg.NaturalLoops[i];
                int loopDepth = Math.Max(1, loop.Depth + 1);
                for (int b = 0; b < loop.Blocks.Length; b++)
                {
                    int blockId = loop.Blocks[b];
                    if ((uint)blockId < (uint)depth.Length && loopDepth > depth[blockId])
                        depth[blockId] = loopDepth;
                }
            }
            return depth;
        }

        private static ImmutableArray<int> OrderSuccessorsForLayout(ControlFlowGraph cfg, int blockId, int[] loopDepth)
        {
            var successors = cfg.Blocks[blockId].Successors;
            if (successors.Length == 0)
                return ImmutableArray<int>.Empty;

            var normal = ImmutableArray.CreateBuilder<CfgEdge>(successors.Length);
            var exceptional = ImmutableArray.CreateBuilder<CfgEdge>();
            for (int i = 0; i < successors.Length; i++)
            {
                var edge = successors[i];
                if (edge.Kind == CfgEdgeKind.Exception)
                    exceptional.Add(edge);
                else
                    normal.Add(edge);
            }

            normal.Sort((left, right) => CompareLayoutEdges(left, right, loopDepth));
            exceptional.Sort((left, right) => left.ToBlockId.CompareTo(right.ToBlockId));

            var ordered = ImmutableArray.CreateBuilder<int>(successors.Length);
            for (int i = 0; i < normal.Count; i++)
                ordered.Add(normal[i].ToBlockId);
            for (int i = 0; i < exceptional.Count; i++)
                ordered.Add(exceptional[i].ToBlockId);
            return ordered.ToImmutable();
        }

        private static int CompareLayoutEdges(CfgEdge left, CfgEdge right, int[] loopDepth)
        {
            int leftFallThrough = left.Kind == CfgEdgeKind.FallThrough ? 0 : 1;
            int rightFallThrough = right.Kind == CfgEdgeKind.FallThrough ? 0 : 1;
            if (leftFallThrough != rightFallThrough)
                return leftFallThrough.CompareTo(rightFallThrough);

            int leftDepth = (uint)left.ToBlockId < (uint)loopDepth.Length ? loopDepth[left.ToBlockId] : 0;
            int rightDepth = (uint)right.ToBlockId < (uint)loopDepth.Length ? loopDepth[right.ToBlockId] : 0;
            if (leftDepth != rightDepth)
                return rightDepth.CompareTo(leftDepth);

            return left.ToBlockId.CompareTo(right.ToBlockId);
        }

        public static ImmutableArray<int> Normalize(ControlFlowGraph cfg, ImmutableArray<int> order)
        {
            if (cfg is null)
                throw new ArgumentNullException(nameof(cfg));

            if (cfg.ExceptionRegions.Length != 0)
                return EhFuncletLayout.ComputeLinearBlockOrder(cfg);

            if (order.IsDefaultOrEmpty)
                return Compute(cfg);

            var result = ImmutableArray.CreateBuilder<int>(cfg.Blocks.Length);
            var seen = new bool[cfg.Blocks.Length];

            for (int i = 0; i < order.Length; i++)
            {
                int blockId = order[i];
                if ((uint)blockId >= (uint)cfg.Blocks.Length)
                    throw new InvalidOperationException($"GenTree LIR block order contains invalid block id B{blockId}.");
                if (seen[blockId])
                    throw new InvalidOperationException($"GenTree LIR block order contains duplicate block id B{blockId}.");
                seen[blockId] = true;
                result.Add(blockId);
            }

            for (int blockId = 0; blockId < cfg.Blocks.Length; blockId++)
            {
                if (!seen[blockId])
                    result.Add(blockId);
            }

            return result.ToImmutable();
        }
    }
    public sealed class LinearRationalizationOptions
    {
        public static LinearRationalizationOptions Default => new LinearRationalizationOptions();

        public bool Validate { get; set; } = true;
        public bool? NonCallOperationsClobberCallerSavedRegisters { get; set; }

        public bool GetNonCallOperationsClobberCallerSavedRegisters(TargetInfo target)
            => NonCallOperationsClobberCallerSavedRegisters ?? !target.IsRegisterBytecode;
    }
    internal static class GenTreeLinearIrRationalizer
    {
        public static GenTreeMethod RationalizeMethod(GenTreeMethod method, SsaMethod? ssa = null, LinearRationalizationOptions? options = null)
        {
            if (method is null)
                throw new ArgumentNullException(nameof(method));

            options ??= LinearRationalizationOptions.Default;

            ControlFlowGraph cfg;
            if (ssa is not null)
            {
                method = ssa.GenTreeMethod;
                if (method.Phase < GenTreeMethodPhase.Ssa)
                    throw new InvalidOperationException("Rationalization received SSA data that is not attached to the GenTree method.");
                cfg = ssa.Cfg;
            }
            else
            {
                if (method.Phase < GenTreeMethodPhase.HirLiveness)
                    throw new InvalidOperationException("Rationalization requires HIR liveness or SSA. Run GenTreeBackendPipeline.PrepareHir before HIR->LIR rationalization.");
                cfg = method.Cfg;
            }

            var builder = new MethodBuilder(method, cfg, ssa, options);
            return builder.Run();
        }

        private sealed class MethodBuilder
        {
            private readonly GenTreeMethod _method;
            private readonly ControlFlowGraph _cfg;
            private readonly SsaMethod? _ssa;
            private readonly TargetInfo _target;
            private readonly GenTreeLinearLoweringClassifier _classifier;
            private readonly bool _nonCallOperationsClobberCallerSavedRegisters;
            private readonly Dictionary<GenTreeValueKey, GenTreeValueInfo> _valueInfos = new();
            private readonly Dictionary<SsaSlot, SsaSlotInfo> _ssaSlotInfos = new();
            private readonly Dictionary<SsaValueName, SsaValueDefinition> _ssaDefinitions = new();
            private readonly Dictionary<SsaValueName, GenTree> _ssaValues = new();
            private readonly HashSet<SsaValueName> _usedSsaValues = new();
            private readonly List<GenTree> _allNodes = new();
            private readonly List<GenTree>[] _nodesByBlock;
            private int[]? _reversePostOrderIndex;
            private int _nextNodeId;
            private int _nextSyntheticTreeId;
            private int _currentBlockId;
            private int _currentBlockOrdinal;

            public MethodBuilder(
                GenTreeMethod method,
                ControlFlowGraph cfg,
                SsaMethod? ssa,
                LinearRationalizationOptions options)
            {
                _method = method;
                _cfg = cfg;
                _ssa = ssa;
                _target = method.Target;
                _nonCallOperationsClobberCallerSavedRegisters = options.GetNonCallOperationsClobberCallerSavedRegisters(_target);
                _classifier = new GenTreeLinearLoweringClassifier(_target, _nonCallOperationsClobberCallerSavedRegisters);
                _nodesByBlock = new List<GenTree>[method.Blocks.Length];
                for (int i = 0; i < _nodesByBlock.Length; i++)
                    _nodesByBlock[i] = new List<GenTree>();
                _nextSyntheticTreeId = ComputeNextSyntheticTreeId(method);
                if (ssa is not null)
                    _nextSyntheticTreeId = Math.Max(_nextSyntheticTreeId, ComputeNextSyntheticTreeId(ssa));

                if (ssa is not null)
                {
                    for (int i = 0; i < ssa.Slots.Length; i++)
                        _ssaSlotInfos[ssa.Slots[i].Slot] = ssa.Slots[i];
                    for (int i = 0; i < ssa.ValueDefinitions.Length; i++)
                        _ssaDefinitions[ssa.ValueDefinitions[i].Name] = ssa.ValueDefinitions[i];
                }
            }

            public GenTreeMethod Run()
            {
                ResetExistingLinearState();
                if (_ssa is not null)
                    PrepareSsaValues();

                LowerBlocks();

                EmitLoopBackEdgeGcPolls();

                if (_ssa is not null)
                    EmitPhiCopies();

                return Freeze();
            }

            private static int ComputeNextSyntheticTreeId(GenTreeMethod method)
            {
                int max = -1;
                for (int b = 0; b < method.Blocks.Length; b++)
                {
                    var statements = method.Blocks[b].Statements;
                    for (int s = 0; s < statements.Length; s++)
                        Visit(statements[s]);
                }
                return max + 1;

                void Visit(GenTree node)
                {
                    if (node.Id > max)
                        max = node.Id;
                    for (int i = 0; i < node.Operands.Length; i++)
                        Visit(node.Operands[i]);
                }
            }

            private static int ComputeNextSyntheticTreeId(SsaMethod method)
            {
                int max = -1;
                for (int b = 0; b < method.Blocks.Length; b++)
                {
                    var statements = method.Blocks[b].Statements;
                    for (int s = 0; s < statements.Length; s++)
                        Visit(statements[s]);
                }
                return max + 1;

                void Visit(SsaTree tree)
                {
                    if (tree.Source.Id > max)
                        max = tree.Source.Id;
                    for (int i = 0; i < tree.Operands.Length; i++)
                        Visit(tree.Operands[i]);
                }
            }

            private void ResetExistingLinearState()
            {
                bool clearSsa = _ssa is null;
                for (int b = 0; b < _method.Blocks.Length; b++)
                {
                    var statements = _method.Blocks[b].Statements;
                    for (int s = 0; s < statements.Length; s++)
                        Reset(statements[s], clearSsa);
                }

                static void Reset(GenTree node, bool clearSsa)
                {
                    node.ResetLinearState();
                    if (clearSsa)
                        node.ClearSsaAnnotation();
                    for (int i = 0; i < node.Operands.Length; i++)
                        Reset(node.Operands[i], clearSsa);
                }
            }

            private void PrepareSsaValues()
            {
                if (_ssa is null)
                    return;

                CollectUsedSsaValues();

                for (int b = 0; b < _ssa.Blocks.Length; b++)
                {
                    var block = _ssa.Blocks[b];
                    for (int p = 0; p < block.Phis.Length; p++)
                    {
                        var phi = block.Phis[p];
                        if (IsSsaValueDemanded(phi.Target) && !_ssaValues.ContainsKey(phi.Target))
                            _ssaValues[phi.Target] = CreateSsaPlaceholderValueNode(phi.Target);
                    }

                    for (int s = 0; s < block.Statements.Length; s++)
                        AttachSsaAnnotations(block.Statements[s]);
                }
            }

            private void CollectUsedSsaValues()
            {
                if (_ssa is null)
                    return;

                var phiByTarget = new Dictionary<SsaValueName, SsaPhi>();
                var storeByTarget = new Dictionary<SsaValueName, SsaTree>();
                var work = new Queue<SsaValueName>();

                for (int b = 0; b < _ssa.Blocks.Length; b++)
                {
                    var block = _ssa.Blocks[b];
                    for (int p = 0; p < block.Phis.Length; p++)
                        phiByTarget[block.Phis[p].Target] = block.Phis[p];

                    for (int s = 0; s < block.Statements.Length; s++)
                        CollectSsaStoreDefinitions(block.Statements[s], storeByTarget);
                }

                for (int b = 0; b < _ssa.Blocks.Length; b++)
                {
                    var block = _ssa.Blocks[b];
                    for (int s = 0; s < block.Statements.Length; s++)
                    {
                        var statement = block.Statements[s];
                        if (statement.StoreTarget.HasValue)
                        {
                            if (StoreRhsHasObservableSsaEffect(statement))
                                MarkSsaUses(statement, work, includeStoreTarget: false);
                        }
                        else if (IsEliminatedBoundsCheck(statement.Source))
                        {
                            for (int i = 0; i < statement.Operands.Length; i++)
                            {
                                if (HasObservableSsaEffect(statement.Operands[i]))
                                    MarkSsaUses(statement.Operands[i], work, includeStoreTarget: true);
                            }
                        }
                        else if (HasObservableSsaEffect(statement))
                        {
                            MarkSsaUses(statement, work, includeStoreTarget: false);
                        }
                    }
                }

                while (work.Count != 0)
                {
                    var value = work.Dequeue();

                    if (storeByTarget.TryGetValue(value, out var definingStore))
                    {
                        MarkSsaUses(definingStore, work, includeStoreTarget: false);
                        continue;
                    }

                    if (phiByTarget.TryGetValue(value, out var phi))
                    {
                        for (int i = 0; i < phi.Inputs.Length; i++)
                            MarkUsedSsaValue(phi.Inputs[i].Value, work);
                    }
                }
            }

            private void CollectSsaStoreDefinitions(SsaTree tree, Dictionary<SsaValueName, SsaTree> storeByTarget)
            {
                for (int i = 0; i < tree.Operands.Length; i++)
                    CollectSsaStoreDefinitions(tree.Operands[i], storeByTarget);

                if (tree.StoreTarget.HasValue)
                    storeByTarget[tree.StoreTarget.Value] = tree;
            }

            private void MarkSsaUses(SsaTree tree, Queue<SsaValueName> work, bool includeStoreTarget)
            {
                if (tree.Value.HasValue)
                    MarkUsedSsaValue(tree.Value.Value, work);

                if (tree.LocalFieldBaseValue.HasValue)
                    MarkUsedSsaValue(tree.LocalFieldBaseValue.Value, work);

                if (includeStoreTarget && tree.StoreTarget.HasValue)
                    MarkUsedSsaValue(tree.StoreTarget.Value, work);

                for (int i = 0; i < tree.Operands.Length; i++)
                    MarkSsaUses(tree.Operands[i], work, includeStoreTarget: true);
            }

            private void MarkUsedSsaValue(SsaValueName value, Queue<SsaValueName> work)
            {
                if (_usedSsaValues.Add(value))
                    work.Enqueue(value);
            }

            private bool StoreRhsHasObservableSsaEffect(SsaTree tree)
            {
                for (int i = 0; i < tree.Operands.Length; i++)
                {
                    if (HasObservableSsaEffect(tree.Operands[i]))
                        return true;
                }

                return false;
            }

            private bool HasObservableSsaEffect(SsaTree tree)
            {
                if (tree.HasMemoryEffects)
                    return true;

                if (tree.Value.HasValue)
                    return false;

                if (tree.StoreTarget.HasValue)
                    return StoreRhsHasObservableSsaEffect(tree);

                switch (tree.Kind)
                {
                    case GenTreeKind.ConstI4:
                    case GenTreeKind.ConstI8:
                    case GenTreeKind.ConstR4Bits:
                    case GenTreeKind.ConstR8Bits:
                    case GenTreeKind.ConstNull:
                    case GenTreeKind.ConstString:
                    case GenTreeKind.TypeHandle:
                    case GenTreeKind.DefaultValue:
                    case GenTreeKind.SizeOf:
                    case GenTreeKind.Local:
                    case GenTreeKind.Arg:
                    case GenTreeKind.Temp:
                    case GenTreeKind.TempAddr:
                        return false;
                }

                if (MustMaterializeForSideEffects(tree.Source))
                    return true;

                for (int i = 0; i < tree.Operands.Length; i++)
                {
                    if (HasObservableSsaEffect(tree.Operands[i]))
                        return true;
                }

                return false;
            }

            private void AttachSsaAnnotations(SsaTree tree)
            {
                if (tree.Value.HasValue)
                {
                    var value = tree.Value.Value;
                    tree.Source.AttachSsaUse(value);
                    AttachSsaDescriptor(tree.Source, value.Slot);
                }

                if (tree.LocalFieldBaseValue.HasValue)
                    AttachSsaDescriptor(tree.Source, tree.LocalFieldBaseValue.Value.Slot);

                for (int i = 0; i < tree.Operands.Length; i++)
                    AttachSsaAnnotations(tree.Operands[i]);

                if (tree.StoreTarget.HasValue)
                {
                    var target = tree.StoreTarget.Value;
                    if (IsSsaValueDemanded(target))
                    {
                        var info = GetSsaSlotInfo(target.Slot);
                        tree.Source.AttachSsaDefinition(target, info.Type, info.StackKind);
                        AttachSsaDescriptor(tree.Source, target.Slot);
                        _ssaValues[target] = tree.Source;
                        EnsureSsaValueInfo(target, tree.Source);
                    }
                }
            }

            private SsaSlotInfo GetSsaSlotInfo(SsaSlot slot)
            {
                if (_ssaSlotInfos.TryGetValue(slot, out var info))
                    return info;
                return new SsaSlotInfo(slot, type: null, stackKind: GenStackKind.Unknown, addressExposed: false);
            }

            private bool IsSsaValueDemanded(SsaValueName value)
                => _ssa is null || _usedSsaValues.Contains(value);

            private bool TryGetSsaDescriptor(SsaSlot slot, out GenLocalDescriptor descriptor)
            {
                if (slot.HasLclNum)
                {
                    var all = _method.AllLocalDescriptors;
                    if ((uint)slot.LclNum < (uint)all.Length)
                    {
                        descriptor = all[slot.LclNum];
                        return descriptor.Kind switch
                        {
                            GenLocalKind.Argument => slot.Kind == SsaSlotKind.Arg,
                            GenLocalKind.Local => slot.Kind == SsaSlotKind.Local,
                            GenLocalKind.Temporary => slot.Kind == SsaSlotKind.Temp,
                            _ => false,
                        };
                    }
                }

                switch (slot.Kind)
                {
                    case SsaSlotKind.Arg:
                        if ((uint)slot.Index < (uint)_method.ArgDescriptors.Length)
                        {
                            descriptor = _method.ArgDescriptors[slot.Index];
                            return true;
                        }
                        break;

                    case SsaSlotKind.Local:
                        if ((uint)slot.Index < (uint)_method.LocalDescriptors.Length)
                        {
                            descriptor = _method.LocalDescriptors[slot.Index];
                            return true;
                        }
                        break;

                    case SsaSlotKind.Temp:
                        for (int i = 0; i < _method.TempDescriptors.Length; i++)
                        {
                            if (_method.TempDescriptors[i].Index == slot.Index)
                            {
                                descriptor = _method.TempDescriptors[i];
                                return true;
                            }
                        }
                        break;
                }

                descriptor = null!;
                return false;
            }

            private void AttachSsaDescriptor(GenTree node, SsaSlot slot)
            {
                if (!TryGetSsaDescriptor(slot, out var descriptor))
                    return;

                if (node.LocalDescriptor is not null && SsaSlotMatchesDescriptor(slot, node.LocalDescriptor))
                    return;

                if (node.SsaValueName.HasValue && !node.SsaValueName.Value.Slot.Equals(slot))
                    return;

                if (node.SsaStoreTargetName.HasValue && !node.SsaStoreTargetName.Value.Slot.Equals(slot))
                    return;

                node.LocalDescriptor = descriptor;
            }

            private static bool SsaSlotMatchesDescriptor(SsaSlot slot, GenLocalDescriptor descriptor)
            {
                if (slot.HasLclNum)
                    return slot.LclNum == descriptor.LclNum;

                return descriptor.Kind switch
                {
                    GenLocalKind.Argument => slot.Kind == SsaSlotKind.Arg && slot.Index == descriptor.Index,
                    GenLocalKind.Local => slot.Kind == SsaSlotKind.Local && slot.Index == descriptor.Index,
                    GenLocalKind.Temporary => slot.Kind == SsaSlotKind.Temp && slot.Index == descriptor.Index,
                    _ => false,
                };
            }

            private GenTree CreateSsaInitialValueNode(SsaValueName value)
            {
                var info = GetSsaSlotInfo(value.Slot);
                var kind = ToLoadKind(value.Slot.Kind);
                var node = new GenTree(
                    _nextSyntheticTreeId++,
                    kind,
                    pc: -1,
                    GenTreeOperator.None,
                    info.Type,
                    info.StackKind,
                    GenTreeFlags.LocalUse | GenTreeFlags.Ordered,
                    ImmutableArray<GenTree>.Empty,
                    int32: value.Slot.Index);
                node.AttachSsaUse(value);
                AttachSsaDescriptor(node, value.Slot);
                EnsureSsaValueInfo(value, node);
                return node;
            }

            private GenTree CreateSsaPlaceholderValueNode(SsaValueName value)
            {
                var info = GetSsaSlotInfo(value.Slot);
                var node = new GenTree(
                    _nextSyntheticTreeId++,
                    GenTreeKind.Nop,
                    pc: -1,
                    GenTreeOperator.None,
                    info.Type,
                    info.StackKind,
                    GenTreeFlags.None,
                    ImmutableArray<GenTree>.Empty);
                node.AttachSsaDefinition(value, info.Type, info.StackKind);
                AttachSsaDescriptor(node, value.Slot);
                EnsureSsaValueInfo(value, node);
                return node;
            }

            private static GenTreeKind ToLoadKind(SsaSlotKind kind)
                => kind switch
                {
                    SsaSlotKind.Arg => GenTreeKind.Arg,
                    SsaSlotKind.Local => GenTreeKind.Local,
                    SsaSlotKind.Temp => GenTreeKind.Temp,
                    _ => GenTreeKind.Nop,
                };

            private GenTree GetOrCreateSsaValue(SsaValueName value, GenTree? suggestedNode = null)
            {
                if (_ssaValues.TryGetValue(value, out var existing))
                {
                    AttachSsaDescriptor(existing, value.Slot);
                    EnsureSsaValueInfo(value, existing);
                    return existing;
                }

                GenTree node;
                if (suggestedNode is not null)
                {
                    var info = GetSsaSlotInfo(value.Slot);
                    suggestedNode.AttachSsaUse(value);
                    suggestedNode.Type = info.Type;
                    suggestedNode.StackKind = info.StackKind;
                    AttachSsaDescriptor(suggestedNode, value.Slot);
                    node = suggestedNode;
                }
                else if (_ssaDefinitions.TryGetValue(value, out var definition) && definition.IsInitial)
                {
                    node = CreateSsaInitialValueNode(value);
                }
                else if (_ssaDefinitions.TryGetValue(value, out definition) && definition.IsPhi)
                {
                    node = CreateSsaPlaceholderValueNode(value);
                }
                else
                {
                    throw new InvalidOperationException(
                        $"SSA value {value} has no lowered defining node.");
                }

                _ssaValues[value] = node;
                EnsureSsaValueInfo(value, node);
                return node;
            }

            private void EnsureSsaValueInfo(SsaValueName value, GenTree representative)
            {
                var key = GenTreeValueKey.ForSsaValue(value);
                if (_valueInfos.ContainsKey(key))
                    return;

                var slotInfo = GetSsaSlotInfo(value.Slot);
                int defBlock = -1;
                int defNode = -1;
                if (_ssaDefinitions.TryGetValue(value, out var definition))
                {
                    defBlock = definition.DefBlockId;
                    defNode = definition.DefTreeId;
                }

                _valueInfos.Add(key, new GenTreeValueInfo(
                    key,
                    representative,
                    slotInfo.Type,
                    slotInfo.StackKind,
                    ResolveRegisterClass(slotInfo.Type, slotInfo.StackKind),
                    _target,
                    defBlock,
                    defNode));
            }

            private RegisterClass ResolveRegisterClass(RuntimeType? type, GenStackKind stackKind)
            {
                AbiValueInfo abi = MachineAbi.ClassifyStorageValue(type, stackKind, _target);
                if (abi.PassingKind == AbiValuePassingKind.ScalarRegister && abi.RegisterClass != RegisterClass.Invalid)
                    return abi.RegisterClass;

                if (abi.PassingKind == AbiValuePassingKind.MultiRegister)
                {
                    var segments = MachineAbi.GetRegisterSegments(abi, _target);
                    if (segments.Length != 0)
                    {
                        RegisterClass cls = segments[0].RegisterClass;
                        bool homogeneous = cls != RegisterClass.Invalid;
                        for (int i = 1; i < segments.Length; i++)
                        {
                            if (segments[i].RegisterClass != cls)
                            {
                                homogeneous = false;
                                break;
                            }
                        }
                        if (homogeneous)
                            return cls;
                    }
                }

                return stackKind is GenStackKind.R4 or GenStackKind.R8
                    ? RegisterClass.Float
                    : RegisterClass.General;
            }

            private void LowerBlocks()
            {
                if (_ssa is null)
                {
                    LowerGenTreeBlocks();
                    return;
                }

                for (int b = 0; b < _ssa.Blocks.Length; b++)
                {
                    var block = _ssa.Blocks[b];
                    _currentBlockId = block.Id;
                    _currentBlockOrdinal = _nodesByBlock[_currentBlockId].Count;

                    for (int s = 0; s < block.Statements.Length; s++)
                        LowerStatement(block.Statements[s]);
                }
            }

            private void LowerGenTreeBlocks()
            {
                for (int b = 0; b < _method.Blocks.Length; b++)
                {
                    var block = _method.Blocks[b];
                    _currentBlockId = block.Id;
                    _currentBlockOrdinal = _nodesByBlock[_currentBlockId].Count;

                    for (int s = 0; s < block.Statements.Length; s++)
                        LowerStatement(block.Statements[s]);
                }
            }

            private void LowerStatement(GenTree tree)
            {
                if (tree is null)
                    throw new ArgumentNullException(nameof(tree));

                if (tree.Kind == GenTreeKind.Eval || IsEliminatedBoundsCheck(tree))
                {
                    LowerEval(tree);
                    return;
                }

                if (IsControlTransfer(tree))
                {
                    LowerControlTransfer(tree);
                    return;
                }

                if (MustMaterializeForSideEffects(tree))
                {
                    _ = LowerValueOrVoid(tree);
                    return;
                }

                LowerForSideEffects(tree);
            }

            private void LowerStatement(SsaTree tree)
            {
                if (tree is null)
                    throw new ArgumentNullException(nameof(tree));

                if (tree.Value.HasValue)
                {
                    _ = LowerValueOrVoid(tree);
                    return;
                }

                if (tree.Source.Kind == GenTreeKind.Eval || IsEliminatedBoundsCheck(tree.Source))
                {
                    LowerEval(tree);
                    return;
                }

                if (IsControlTransfer(tree.Source))
                {
                    LowerControlTransfer(tree);
                    return;
                }

                if (tree.StoreTarget.HasValue && !IsSsaValueDemanded(tree.StoreTarget.Value))
                {
                    LowerDeadSsaDefinitionForSideEffects(tree);
                    return;
                }

                if (tree.StoreTarget.HasValue || MustMaterializeForSideEffects(tree.Source))
                {
                    _ = LowerValueOrVoid(tree);
                    return;
                }

                LowerForSideEffects(tree);
            }

            private static bool IsEliminatedBoundsCheck(GenTree tree)
                => tree.Kind == GenTreeKind.BoundsCheck && (tree.Flags & GenTreeFlags.BoundsCheckEliminated) != 0;

            private void LowerEval(GenTree tree)
            {
                for (int i = 0; i < tree.Operands.Length; i++)
                    LowerForSideEffects(tree.Operands[i]);
            }

            private void LowerEval(SsaTree tree)
            {
                for (int i = 0; i < tree.Operands.Length; i++)
                    LowerForSideEffects(tree.Operands[i]);
            }

            private void LowerForSideEffects(GenTree tree)
            {
                if (IsControlTransfer(tree))
                {
                    LowerControlTransfer(tree);
                    return;
                }

                if (MustMaterializeForSideEffects(tree))
                {
                    _ = LowerValueOrVoid(tree);
                    return;
                }

                for (int i = 0; i < tree.Operands.Length; i++)
                    LowerForSideEffects(tree.Operands[i]);
            }

            private void LowerForSideEffects(SsaTree tree)
            {
                if (tree.Value.HasValue)
                    return;

                if (tree.StoreTarget.HasValue && !IsSsaValueDemanded(tree.StoreTarget.Value))
                {
                    LowerDeadSsaDefinitionForSideEffects(tree);
                    return;
                }

                if (IsControlTransfer(tree.Source))
                {
                    LowerControlTransfer(tree);
                    return;
                }

                if (tree.StoreTarget.HasValue || MustMaterializeForSideEffects(tree.Source))
                {
                    _ = LowerValueOrVoid(tree);
                    return;
                }

                for (int i = 0; i < tree.Operands.Length; i++)
                    LowerForSideEffects(tree.Operands[i]);
            }

            private void LowerDeadSsaDefinitionForSideEffects(SsaTree tree)
            {
                if (!MustMaterializeDeadSsaDefinitionSource(tree.Source))
                {
                    LowerOperandsForSideEffectsOnly(tree);
                    return;
                }

                var uses = LowerOperands(tree);

                GenTree? result = RequiresCodegenResultForDeadDefinition(tree.Source)
                    ? NewTemp(tree.Source)
                    : null;

                EmitTree(tree.Source, uses, result);
            }

            private void LowerOperandsForSideEffectsOnly(SsaTree tree)
            {
                for (int i = 0; i < tree.Operands.Length; i++)
                    LowerForSideEffects(tree.Operands[i]);
            }

            private static bool MustMaterializeDeadSsaDefinitionSource(GenTree tree)
            {
                if (!MustMaterializeForSideEffects(tree))
                    return false;

                return tree.Kind is not (
                    GenTreeKind.StoreLocal or
                    GenTreeKind.StoreArg or
                    GenTreeKind.StoreTemp or
                    GenTreeKind.StoreField or
                    GenTreeKind.StoreStaticField or
                    GenTreeKind.StoreIndirect or
                    GenTreeKind.StoreArrayElement);
            }

            private bool RequiresCodegenResultForDeadDefinition(GenTree tree)
            {
                if (!ProducesValue(tree))
                    return false;

                if (tree.Kind is GenTreeKind.Intrinsic or GenTreeKind.Call or GenTreeKind.IndirectCall or GenTreeKind.VirtualCall or GenTreeKind.DelegateInvoke)
                {
                    RuntimeType? returnType;
                    GenStackKind returnKind;
                    if (tree.Kind == GenTreeKind.IndirectCall)
                    {
                        returnType = tree.Type;
                        returnKind = tree.StackKind;
                    }
                    else
                    {
                        var method = tree.Method;
                        if (method is null)
                            return true;
                        returnType = method.ReturnType;
                        returnKind = MachineAbi.StackKindForType(returnType, _target);
                    }

                    var returnAbi = MachineAbi.ClassifyValue(returnType, returnKind, isReturn: true, target: _target);
                    return returnAbi.PassingKind is AbiValuePassingKind.Indirect or AbiValuePassingKind.Stack;
                }

                return true;
            }

            private static bool MustMaterializeForSideEffects(GenTree tree)
            {
                if (tree.HasSideEffect || tree.CanThrow || tree.ContainsCall)
                    return true;

                if ((tree.Flags & (GenTreeFlags.MemoryWrite | GenTreeFlags.Allocation | GenTreeFlags.ControlFlow | GenTreeFlags.ExceptionFlow | GenTreeFlags.Ordered)) != 0)
                    return true;

                return tree.Kind is
                    GenTreeKind.Intrinsic or
                    GenTreeKind.Call or
                    GenTreeKind.IndirectCall or
                    GenTreeKind.VirtualCall or
                    GenTreeKind.DelegateInvoke or
                    GenTreeKind.NewDelegate or
                    GenTreeKind.DelegateCombine or
                    GenTreeKind.DelegateRemove or
                    GenTreeKind.AllocObject or
                    GenTreeKind.NewArray or
                    GenTreeKind.StoreIndirect or
                    GenTreeKind.StoreLocal or
                    GenTreeKind.StoreArg or
                    GenTreeKind.StoreTemp or
                    GenTreeKind.StoreField or
                    GenTreeKind.StoreStaticField or
                    GenTreeKind.StoreArrayElement or
                    GenTreeKind.Throw or
                    GenTreeKind.Rethrow or
                    GenTreeKind.EndFinally or GenTreeKind.CallFinally or GenTreeKind.CatchReturn or GenTreeKind.EndFilter;
            }

            private void LowerControlTransfer(GenTree tree)
            {
                if (TryLowerBooleanBranch(tree))
                    return;

                var uses = LowerOperands(tree);

                GenTree? result = ProducesValue(tree)
                    ? NewTemp(tree)
                    : null;

                EmitTree(tree, uses, result);
            }

            private readonly struct LoweredBranchCondition
            {
                public readonly bool BranchWhenTrue;
                public readonly GenTreeOperator CompareOp;
                public readonly GenTree? GenTreeValue;
                public readonly GenTree? GenTreeLeft;
                public readonly GenTree? GenTreeRight;
                public readonly SsaTree? SsaValue;
                public readonly SsaTree? SsaLeft;
                public readonly SsaTree? SsaRight;

                private LoweredBranchCondition(
                    bool branchWhenTrue,
                    GenTreeOperator compareOp,
                    GenTree? genTreeValue,
                    GenTree? genTreeLeft,
                    GenTree? genTreeRight,
                    SsaTree? ssaValue,
                    SsaTree? ssaLeft,
                    SsaTree? ssaRight)
                {
                    BranchWhenTrue = branchWhenTrue;
                    CompareOp = compareOp;
                    GenTreeValue = genTreeValue;
                    GenTreeLeft = genTreeLeft;
                    GenTreeRight = genTreeRight;
                    SsaValue = ssaValue;
                    SsaLeft = ssaLeft;
                    SsaRight = ssaRight;
                }

                public bool IsCompare => CompareOp != GenTreeOperator.None;

                public static LoweredBranchCondition Truth(GenTree value, bool branchWhenTrue)
                    => new LoweredBranchCondition(branchWhenTrue, GenTreeOperator.None, value, null, null, null, null, null);

                public static LoweredBranchCondition Truth(SsaTree value, bool branchWhenTrue)
                    => new LoweredBranchCondition(branchWhenTrue, GenTreeOperator.None, null, null, null, value, null, null);

                public static LoweredBranchCondition Compare(GenTreeOperator compareOp, GenTree left, GenTree right, bool branchWhenTrue)
                    => new LoweredBranchCondition(branchWhenTrue, compareOp, null, left, right, null, null, null);

                public static LoweredBranchCondition Compare(GenTreeOperator compareOp, SsaTree left, SsaTree right, bool branchWhenTrue)
                    => new LoweredBranchCondition(branchWhenTrue, compareOp, null, null, null, null, left, right);
            }

            private bool TryLowerBooleanBranch(GenTree branch)
            {
                if (branch.Kind is not (GenTreeKind.BranchTrue or GenTreeKind.BranchFalse) || branch.Operands.Length != 1)
                    return false;

                bool branchWhenTrue = branch.Kind == GenTreeKind.BranchTrue;
                if (!TryReduceBooleanBranchCondition(branch.Operands[0], branchWhenTrue, allowTruthValue: false, out var condition))
                    return false;

                if (condition.IsCompare)
                {
                    var left = condition.GenTreeLeft ?? throw new InvalidOperationException("Lowered compare branch is missing its left operand.");
                    var right = condition.GenTreeRight ?? throw new InvalidOperationException("Lowered compare branch is missing its right operand.");
                    if (!CanEmitDirectCompareBranch(condition.CompareOp, left, right, condition.BranchWhenTrue))
                        return false;

                    branch.Kind = condition.BranchWhenTrue ? GenTreeKind.BranchTrue : GenTreeKind.BranchFalse;
                    branch.Operator = condition.CompareOp;
                    left.RegisterResult = LowerValue(left);

                    var operandFlags = LowerCompareBranchRightOperand(branch, left, right);
                    branch.SetOperands(ImmutableArray.Create(left, right));

                    EmitTree(branch, operandFlags, result: null);
                    return true;
                }

                var value = condition.GenTreeValue ?? throw new InvalidOperationException("Lowered truth branch is missing its operand.");
                value.RegisterResult = LowerValue(value);
                branch.Kind = condition.BranchWhenTrue ? GenTreeKind.BranchTrue : GenTreeKind.BranchFalse;
                branch.Operator = GenTreeOperator.None;
                branch.SetOperands(ImmutableArray.Create(value));

                EmitTree(branch, ImmutableArray.Create(LirOperandFlags.None), result: null);
                return true;
            }

            private bool TryLowerBooleanBranch(SsaTree branchTree)
            {
                var branch = branchTree.Source;
                if (branch.Kind is not (GenTreeKind.BranchTrue or GenTreeKind.BranchFalse) || branchTree.Operands.Length != 1)
                    return false;

                bool branchWhenTrue = branch.Kind == GenTreeKind.BranchTrue;
                if (!TryReduceBooleanBranchCondition(branchTree.Operands[0], branchWhenTrue, allowTruthValue: false, out var condition))
                    return false;

                if (condition.IsCompare)
                {
                    var left = condition.SsaLeft ?? throw new InvalidOperationException("Lowered SSA compare branch is missing its left operand.");
                    var right = condition.SsaRight ?? throw new InvalidOperationException("Lowered SSA compare branch is missing its right operand.");
                    if (!CanEmitDirectCompareBranch(condition.CompareOp, left.Source, right.Source, condition.BranchWhenTrue))
                        return false;

                    branch.Kind = condition.BranchWhenTrue ? GenTreeKind.BranchTrue : GenTreeKind.BranchFalse;
                    branch.Operator = condition.CompareOp;
                    left.Source.RegisterResult = LowerValue(left);

                    ImmutableArray<LirOperandFlags> operandFlags;
                    if (CanContainCompareBranchImmediate(branch, left.Source, right.Source))
                    {
                        right.Source.IsContainedInLinear = true;
                        operandFlags = ImmutableArray.Create(LirOperandFlags.None, LirOperandFlags.Contained);
                    }
                    else
                    {
                        right.Source.RegisterResult = LowerValue(right);
                        operandFlags = ImmutableArray.Create(LirOperandFlags.None, LirOperandFlags.None);
                    }

                    branch.SetOperands(ImmutableArray.Create(left.Source, right.Source));

                    EmitTree(branch, operandFlags, result: null);
                    return true;
                }

                var value = condition.SsaValue ?? throw new InvalidOperationException("Lowered SSA truth branch is missing its operand.");
                value.Source.RegisterResult = LowerValue(value);
                branch.Kind = condition.BranchWhenTrue ? GenTreeKind.BranchTrue : GenTreeKind.BranchFalse;
                branch.Operator = GenTreeOperator.None;
                branch.SetOperands(ImmutableArray.Create(value.Source));

                EmitTree(branch, ImmutableArray.Create(LirOperandFlags.None), result: null);
                return true;
            }

            private static bool TryReduceBooleanBranchCondition(
                GenTree condition,
                bool branchWhenTrue,
                bool allowTruthValue,
                out LoweredBranchCondition lowered)
            {
                if (condition.Kind == GenTreeKind.Binary && IsCompareOp(condition.Operator) && condition.Operands.Length == 2)
                {
                    var left = condition.Operands[0];
                    var right = condition.Operands[1];
                    if (condition.Operator == GenTreeOperator.Ceq && TryGetIntegralZeroCompareOperand(left, right, out var comparedWithZero))
                        return TryReduceBooleanBranchCondition(comparedWithZero, !branchWhenTrue, allowTruthValue: true, out lowered);

                    if (condition.Operator == GenTreeOperator.Ceq && TryGetBooleanOneCompareOperand(left, right, out var comparedWithOne))
                        return TryReduceBooleanBranchCondition(comparedWithOne, branchWhenTrue, allowTruthValue: true, out lowered);

                    if (IsUnsignedNonZeroTest(condition.Operator, left, right, out comparedWithZero))
                        return TryReduceBooleanBranchCondition(comparedWithZero, branchWhenTrue, allowTruthValue: true, out lowered);

                    lowered = LoweredBranchCondition.Compare(condition.Operator, left, right, branchWhenTrue);
                    return true;
                }

                if (allowTruthValue && ProducesValue(condition))
                {
                    lowered = LoweredBranchCondition.Truth(condition, branchWhenTrue);
                    return true;
                }

                lowered = default;
                return false;
            }

            private static bool TryReduceBooleanBranchCondition(
                SsaTree condition,
                bool branchWhenTrue,
                bool allowTruthValue,
                out LoweredBranchCondition lowered)
            {
                if (condition.Source.Kind == GenTreeKind.Binary && IsCompareOp(condition.Source.Operator) && condition.Operands.Length == 2)
                {
                    var left = condition.Operands[0];
                    var right = condition.Operands[1];
                    if (condition.Source.Operator == GenTreeOperator.Ceq && TryGetIntegralZeroCompareOperand(left.Source, right.Source, out var comparedWithZero))
                    {
                        SsaTree next = ReferenceEquals(comparedWithZero, left.Source) ? left : right;
                        return TryReduceBooleanBranchCondition(next, !branchWhenTrue, allowTruthValue: true, out lowered);
                    }

                    if (condition.Source.Operator == GenTreeOperator.Ceq && TryGetBooleanOneCompareOperand(left.Source, right.Source, out var comparedWithOne))
                    {
                        SsaTree next = ReferenceEquals(comparedWithOne, left.Source) ? left : right;
                        return TryReduceBooleanBranchCondition(next, branchWhenTrue, allowTruthValue: true, out lowered);
                    }

                    if (IsUnsignedNonZeroTest(condition.Source.Operator, left.Source, right.Source, out comparedWithZero))
                    {
                        SsaTree next = ReferenceEquals(comparedWithZero, left.Source) ? left : right;
                        return TryReduceBooleanBranchCondition(next, branchWhenTrue, allowTruthValue: true, out lowered);
                    }

                    lowered = LoweredBranchCondition.Compare(condition.Source.Operator, left, right, branchWhenTrue);
                    return true;
                }

                if (allowTruthValue && ProducesValue(condition.Source))
                {
                    lowered = LoweredBranchCondition.Truth(condition, branchWhenTrue);
                    return true;
                }

                lowered = default;
                return false;
            }

            private static bool TryGetIntegralZeroCompareOperand(GenTree left, GenTree right, out GenTree value)
            {
                if (IsIntegralZero(right))
                {
                    value = left;
                    return true;
                }

                if (IsIntegralZero(left))
                {
                    value = right;
                    return true;
                }

                value = null!;
                return false;
            }

            private static bool TryGetBooleanOneCompareOperand(GenTree left, GenTree right, out GenTree value)
            {
                if (IsIntegralOne(right) && IsBooleanBranchValue(left))
                {
                    value = left;
                    return true;
                }

                if (IsIntegralOne(left) && IsBooleanBranchValue(right))
                {
                    value = right;
                    return true;
                }

                value = null!;
                return false;
            }

            private static bool IsBooleanBranchValue(GenTree value)
            {
                RuntimeType? type = value.LocalDescriptor?.Type ?? value.RuntimeType ?? value.Type;
                return (value.Kind == GenTreeKind.Binary && IsCompareOp(value.Operator)) ||
                       type?.PrimitiveKind == RuntimePrimitiveKind.Boolean;
            }

            private static bool IsUnsignedNonZeroTest(GenTreeOperator op, GenTree left, GenTree right, out GenTree value)
            {
                if (op == GenTreeOperator.CgtUn && IsIntegralZero(right) && CanUseTruthinessForUnsignedNonZero(left))
                {
                    value = left;
                    return true;
                }

                if (op == GenTreeOperator.CltUn && IsIntegralZero(left) && CanUseTruthinessForUnsignedNonZero(right))
                {
                    value = right;
                    return true;
                }

                value = null!;
                return false;
            }

            private static bool CanUseTruthinessForUnsignedNonZero(GenTree value)
                => !IsFloatLike(value.Type, value.StackKind) && value.StackKind != GenStackKind.Value && value.StackKind != GenStackKind.Void;

            private static bool IsIntegralZero(GenTree value)
            {
                if (value.Operands.Length != 0)
                    return false;

                return value.Kind switch
                {
                    GenTreeKind.ConstI4 => value.Int32 == 0,
                    GenTreeKind.ConstI8 => value.Int64 == 0,
                    GenTreeKind.ConstNull => true,
                    _ => false,
                };
            }

            private static bool IsIntegralOne(GenTree value)
            {
                if (value.Operands.Length != 0)
                    return false;

                return value.Kind switch
                {
                    GenTreeKind.ConstI4 => value.Int32 == 1,
                    GenTreeKind.ConstI8 => value.Int64 == 1,
                    _ => false,
                };
            }

            private static bool CanEmitDirectCompareBranch(GenTreeOperator op, GenTree left, GenTree right, bool branchWhenTrue)
            {
                if (!IsCompareOp(op))
                    return false;

                var kind = left.StackKind;
                var type = left.Type;
                bool f32 = IsFloatLike(type, kind) && (kind == GenStackKind.R4 || type?.Name == "Single");
                bool f64 = IsFloatLike(type, kind) && !f32;
                if (f32 || f64)
                    return op == GenTreeOperator.Ceq || (branchWhenTrue && (op == GenTreeOperator.Clt || op == GenTreeOperator.Cgt));

                if (left.StackKind == GenStackKind.Value || right.StackKind == GenStackKind.Value)
                    return false;

                if (left.StackKind is GenStackKind.Ref or GenStackKind.Null or GenStackKind.ByRef ||
                    right.StackKind is GenStackKind.Ref or GenStackKind.Null or GenStackKind.ByRef)
                    return op == GenTreeOperator.Ceq;

                return true;
            }

            private static bool IsCompareOp(GenTreeOperator op)
                => op is GenTreeOperator.Ceq or GenTreeOperator.Clt or GenTreeOperator.CltUn or GenTreeOperator.Cgt or GenTreeOperator.CgtUn;

            private void LowerControlTransfer(SsaTree tree)
            {
                if (TryLowerBooleanBranch(tree))
                    return;

                var uses = LowerOperands(tree);

                GenTree? result = ProducesValue(tree.Source)
                    ? NewTemp(tree.Source)
                    : null;

                EmitTree(tree.Source, uses, result);
            }

            private ImmutableArray<LirOperandFlags> LowerOperands(GenTree tree)
            {
                if (TryLowerCommutativeBinaryOperands(tree, out var binaryOperands))
                    return binaryOperands;

                var flags = ImmutableArray.CreateBuilder<LirOperandFlags>(tree.Operands.Length);
                for (int i = 0; i < tree.Operands.Length; i++)
                {
                    var operandTree = tree.Operands[i];
                    if (TryCreateContainedOperand(tree, i, operandTree, out var containedFlags))
                    {
                        flags.Add(containedFlags);
                        continue;
                    }

                    _ = LowerValueOrVoid(operandTree);
                    flags.Add(LirOperandFlags.None);
                }
                return flags.ToImmutable();
            }

            private ImmutableArray<LirOperandFlags> LowerOperands(SsaTree tree)
            {
                if (TryLowerCommutativeBinaryOperands(tree, out var binaryOperands))
                    return binaryOperands;

                if ((tree.LocalFieldBaseValue.HasValue || tree.StoreTarget.HasValue) &&
                    SsaSlotHelpers.TryGetLocalFieldAccess(tree.Source, out var localFieldAccess))
                {
                    return LowerLocalFieldOperands(tree, localFieldAccess);
                }

                var flags = ImmutableArray.CreateBuilder<LirOperandFlags>(tree.Operands.Length);
                var sources = ImmutableArray.CreateBuilder<GenTree>(tree.Operands.Length);
                for (int i = 0; i < tree.Operands.Length; i++)
                {
                    var operandTree = tree.Operands[i];
                    sources.Add(operandTree.Source);
                    if (TryCreateContainedOperand(tree.Source, i, operandTree.Source, out var containedFlags))
                    {
                        flags.Add(containedFlags);
                        continue;
                    }

                    var value = LowerValueOrVoid(operandTree);
                    if (value is not null)
                        operandTree.Source.RegisterResult = value;
                    flags.Add(LirOperandFlags.None);
                }

                tree.Source.SetOperands(sources.ToImmutable());
                return flags.ToImmutable();
            }

            private ImmutableArray<LirOperandFlags> LowerLocalFieldOperands(SsaTree tree, SsaLocalAccess localFieldAccess)
            {
                var originalOperands = tree.Source.Operands;
                var flags = ImmutableArray.CreateBuilder<LirOperandFlags>(originalOperands.Length);
                var sources = ImmutableArray.CreateBuilder<GenTree>(originalOperands.Length);

                var ssaOperands = tree.Operands;
                if (ssaOperands.Length != originalOperands.Length)
                    throw new InvalidOperationException($"SSA local-field operand mapping is malformed for node {tree.Source.Id}.");

                bool promotedFieldDefinition =
                    tree.StoreTarget.HasValue &&
                    localFieldAccess.Kind == SsaLocalAccessKind.FullDefinition &&
                    localFieldAccess.IsPromotedFieldAccess;

                for (int originalIndex = 0; originalIndex < originalOperands.Length; originalIndex++)
                {
                    var operandTree = ssaOperands[originalIndex];
                    sources.Add(operandTree.Source);

                    if (originalIndex == localFieldAccess.ReceiverOperandIndex)
                    {
                        if (promotedFieldDefinition)
                        {
                            operandTree.Source.IsContainedInLinear = true;
                            flags.Add(LirOperandFlags.Contained);
                            continue;
                        }

                        var value = LowerValueOrVoid(operandTree.Source);
                        if (value is not null)
                            operandTree.Source.RegisterResult = value;
                        flags.Add(LirOperandFlags.None);
                        continue;
                    }

                    if (TryCreateContainedOperand(tree.Source, originalIndex, operandTree.Source, out var containedFlags))
                    {
                        flags.Add(containedFlags);
                        continue;
                    }

                    if (TryCreateContainedOperand(tree.Source, originalIndex, operandTree.Source, out var containedFlag))
                    {
                        flags.Add(containedFlag);
                        continue;
                    }

                    var loweredValue = LowerValueOrVoid(operandTree);
                    if (loweredValue is not null)
                        operandTree.Source.RegisterResult = loweredValue;

                    flags.Add(LirOperandFlags.None);
                }

                tree.Source.SetOperands(sources.ToImmutable());
                return flags.ToImmutable();
            }

            private bool TryLowerCommutativeBinaryOperands(GenTree tree, out ImmutableArray<LirOperandFlags> operands)
            {
                operands = default;

                if (tree.Kind != GenTreeKind.Binary || tree.Operands.Length != 2)
                    return false;

                if (!IsCommutativeBinaryImmediateOp(tree.Operator))
                    return false;

                var left = tree.Operands[0];
                var right = tree.Operands[1];

                if (!CanContainBinaryImmediate(tree, operandIndex: 1, left))
                    return false;

                if (CanContainBinaryImmediate(tree, operandIndex: 1, right))
                    return false;

                _ = LowerValue(right);
                left.IsContainedInLinear = true;
                tree.SetOperands(ImmutableArray.Create(right, left));
                operands = ImmutableArray.Create(LirOperandFlags.None, LirOperandFlags.Contained);
                return true;
            }

            private bool TryLowerCommutativeBinaryOperands(SsaTree tree, out ImmutableArray<LirOperandFlags> operands)
            {
                operands = default;

                if (tree.Source.Kind != GenTreeKind.Binary || tree.Operands.Length != 2)
                    return false;

                if (!IsCommutativeBinaryImmediateOp(tree.Source.Operator))
                    return false;

                var left = tree.Operands[0];
                var right = tree.Operands[1];

                if (!CanContainBinaryImmediate(tree.Source, operandIndex: 1, left.Source))
                    return false;

                if (CanContainBinaryImmediate(tree.Source, operandIndex: 1, right.Source))
                    return false;

                var rightValue = LowerValue(right);
                right.Source.RegisterResult = rightValue;
                left.Source.IsContainedInLinear = true;
                tree.Source.SetOperands(ImmutableArray.Create(right.Source, left.Source));
                operands = ImmutableArray.Create(LirOperandFlags.None, LirOperandFlags.Contained);
                return true;
            }

            private bool TryCreateContainedOperand(GenTree parent, int operandIndex, GenTree operand, out LirOperandFlags result)
            {
                if (CanContainBinaryImmediate(parent, operandIndex, operand) ||
                    CanContainPointerElementImmediate(parent, operandIndex, operand) ||
                    CanContainDefaultStoreValue(parent, operandIndex, operand) ||
                    parent.Kind == GenTreeKind.HWIntrinsic && HWIntrinsics.IsContainableOperand(parent, operandIndex, operand))
                {
                    operand.IsContainedInLinear = true;
                    result = LirOperandFlags.Contained;
                    return true;
                }

                result = LirOperandFlags.None;
                return false;
            }

            private static bool CanContainDefaultStoreValue(GenTree parent, int operandIndex, GenTree operand)
            {
                if (operand.Kind != GenTreeKind.DefaultValue || operand.Operands.Length != 0)
                    return false;

                // An aggregate is zeroed where it lives rather than through a zeroed copy
                return parent.Kind switch
                {
                    GenTreeKind.StoreField => operandIndex == 1,
                    GenTreeKind.StoreStaticField => operandIndex == 0,
                    GenTreeKind.StoreIndirect => operandIndex == 1 && operand.StackKind == GenStackKind.Value,
                    GenTreeKind.StoreLocal or GenTreeKind.StoreArg or GenTreeKind.StoreTemp =>
                        operandIndex == 0 &&
                        operand.StackKind == GenStackKind.Value &&
                        parent.LocalDescriptor is GenLocalDescriptor local &&
                        local.HasMemoryAlias,
                    _ => false,
                };
            }

            /// <summary>
            /// Reports whether a comparison folded into its branch can keep the compared constant as an
            /// immediate, which needs a target whose compare instruction takes one.
            /// </summary>
            /// <remarks>
            /// The RISC-V branches compare two registers, so there the constant has to be materialized
            /// and containing it would only move the load.
            /// </remarks>
            private ImmutableArray<LirOperandFlags> LowerCompareBranchRightOperand(GenTree branch, GenTree left, GenTree right)
            {
                if (CanContainCompareBranchImmediate(branch, left, right))
                {
                    right.IsContainedInLinear = true;
                    return ImmutableArray.Create(LirOperandFlags.None, LirOperandFlags.Contained);
                }

                right.RegisterResult = LowerValue(right);
                return ImmutableArray.Create(LirOperandFlags.None, LirOperandFlags.None);
            }

            // The parent of a folded comparison reports the branch, not what was compared, so the
            // operand kinds the immediate rules depend on have to come from the left side
            private bool CanContainCompareBranchImmediate(GenTree branch, GenTree left, GenTree right)
                => !IsFloatLike(left.Type, left.StackKind) &&
                   left.StackKind is not (GenStackKind.Ref or GenStackKind.Null) &&
                   CanContainBinaryImmediate(branch, operandIndex: 1, right);

            private bool IsCompareBranchWithImmediate(GenTree parent)
                => parent.Kind is GenTreeKind.BranchTrue or GenTreeKind.BranchFalse &&
                   parent.Operator is GenTreeOperator.Ceq or GenTreeOperator.Clt or GenTreeOperator.CltUn or GenTreeOperator.Cgt or GenTreeOperator.CgtUn &&
                   (_target.IsX86 || RegisterInfo.IsArm64(_target) || _target.IsRegisterBytecode);

            private bool CanContainBinaryImmediate(GenTree parent, int operandIndex, GenTree operand)
            {
                if (operandIndex != 1)
                    return false;

                if (parent.Kind != GenTreeKind.Binary && !IsCompareBranchWithImmediate(parent))
                    return false;

                if (operand.Operands.Length != 0)
                    return false;

                if (operand.Kind is not (GenTreeKind.ConstI4 or GenTreeKind.ConstI8))
                    return false;

                if (IsFloatLike(parent.Type, parent.StackKind) || parent.StackKind is GenStackKind.Ref or GenStackKind.Null)
                    return false;

                if (parent.Operator is GenTreeOperator.Div or GenTreeOperator.DivUn or GenTreeOperator.Rem or GenTreeOperator.RemUn)
                    return false;

                if (parent.Operator == GenTreeOperator.CgtUn)
                    return false;

                if (_target.Architecture == TargetArchitectureKind.X86_64 &&
                    operand.Kind == GenTreeKind.ConstI8 &&
                    parent.Operator is not (GenTreeOperator.Shl or GenTreeOperator.Shr or GenTreeOperator.ShrUn) &&
                    (operand.Int64 < int.MinValue || operand.Int64 > int.MaxValue))
                {
                    return false;
                }

                if (!IsBinaryImmediateOp(parent.Operator))
                    return false;

                if (RegisterInfo.IsArm64(_target))
                {
                    long value = operand.Kind == GenTreeKind.ConstI8 ? operand.Int64 : operand.Int32;
                    return IsArm64ContainableImmediate(parent.Operator, value, IsArm64WideOperation(parent, operand));
                }

                return true;
            }

            // A comparison reports the width of its result, not of what it compared
            private static bool IsArm64WideOperation(GenTree parent, GenTree operand)
            {
                var stackKind = parent.Operator is GenTreeOperator.Ceq or GenTreeOperator.Clt or GenTreeOperator.CltUn or GenTreeOperator.Cgt or GenTreeOperator.CgtUn
                    ? operand.StackKind
                    : parent.StackKind;

                return stackKind is GenStackKind.I8 or GenStackKind.NativeInt or GenStackKind.NativeUInt or GenStackKind.Ptr or GenStackKind.ByRef;
            }

            private static bool IsArm64ContainableImmediate(GenTreeOperator op, long value, bool is64Bit)
            {
                switch (op)
                {
                    case GenTreeOperator.Shl:
                    case GenTreeOperator.Shr:
                    case GenTreeOperator.ShrUn:
                        return value >= 0 && value < (is64Bit ? 64 : 32);

                    case GenTreeOperator.And:
                    case GenTreeOperator.Or:
                    case GenTreeOperator.Xor:
                        return IsArm64LogicalImmediate(value, is64Bit);

                    // Subtracting the immediate is adding its negation, so either sign fits
                    default:
                        return IsArm64AddSubImmediate(value) || IsArm64AddSubImmediate(-value);
                }
            }

            private static bool IsArm64AddSubImmediate(long value)
            {
                if (value < 0)
                    return false;
                if (value <= 0xFFF)
                    return true;
                return (value & 0xFFF) == 0 && (value >> 12) <= 0xFFF;
            }

            // A run of ones rotated inside a power of two wide element repeated across the register
            private static bool IsArm64LogicalImmediate(long value, bool is64Bit)
            {
                ulong bits = is64Bit ? (ulong)value : (uint)value;
                if (!is64Bit)
                    bits |= bits << 32;

                if (bits == 0 || bits == ulong.MaxValue)
                    return false;

                int width = 64;
                while (width > 2)
                {
                    int half = width >> 1;
                    ulong halfMask = (1UL << half) - 1;
                    if ((bits & halfMask) != ((bits >> half) & halfMask))
                        break;
                    width = half;
                }

                ulong mask = width == 64 ? ulong.MaxValue : (1UL << width) - 1;
                ulong element = bits & mask;
                if (element == 0 || element == mask)
                    return false;

                for (int rotation = 0; rotation < width; rotation++)
                {
                    ulong rotated = rotation == 0
                        ? element
                        : ((element >> rotation) | (element << (width - rotation))) & mask;
                    if (((rotated + 1) & rotated) == 0)
                        return true;
                }

                return false;
            }

            private bool CanContainPointerElementImmediate(GenTree parent, int operandIndex, GenTree operand)
            {
                if ((!_target.IsX86 && !_target.IsRiscV && !_target.IsArm) || parent.Kind != GenTreeKind.PointerElementAddr || operandIndex != 1)
                    return false;

                if (operand.Operands.Length != 0)
                    return false;

                return operand.Kind == GenTreeKind.ConstI4 ||
                       (_target.Is64Bit && operand.Kind == GenTreeKind.ConstI8);
            }

            private static bool IsBinaryImmediateOp(GenTreeOperator op)
                => op is
                    GenTreeOperator.Add or GenTreeOperator.Sub or GenTreeOperator.Mul or
                    GenTreeOperator.And or GenTreeOperator.Or or GenTreeOperator.Xor or
                    GenTreeOperator.Shl or GenTreeOperator.Shr or GenTreeOperator.ShrUn or
                    GenTreeOperator.Ceq or GenTreeOperator.Clt or GenTreeOperator.CltUn or GenTreeOperator.Cgt;

            private static bool IsCommutativeBinaryImmediateOp(GenTreeOperator op)
                => op is GenTreeOperator.Add or GenTreeOperator.Mul or GenTreeOperator.And or GenTreeOperator.Or or GenTreeOperator.Xor or GenTreeOperator.Ceq;

            private static bool IsFloatLike(RuntimeType? type, GenStackKind stackKind)
                => stackKind is GenStackKind.R4 or GenStackKind.R8 || type?.Name is "Single" or "Double";

            private GenTree LowerValue(GenTree tree)
            {
                var result = LowerValueOrVoid(tree);
                if (result is null)
                    throw new InvalidOperationException($"Tree node {tree.Id} ({tree.Kind}) does not produce a value.");
                return result;
            }

            private GenTree LowerValue(SsaTree tree)
            {
                var result = LowerValueOrVoid(tree);
                if (result is null)
                    throw new InvalidOperationException($"Tree node {tree.Source.Id} ({tree.Source.Kind}) does not produce a value.");
                return result;
            }

            private bool TryLowerBinaryStrengthReduction(GenTree tree, out GenTree? result)
            {
                result = null;
                if (!IsStrengthReductionCandidate(tree))
                    return false;

                if (TryLowerMulStrengthReduction(
                    tree,
                    tree.Operands[0],
                    tree.Operands[1],
                    operandIndex => LowerGenTreeOperandForLoweredTree(tree.Operands[operandIndex]),
                    _ => false,
                    null,
                    out result))
                    return true;

                if (TryLowerDivRemStrengthReduction(
                    tree,
                    tree.Operands[0],
                    tree.Operands[1],
                    operandIndex => LowerGenTreeOperandForLoweredTree(tree.Operands[operandIndex]),
                    _ => false,
                    null,
                    out result))
                    return true;

                return false;
            }

            private bool TryLowerBinaryStrengthReduction(SsaTree tree, out GenTree? result)
            {
                result = null;
                if (!IsStrengthReductionCandidate(tree.Source) || tree.Operands.Length != 2)
                    return false;

                if (TryLowerMulStrengthReduction(
                    tree.Source,
                    tree.Operands[0].Source,
                    tree.Operands[1].Source,
                    operandIndex => LowerSsaOperandForLoweredTree(tree.Operands[operandIndex]),
                    operandIndex => tree.Operands[operandIndex].Value.HasValue,
                    tree,
                    out result))
                    return true;

                if (TryLowerDivRemStrengthReduction(
                    tree.Source,
                    tree.Operands[0].Source,
                    tree.Operands[1].Source,
                    operandIndex => LowerSsaOperandForLoweredTree(tree.Operands[operandIndex]),
                    operandIndex => tree.Operands[operandIndex].Value.HasValue,
                    tree,
                    out result))
                    return true;

                return false;
            }

            private static bool IsStrengthReductionCandidate(GenTree source)
                => source.Kind == GenTreeKind.Binary &&
                   source.Operands.Length == 2 &&
                   GenTreeArithmeticSemantics.IsIntegralArithmeticType(source.Type, source.StackKind);

            private GenTree LowerGenTreeOperandForLoweredTree(GenTree operand)
            {
                var value = LowerValue(operand);
                operand.RegisterResult = value;
                return value;
            }

            private GenTree LowerSsaOperandForLoweredTree(SsaTree operand)
            {
                var value = LowerValue(operand);
                operand.Source.RegisterResult = value;
                return value;
            }

            private bool TryLowerMulStrengthReduction(
                GenTree template,
                GenTree leftSource,
                GenTree rightSource,
                Func<int, GenTree> lowerOperand,
                Func<int, bool> isSharedOperand,
                SsaTree? ssaTree,
                out GenTree? result)
            {
                result = null;
                if (template.Operator != GenTreeOperator.Mul)
                    return false;

                int bits = GenTreeArithmeticSemantics.IntegralBits(template.Type, template.StackKind, _target);
                int valueIndex;
                long multiplier;
                if (GenTreeArithmeticSemantics.TryGetIntegralConstant(rightSource, bits, out multiplier, out _))
                    valueIndex = 0;
                else if (GenTreeArithmeticSemantics.TryGetIntegralConstant(leftSource, bits, out multiplier, out _))
                    valueIndex = 1;
                else
                    return false;

                GenTree source = valueIndex == 0 ? leftSource : rightSource;
                ulong magnitude = MaskToWidth(multiplier < 0 ? unchecked(0UL - (ulong)multiplier) : (ulong)multiplier, bits);

                if (multiplier == -1)
                {
                    GenTree value = lowerOperand(valueIndex);
                    result = EmitFinalUnaryLoweredTree(template, GenTreeOperator.Neg, source, value, ssaTree);
                    return true;
                }

                if (GenTreeArithmeticSemantics.TryGetUnsignedPowerOfTwoDivisor(magnitude, bits, out int shift))
                {
                    bool negate = multiplier < 0 && !GenTreeArithmeticSemantics.IsSignedMinValue(multiplier, bits);
                    if (negate && _target.IsRegisterBytecode)
                        return false;

                    GenTree value = lowerOperand(valueIndex);
                    GenTree operand = Use(source, value);
                    if (negate)
                        operand = EmitSyntheticUnary(template, GenTreeOperator.Neg, operand);
                    result = EmitFinalBinaryImmediateLoweredTree(template, GenTreeOperator.Shl, operand, operand.RegisterResult!, shift, ssaTree);
                    return true;
                }

                if (!_target.IsX86)
                    return false;

                ulong lowestBit = magnitude & unchecked(0UL - magnitude);
                ulong factor = lowestBit is 2 or 4 or 8 ? magnitude / lowestBit : 0;
                if (factor is 3 or 5 or 9)
                {
                    GenTree value = lowerOperand(valueIndex);
                    GenTree operand = Use(source, value);
                    if (multiplier < 0)
                        operand = EmitSyntheticUnary(template, GenTreeOperator.Neg, operand);
                    GenTree scaled = EmitSyntheticBinaryImmediate(template, GenTreeOperator.Mul, operand, factor);
                    result = EmitFinalBinaryImmediateLoweredTree(template, GenTreeOperator.Shl, scaled, scaled, Log2(lowestBit), ssaTree);
                    return true;
                }

                if (!_target.Is64Bit || multiplier is 3 or 5 or 9 || multiplier <= 0 || !isSharedOperand(valueIndex))
                    return false;

                ulong positive = (ulong)multiplier;
                bool useSub = IsPowerOfTwo(positive + 1);
                if (!useSub && !IsPowerOfTwo(positive - 1))
                    return false;

                GenTree multiplicand = lowerOperand(valueIndex);
                GenTree shifted = EmitSyntheticBinaryImmediate(template, GenTreeOperator.Shl, Use(source, multiplicand), (ulong)Log2(useSub ? positive + 1 : positive - 1));
                result = EmitFinalBinaryLoweredTree(template, useSub ? GenTreeOperator.Sub : GenTreeOperator.Add, shifted, UseOf(multiplicand), ssaTree);
                return true;
            }

            private bool TryLowerDivRemStrengthReduction(
                GenTree template,
                GenTree dividendSource,
                GenTree divisorSource,
                Func<int, GenTree> lowerOperand,
                Func<int, bool> isSharedOperand,
                SsaTree? ssaTree,
                out GenTree? result)
            {
                result = null;
                if (template.Operator is not (GenTreeOperator.Div or GenTreeOperator.DivUn or GenTreeOperator.Rem or GenTreeOperator.RemUn))
                    return false;

                int bits = GenTreeArithmeticSemantics.IntegralBits(template.Type, template.StackKind, _target);
                if (!GenTreeArithmeticSemantics.TryGetIntegralConstant(divisorSource, bits, out long signedDivisor, out ulong unsignedDivisor) ||
                    GenTreeArithmeticSemantics.TryGetIntegralConstant(dividendSource, bits, out _, out _))
                    return false;

                unsignedDivisor = MaskToWidth(unsignedDivisor, bits);
                if (unsignedDivisor == 0)
                    return false;

                if (template.Operator is GenTreeOperator.DivUn or GenTreeOperator.RemUn)
                {
                    if (GenTreeArithmeticSemantics.TryGetUnsignedPowerOfTwoDivisor(unsignedDivisor, bits, out int unsignedShift))
                    {
                        GenTree dividend = lowerOperand(0);
                        result = template.Operator == GenTreeOperator.DivUn
                            ? EmitFinalBinaryImmediateLoweredTree(template, GenTreeOperator.ShrUn, dividendSource, dividend, unsignedShift, ssaTree)
                            : EmitFinalBinaryImmediateLoweredTree(template, GenTreeOperator.And, dividendSource, dividend, unsignedDivisor - 1, ssaTree);
                        return true;
                    }

                    if (template.Operator == GenTreeOperator.DivUn && !_target.IsRegisterBytecode && unsignedDivisor > MaskToWidth(ulong.MaxValue, bits) / 2)
                    {
                        GenTree dividend = lowerOperand(0);
                        GenTree limit = LowerConstant(template, unsignedDivisor - 1);
                        result = EmitFinalBinaryLoweredTree(template, GenTreeOperator.CgtUn, Use(dividendSource, dividend), limit, ssaTree);
                        return true;
                    }

                    return TryLowerUnsignedMagicDivRem(template, dividendSource, unsignedDivisor, bits, lowerOperand, isSharedOperand, ssaTree, out result);
                }

                // x / -1 and x % -1 have to throw for the minimum value, x / 0 and x % 0 always
                if (_target.IsRegisterBytecode || signedDivisor == -1)
                    return false;

                bool isDiv = template.Operator == GenTreeOperator.Div;
                if (isDiv && GenTreeArithmeticSemantics.IsSignedMinValue(signedDivisor, bits))
                {
                    GenTree dividend = lowerOperand(0);
                    result = EmitFinalBinaryLoweredTree(template, GenTreeOperator.Ceq, Use(dividendSource, dividend), LowerConstant(template, unsignedDivisor), ssaTree);
                    return true;
                }

                ulong absDivisor = MaskToWidth(signedDivisor < 0 ? unchecked(0UL - (ulong)signedDivisor) : (ulong)signedDivisor, bits);
                if (!IsPowerOfTwo(absDivisor))
                    return TryLowerSignedMagicDivRem(template, dividendSource, signedDivisor, bits, lowerOperand, isSharedOperand, ssaTree, out result);

                if (!CanReuseOperand(0, isSharedOperand))
                    return false;

                GenTree value = LowerMultiUseOperand(template, dividendSource, 0, lowerOperand, isSharedOperand);
                GenTree adjustment = absDivisor == 2
                    ? EmitSyntheticBinaryImmediate(template, GenTreeOperator.ShrUn, UseOf(value), (ulong)(bits - 1))
                    : EmitSyntheticBinaryImmediate(template, GenTreeOperator.And,
                        EmitSyntheticBinaryImmediate(template, GenTreeOperator.Shr, UseOf(value), (ulong)(bits - 1)), absDivisor - 1);
                GenTree adjusted = EmitSyntheticBinary(template, GenTreeOperator.Add, adjustment, UseOf(value));

                if (!isDiv)
                {
                    GenTree rounded = EmitSyntheticBinaryImmediate(template, GenTreeOperator.And, adjusted, MaskToWidth(~(absDivisor - 1), bits));
                    result = EmitFinalBinaryLoweredTree(template, GenTreeOperator.Sub, UseOf(value), rounded, ssaTree);
                    return true;
                }

                if (signedDivisor > 0)
                {
                    result = EmitFinalBinaryImmediateLoweredTree(template, GenTreeOperator.Shr, adjusted, adjusted, Log2(absDivisor), ssaTree);
                    return true;
                }

                GenTree quotient = EmitSyntheticBinaryImmediate(template, GenTreeOperator.Shr, adjusted, (ulong)Log2(absDivisor));
                result = EmitFinalUnaryLoweredTree(template, GenTreeOperator.Neg, quotient, quotient, ssaTree);
                return true;
            }

            // A word is divided in 64-bit arithmetic, where its magic never needs the saturating increment
            private bool TryLowerUnsignedMagicDivRem(
                GenTree template,
                GenTree dividendSource,
                ulong divisor,
                int bits,
                Func<int, GenTree> lowerOperand,
                Func<int, bool> isSharedOperand,
                SsaTree? ssaTree,
                out GenTree? result)
            {
                result = null;
                if (!_target.Is64Bit || _target.IsRegisterBytecode || divisor < 3)
                    return false;

                bool isDiv = template.Operator == GenTreeOperator.DivUn;
                bool widen = bits == 32;
                bool simpleMul = false;
                int numeratorBits = Math.Max(UnsignedDividendBits(dividendSource, bits), 64 - BitOperations.LeadingZeroCount(divisor));
                ulong magic = MagicDivide.GetUnsignedMagic(divisor, bits, numeratorBits, out bool increment, out int preShift, out int postShift);
                if (widen)
                {
                    // x86 sign-extends an imul immediate, so a pre-shifted dividend needs the magic to stay below 2^31
                    if (increment || (preShift != 0 && _target.IsX86 && (int)(uint)magic < 0))
                    {
                        magic = MagicDivide.GetUnsignedMagic(divisor, 64, numeratorBits, out increment, out preShift, out postShift);
                    }
                    else
                    {
                        postShift += 32;
                        simpleMul = true;
                    }
                }

                bool requiresDividendMultiUse = !isDiv || increment;
                if (requiresDividendMultiUse && !CanReuseOperand(0, isSharedOperand))
                    return false;

                GenTree? dividendLocal = requiresDividendMultiUse
                    ? LowerMultiUseOperand(template, dividendSource, 0, lowerOperand, isSharedOperand)
                    : null;
                GenTree adjusted = dividendLocal is null ? Use(dividendSource, lowerOperand(0)) : UseOf(dividendLocal);
                if (increment)
                {
                    GenTree belowMaximum = EmitSyntheticBinaryImmediate(template, GenTreeOperator.CltUn, adjusted, MaskToWidth(ulong.MaxValue, bits));
                    adjusted = EmitSyntheticBinary(template, GenTreeOperator.Add, UseOf(dividendLocal!), belowMaximum);
                }
                else if (preShift != 0)
                {
                    adjusted = EmitSyntheticBinaryImmediate(template, GenTreeOperator.ShrUn, adjusted, (ulong)preShift);
                }

                GenStackKind productKind = template.StackKind;
                if (widen)
                {
                    // A pre-shifted word is below 2^31, where extending either way gives the same value
                    adjusted = EmitSyntheticConversion(template, adjusted, NumericConvKind.I8,
                        preShift != 0 ? NumericConvFlags.None : NumericConvFlags.SourceUnsigned);
                    productKind = GenStackKind.I8;
                }

                if (isDiv && postShift == 0 && !widen)
                {
                    result = EmitFinalBinaryLoweredTree(template, GenTreeOperator.MulHiUn, LowerConstant(template, magic), adjusted, ssaTree);
                    return true;
                }

                GenTree quotient = simpleMul
                    ? EmitSyntheticBinaryImmediate(template, GenTreeOperator.Mul, adjusted, magic, productKind)
                    : EmitSyntheticBinary(template, GenTreeOperator.MulHiUn, LowerConstant(template, magic, productKind), adjusted, productKind);
                if (postShift != 0)
                {
                    if (isDiv && !widen)
                    {
                        result = EmitFinalBinaryImmediateLoweredTree(template, GenTreeOperator.ShrUn, quotient, quotient, postShift, ssaTree);
                        return true;
                    }
                    quotient = EmitSyntheticBinaryImmediate(template, GenTreeOperator.ShrUn, quotient, (ulong)postShift, productKind);
                }

                if (widen)
                {
                    if (isDiv)
                    {
                        result = EmitFinalConversionLoweredTree(template, NumericConvKind.I4, quotient, ssaTree);
                        return true;
                    }
                    quotient = EmitSyntheticConversion(template, quotient, NumericConvKind.I4, NumericConvFlags.None);
                }

                GenTree product = EmitSyntheticBinaryImmediate(template, GenTreeOperator.Mul, quotient, divisor);
                result = EmitFinalBinaryLoweredTree(template, GenTreeOperator.Sub, UseOf(dividendLocal!), product, ssaTree);
                return true;
            }

            private bool TryLowerSignedMagicDivRem(
                GenTree template,
                GenTree dividendSource,
                long divisor,
                int bits,
                Func<int, GenTree> lowerOperand,
                Func<int, bool> isSharedOperand,
                SsaTree? ssaTree,
                out GenTree? result)
            {
                result = null;
                if (!_target.Is64Bit || _ssa is null)
                    return false;

                bool isDiv = template.Operator == GenTreeOperator.Div;
                long magic = MagicDivide.GetSignedMagic(divisor, bits, out int shift);
                bool requiresAddSubAdjust = Math.Sign(divisor) != Math.Sign(magic);
                GenTree? dividendLocal = requiresAddSubAdjust || !isDiv
                    ? LowerMultiUseOperand(template, dividendSource, 0, lowerOperand, isSharedOperand)
                    : null;

                GenTree dividend = dividendLocal is null ? Use(dividendSource, lowerOperand(0)) : UseOf(dividendLocal);
                GenTree adjusted = EmitSyntheticBinary(template, GenTreeOperator.MulHi, LowerConstant(template, unchecked((ulong)magic)), dividend);
                if (requiresAddSubAdjust)
                    adjusted = EmitSyntheticBinary(template, divisor > 0 ? GenTreeOperator.Add : GenTreeOperator.Sub, adjusted, UseOf(dividendLocal!));

                GenTree adjustedLocal = ReplaceWithLocal(template, adjusted);
                GenTree signBit = EmitSyntheticBinaryImmediate(template, GenTreeOperator.ShrUn, UseOf(adjustedLocal), (ulong)(bits - 1));
                GenTree quotient = shift != 0
                    ? EmitSyntheticBinaryImmediate(template, GenTreeOperator.Shr, UseOf(adjustedLocal), (ulong)shift)
                    : UseOf(adjustedLocal);
                if (isDiv)
                {
                    result = EmitFinalBinaryLoweredTree(template, GenTreeOperator.Add, quotient, signBit, ssaTree);
                    return true;
                }

                quotient = EmitSyntheticBinary(template, GenTreeOperator.Add, quotient, signBit);
                GenTree product = EmitSyntheticBinaryImmediate(template, GenTreeOperator.Mul, quotient, unchecked((ulong)divisor));
                result = EmitFinalBinaryLoweredTree(template, GenTreeOperator.Sub, UseOf(dividendLocal!), product, ssaTree);
                return true;
            }

            // An and-mask or a logical shift bounds the dividend, and fewer numerator bits can make a cheaper magic
            private static int UnsignedDividendBits(GenTree dividend, int bits)
            {
                if (dividend.Kind != GenTreeKind.Binary || dividend.Operands.Length != 2 ||
                    !GenTreeArithmeticSemantics.TryGetIntegralConstant(dividend.Operands[1], bits, out _, out ulong constant))
                {
                    return bits;
                }

                constant = MaskToWidth(constant, bits);
                if (dividend.Operator == GenTreeOperator.And && constant != 0)
                    return Math.Min(bits, 64 - BitOperations.LeadingZeroCount(constant));
                if (dividend.Operator == GenTreeOperator.ShrUn && constant < (ulong)bits)
                    return bits - (int)constant;
                return bits;
            }

            // Lowering temps enter SSA, so a method compiled without it can reuse only operands that already are SSA values
            private bool CanReuseOperand(int operandIndex, Func<int, bool> isSharedOperand)
                => isSharedOperand(operandIndex) || _ssa is not null;

            private GenTree LowerMultiUseOperand(GenTree template, GenTree source, int operandIndex, Func<int, GenTree> lowerOperand, Func<int, bool> isSharedOperand)
            {
                GenTree value = lowerOperand(operandIndex);
                return isSharedOperand(operandIndex) ? value : ReplaceWithLocal(template, Use(source, value));
            }

            // A store to a fresh single-def temp lets a lowered value be read more than once
            private GenTree ReplaceWithLocal(GenTree template, GenTree operand)
            {
                SsaMethod ssa = _ssa ?? throw new InvalidOperationException("Lowering temps exist only in SSA methods.");
                GenLocalDescriptor local = _method.AppendLoweringTemp(operand.Type, operand.StackKind);
                SsaValueDefinition definition = ssa.AddLoweringTemp(local, _currentBlockId);
                SsaValueName name = definition.Name;
                _ssaSlotInfos[name.Slot] = ssa.Slots[^1];
                _ssaDefinitions[name] = definition;
                _usedSsaValues.Add(name);

                var store = new GenTree(
                    _nextSyntheticTreeId++,
                    GenTreeKind.StoreTemp,
                    template.Pc,
                    GenTreeOperator.None,
                    local.Type,
                    local.StackKind,
                    GenTreeFlags.None,
                    ImmutableArray.Create(operand),
                    int32: local.Index);
                GenTree target = GetOrCreateSsaValue(name, store);
                store.AttachSsaDefinition(name, local.Type, local.StackKind);
                AttachSsaDescriptor(store, name.Slot);
                store.RegisterResult = target;
                EmitTree(store, ImmutableArray.Create(LirOperandFlags.None), target);
                return target;
            }

            private static bool IsPowerOfTwo(ulong value)
                => value != 0 && (value & (value - 1)) == 0;

            private static int Log2(ulong value)
            {
                int result = 0;
                while ((value >>= 1) != 0)
                    result++;
                return result;
            }

            private static GenTree Use(GenTree source, GenTree value)
            {
                source.RegisterResult = value;
                return source;
            }

            private GenTree UseOf(GenTree value)
            {
                var use = new GenTree(
                    _nextSyntheticTreeId++,
                    GenTreeKind.Nop,
                    pc: -1,
                    GenTreeOperator.None,
                    value.Type,
                    value.StackKind,
                    GenTreeFlags.None,
                    ImmutableArray<GenTree>.Empty);
                use.RegisterResult = value;
                return use;
            }

            private GenTree EmitSyntheticUnary(GenTree template, GenTreeOperator op, GenTree operand)
            {
                var node = new GenTree(
                    _nextSyntheticTreeId++,
                    GenTreeKind.Unary,
                    template.Pc,
                    op,
                    template.Type,
                    template.StackKind,
                    GenTreeFlags.None,
                    ImmutableArray.Create(operand));
                EmitTree(node, ImmutableArray.Create(LirOperandFlags.None), NewTemp(node));
                return node;
            }

            private GenTree EmitSyntheticBinary(GenTree template, GenTreeOperator op, GenTree left, GenTree right)
                => EmitSyntheticBinary(template, op, left, right, template.StackKind);

            private GenTree EmitSyntheticBinary(GenTree template, GenTreeOperator op, GenTree left, GenTree right, GenStackKind stackKind)
            {
                var node = new GenTree(
                    _nextSyntheticTreeId++,
                    GenTreeKind.Binary,
                    template.Pc,
                    op,
                    stackKind == template.StackKind ? template.Type : null,
                    stackKind,
                    GenTreeFlags.None,
                    ImmutableArray.Create(left, right));
                EmitTree(node, ImmutableArray.Create(LirOperandFlags.None, LirOperandFlags.None), NewTemp(node));
                return node;
            }

            private GenTree EmitSyntheticBinaryImmediate(GenTree template, GenTreeOperator op, GenTree left, ulong immediate)
                => EmitSyntheticBinaryImmediate(template, op, left, immediate, template.StackKind);

            private GenTree EmitSyntheticBinaryImmediate(GenTree template, GenTreeOperator op, GenTree left, ulong immediate, GenStackKind stackKind)
            {
                bool templateKind = stackKind == template.StackKind;
                var constant = templateKind
                    ? CreateIntegerConstant(template, immediate)
                    : CreateIntegerConstant(template.Pc, GenTreeArithmeticSemantics.IntegralBits(null, stackKind, _target), immediate);
                var node = new GenTree(
                    _nextSyntheticTreeId++,
                    GenTreeKind.Binary,
                    template.Pc,
                    op,
                    templateKind ? template.Type : null,
                    stackKind,
                    GenTreeFlags.None,
                    ImmutableArray.Create(left, constant));
                EmitTree(node, ImmutableArray.Create(LirOperandFlags.None, ContainImmediateOrLower(node, constant)), NewTemp(node));
                return node;
            }

            private GenTree EmitSyntheticConversion(GenTree template, GenTree operand, NumericConvKind convKind, NumericConvFlags convFlags)
            {
                var node = new GenTree(
                    _nextSyntheticTreeId++,
                    GenTreeKind.Conv,
                    template.Pc,
                    GenTreeOperator.None,
                    convKind == NumericConvKind.I4 ? template.Type : null,
                    convKind == NumericConvKind.I4 ? GenStackKind.I4 : GenStackKind.I8,
                    GenTreeFlags.None,
                    ImmutableArray.Create(operand),
                    convKind: convKind,
                    convFlags: convFlags);
                EmitTree(node, ImmutableArray.Create(LirOperandFlags.None), NewTemp(node));
                return node;
            }

            private GenTree LowerConstant(GenTree template, ulong value)
                => LowerConstant(template, value, template.StackKind);

            private GenTree LowerConstant(GenTree template, ulong value, GenStackKind stackKind)
            {
                var constant = stackKind == template.StackKind
                    ? CreateIntegerConstant(template, value)
                    : CreateIntegerConstant(template.Pc, GenTreeArithmeticSemantics.IntegralBits(null, stackKind, _target), value);
                constant.RegisterResult = LowerValue(constant);
                return constant;
            }

            private LirOperandFlags ContainImmediateOrLower(GenTree parent, GenTree constant)
            {
                if (CanContainBinaryImmediate(parent, 1, constant))
                {
                    constant.IsContainedInLinear = true;
                    return LirOperandFlags.Contained;
                }

                constant.RegisterResult = LowerValue(constant);
                return LirOperandFlags.None;
            }

            private GenTree EmitFinalUnaryLoweredTree(GenTree template, GenTreeOperator op, GenTree operandSource, GenTree operandValue, SsaTree? ssaTree)
            {
                operandSource.RegisterResult = operandValue;
                template.Kind = GenTreeKind.Unary;
                template.Operator = op;
                template.Flags = GenTreeFlags.None;
                template.SetOperands(ImmutableArray.Create(operandSource));
                return EmitFinalLoweredTree(template, ImmutableArray.Create(LirOperandFlags.None), ssaTree);
            }

            private GenTree EmitFinalConversionLoweredTree(GenTree template, NumericConvKind convKind, GenTree operand, SsaTree? ssaTree)
            {
                template.Kind = GenTreeKind.Conv;
                template.Operator = GenTreeOperator.None;
                template.ConvKind = convKind;
                template.ConvFlags = NumericConvFlags.None;
                template.Flags = GenTreeFlags.None;
                template.SetOperands(ImmutableArray.Create(operand));
                return EmitFinalLoweredTree(template, ImmutableArray.Create(LirOperandFlags.None), ssaTree);
            }

            private GenTree EmitFinalBinaryLoweredTree(GenTree template, GenTreeOperator op, GenTree left, GenTree right, SsaTree? ssaTree)
            {
                template.Kind = GenTreeKind.Binary;
                template.Operator = op;
                template.Flags = GenTreeFlags.None;
                template.SetOperands(ImmutableArray.Create(left, right));
                return EmitFinalLoweredTree(template, ImmutableArray.Create(LirOperandFlags.None, LirOperandFlags.None), ssaTree);
            }

            private GenTree EmitFinalBinaryImmediateLoweredTree(GenTree template, GenTreeOperator op, GenTree leftSource, GenTree leftValue, long immediate, SsaTree? ssaTree)
                => EmitFinalBinaryImmediateLoweredTree(template, op, leftSource, leftValue, unchecked((ulong)immediate), ssaTree);

            private GenTree EmitFinalBinaryImmediateLoweredTree(GenTree template, GenTreeOperator op, GenTree leftSource, GenTree leftValue, ulong immediate, SsaTree? ssaTree)
            {
                leftSource.RegisterResult = leftValue;
                var constant = CreateIntegerConstant(template, immediate);
                template.Kind = GenTreeKind.Binary;
                template.Operator = op;
                template.Flags = GenTreeFlags.None;
                template.SetOperands(ImmutableArray.Create(leftSource, constant));
                return EmitFinalLoweredTree(template, ImmutableArray.Create(LirOperandFlags.None, ContainImmediateOrLower(template, constant)), ssaTree);
            }

            private GenTree EmitFinalLoweredTree(GenTree finalNode, ImmutableArray<LirOperandFlags> operandFlags, SsaTree? ssaTree)
            {
                GenTree result;
                if (ssaTree is not null && ssaTree.StoreTarget.HasValue)
                {
                    var targetName = ssaTree.StoreTarget.Value;
                    result = GetOrCreateSsaValue(targetName, finalNode);
                    var info = GetSsaSlotInfo(targetName.Slot);
                    finalNode.AttachSsaDefinition(targetName, info.Type, info.StackKind);
                    AttachSsaDescriptor(finalNode, targetName.Slot);
                    finalNode.RegisterResult = result;
                }
                else
                {
                    result = NewTemp(finalNode);
                }

                EmitTree(finalNode, operandFlags, result);
                return result;
            }

            private GenTree CreateIntegerConstant(GenTree template, ulong value)
                => CreateIntegerConstant(template.Pc, GenTreeArithmeticSemantics.IntegralBits(template.Type, template.StackKind, _target), value);

            private GenTree CreateIntegerConstant(int pc, int bits, ulong value)
            {
                return bits <= 32
                    ? new GenTree(
                        _nextSyntheticTreeId++,
                        GenTreeKind.ConstI4,
                        pc,
                        GenTreeOperator.None,
                        type: null,
                        stackKind: GenStackKind.I4,
                        flags: GenTreeFlags.None,
                        operands: ImmutableArray<GenTree>.Empty,
                        int32: unchecked((int)(uint)value))
                    : new GenTree(
                        _nextSyntheticTreeId++,
                        GenTreeKind.ConstI8,
                        pc,
                        GenTreeOperator.None,
                        type: null,
                        stackKind: GenStackKind.I8,
                        flags: GenTreeFlags.None,
                        operands: ImmutableArray<GenTree>.Empty,
                        int64: unchecked((long)value));
            }

            private static ulong MaskToWidth(ulong value, int bits)
                => bits <= 32 ? unchecked((uint)value) : value;

            private GenTree? LowerValueOrVoid(GenTree tree)
            {
                if (TryLowerBinaryStrengthReduction(tree, out var loweredResult))
                    return loweredResult;

                var uses = LowerOperands(tree);

                GenTree? result = ProducesValue(tree) ? NewTemp(tree) : null;

                EmitTree(tree, uses, result);
                return result;
            }

            private GenTree? LowerValueOrVoid(SsaTree tree)
            {
                if (tree.Value.HasValue)
                {
                    var value = GetOrCreateSsaValue(tree.Value.Value, tree.Source);
                    tree.Source.RegisterResult = value;
                    tree.Source.ValueKey = value.ValueKey;
                    return value;
                }

                if (TryLowerBinaryStrengthReduction(tree, out var loweredResult))
                    return loweredResult;

                var uses = LowerOperands(tree);

                if (tree.StoreTarget.HasValue)
                {
                    var targetName = tree.StoreTarget.Value;
                    var target = GetOrCreateSsaValue(targetName, tree.Source);
                    var info = GetSsaSlotInfo(targetName.Slot);
                    tree.Source.AttachSsaDefinition(targetName, info.Type, info.StackKind);
                    AttachSsaDescriptor(tree.Source, targetName.Slot);
                    tree.Source.RegisterResult = target;
                    EmitTree(tree.Source, uses, target);
                    return target;
                }

                GenTree? result = ProducesValue(tree.Source) ? NewTemp(tree.Source) : null;

                EmitTree(tree.Source, uses, result);
                return result;
            }

            private GenTree NewTemp(GenTree source)
            {
                return GetOrCreateGenTree(source);
            }

            private GenTree GetOrCreateGenTree(GenTree source)
            {
                var key = ValueKeyForNode(source);
                if (_valueInfos.TryGetValue(key, out var existing))
                    return existing.RepresentativeNode;

                _valueInfos.Add(key, new GenTreeValueInfo(
                    key,
                    source,
                    source.Type,
                    source.StackKind,
                    ResolveRegisterClass(source.Type, source.StackKind),
                    _target,
                    _currentBlockId,
                    definitionNodeId: key.IsTreeNode ? -1 : source.LinearId));

                return source;
            }

            private static GenTreeValueKey ValueKeyForNode(GenTree source)
                => source.LinearValueKey;

            private GenTree EmitTree(GenTree tree, ImmutableArray<LirOperandFlags> operands, GenTree? result)
            {
                int id = _nextNodeId++;
                int ordinal = _currentBlockOrdinal++;
                operands = operands.IsDefault ? ImmutableArray<LirOperandFlags>.Empty : operands;
                var uses = BuildUses(tree, operands);
                var memoryAccess = _classifier.ClassifyMemoryAccess(tree);
                var lowering = _classifier.Classify(tree, result, uses, _currentBlockId, memoryAccess);
                tree.SetLinearState(id, _currentBlockId, ordinal, GenTreeLinearKind.Tree, result, operands, uses, lowering, memoryAccess);
                RecordNode(tree);
                return tree;
            }

            private GenTree CreateGcPoll(GenTree? sourceTree)
            {
                var pollTree = new GenTree(
                    _nextSyntheticTreeId++,
                    GenTreeKind.Nop,
                    sourceTree?.Pc ?? -1,
                    GenTreeOperator.None,
                    type: null,
                    stackKind: GenStackKind.Void,
                    flags: GenTreeFlags.SideEffect | GenTreeFlags.Ordered,
                    operands: ImmutableArray<GenTree>.Empty);

                var flags = GenTreeLinearFlags.IsStandaloneLoweredNode |
                    GenTreeLinearFlags.GcSafePoint |
                    GenTreeLinearFlags.CallerSavedRegistersPreserved;
                if (!_target.IsRegisterBytecode)
                    flags |= GenTreeLinearFlags.MayCall;

                var lowering = new GenTreeLinearLoweringInfo(
                    flags,
                    0,
                    0);
                pollTree.SetLinearState(
                    _nextNodeId++,
                    _currentBlockId,
                    _currentBlockOrdinal++,
                    GenTreeLinearKind.GcPoll,
                    result: null,
                    ImmutableArray<LirOperandFlags>.Empty,
                    ImmutableArray<GenTree>.Empty,
                    lowering,
                    LinearMemoryAccess.None);
                return pollTree;
            }

            private void EmitPhiCopies()
            {
                if (_ssa is null)
                    return;

                for (int b = 0; b < _ssa.Blocks.Length; b++)
                {
                    var block = _ssa.Blocks[b];
                    for (int p = 0; p < block.Phis.Length; p++)
                    {
                        var phi = block.Phis[p];
                        if (!IsSsaValueDemanded(phi.Target))
                            continue;

                        var target = GetOrCreateSsaValue(phi.Target);

                        for (int i = 0; i < phi.Inputs.Length; i++)
                        {
                            var input = phi.Inputs[i];
                            if (input.Value.Equals(phi.Target))
                                continue;

                            var source = GetOrCreateSsaValue(input.Value);
                            EmitPhiCopy(input.PredecessorBlockId, block.Id, source, target);
                        }
                    }
                }
            }

            private void EmitPhiCopy(int fromBlockId, int toBlockId, GenTree source, GenTree destination)
            {
                if ((uint)fromBlockId >= (uint)_nodesByBlock.Length)
                    throw new InvalidOperationException($"SSA phi input references invalid predecessor B{fromBlockId}.");

                var copy = new GenTree(
                    _nextSyntheticTreeId++,
                    GenTreeKind.Copy,
                    pc: -1,
                    GenTreeOperator.None,
                    destination.Type ?? source.Type,
                    destination.StackKind != GenStackKind.Unknown ? destination.StackKind : source.StackKind,
                    GenTreeFlags.Ordered,
                    ImmutableArray.Create(source));

                var uses = ImmutableArray.Create(source);
                var lowering = new GenTreeLinearLoweringInfo(GenTreeLinearFlags.IsStandaloneLoweredNode, 0, 0);
                int placementBlockId = SelectPhiCopyPlacementBlock(fromBlockId, toBlockId);
                copy.SetLinearState(
                    _nextNodeId++,
                    placementBlockId,
                    ordinal: 0,
                    GenTreeLinearKind.PhiCopy,
                    destination,
                    ImmutableArray<LirOperandFlags>.Empty,
                    uses,
                    lowering,
                    LinearMemoryAccess.None,
                    phiCopyFromBlockId: fromBlockId,
                    phiCopyToBlockId: toBlockId);

                if (placementBlockId == fromBlockId)
                    InsertNodeBeforeTerminator(fromBlockId, copy);
                else
                    InsertNodeAtBlockEntry(toBlockId, copy);

                _allNodes.Add(copy);
                UpdateDefinitionInfo(copy);
            }

            private int SelectPhiCopyPlacementBlock(int fromBlockId, int toBlockId)
            {
                if (CountNormalSuccessors(fromBlockId) <= 1)
                    return fromBlockId;

                if (CountNormalPredecessors(toBlockId) <= 1)
                    return toBlockId;

                throw new InvalidOperationException(
                    $"SSA phi copy for critical edge B{fromBlockId}->B{toBlockId} requires CFG edge splitting before LIR/LSRA.");
            }

            private int CountNormalSuccessors(int blockId)
            {
                int count = 0;
                var successors = _cfg.Blocks[blockId].Successors;
                for (int i = 0; i < successors.Length; i++)
                {
                    if (successors[i].Kind != CfgEdgeKind.Exception)
                        count++;
                }
                return count;
            }

            private int CountNormalPredecessors(int blockId)
            {
                int count = 0;
                var predecessors = _cfg.Blocks[blockId].Predecessors;
                for (int i = 0; i < predecessors.Length; i++)
                {
                    if (predecessors[i].Kind != CfgEdgeKind.Exception)
                        count++;
                }
                return count;
            }

            private void InsertNodeAtBlockEntry(int blockId, GenTree node)
            {
                var list = _nodesByBlock[blockId];
                int index = 0;
                while (index < list.Count && list[index].IsPhiCopy)
                    index++;
                list.Insert(index, node);
            }

            private void InsertNodeBeforeTerminator(int blockId, GenTree node)
            {
                var list = _nodesByBlock[blockId];
                int index = list.Count;
                if (index > 0 && IsControlTransfer(list[index - 1]))
                    index--;
                list.Insert(index, node);
            }

            private static ImmutableArray<GenTree> BuildUses(GenTree tree, ImmutableArray<LirOperandFlags> operandFlags)
            {
                if (tree.Operands.IsDefaultOrEmpty)
                    return ImmutableArray<GenTree>.Empty;

                if (!operandFlags.IsDefault && operandFlags.Length != tree.Operands.Length)
                    throw new InvalidOperationException($"GenTree LIR node {tree.Id} has {tree.Operands.Length} operands but {operandFlags.Length} operand flag entries.");

                var builder = ImmutableArray.CreateBuilder<GenTree>(tree.Operands.Length);
                for (int i = 0; i < tree.Operands.Length; i++)
                {
                    var flags = operandFlags.IsDefaultOrEmpty ? LirOperandFlags.None : operandFlags[i];
                    if ((flags & LirOperandFlags.Contained) != 0)
                        continue;

                    var operandTree = tree.Operands[i];
                    if (operandTree.RegisterResult is not null)
                        builder.Add(operandTree.RegisterResult);
                }
                return builder.ToImmutable();
            }

            // Every cycle needs a poll to stay preemptible, and every cycle contains at least one
            // retreating edge, so placement runs off the CFG. Branch trees are not enough: a latch that
            // is a bare goto carries no statement, and its jump is synthesized from the block layout.
            private void EmitLoopBackEdgeGcPolls()
            {
                var order = GetReversePostOrderIndex();
                for (int blockId = 0; blockId < _nodesByBlock.Length; blockId++)
                {
                    if (!HasRetreatingSuccessor(blockId, order))
                        continue;

                    _currentBlockId = blockId;
                    _currentBlockOrdinal = _nodesByBlock[blockId].Count;
                    InsertNodeBeforeTerminator(blockId, CreateGcPoll(sourceTree: null));
                }
            }

            private bool HasRetreatingSuccessor(int blockId, int[] order)
            {
                if ((uint)blockId >= (uint)_cfg.Blocks.Length)
                    return false;

                int sourceOrder = (uint)blockId < (uint)order.Length ? order[blockId] : -1;
                var successors = _cfg.Blocks[blockId].Successors;
                for (int i = 0; i < successors.Length; i++)
                {
                    var edge = successors[i];
                    if (edge.Kind == CfgEdgeKind.Exception)
                        continue;

                    int target = edge.ToBlockId;
                    if ((uint)target >= (uint)order.Length)
                        continue;

                    int targetOrder = order[target];

                    // Unreachable from the entry, so it has no post-order position to compare
                    if (targetOrder < 0 || sourceOrder < 0)
                    {
                        if (target <= blockId)
                            return true;
                        continue;
                    }

                    if (targetOrder <= sourceOrder)
                        return true;
                }

                return false;
            }

            private int[] GetReversePostOrderIndex()
            {
                if (_reversePostOrderIndex is not null)
                    return _reversePostOrderIndex;

                var index = new int[_cfg.Blocks.Length];
                for (int i = 0; i < index.Length; i++)
                    index[i] = -1;

                var order = _cfg.ReversePostOrder;
                for (int i = 0; i < order.Length; i++)
                {
                    int blockId = order[i];
                    if ((uint)blockId < (uint)index.Length)
                        index[blockId] = i;
                }

                _reversePostOrderIndex = index;
                return index;
            }

            private void RecordNode(GenTree node)
            {
                _nodesByBlock[_currentBlockId].Add(node);
                _allNodes.Add(node);
                UpdateDefinitionInfo(node);
            }

            private void UpdateDefinitionInfo(GenTree node)
            {
                if (node.RegisterResult is not null)
                {
                    var value = ValueKeyForNode(node.RegisterResult);
                    if (_valueInfos.TryGetValue(value, out var info))
                    {
                        _valueInfos[value] = info.WithDefinitionNode(info.RepresentativeNode, node.LinearBlockId, node.LinearId);
                    }
                }
            }

            private static bool IsControlTransfer(GenTree source)
                => source.Kind is GenTreeKind.Branch or GenTreeKind.BranchTrue or GenTreeKind.BranchFalse or
                   GenTreeKind.Return or GenTreeKind.Throw or GenTreeKind.Rethrow or GenTreeKind.EndFinally or GenTreeKind.CallFinally or GenTreeKind.CatchReturn or GenTreeKind.EndFilter;

            private GenTreeMethod Freeze()
            {
                _allNodes.Clear();
                for (int b = 0; b < _method.Blocks.Length; b++)
                {
                    var nodes = _nodesByBlock[b].ToImmutableArray();
                    _method.Blocks[b].SetLinearNodes(nodes);
                    for (int i = 0; i < nodes.Length; i++)
                        _allNodes.Add(nodes[i]);
                }

                NormalizeRepresentativeValueKeys();

                var values = new List<GenTreeValueInfo>(_valueInfos.Values);
                values.Sort(static (a, b) => string.Compare(a.Value.ToString(), b.Value.ToString(), StringComparison.Ordinal));

                _method.AttachLinearBackendState(
                    _cfg,
                    _allNodes.ToImmutableArray(),
                    values.ToImmutableArray(),
                    new Dictionary<GenTreeValueKey, GenTreeValueInfo>(_valueInfos),
                    LinearBlockOrder.Compute(_cfg),
                    _ssa);
                return _method;
            }

            private void NormalizeRepresentativeValueKeys()
            {
                foreach (var kv in _valueInfos)
                {
                    var value = kv.Key;
                    var representative = kv.Value.RepresentativeNode;
                    if (!representative.LinearValueKey.Equals(value))
                        representative.ValueKey = value;
                }
            }

            private static bool ProducesValue(GenTree node)
            {
                if (node.StackKind == GenStackKind.Void)
                    return false;

                return node.Kind switch
                {
                    GenTreeKind.Nop => false,
                    GenTreeKind.StoreIndirect => false,
                    GenTreeKind.StoreLocal => false,
                    GenTreeKind.StoreArg => false,
                    GenTreeKind.StoreTemp => false,
                    GenTreeKind.StoreField => false,
                    GenTreeKind.StoreStaticField => false,
                    GenTreeKind.StoreArrayElement => false,
                    GenTreeKind.Eval => false,
                    GenTreeKind.Branch => false,
                    GenTreeKind.BranchTrue => false,
                    GenTreeKind.BranchFalse => false,
                    GenTreeKind.Return => false,
                    GenTreeKind.Throw => false,
                    GenTreeKind.Rethrow => false,
                    GenTreeKind.EndFinally => false,
                    GenTreeKind.CallFinally => false,
                    GenTreeKind.CatchReturn => false,
                    GenTreeKind.EndFilter => false,
                    _ => true,
                };
            }
        }
    }
}
