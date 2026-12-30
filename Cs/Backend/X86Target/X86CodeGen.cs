using Cnidaria.X86;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;

namespace Cnidaria.Cs
{
    public sealed class X86CodeGeneratorOptions
    {
        public static X86CodeGeneratorOptions Default => new X86CodeGeneratorOptions();

        public int EntryMethodId { get; set; } = -1;
        public bool EmitStartup { get; set; } = true;
        public bool MarkMethodsCodeGenerated { get; set; } = true;
        public bool EmbedRuntime { get; set; } = true;
        public bool TrimRuntime { get; set; } = true;
        public Func<RuntimeMethod, string>? InternalCallSymbolResolver { get; set; }
        public Func<RuntimeMethod, string>? ExternalSymbolResolver { get; set; }
    }

    internal static partial class X86CodeGenerator
    {
        private const string TextSectionName = ".text";
        private const string RodataSectionName = ".rodata";
        private const string DataSectionName = ".data";

        public static X86Program Build(
            GenTreeProgram program,
            X86CodeGeneratorOptions? options = null,
            TargetInfo? target = null)
        {
            if (program is null)
                throw new ArgumentNullException(nameof(program));

            options ??= X86CodeGeneratorOptions.Default;
            target ??= program.Target;
            if (target.Architecture is not (TargetArchitectureKind.I386 or TargetArchitectureKind.X86_64))
                throw new ArgumentException("Managed x86 code generation requires an x86 or x64 target.", nameof(target));
            if (target.OperatingSystem is not (OperatingSystemKind.Linux or OperatingSystemKind.Windows))
                throw new ArgumentException("Managed x86 code generation requires a Linux or Windows target.", nameof(target));
            if (target.Endianness != TargetEndianness.Little)
                throw new NotSupportedException("Big-endian x86 code generation is not supported.");

            var allocatedTarget = program.Target;
            if (allocatedTarget.Architecture != target.Architecture ||
                allocatedTarget.PointerSize != target.PointerSize ||
                allocatedTarget.OperatingSystem != target.OperatingSystem)
            {
                throw new ArgumentException("x86 code generation target is ABI-incompatible with the LSRA input.", nameof(target));
            }

            var generator = new Generator(program, target, X86Target.FromTargetInfo(target), options);
            X86Program managed = generator.Generate();
            if (!options.EmbedRuntime)
                return managed;

            X86Program runtime = X86Runtime.GetObject(target);
            var unwind = X86Runtime.GetUnwindInfo(runtime);
            if (options.TrimRuntime)
                runtime = X86Runtime.Trim(runtime, CollectUndefinedSymbols(managed));
            runtime = generator.AppendRuntimeUnwindInfo(runtime, unwind);
            return X86ObjectComposer.Compose(managed, runtime);
        }

        private static List<string> CollectUndefinedSymbols(X86Program managed)
        {
            var defined = new HashSet<string>(StringComparer.Ordinal);
            foreach (var label in managed.Text.Labels)
                defined.Add(label.Key);
            foreach (var symbol in managed.Symbols)
            {
                if (symbol.Binding != X86ObjectSymbolBinding.External && symbol.Name.Length != 0)
                    defined.Add(symbol.Name);
            }

            var undefined = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            void Add(string name)
            {
                if (name.Length != 0 && !defined.Contains(name) && seen.Add(name))
                    undefined.Add(name);
            }

            foreach (var symbol in managed.Symbols)
            {
                if (symbol.Binding == X86ObjectSymbolBinding.External)
                    Add(symbol.Name);
            }
            foreach (var relocation in managed.Text.Relocations)
                Add(relocation.SymbolName);
            foreach (var section in managed.DataSections)
            {
                foreach (var relocation in section.Relocations)
                    Add(relocation.SymbolName);
            }

            return undefined;
        }

        private sealed partial class Generator
        {
            private readonly GenTreeProgram _program;
            private readonly TargetInfo _target;
            private readonly X86Target _machineTarget;
            private readonly X86CodeGeneratorOptions _options;
            private readonly TextSectionBuilder _text;
            private readonly DataSectionBuilder _rodata;
            private readonly DataSectionBuilder _data;
            private readonly List<PeImport> _imports = new();
            private readonly List<X86ObjectSymbol> _symbols = new List<X86ObjectSymbol>();
            private readonly Dictionary<int, GenTreeMethod> _methodsById = new Dictionary<int, GenTreeMethod>();
            private readonly Dictionary<int, string> _methodLabels = new Dictionary<int, string>();
            private readonly Dictionary<string, StringLiteralDraft> _stringLiterals = new Dictionary<string, StringLiteralDraft>(StringComparer.Ordinal);
            private readonly Dictionary<int, TypeDescriptorDraft> _typeDescriptors = new Dictionary<int, TypeDescriptorDraft>();
            private readonly Dictionary<int, (RuntimeType Type, string Label)> _genericDefinitions = new Dictionary<int, (RuntimeType Type, string Label)>();
            private readonly HashSet<int> _reflectedGenericDefinitions = new HashSet<int>();
            private readonly Dictionary<string, string> _genericCompositionLabels = new Dictionary<string, string>(StringComparer.Ordinal);
            private readonly List<InterfaceDispatchCellDraft> _interfaceDispatchCells = new List<InterfaceDispatchCellDraft>();
            private readonly Dictionary<int, string> _unboxingStubLabels = new Dictionary<int, string>();
            private readonly List<UnboxingStubDraft> _unboxingStubs = new List<UnboxingStubDraft>();
            private readonly Dictionary<int, string> _virtualDispatchMethodLabels = new Dictionary<int, string>();
            private readonly Dictionary<DelegateTargetThunkKey, DelegateTargetThunkDraft> _delegateTargetThunks = new Dictionary<DelegateTargetThunkKey, DelegateTargetThunkDraft>();
            private readonly List<SafePointDraft> _safePoints = new List<SafePointDraft>();
            private readonly Dictionary<int, StaticStorageDraft> _staticStorageByTypeId = new Dictionary<int, StaticStorageDraft>();
            private readonly Dictionary<int, TypeInitializationThunkDraft> _typeInitializationThunksByTypeId = new Dictionary<int, TypeInitializationThunkDraft>();
            private readonly List<TypeInitializationThunkDraft> _typeInitializationThunks = new List<TypeInitializationThunkDraft>();
            private readonly List<StaticRootDraft> _staticRoots = new List<StaticRootDraft>();
            private readonly Dictionary<int, int> _threadStaticOffsetByTypeId = new Dictionary<int, int>();
            private readonly List<TypeGcFieldDraft> _threadStaticRoots = new List<TypeGcFieldDraft>();
            private int _threadStaticSize;
            private readonly Dictionary<int, StaticExceptionDraft> _staticExceptionsByTypeId = new Dictionary<int, StaticExceptionDraft>();
            private readonly List<StaticExceptionDraft> _staticExceptions = new List<StaticExceptionDraft>();
            private readonly Dictionary<int, EhMethodDraft> _ehMethodsByMethodId = new Dictionary<int, EhMethodDraft>();
            private readonly List<EhMethodDraft> _ehMethods = new List<EhMethodDraft>();
            private readonly List<CodeRegionDraft> _regions = new List<CodeRegionDraft>();
            private readonly HashSet<string> _usedLabels = new HashSet<string>(StringComparer.Ordinal);
            private readonly HashSet<string> _externalFunctions = new HashSet<string>(StringComparer.Ordinal);
            private readonly HashSet<string> _externalObjects = new HashSet<string>(StringComparer.Ordinal);
            private string? _virtualDispatchFailureStubLabel;
            private bool _virtualDispatchMetadataPrepared;
            private RuntimeType? _runtimeTypeInfoStringType;
            private int _nextLocalLabel;

            public Generator(
                GenTreeProgram program,
                TargetInfo target,
                X86Target machineTarget,
                X86CodeGeneratorOptions options)
            {
                _program = program;
                _target = target;
                _machineTarget = machineTarget;
                _options = options;
                _text = new TextSectionBuilder(machineTarget, TextSectionName);
                _rodata = new DataSectionBuilder(RodataSectionName, X86ObjectSectionKind.Rodata, machineTarget);
                _data = new DataSectionBuilder(DataSectionName, X86ObjectSectionKind.Data, machineTarget);
            }

            public X86Program Generate()
            {
                IndexMethods();
                IndexDelegateStubs();
                GenTreeMethod entryMethod = SelectEntryMethod();

                foreach (GenTreeMethod method in _program.Methods)
                    EmitMethod(method);

                EmitDelegateStubs();

                RuntimeMethod? entryTypeInitializer = null;
                if (_options.EmitStartup &&
                    entryMethod.RuntimeMethod.Name != ".cctor" &&
                    !entryMethod.RuntimeMethod.DeclaringType.IsBeforeFieldInit &&
                    (entryMethod.RuntimeMethod.IsStatic ||
                     entryMethod.RuntimeMethod.DeclaringType.IsValueType ||
                     entryMethod.RuntimeMethod.Name == ".ctor"))
                {
                    entryTypeInitializer = FindTypeInitializer(entryMethod.RuntimeMethod.DeclaringType);
                    if (entryTypeInitializer is not null)
                        _ = GetTypeInitializationThunkLabel(entryTypeInitializer.DeclaringType);
                }

                EmitTypeInitializationThunks();
                EmitExceptionHelpers();
                PrepareVirtualDispatchMetadata();
                EmitUnboxingStubs();
                EmitVirtualDispatchFailureStub();
                EmitCollectHelper();
                EmitFinalizerDrainThunk();
                RuntimeMetadataLabels metadata = EmitRuntimeMetadata();
                string entry = _methodLabels[entryMethod.RuntimeMethod.MethodId];
                if (_options.EmitStartup)
                {
                    entry = EmitStartup(
                        entryMethod,
                        entry,
                        metadata.SafePointTableLabel,
                        _safePoints.Count,
                        metadata.TypeInfoTableLabel,
                        _typeDescriptors.Count,
                        metadata.StaticRootTableLabel,
                        _staticRoots.Count,
                        metadata.RegionTableLabel,
                        _regions.Count,
                        entryTypeInitializer);
                }

                _symbols.Add(new X86ObjectSymbol(
                    TextSectionName,
                    TextSectionName,
                    0,
                    _text.ByteLength,
                    X86ObjectSymbolBinding.Local,
                    X86ObjectSymbolKind.Section));

                var sections = ImmutableArray.CreateBuilder<X86DataSection>();
                if (_rodata.ByteLength != 0)
                {
                    sections.Add(_rodata.ToSection());
                    _symbols.Add(new X86ObjectSymbol(
                        RodataSectionName,
                        RodataSectionName,
                        0,
                        _rodata.ByteLength,
                        X86ObjectSymbolBinding.Local,
                        X86ObjectSymbolKind.Section));
                }
                if (_data.ByteLength != 0)
                {
                    sections.Add(_data.ToSection());
                    _symbols.Add(new X86ObjectSymbol(
                        DataSectionName,
                        DataSectionName,
                        0,
                        _data.ByteLength,
                        X86ObjectSymbolBinding.Local,
                        X86ObjectSymbolKind.Section));
                }

                return new X86Program(
                    _machineTarget,
                    _text.ToSection(),
                    sections.ToImmutable(),
                    _symbols.ToImmutableArray(),
                    entry,
                    _imports.ToImmutableArray());
            }

            public X86Program AppendRuntimeUnwindInfo(
                X86Program runtime,
                IReadOnlyDictionary<string, C.NativeUnwindInfo> unwind)
            {
                const string sectionName = ".rodata.unwind";
                var data = new DataSectionBuilder(sectionName, X86ObjectSectionKind.Rodata, _machineTarget);
                data.Align(_target.PointerSize);
                var symbols = ImmutableArray.CreateBuilder<X86ObjectSymbol>();
                foreach (var symbol in runtime.Symbols)
                {
                    if (symbol.Binding != X86ObjectSymbolBinding.External ||
                        symbol.Name is not ("RhpRuntimeRegions" or "RhpRuntimeRegionCount"))
                        symbols.Add(symbol);
                }
                var regions = new List<(X86ObjectSymbol Symbol, C.NativeUnwindInfo Frame, string End, string Saved, int Count)>();
                foreach (var symbol in runtime.Symbols.OrderBy(static symbol => symbol.Offset))
                {
                    if (symbol.Kind != X86ObjectSymbolKind.Function || !unwind.TryGetValue(symbol.Name, out var frame))
                        continue;
                    string savedLabel = ".Lruntime_unwind_saved_" + regions.Count;
                    string endLabel = ".Lruntime_unwind_end_" + regions.Count;
                    symbols.Add(new X86ObjectSymbol(endLabel, ".text", checked(symbol.Offset + symbol.Size), 0,
                        X86ObjectSymbolBinding.Local, X86ObjectSymbolKind.None));
                    int savedOffset = data.ByteLength;
                    int savedCount = 0;
                    foreach (var saved in frame.SavedRegisters)
                    {
                        if (MachineRegisters.GetClass(saved.Register) != RegisterClass.General)
                            continue;
                        data.EmitPointer(UnwindRegisterIndex(C.X86CodeGenerator.ToX86Register(saved.Register, _machineTarget)));
                        data.EmitPointer(saved.Offset);
                        data.EmitPointer(_target.PointerSize);
                        savedCount++;
                    }
                    if (savedCount != 0)
                        symbols.Add(new X86ObjectSymbol(savedLabel, sectionName, savedOffset, data.ByteLength - savedOffset,
                            X86ObjectSymbolBinding.Local, X86ObjectSymbolKind.Object));
                    regions.Add((symbol, frame, endLabel, savedLabel, savedCount));
                }
                int tableOffset = data.ByteLength;
                foreach (var region in regions)
                {
                    data.EmitPointerRelocation(region.Symbol.Name, 0);
                    data.EmitPointerRelocation(region.End, 0);
                    data.EmitPointer(region.Frame.FramePointerOffset < 0 ? RuntimeRegionKind.Frameless : RuntimeRegionKind.Frame);
                    data.EmitPointer(region.Frame.FrameSize);
                    data.EmitPointer(region.Frame.FramePointerOffset);
                    data.EmitPointer(region.Frame.ReturnAddressOffset);
                    data.EmitPointer(region.Count);
                    if (region.Count == 0)
                        data.EmitPointer(0);
                    else
                        data.EmitPointerRelocation(region.Saved, 0);
                    data.EmitPointer(0);
                    data.EmitPointer(-1);
                }
                symbols.Add(new X86ObjectSymbol("RhpRuntimeRegions", sectionName, tableOffset, data.ByteLength - tableOffset,
                    X86ObjectSymbolBinding.Global, X86ObjectSymbolKind.Object));
                int countOffset = data.ByteLength;
                data.EmitPointer(regions.Count);
                symbols.Add(new X86ObjectSymbol("RhpRuntimeRegionCount", sectionName, countOffset, _target.PointerSize,
                    X86ObjectSymbolBinding.Global, X86ObjectSymbolKind.Object));
                return new X86Program(runtime.Target, runtime.Text, runtime.DataSections.Add(data.ToSection()), symbols.ToImmutable(), runtime.EntrySymbol, runtime.Imports);
            }

            private void IndexMethods()
            {
                foreach (GenTreeMethod method in _program.Methods)
                {
                    if (method.Phase < GenTreeMethodPhase.RegisterAllocated)
                        throw new InvalidOperationException("x86 code generation requires LSRA-annotated LIR.");
                    if (!_methodsById.TryAdd(method.RuntimeMethod.MethodId, method))
                        throw new InvalidOperationException($"Duplicate method in x86 code generation input: M{method.RuntimeMethod.MethodId}.");
                    string methodLabel = CreateUniqueGlobalLabel(FormatMethodSymbol(method.RuntimeMethod));
                    _methodLabels.Add(method.RuntimeMethod.MethodId, methodLabel);
                    if (method.Cfg.ExceptionRegions.Length != 0)
                        PrepareEhMethod(method, methodLabel);
                }
            }

            private void IndexDelegateStubs()
            {
                for (int m = 0; m < _program.Methods.Length; m++)
                {
                    GenTreeMethod method = _program.Methods[m];
                    for (int i = 0; i < method.LinearNodes.Length; i++)
                    {
                        GenTree node = method.LinearNodes[i];
                        if (node.TreeKind == GenTreeKind.NewDelegate)
                        {
                            RuntimeType delegateType = node.RuntimeType ?? node.Type ??
                                throw new InvalidOperationException("NewDelegate node has no delegate type.");
                            RuntimeMethod target = node.Method ??
                                throw new InvalidOperationException("NewDelegate node has no target method.");
                            EnsureDelegateType(delegateType);
                            RuntimeMethod invoke = ResolveDelegateInvoke(delegateType);
                            bool closed = node.IsClosedNewDelegate;
                            var key = new DelegateTargetThunkKey(delegateType.TypeId, target.MethodId, closed);
                            if (!_delegateTargetThunks.ContainsKey(key))
                            {
                                _delegateTargetThunks.Add(
                                    key,
                                    new DelegateTargetThunkDraft(
                                        delegateType,
                                        invoke,
                                        target,
                                        closed,
                                        CreateUniqueGlobalLabel($"__delegate_target_T{delegateType.TypeId}_M{target.MethodId}_{(closed ? "closed" : "open")}")));
                            }
                        }
                    }
                }
            }

            private string GetDelegateTargetThunkLabel(RuntimeType delegateType, RuntimeMethod target, bool closed)
            {
                var key = new DelegateTargetThunkKey(delegateType.TypeId, target.MethodId, closed);
                if (_delegateTargetThunks.TryGetValue(key, out DelegateTargetThunkDraft? draft))
                    return draft.Label;
                throw new InvalidOperationException(
                    $"Missing x86 delegate target thunk for T{delegateType.TypeId}, M{target.MethodId}, closed={closed}.");
            }

            private static RuntimeMethod ResolveDelegateInvoke(RuntimeType delegateType)
            {
                for (RuntimeType? current = delegateType; current is not null; current = current.BaseType)
                {
                    for (int i = 0; i < current.Methods.Length; i++)
                    {
                        RuntimeMethod method = current.Methods[i];
                        if (method.Name == "Invoke")
                            return method;
                    }
                }
                throw new MissingMethodException(delegateType.Name, "Invoke");
            }

            private static void EnsureDelegateType(RuntimeType type)
            {
                for (RuntimeType? current = type; current is not null; current = current.BaseType)
                {
                    if (current.Namespace == "System" &&
                        current.Name == "MulticastDelegate")
                    {
                        return;
                    }
                }
                throw new TypeLoadException($"T{type.TypeId} '{type}' is not a delegate type.");
            }

            private int FindDelegateFieldOffset(RuntimeType delegateType, string fieldName)
            {
                for (RuntimeType? current = delegateType; current is not null; current = current.BaseType)
                {
                    for (int i = 0; i < current.InstanceFields.Length; i++)
                    {
                        RuntimeField field = current.InstanceFields[i];
                        if (!field.IsStatic && field.Name == fieldName)
                            return field.Offset;
                    }
                }
                throw new MissingFieldException(delegateType.Name, fieldName);
            }

            private RuntimeType FindSystemType(string name)
            {
                RuntimeTypeSystem typeSystem = _program.TypeSystem ??
                    throw new InvalidOperationException("Code generation requires a runtime type system.");
                RuntimeType[] knownTypes = typeSystem.SnapshotKnownTypes();
                for (int i = 0; i < knownTypes.Length; i++)
                {
                    RuntimeType candidate = knownTypes[i];
                    if (candidate.Namespace == "System" &&
                        candidate.Name == name)
                    {
                        return candidate;
                    }
                }
                throw new TypeLoadException($"Runtime type 'System.{name}' is required by x86 delegate lowering.");
            }

            private RuntimeType GetDelegateInvocationListArrayType()
            {
                RuntimeTypeSystem typeSystem = _program.TypeSystem ??
                    throw new InvalidOperationException("Code generation requires a runtime type system.");
                return typeSystem.GetArrayType(FindSystemType("Delegate"));
            }

            private DelegateAbiBundle GetDelegateInvokeAbi(RuntimeMethod invokeMethod)
                => BuildDelegateAbiBundle(invokeMethod);

            private DelegateAbiBundle BuildDelegateAbiBundle(RuntimeMethod method)
            {
                int logicalCount = method.ParameterTypes.Length + (method.HasThis ? 1 : 0);
                int hiddenInsertion = MachineAbi.RequiresHiddenReturnBuffer(method, _target)
                    ? MachineAbi.HiddenReturnBufferInsertionIndex(method, logicalCount, _target)
                    : -1;
                int general = 0;
                int floating = 0;
                int stack = RegisterInfo.MinimumOutgoingArgumentSlots(_target);
                int saveCursor = 0;
                int maxStackSlot = stack - 1;
                DelegateAbiEntity? hidden = null;
                var arguments = ImmutableArray.CreateBuilder<DelegateAbiEntity>(logicalCount);
                var ordered = ImmutableArray.CreateBuilder<DelegateAbiSlice>();

                for (int i = 0; i < logicalCount; i++)
                {
                    if (hiddenInsertion == i)
                        hidden = AddHiddenReturnBuffer();

                    RuntimeType type = GetLogicalArgumentType(method, i);
                    int entityBase = saveCursor;
                    ImmutableArray<DelegateAbiSlice> slices = BuildDelegateArgumentSlices(
                        type,
                        ref general,
                        ref floating,
                        ref stack,
                        entityBase,
                        ref maxStackSlot);
                    arguments.Add(new DelegateAbiEntity(type, entityBase, slices));
                    ordered.AddRange(slices);
                    int entitySize = Math.Max(_target.PointerSize, Math.Max(1, type.SizeOf));
                    for (int sliceIndex = 0; sliceIndex < slices.Length; sliceIndex++)
                        entitySize = Math.Max(entitySize, checked(slices[sliceIndex].ValueOffset + slices[sliceIndex].Size));
                    saveCursor = AlignUp(checked(entityBase + entitySize), _target.PointerSize);
                }

                if (hiddenInsertion == logicalCount)
                    hidden = AddHiddenReturnBuffer();

                int outgoingStackSize = maxStackSlot < 0
                    ? 0
                    : checked((maxStackSlot + 1) * _target.StackSlotSize);
                return new DelegateAbiBundle(
                    method,
                    hidden,
                    arguments.ToImmutable(),
                    ordered.ToImmutable(),
                    saveCursor,
                    outgoingStackSize);

                DelegateAbiEntity AddHiddenReturnBuffer()
                {
                    int entityBase = saveCursor;
                    AbiArgumentLocation location = MachineAbi.AssignScalarArgumentLocation(
                        RegisterClass.General,
                        _target.PointerSize,
                        ref general,
                        ref floating,
                        ref stack,
                        _target);
                    var slice = new DelegateAbiSlice(
                        location,
                        RegisterClass.General,
                        0,
                        _target.PointerSize,
                        entityBase);
                    if (location.IsStack)
                        maxStackSlot = Math.Max(maxStackSlot, MachineAbi.LastStackSlotIndex(location, _target));
                    ordered.Add(slice);
                    saveCursor = AlignUp(checked(saveCursor + _target.PointerSize), _target.PointerSize);
                    return new DelegateAbiEntity(null, entityBase, ImmutableArray.Create(slice));
                }
            }

            private ImmutableArray<DelegateAbiSlice> BuildDelegateArgumentSlices(
                RuntimeType type,
                ref int general,
                ref int floating,
                ref int stack,
                int saveBase,
                ref int maxStackSlot)
            {
                AbiValueInfo valueAbi = MachineAbi.ClassifyValue(
                    type,
                    MachineAbi.StackKindForType(type, _target),
                    isReturn: false,
                    target: _target);
                AbiValueInfo abi = MachineAbi.AdjustArgumentAbiForRegisterAvailability(
                    valueAbi,
                    general,
                    floating,
                    _target);
                var result = ImmutableArray.CreateBuilder<DelegateAbiSlice>();

                switch (abi.PassingKind)
                {
                    case AbiValuePassingKind.Void:
                        return result.ToImmutable();

                    case AbiValuePassingKind.ScalarRegister:
                        {
                            RegisterClass registerClass = abi.RegisterClass == RegisterClass.Invalid
                                ? RegisterClass.General
                                : abi.RegisterClass;
                            int size = Math.Max(1, abi.Size <= 0 ? _target.GeneralRegisterSize : abi.Size);
                            AbiArgumentLocation location = MachineAbi.AssignScalarArgumentLocation(
                                registerClass,
                                size,
                                ref general,
                                ref floating,
                                ref stack,
                                _target);
                            if (location.IsStack)
                                maxStackSlot = Math.Max(maxStackSlot, MachineAbi.LastStackSlotIndex(location, _target));
                            result.Add(new DelegateAbiSlice(location, registerClass, 0, size, saveBase));
                            return result.ToImmutable();
                        }

                    case AbiValuePassingKind.MultiRegister:
                        {
                            int aggregateStackSlot = -1;
                            int aggregateStackBaseOffset = 0;
                            ImmutableArray<AbiRegisterSegment> segments = MachineAbi.GetRegisterSegments(abi, _target);
                            for (int i = 0; i < segments.Length; i++)
                            {
                                AbiRegisterSegment segment = segments[i];
                                AbiArgumentLocation location = MachineAbi.AssignAggregateSegmentArgumentLocation(
                                    segment,
                                    ref general,
                                    ref floating,
                                    ref stack,
                                    ref aggregateStackSlot,
                                    ref aggregateStackBaseOffset,
                                    _target);
                                if (location.IsStack)
                                    maxStackSlot = Math.Max(maxStackSlot, MachineAbi.LastStackSlotIndex(location, _target));
                                result.Add(new DelegateAbiSlice(
                                    location,
                                    segment.RegisterClass,
                                    segment.Offset,
                                    segment.Size,
                                    checked(saveBase + segment.Offset)));
                            }
                            return result.ToImmutable();
                        }

                    case AbiValuePassingKind.Stack:
                    case AbiValuePassingKind.Indirect:
                        {
                            int size = Math.Max(1, abi.Size <= 0 ? _target.PointerSize : abi.Size);
                            int stackSlot = stack;
                            stack = checked(stack + MachineAbi.StackSlotsForArgumentSize(size, _target));
                            AbiArgumentLocation location = AbiArgumentLocation.ForStack(
                                RegisterClass.General,
                                stackSlot,
                                0,
                                size);
                            maxStackSlot = Math.Max(maxStackSlot, MachineAbi.LastStackSlotIndex(location, _target));
                            result.Add(new DelegateAbiSlice(location, RegisterClass.General, 0, size, saveBase));
                            return result.ToImmutable();
                        }

                    default:
                        throw new InvalidOperationException($"Unsupported delegate ABI passing kind {abi.PassingKind}.");
                }
            }

            private static RuntimeType GetLogicalArgumentType(RuntimeMethod method, int logicalIndex)
            {
                if (method.HasThis)
                {
                    if (logicalIndex == 0)
                        return method.DeclaringType;
                    logicalIndex--;
                }
                if ((uint)logicalIndex >= (uint)method.ParameterTypes.Length)
                    throw new ArgumentOutOfRangeException(nameof(logicalIndex));
                return method.ParameterTypes[logicalIndex];
            }

            private void EmitDelegateStubs()
            {
                foreach (DelegateTargetThunkDraft thunk in _delegateTargetThunks.Values.OrderBy(static thunk => thunk.Label, StringComparer.Ordinal))
                    EmitDelegateTargetThunk(thunk);
            }

            private void EmitDelegateTargetThunk(DelegateTargetThunkDraft thunk)
            {
                DelegateAbiBundle incoming = BuildDelegateAbiBundle(thunk.InvokeMethod);
                DelegateAbiBundle target = BuildDelegateAbiBundle(thunk.TargetMethod);
                ValidateDelegateTargetThunk(thunk, incoming, target);

                int outgoingSize = AlignUp(
                    Math.Max(incoming.OutgoingStackSize, target.OutgoingStackSize),
                    Math.Max(1, _target.StackSlotSize));
                int incomingSaveOffset = AlignUp(outgoingSize, _target.PointerSize);
                int targetSaveOffset = AlignUp(
                    checked(incomingSaveOffset + incoming.TotalSaveSize),
                    _target.PointerSize);
                int frameSize = AlignUp(
                    checked(targetSaveOffset + target.TotalSaveSize),
                    _target.CallFrameAlignment);

                int start = _text.ByteLength;
                DefineLabel(thunk.Label);
                CodeRegionDraft region = BeginFrameRecordRegion(thunk.Label);
                Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(X86Register.Rbp, 8)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rbp, 8), Reg(X86Register.Rsp, 8)));
                if (frameSize != 0)
                    Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rsp, 8), Imm(frameSize)));

                EmitDelegateSaveIncomingBundle(incoming, incomingSaveOffset, frameSize);
                MaterializeDelegateTargetArguments(thunk, incoming, incomingSaveOffset, target, targetSaveOffset, frameSize);

                var roots = ImmutableArray.CreateBuilder<SafePointRootDraft>();
                if (target.HiddenReturnBuffer is DelegateAbiEntity hidden)
                {
                    roots.Add(new SafePointRootDraft(
                        checked(-frameSize + targetSaveOffset + hidden.SaveBase),
                        RegisterGcRootKind.InteriorPointer));
                }
                for (int i = 0; i < target.LogicalArguments.Length; i++)
                {
                    DelegateAbiEntity entity = target.LogicalArguments[i];
                    if (entity.Type is null)
                        continue;
                    var fields = ImmutableArray.CreateBuilder<TypeGcFieldDraft>();
                    AppendTypedGcFields(
                        fields,
                        checked(-frameSize + targetSaveOffset + entity.SaveBase),
                        entity.Type);
                    for (int fieldIndex = 0; fieldIndex < fields.Count; fieldIndex++)
                    {
                        roots.Add(new SafePointRootDraft(fields[fieldIndex].Offset, fields[fieldIndex].Kind));
                    }
                }

                string returnLabel = CreateLocalLabel(thunk.Label + "_gc_return");
                SafePointDraft safePoint = AddSafePoint(
                    thunk.Label,
                    returnLabel,
                    region,
                    roots.ToImmutable());
                EmitDelegateRestoreBundle(target, targetSaveOffset, frameSize);
                EmitCall(ResolveMethodLabel(thunk.TargetMethod));
                DefineLabel(returnLabel);

                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rsp, 8), Reg(X86Register.Rbp, 8)));
                Emit(X86Instruction.Unary(X86InstrKind.Pop, Reg(X86Register.Rbp, 8)));
                Emit(X86Instruction.Ret());
                EndRegion(region);

                _symbols.Add(new X86ObjectSymbol(
                    thunk.Label,
                    TextSectionName,
                    start,
                    _text.ByteLength - start,
                    X86ObjectSymbolBinding.Local,
                    X86ObjectSymbolKind.Function));
            }

            private void ValidateDelegateTargetThunk(
                DelegateTargetThunkDraft thunk,
                DelegateAbiBundle incoming,
                DelegateAbiBundle target)
            {
                if ((incoming.HiddenReturnBuffer is null) != (target.HiddenReturnBuffer is null))
                {
                    throw new InvalidOperationException(
                        $"Delegate Invoke and target M{thunk.TargetMethod.MethodId} use incompatible return ABIs.");
                }

                AbiValueInfo incomingReturn = MachineAbi.ClassifyValue(
                    thunk.InvokeMethod.ReturnType,
                    MachineAbi.StackKindForType(thunk.InvokeMethod.ReturnType, _target),
                    isReturn: true,
                    target: _target);
                AbiValueInfo targetReturn = MachineAbi.ClassifyValue(
                    thunk.TargetMethod.ReturnType,
                    MachineAbi.StackKindForType(thunk.TargetMethod.ReturnType, _target),
                    isReturn: true,
                    target: _target);
                if (!MachineAbi.HaveMatchingArgumentValueLayout(
                        incomingReturn,
                        targetReturn,
                        _target,
                        requireMatchingRegisterClasses: true))
                {
                    throw new InvalidOperationException(
                        $"Delegate Invoke and target M{thunk.TargetMethod.MethodId} use incompatible return ABIs.");
                }

                int expectedTargetArgumentCount = checked(
                    incoming.LogicalArguments.Length - 1 + (thunk.Closed ? 1 : 0));
                if (incoming.LogicalArguments.Length == 0 ||
                    target.LogicalArguments.Length != expectedTargetArgumentCount)
                {
                    throw new InvalidOperationException(
                        $"Delegate target thunk argument mismatch for M{thunk.TargetMethod.MethodId}.");
                }
            }

            private void EmitDelegateSaveIncomingBundle(DelegateAbiBundle bundle, int saveBase, int frameSize)
            {
                for (int i = 0; i < bundle.OrderedSlices.Length; i++)
                {
                    DelegateAbiSlice slice = bundle.OrderedSlices[i];
                    int destinationOffset = checked(-frameSize + saveBase + slice.SaveOffset);
                    if (slice.Location.IsRegister)
                    {
                        EmitDelegateMemoryStore(
                            slice.Location.Register,
                            X86Register.Rbp,
                            destinationOffset,
                            slice.Size);
                    }
                    else
                    {
                        int sourceOffset = checked(
                            2 * _target.PointerSize +
                            slice.Location.StackSlotIndex * _target.StackSlotSize +
                            slice.Location.StackOffset);
                        EmitDelegateCopyMemory(
                            X86Register.Rbp,
                            sourceOffset,
                            X86Register.Rbp,
                            destinationOffset,
                            slice.Size);
                    }
                }
            }

            private void EmitDelegateRestoreBundle(DelegateAbiBundle bundle, int saveBase, int frameSize)
            {
                for (int i = 0; i < bundle.OrderedSlices.Length; i++)
                {
                    DelegateAbiSlice slice = bundle.OrderedSlices[i];
                    int sourceOffset = checked(-frameSize + saveBase + slice.SaveOffset);
                    if (slice.Location.IsRegister)
                    {
                        EmitDelegateMemoryLoad(
                            slice.Location.Register,
                            X86Register.Rbp,
                            sourceOffset,
                            slice.Size);
                    }
                    else
                    {
                        int destinationOffset = checked(
                            slice.Location.StackSlotIndex * _target.StackSlotSize +
                            slice.Location.StackOffset);
                        EmitDelegateCopyMemory(
                            X86Register.Rbp,
                            sourceOffset,
                            X86Register.Rsp,
                            destinationOffset,
                            slice.Size);
                    }
                }
            }

            private void MaterializeDelegateTargetArguments(
                DelegateTargetThunkDraft thunk,
                DelegateAbiBundle incoming,
                int incomingSaveBase,
                DelegateAbiBundle target,
                int targetSaveBase,
                int frameSize)
            {
                if (incoming.HiddenReturnBuffer is DelegateAbiEntity incomingHidden &&
                    target.HiddenReturnBuffer is DelegateAbiEntity targetHidden)
                {
                    CopyDelegateSavedEntity(
                        incomingHidden,
                        incomingSaveBase,
                        targetHidden,
                        targetSaveBase,
                        frameSize);
                }

                for (int i = 0; i < target.LogicalArguments.Length; i++)
                {
                    DelegateAbiEntity destination = target.LogicalArguments[i];
                    if (thunk.Closed && i == 0)
                    {
                        if (incoming.LogicalArguments.Length == 0 || incoming.LogicalArguments[0].Slices.Length == 0)
                            throw new InvalidOperationException($"Delegate target thunk for M{thunk.TargetMethod.MethodId} has no delegate receiver.");
                        DelegateAbiSlice receiver = incoming.LogicalArguments[0].Slices[0];
                        Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(X86Register.R10, _target.PointerSize),
                            Mem(X86Register.Rbp, checked(-frameSize + incomingSaveBase + receiver.SaveOffset), _target.PointerSize)));
                        Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(X86Register.R11, _target.PointerSize),
                            Mem(X86Register.R10, FindDelegateFieldOffset(thunk.DelegateType, "_target"), _target.PointerSize)));
                        StoreRegisterToDelegateSavedEntity(
                            X86Register.R11,
                            destination,
                            targetSaveBase,
                            frameSize);
                        continue;
                    }

                    int incomingArgumentIndex = checked(1 + i - (thunk.Closed ? 1 : 0));
                    if ((uint)incomingArgumentIndex >= (uint)incoming.LogicalArguments.Length)
                    {
                        throw new InvalidOperationException(
                            $"Delegate target thunk argument mismatch for M{thunk.TargetMethod.MethodId}.");
                    }
                    CopyDelegateSavedEntity(
                        incoming.LogicalArguments[incomingArgumentIndex],
                        incomingSaveBase,
                        destination,
                        targetSaveBase,
                        frameSize);
                }
            }

            private void CopyDelegateSavedEntity(
                DelegateAbiEntity source,
                int sourceSaveBase,
                DelegateAbiEntity destination,
                int destinationSaveBase,
                int frameSize)
            {
                if (source.Slices.Length != destination.Slices.Length)
                    throw new InvalidOperationException("Delegate argument ABI slice count mismatch.");

                for (int i = 0; i < source.Slices.Length; i++)
                {
                    DelegateAbiSlice sourceSlice = source.Slices[i];
                    DelegateAbiSlice destinationSlice = destination.Slices[i];
                    if (sourceSlice.ValueOffset != destinationSlice.ValueOffset ||
                        sourceSlice.Size != destinationSlice.Size)
                    {
                        throw new InvalidOperationException("Delegate argument ABI slice layout mismatch.");
                    }
                    EmitDelegateCopyMemory(
                        X86Register.Rbp,
                        checked(-frameSize + sourceSaveBase + sourceSlice.SaveOffset),
                        X86Register.Rbp,
                        checked(-frameSize + destinationSaveBase + destinationSlice.SaveOffset),
                        sourceSlice.Size);
                }
            }

            private void StoreRegisterToDelegateSavedEntity(
                X86Register source,
                DelegateAbiEntity destination,
                int destinationSaveBase,
                int frameSize)
            {
                if (destination.Slices.Length != 1)
                    throw new InvalidOperationException("A closed delegate target must bind to a scalar first argument.");
                DelegateAbiSlice slice = destination.Slices[0];
                Emit(X86Instruction.Binary(
                    X86InstrKind.Mov,
                    Mem(
                        X86Register.Rbp,
                        checked(-frameSize + destinationSaveBase + slice.SaveOffset),
                        Math.Min(_target.PointerSize, slice.Size)),
                    Reg(source, Math.Min(_target.PointerSize, slice.Size))));
            }

            private void EmitDelegateCopyMemory(
                X86Register sourceBase,
                int sourceOffset,
                X86Register destinationBase,
                int destinationOffset,
                int size)
            {
                int copied = 0;
                while (copied < size)
                {
                    int remaining = size - copied;
                    int chunk = remaining >= 8 ? 8 : remaining >= 4 ? 4 : remaining >= 2 ? 2 : 1;
                    Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R11, chunk),
                        Mem(sourceBase, checked(sourceOffset + copied), chunk)));
                    Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Mem(destinationBase, checked(destinationOffset + copied), chunk),
                        Reg(X86Register.R11, chunk)));
                    copied += chunk;
                }
            }

            private void EmitVectorMemoryLoad(X86Register destination, X86Operand source, int size)
            {
                if (size == 12)
                {
                    Emit(X86Instruction.Binary(X86InstrKind.Movss, Reg(destination, 16), source.WithSize(4).WithDisplacement(source.Displacement + 8)));
                    Emit(X86Instruction.Binary(X86InstrKind.Pslldq, Reg(destination, 16), Imm(8)));
                    Emit(X86Instruction.Binary(X86InstrKind.Movlps, Reg(destination, 16), source.WithSize(8)));
                    return;
                }
                Emit(X86Instruction.Binary(VectorMoveOpcode(size), Reg(destination, size), source));
            }

            private void EmitVectorMemoryStore(X86Operand destination, X86Register source, int size)
            {
                if (size == 12)
                {
                    Emit(X86Instruction.Binary(X86InstrKind.Movlps, destination.WithSize(8), Reg(source, 16)));
                    // Swapping the halves twice preserves a live source without borrowing an allocatable XMM register.
                    Emit(X86Instruction.Ternary(X86InstrKind.Pshufd, Reg(source, 16), Reg(source, 16), Imm(0x4E)));
                    Emit(X86Instruction.Binary(X86InstrKind.Movss, destination.WithSize(4).WithDisplacement(destination.Displacement + 8), Reg(source, 16)));
                    Emit(X86Instruction.Ternary(X86InstrKind.Pshufd, Reg(source, 16), Reg(source, 16), Imm(0x4E)));
                    return;
                }
                Emit(X86Instruction.Binary(VectorMoveOpcode(size), destination, Reg(source, size)));
            }

            private static X86InstrKind VectorMoveOpcode(int size)
                => size switch
                {
                    4 => X86InstrKind.Movss,
                    8 => X86InstrKind.Movsd,
                    16 or 32 or 64 => X86InstrKind.Movups,
                    _ => throw new NotSupportedException($"x86 vector register memory access does not support size {size}."),
                };

            private void EmitDelegateMemoryLoad(
                MachineRegister destination,
                X86Register baseRegister,
                int offset,
                int size)
            {
                X86Register register = ToX86Register(destination, _target);
                if (MachineRegisters.GetClass(destination) == RegisterClass.Float)
                    EmitVectorMemoryLoad(register, Mem(baseRegister, offset, size), size);
                else
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(register, size), Mem(baseRegister, offset, size)));
            }

            private void EmitDelegateMemoryStore(
                MachineRegister source,
                X86Register baseRegister,
                int offset,
                int size)
            {
                X86Register register = ToX86Register(source, _target);
                if (MachineRegisters.GetClass(source) == RegisterClass.Float)
                    EmitVectorMemoryStore(Mem(baseRegister, offset, size), register, size);
                else
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(baseRegister, offset, size), Reg(register, size)));
            }

            private void PrepareEhMethod(GenTreeMethod method, string methodLabel)
            {
                FuncletPlan plan = FuncletPlan.Create(method) ??
                    throw new InvalidOperationException($"Method M{method.RuntimeMethod.MethodId} has no exception regions.");
                var clauses = ImmutableArray.CreateBuilder<EhClauseDraft>(plan.Clauses.Length);
                for (int i = 0; i < plan.Clauses.Length; i++)
                {
                    CfgExceptionRegion region = plan.Clauses[i];
                    string? catchTypeLabel = null;
                    if (plan.ClauseKinds[i] == RuntimeEhKind.Catch)
                    {
                        RuntimeModule bodyModule = method.RuntimeMethod.BodyModule ?? method.Module;
                        if (_program.TypeSystem == null)
                            throw new InvalidOperationException("Code generation requires a runtime type system for exception metadata.");
                        RuntimeType catchType = _program.TypeSystem.ResolveTypeInMethodContext(
                            bodyModule,
                            region.CatchTypeToken,
                            method.RuntimeMethod);
                        catchTypeLabel = GetTypeDescriptorLabel(catchType);
                    }

                    clauses.Add(new EhClauseDraft(region, plan.ClauseKinds[i], catchTypeLabel));
                }

                var draft = new EhMethodDraft(
                    plan,
                    CreateLocalLabel(methodLabel + "_eh_info"),
                    CreateLocalLabel(methodLabel + "_eh_clauses"),
                    clauses.ToImmutable());
                _ehMethodsByMethodId.Add(method.RuntimeMethod.MethodId, draft);
                _ehMethods.Add(draft);
            }

            private void BeginRegion(CodeRegionDraft region, string startLabel)
            {
                region.StartLabel = startLabel;
                _regions.Add(region);
            }

            private void EndRegion(CodeRegionDraft region)
            {
                string end = CreateLocalLabel(region.DescriptorLabel + "_end");
                DefineLabel(end);
                region.EndLabel = end;
            }

            private CodeRegionDraft BeginFrameRecordRegion(string startLabel)
            {
                var region = new CodeRegionDraft(
                    CreateLocalLabel(startLabel + "_region"),
                    RuntimeRegionKind.Frame,
                    2 * _target.PointerSize,
                    framePointerOffset: 0,
                    returnAddressOffset: _target.PointerSize,
                    ImmutableArray<SavedRegisterDraft>.Empty,
                    ehInfoLabel: null,
                    clause: -1);
                BeginRegion(region, startLabel);
                return region;
            }

            public int UnwindRegisterIndex(X86Register register)
                => register switch
                {
                    X86Register.Rbx => 0,
                    X86Register.Rsi => 1,
                    X86Register.Rdi => 2,
                    X86Register.R12 => 3,
                    X86Register.R13 => 4,
                    X86Register.R14 => 5,
                    X86Register.R15 => 6,
                    >= X86Register.Xmm6 and <= X86Register.Xmm15 => 8 + ((int)register - (int)X86Register.Xmm6) * 2,
                    _ => throw new InvalidOperationException($"x86 register {register} is not preserved across calls."),
                };

            private ImmutableArray<X86Register> UnwindRegisters()
            {
                var registers = ImmutableArray.CreateBuilder<X86Register>();
                registers.Add(X86Register.Rbx);
                if (_target.OperatingSystem == OperatingSystemKind.Windows)
                {
                    registers.Add(X86Register.Rsi);
                    registers.Add(X86Register.Rdi);
                }
                registers.Add(X86Register.R12);
                registers.Add(X86Register.R13);
                registers.Add(X86Register.R14);
                registers.Add(X86Register.R15);
                if (_target.OperatingSystem == OperatingSystemKind.Windows)
                {
                    for (X86Register register = X86Register.Xmm6; register <= X86Register.Xmm15; register++)
                        registers.Add(register);
                }
                return registers.ToImmutable();
            }

            private GenTreeMethod SelectEntryMethod()
            {
                if (_program.Methods.IsDefaultOrEmpty)
                    throw new InvalidOperationException("Cannot generate an x86 program without methods.");

                if (_options.EntryMethodId >= 0)
                {
                    if (_methodsById.TryGetValue(_options.EntryMethodId, out GenTreeMethod? selected))
                        return selected;
                    throw new InvalidOperationException($"Entry method M{_options.EntryMethodId} is not present in the generated program.");
                }

                GenTreeMethod? firstStaticParameterless = null;
                GenTreeMethod? namedMain = null;
                GenTreeMethod? topLevelEntry = null;
                foreach (GenTreeMethod method in _program.Methods)
                {
                    RuntimeMethod runtimeMethod = method.RuntimeMethod;
                    if (runtimeMethod.IsStatic && runtimeMethod.ParameterTypes.Length == 0 && firstStaticParameterless is null)
                        firstStaticParameterless = method;

                    bool isAsyncEntry = runtimeMethod.Name == "<Main>";
                    bool isTopLevelEntry = runtimeMethod.Name == "<Main>$";
                    if (!isAsyncEntry && !isTopLevelEntry && runtimeMethod.Name != "Main")
                        continue;
                    if (!runtimeMethod.IsStatic)
                        continue;
                    if (runtimeMethod.ParameterTypes.Length != 0 &&
                        (runtimeMethod.ParameterTypes.Length != 1 || !IsStringArray(runtimeMethod.ParameterTypes[0])))
                    {
                        continue;
                    }

                    // <Main> runs an awaitable entry, including one written as top-level statements, so it wins over <Main>$ and Main
                    if (isAsyncEntry)
                        return method;
                    // Top-level statements compile to <Main>$ and are the entry whenever one exists, so it
                    // wins over any Main the program also happens to carry
                    if (isTopLevelEntry)
                        topLevelEntry ??= method;
                    else
                        namedMain ??= method;
                }

                return topLevelEntry ?? namedMain ?? firstStaticParameterless ?? _program.Methods[0];
            }

            private void EmitMethod(GenTreeMethod method)
            {
                string label = _methodLabels[method.RuntimeMethod.MethodId];
                int start = _text.ByteLength;
                _text.DefineLabel(label);
                new MethodEmitter(this, method, label).Emit();
                _symbols.Add(new X86ObjectSymbol(
                    label,
                    TextSectionName,
                    start,
                    _text.ByteLength - start,
                    X86ObjectSymbolBinding.Global,
                    X86ObjectSymbolKind.Function));
                if (_options.MarkMethodsCodeGenerated)
                    method.SetPhase(GenTreeMethodPhase.CodeGenerated);
            }

            public string ResolveMethodLabel(RuntimeMethod method)
            {
                if (method.HasInternalCall)
                {
                    if (X86Runtime.TryEvaluateIsReferenceOrContainsReferences(method, out _))
                        throw new InvalidOperationException("Compile-time InternalCall has no external symbol.");
                    if (X86Runtime.IsAllocateNewArrayInternalCall(method))
                        return ResolveExternalFunction(X86Runtime.NewUninitializedArraySymbol);
                    if (X86Runtime.IsFastAllocateStringInternalCall(method))
                        return ResolveExternalFunction(X86Runtime.NewArraySymbol);

                    string? label = _options.InternalCallSymbolResolver?.Invoke(method);
                    if (string.IsNullOrWhiteSpace(label))
                        label = X86Runtime.ResolveInternalCall(method);
                    return ResolveExternalFunction(label);
                }

                if (method.IsExtern)
                {
                    string? label = _options.ExternalSymbolResolver?.Invoke(method);
                    if (string.IsNullOrWhiteSpace(label) && _target.OperatingSystem == OperatingSystemKind.Windows &&
                        method.DllImportData is not null && !RuntimeGcImports.IsRuntimeLibrary(method.DllImportData))
                    {
                        PeImport import = WindowsImport(method);
                        _imports.Add(import);
                        return ResolveExternalFunction(import.SymbolName);
                    }
                    if (string.IsNullOrWhiteSpace(label))
                        label = method.DllImportData?.EntryPointName;
                    if (string.IsNullOrWhiteSpace(label))
                        label = method.Name;
                    return ResolveExternalFunction(label);
                }

                if (_methodLabels.TryGetValue(method.MethodId, out string? managedLabel))
                    return managedLabel;

                string? external = _options.ExternalSymbolResolver?.Invoke(method);
                if (string.IsNullOrWhiteSpace(external))
                    external = SanitizeSymbolName(FormatMethodSymbol(method));
                return ResolveExternalFunction(external);
            }

            public static PeImport WindowsImport(RuntimeMethod method)
            {
                DllImportData import = method.DllImportData ?? throw new InvalidOperationException("Native import metadata is missing");
                string library = System.IO.Path.HasExtension(import.ModuleName) ? import.ModuleName : $"{import.ModuleName}.dll";
                string entry = string.IsNullOrEmpty(import.EntryPointName) ? method.Name : import.EntryPointName;
                string symbol = 
                    $"__pinvoke_{Convert.ToHexString(Encoding.UTF8.GetBytes(library.ToUpperInvariant()))}_{Convert.ToHexString(Encoding.UTF8.GetBytes(entry))}";
                return new PeImport(symbol, library, entry);
            }

            public string ResolveExternalFunction(string label)
            {
                if (string.IsNullOrWhiteSpace(label))
                    throw new ArgumentException("External function symbol is empty.", nameof(label));
                if (_externalFunctions.Add(label))
                {
                    _symbols.Add(new X86ObjectSymbol(
                        label,
                        string.Empty,
                        0,
                        0,
                        X86ObjectSymbolBinding.External,
                        X86ObjectSymbolKind.Function));
                }
                return label;
            }

            private void EmitCollectHelper()
            {
                const string label = X86Runtime.CollectSymbol;
                if (_machineTarget.Is32Bit)
                {
                    EmitFailFastHelper(label);
                    return;
                }
                int shadow = _target.OperatingSystem == OperatingSystemKind.Windows ? 32 : 0;
                int frameSize = AlignUp(shadow + UnwindContextSize + 8, 16) - 8;
                int start = _text.ByteLength;
                _usedLabels.Add(label);
                DefineLabel(label);
                Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rsp, 8), Imm(frameSize)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 8), Mem(X86Register.Rsp, frameSize, 8)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(X86Register.Rsp, shadow, 8), Reg(X86Register.Rax, 8)));
                Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(X86Register.Rax, 8), Mem(X86Register.Rsp, frameSize + 8, 8)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(X86Register.Rsp, shadow + 8, 8), Reg(X86Register.Rax, 8)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(X86Register.Rsp, shadow + 16, 8), Reg(X86Register.Rbp, 8)));
                foreach (X86Register register in UnwindRegisters())
                {
                    if (register < X86Register.Xmm0)
                        Emit(X86Instruction.Binary(X86InstrKind.Mov,
                            Mem(X86Register.Rsp, shadow + UnwindContextRegistersOffset + UnwindRegisterIndex(register) * 8, 8), Reg(register, 8)));
                }
                Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(AbiArgumentRegister(0), 8), Mem(X86Register.Rsp, shadow, 8)));
                EmitCall(ResolveExternalFunction("RhpCollectFromContext"));
                Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rsp, 8), Imm(frameSize)));
                Emit(X86Instruction.Ret());
                AddHelperSymbol(label, start);
            }

            // The runtime calls this like a funclet
            private void EmitFinalizerDrainThunk()
            {
                const string label = RuntimeGcImports.FinalizerDrainSymbol;
                string? target = null;
                foreach (GenTreeMethod method in _program.Methods)
                {
                    if (RuntimeGcImports.IsFinalizerDrain(method.RuntimeMethod))
                        target = _methodLabels[method.RuntimeMethod.MethodId];
                }

                if (target is null || _machineTarget.Is32Bit)
                {
                    EmitFailFastHelper(label);
                    return;
                }

                if (!_usedLabels.Add(label))
                    throw new InvalidOperationException($"Duplicate x86 runtime helper symbol: {label}.");
                int start = _text.ByteLength;
                DefineLabel(label);
                Emit(X86Instruction.Branch(X86InstrKind.Jmp, X86Operand.SymbolOperand(target, 4, X86ObjectRelocationKind.Relative32)));
                AddHelperSymbol(label, start);
            }

            public string ResolveExternalObject(string label)
            {
                if (string.IsNullOrWhiteSpace(label))
                    throw new ArgumentException("External object symbol is empty.", nameof(label));
                if (_externalObjects.Add(label))
                {
                    _symbols.Add(new X86ObjectSymbol(
                        label,
                        string.Empty,
                        0,
                        0,
                        X86ObjectSymbolBinding.External,
                        X86ObjectSymbolKind.Object));
                }
                return label;
            }

            public string GetStringLiteralLabel(RuntimeType type, string text)
            {
                if (!IsSystemStringType(type))
                    throw new InvalidOperationException("A string literal must have System.String runtime type.");
                text ??= string.Empty;
                if (_stringLiterals.TryGetValue(text, out StringLiteralDraft? existing))
                    return existing.Label;

                string typeLabel = GetTypeDescriptorLabel(type);
                var literal = new StringLiteralDraft(text, CreateLocalLabel("string_literal"), typeLabel);
                _stringLiterals.Add(text, literal);
                return literal.Label;
            }

            public string AddConstantData(byte[] bytes, int alignment, string prefix)
            {
                if (bytes is null)
                    throw new ArgumentNullException(nameof(bytes));
                if (bytes.Length == 0)
                    throw new ArgumentException("Constant data is empty.", nameof(bytes));
                if (alignment <= 0 || (alignment & (alignment - 1)) != 0)
                    throw new ArgumentOutOfRangeException(nameof(alignment));

                int offset = _rodata.Align(alignment);
                string label = CreateLocalLabel(prefix);
                _rodata.EmitBytes(bytes);
                AddDataSymbol(label, offset, bytes.Length);
                return label;
            }

            private string GetTypeDescriptorLabel(RuntimeType type)
            {
                if (type is null)
                    throw new ArgumentNullException(nameof(type));
                if (type.IsGenericTypeDefinition)
                {
                    _reflectedGenericDefinitions.Add(type.TypeId);
                    return GetGenericDefinitionLabel(type);
                }
                if (_typeDescriptors.TryGetValue(type.TypeId, out TypeDescriptorDraft? existing))
                    return existing.Label;
                if (_virtualDispatchMetadataPrepared)
                    throw new InvalidOperationException("A MethodTable was requested after virtual dispatch metadata was finalized.");
                if (type.Kind == RuntimeTypeKind.TypeParam)
                    throw new NotSupportedException("Open generic parameters do not have standalone MethodTables.");

                _program.TypeSystem?.EnsureConstructedMembers(type);
                EnsureVirtualTable(type);
                string label = CreateLocalLabel($"type_{type.TypeId}");
                ImmutableArray<RuntimeType> interfaces = type.HasObjects ? CollectImplementedInterfaces(type) : ImmutableArray<RuntimeType>.Empty;
                var descriptor = new TypeDescriptorDraft(type, label, interfaces);
                _typeDescriptors.Add(type.TypeId, descriptor);

                var fields = ImmutableArray.CreateBuilder<TypeGcFieldDraft>();
                var componentFields = ImmutableArray.CreateBuilder<TypeGcFieldDraft>();
                if (type.Kind == RuntimeTypeKind.Array)
                {
                    RuntimeType elementType = type.ElementType ?? throw new InvalidOperationException("Array runtime type has no element type.");
                    AppendTypedGcFields(componentFields, 0, elementType);
                }
                else if (type.IsValueType)
                {
                    AppendTypedGcFields(fields, _target.ManagedObjectHeaderSize, type);
                }
                else
                {
                    AppendObjectGcFields(fields, type);
                }
                descriptor.Fields = fields.ToImmutable();
                descriptor.ComponentFields = componentFields.ToImmutable();

                RuntimeType? relatedType = RuntimeMethodTables.RelatedType(type, _program.TypeSystem);
                if (relatedType is not null)
                    descriptor.RelatedTypeLabel = GetTypeDescriptorLabel(relatedType);
                for (int i = 0; i < interfaces.Length; i++)
                    _ = GetTypeDescriptorLabel(interfaces[i]);
                if (type.GenericTypeDefinition is RuntimeType definition)
                {
                    _ = GetGenericDefinitionLabel(definition);
                    foreach (RuntimeType argument in type.GenericTypeArguments)
                        _ = GetTypeDescriptorLabel(argument);
                }
                foreach (RuntimeType parameter in RuntimeMethodTables.FunctionPointerParameters(type, _program.TypeSystem))
                    _ = GetTypeDescriptorLabel(parameter);
                return label;
            }

            private string GetGenericDefinitionLabel(RuntimeType definition)
            {
                if (_genericDefinitions.TryGetValue(definition.TypeId, out (RuntimeType Type, string Label) existing))
                    return existing.Label;
                if (_virtualDispatchMetadataPrepared)
                    throw new InvalidOperationException("The MethodTable of a generic definition was requested after virtual dispatch metadata was finalized.");

                string label = CreateLocalLabel($"type_{definition.TypeId}");
                _genericDefinitions.Add(definition.TypeId, (definition, label));
                return label;
            }

            private void EnsureVirtualTable(RuntimeType type)
            {
                _program.TypeSystem?.EnsureVirtualTable(type);
            }

            public string CreateInterfaceDispatchCell(RuntimeMethod declaredMethod)
            {
                if (declaredMethod is null)
                    throw new ArgumentNullException(nameof(declaredMethod));
                if (_virtualDispatchMetadataPrepared)
                    throw new InvalidOperationException("An interface dispatch cell was requested after virtual dispatch metadata was finalized.");
                if (declaredMethod.DeclaringType.Kind != RuntimeTypeKind.Interface)
                    throw new ArgumentException("Interface dispatch cells require an interface method.", nameof(declaredMethod));

                _ = GetTypeDescriptorLabel(declaredMethod.DeclaringType);
                string label = CreateLocalLabel($"interface_dispatch_M{declaredMethod.MethodId}");
                _interfaceDispatchCells.Add(new InterfaceDispatchCellDraft(declaredMethod, label));
                return label;
            }

            private bool UsesRuntimeTypeInfo()
            {
                foreach (var method in _program.Methods)
                {
                    if (method.RuntimeMethod.DeclaringType.Namespace == "System" && method.RuntimeMethod.DeclaringType.Name == "RuntimeType")
                        return true;
                }
                return false;
            }

            private string EmitRuntimeTypeInfo(RuntimeType type, RuntimeType stringType)
            {
                void Text(string? text)
                {
                    if (text is null)
                        _rodata.EmitPointer(0);
                    else
                        _rodata.EmitPointerRelocation(GetStringLiteralLabel(stringType, text));
                }

                int pointerSize = _target.PointerSize;
                string? enumLabel = type.Kind == RuntimeTypeKind.Enum ? EmitRuntimeEnumInfo(type, stringType) : null;
                string label = CreateLocalLabel($"type_{type.TypeId}_info");
                AddDataSymbol(label, _rodata.Align(pointerSize), pointerSize * 7);
                Text(RuntimeTypeNames.Name(type));
                Text(RuntimeTypeNames.Namespace(type));
                Text(RuntimeTypeNames.FullName(type));
                Text(RuntimeTypeNames.DisplayName(type));
                Text(type.AssemblyName);
                _rodata.EmitPointer((int)RuntimeTypeNames.Flags(type));
                if (enumLabel is null)
                    _rodata.EmitPointer(0);
                else
                    _rodata.EmitPointerRelocation(enumLabel);
                return label;
            }

            // Values, names and count of the enum's literals, sorted by value
            private string EmitRuntimeEnumInfo(RuntimeType type, RuntimeType stringType)
            {
                RuntimeEnumLiteral[] literals = RuntimeTypeNames.EnumLiterals(type);
                int pointerSize = _target.PointerSize;
                string? values = null;
                string? names = null;
                if (literals.Length != 0)
                {
                    values = CreateLocalLabel($"type_{type.TypeId}_enum_values");
                    AddDataSymbol(values, _rodata.Align(8), literals.Length * 8);
                    foreach (RuntimeEnumLiteral literal in literals)
                    {
                        _rodata.EmitUInt32(unchecked((uint)literal.Value));
                        _rodata.EmitUInt32((uint)(literal.Value >> 32));
                    }
                    names = CreateLocalLabel($"type_{type.TypeId}_enum_names");
                    AddDataSymbol(names, _rodata.Align(pointerSize), literals.Length * pointerSize);
                    foreach (RuntimeEnumLiteral literal in literals)
                        _rodata.EmitPointerRelocation(GetStringLiteralLabel(stringType, literal.Name));
                }

                string label = CreateLocalLabel($"type_{type.TypeId}_enum");
                AddDataSymbol(label, _rodata.Align(pointerSize), pointerSize * 3);
                if (values is null || names is null)
                {
                    _rodata.EmitPointer(0);
                    _rodata.EmitPointer(0);
                }
                else
                {
                    _rodata.EmitPointerRelocation(values);
                    _rodata.EmitPointerRelocation(names);
                }
                _rodata.EmitPointer(literals.Length);
                return label;
            }

            private void PrepareVirtualDispatchMetadata()
            {
                if (_virtualDispatchMetadataPrepared)
                    throw new InvalidOperationException("Virtual dispatch metadata was already finalized.");

                RuntimeTypeSystem? typeSystem = _program.TypeSystem;
                if (_interfaceDispatchCells.Count != 0 && typeSystem is null)
                    throw new InvalidOperationException("Interface dispatch metadata requires a runtime type system.");

                if (typeSystem is not null && UsesRuntimeTypeInfo())
                {
                    _runtimeTypeInfoStringType = typeSystem.SystemString;
                    _ = GetTypeDescriptorLabel(_runtimeTypeInfoStringType);
                }

                TypeDescriptorDraft[] descriptors = _typeDescriptors.Values.OrderBy(static d => d.Type.TypeId).ToArray();
                if (typeSystem is not null)
                {
                    Dictionary<int, List<RuntimeType>> variantTargets = typeSystem.CollectVariantCastTargets(Array.ConvertAll(descriptors, static d => d.Type));
                    foreach (TypeDescriptorDraft descriptor in descriptors)
                    {
                        if (variantTargets.TryGetValue(descriptor.Type.TypeId, out List<RuntimeType>? targets))
                            descriptor.VariantCastTargets = targets.ToImmutableArray();
                    }
                }

                for (int i = 0; i < descriptors.Length; i++)
                {
                    TypeDescriptorDraft descriptor = descriptors[i];
                    RuntimeMethod[] vtable = descriptor.Type.HasObjects ? descriptor.Type.VTable : Array.Empty<RuntimeMethod>();
                    var targets = ImmutableArray.CreateBuilder<string>(vtable.Length);
                    for (int slot = 0; slot < vtable.Length; slot++)
                        targets.Add(GetVirtualDispatchTargetLabel(vtable[slot]));
                    descriptor.VTableTargets = targets.ToImmutable();
                }

                for (int i = 0; i < _interfaceDispatchCells.Count; i++)
                {
                    InterfaceDispatchCellDraft cell = _interfaceDispatchCells[i];
                    var entries = ImmutableArray.CreateBuilder<InterfaceDispatchEntryDraft>();
                    for (int t = 0; t < descriptors.Length; t++)
                    {
                        TypeDescriptorDraft descriptor = descriptors[t];
                        RuntimeType receiverType = descriptor.Type;
                        if (receiverType.Kind == RuntimeTypeKind.Interface || !receiverType.HasObjects ||
                            (!receiverType.IsReferenceType && !receiverType.IsValueType))
                        {
                            continue;
                        }

                        RuntimeMethod? target = typeSystem!.ResolveVirtualMethod(cell.DeclaredMethod, receiverType);
                        if (target is null)
                            continue;

                        entries.Add(new InterfaceDispatchEntryDraft(
                            descriptor.Label,
                            GetVirtualDispatchTargetLabel(target)));
                    }
                    cell.Entries = entries.ToImmutable();
                }

                _virtualDispatchMetadataPrepared = true;
            }

            private string GetVirtualDispatchTargetLabel(RuntimeMethod target)
            {
                if (!TryResolveVirtualDispatchMethodLabel(target, out string targetLabel))
                    return GetVirtualDispatchFailureStubLabel();

                if (!target.DeclaringType.IsValueType)
                    return targetLabel;

                if (_unboxingStubLabels.TryGetValue(target.MethodId, out string? existing))
                    return existing;

                string label = CreateLocalLabel($"unbox_M{target.MethodId}");
                _unboxingStubLabels.Add(target.MethodId, label);
                _unboxingStubs.Add(new UnboxingStubDraft(targetLabel, label));
                return label;
            }

            private bool TryResolveVirtualDispatchMethodLabel(RuntimeMethod target, out string label)
            {
                if (_virtualDispatchMethodLabels.TryGetValue(target.MethodId, out string? existing))
                {
                    label = existing;
                    return true;
                }

                if (target.HasInternalCall)
                {
                    string? internalCallLabel = _options.InternalCallSymbolResolver?.Invoke(target);
                    if (string.IsNullOrWhiteSpace(internalCallLabel))
                    {
                        try
                        {
                            internalCallLabel = X86Runtime.ResolveInternalCall(target);
                        }
                        catch (MissingMethodException)
                        {
                            internalCallLabel = null;
                        }
                    }
                    if (string.IsNullOrWhiteSpace(internalCallLabel))
                    {
                        label = string.Empty;
                        return false;
                    }
                    label = ResolveExternalFunction(internalCallLabel);
                }
                else if (target.IsExtern)
                {
                    label = ResolveMethodLabel(target);
                }
                else if (_methodLabels.TryGetValue(target.MethodId, out string? methodLabel))
                {
                    label = methodLabel;
                }
                else
                {
                    string? externalLabel = _options.ExternalSymbolResolver?.Invoke(target);
                    if (string.IsNullOrWhiteSpace(externalLabel))
                    {
                        label = string.Empty;
                        return false;
                    }
                    label = ResolveExternalFunction(externalLabel);
                }

                _virtualDispatchMethodLabels.Add(target.MethodId, label);
                return true;
            }

            public string GetVirtualDispatchFailureStubLabel()
            {
                _virtualDispatchFailureStubLabel ??= CreateLocalLabel("virtual_dispatch_failure");
                return _virtualDispatchFailureStubLabel;
            }

            private void EmitUnboxingStubs()
            {
                for (int i = 0; i < _unboxingStubs.Count; i++)
                {
                    UnboxingStubDraft stub = _unboxingStubs[i];
                    int start = _text.ByteLength;
                    DefineLabel(stub.Label);
                    X86Register receiver = AbiArgumentRegister(0);
                    Emit(X86Instruction.Binary(
                        X86InstrKind.Add,
                        Reg(receiver, _target.PointerSize),
                        Imm(_target.ManagedObjectHeaderSize)));
                    Emit(X86Instruction.Branch(
                        X86InstrKind.Jmp,
                        X86Operand.SymbolOperand(stub.TargetLabel, 4, X86ObjectRelocationKind.Relative32)));
                    _symbols.Add(new X86ObjectSymbol(
                        stub.Label,
                        TextSectionName,
                        start,
                        _text.ByteLength - start,
                        X86ObjectSymbolBinding.Local,
                        X86ObjectSymbolKind.Function));
                }
            }

            private void EmitVirtualDispatchFailureStub()
            {
                if (_virtualDispatchFailureStubLabel is null)
                    return;

                int start = _text.ByteLength;
                DefineLabel(_virtualDispatchFailureStubLabel);
                Emit(X86Instruction.Binary(
                    X86InstrKind.Mov,
                    Reg(AbiArgumentRegister(0), _target.PointerSize),
                    Imm(151)));
                Emit(X86Instruction.Branch(
                    X86InstrKind.Jmp,
                    X86Operand.SymbolOperand(
                        ResolveExternalFunction(X86Runtime.FailFastSymbol),
                        4,
                        X86ObjectRelocationKind.Relative32)));
                _symbols.Add(new X86ObjectSymbol(
                    _virtualDispatchFailureStubLabel,
                    TextSectionName,
                    start,
                    _text.ByteLength - start,
                    X86ObjectSymbolBinding.Local,
                    X86ObjectSymbolKind.Function));
            }

            public string GetStaticStorageLabel(RuntimeType type)
                => GetOrCreateStaticStorage(type).StorageLabel;

            public RuntimeMethod? FindTypeInitializer(RuntimeType type)
            {
                if (type is null)
                    throw new ArgumentNullException(nameof(type));

                _program.TypeSystem?.EnsureConstructedMembers(type);
                for (int i = 0; i < type.Methods.Length; i++)
                {
                    RuntimeMethod method = type.Methods[i];
                    if (method.IsStatic &&
                        method.ParameterTypes.Length == 0 &&
                        method.Name == ".cctor")
                    {
                        return method;
                    }
                }

                return null;
            }

            public string GetTypeInitializationThunkLabel(RuntimeType type)
            {
                if (type is null)
                    throw new ArgumentNullException(nameof(type));
                if (_typeInitializationThunksByTypeId.TryGetValue(type.TypeId, out TypeInitializationThunkDraft? existing))
                    return existing.Label;

                RuntimeMethod initializer = FindTypeInitializer(type) ??
                    throw new InvalidOperationException($"Type T{type.TypeId} '{type}' has no static initializer.");
                string stateLabel = GetTypeInitializationStateLabel(type);
                string label = CreateUniqueGlobalLabel($"__cctor_thunk_T{type.TypeId}");
                var draft = new TypeInitializationThunkDraft(initializer, stateLabel, label);
                _typeInitializationThunksByTypeId.Add(type.TypeId, draft);
                _typeInitializationThunks.Add(draft);
                return label;
            }

            private void EmitTypeInitializationThunks()
            {
                for (int i = 0; i < _typeInitializationThunks.Count; i++)
                    EmitTypeInitializationThunk(_typeInitializationThunks[i]);
            }

            private void EmitTypeInitializationThunk(TypeInitializationThunkDraft thunk)
            {
                int start = _text.ByteLength;
                DefineLabel(thunk.Label);
                CodeRegionDraft region = BeginFrameRecordRegion(thunk.Label);

                Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(X86Register.Rbp, _target.PointerSize)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rbp, _target.PointerSize), Reg(X86Register.Rsp, _target.PointerSize)));
                if (RegisterInfo.IsWindowsX64(_target))
                    Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rsp, _target.PointerSize), Imm(32)));

                EmitLea(AbiArgumentRegister(0), thunk.StateLabel);
                EmitLea(AbiArgumentRegister(1), ResolveMethodLabel(thunk.Initializer));
                string returnLabel = CreateLocalLabel(thunk.Label + "_gc_return");
                AddSafePoint(thunk.Label, returnLabel, region, ImmutableArray<SafePointRootDraft>.Empty);
                EmitCall(ResolveMethodLabel((_program.ClassConstructorRunnerMethod ?? throw new MissingMethodException("The class constructor runner is missing."))));
                DefineLabel(returnLabel);
                if (RegisterInfo.IsWindowsX64(_target))
                    Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rsp, _target.PointerSize), Imm(32)));
                Emit(X86Instruction.Unary(X86InstrKind.Pop, Reg(X86Register.Rbp, _target.PointerSize)));
                Emit(X86Instruction.Ret());
                EndRegion(region);

                _symbols.Add(new X86ObjectSymbol(
                    thunk.Label,
                    TextSectionName,
                    start,
                    _text.ByteLength - start,
                    X86ObjectSymbolBinding.Local,
                    X86ObjectSymbolKind.Function));
            }

            public string GetTypeInitializationStateLabel(RuntimeType type)
            {
                StaticStorageDraft storage = GetOrCreateStaticStorage(type);
                if (storage.InitializationStateLabel is not null)
                    return storage.InitializationStateLabel;

                string label = CreateLocalLabel($"type_init_{type.TypeId}");
                int size = checked(_target.PointerSize * 3);
                int offset = _data.Align(_target.PointerSize);
                var context = new byte[size];
                context[0] = 1;
                _data.EmitBytes(context);
                AddDataSymbol(label, DataSectionName, offset, size);
                storage.InitializationStateLabel = label;
                return label;
            }

            private StaticStorageDraft GetOrCreateStaticStorage(RuntimeType type)
            {
                if (type is null)
                    throw new ArgumentNullException(nameof(type));
                if (_staticStorageByTypeId.TryGetValue(type.TypeId, out StaticStorageDraft? existing))
                    return existing;
                if (type.StaticFields.Length != 0 && type.StaticSize <= 0 && type.ThreadStaticSize <= 0)
                    throw new InvalidOperationException($"Static layout was not computed for T{type.TypeId} '{type.Namespace}.{type.Name}'.");

                string label = CreateLocalLabel($"statics_{type.TypeId}");
                int alignment = Math.Max(1, type.StaticAlign);
                int offset = _data.Align(alignment);
                int size = Math.Max(1, type.StaticSize);
                _data.EmitBytes(new byte[size]);
                AddDataSymbol(label, DataSectionName, offset, size);

                var storage = new StaticStorageDraft(type, label);
                _staticStorageByTypeId.Add(type.TypeId, storage);

                ImmutableArray<TypeGcFieldDraft>.Builder roots = ImmutableArray.CreateBuilder<TypeGcFieldDraft>();
                for (int i = 0; i < type.StaticFields.Length; i++)
                {
                    RuntimeField field = type.StaticFields[i];
                    if (!field.IsThreadStatic)
                        AppendTypedGcFields(roots, field.Offset, field.FieldType);
                }
                for (int i = 0; i < roots.Count; i++)
                    _staticRoots.Add(new StaticRootDraft(label, roots[i].Offset, roots[i].Kind));

                return storage;
            }

            private int GetThreadStaticOffset(RuntimeType type)
            {
                if (_threadStaticOffsetByTypeId.TryGetValue(type.TypeId, out int existing))
                    return existing;

                int offset = AlignUp(_threadStaticSize, Math.Max(1, type.ThreadStaticAlign));
                _threadStaticSize = checked(offset + type.ThreadStaticSize);
                _threadStaticOffsetByTypeId.Add(type.TypeId, offset);

                ImmutableArray<TypeGcFieldDraft>.Builder roots = ImmutableArray.CreateBuilder<TypeGcFieldDraft>();
                for (int i = 0; i < type.StaticFields.Length; i++)
                {
                    RuntimeField field = type.StaticFields[i];
                    if (field.IsThreadStatic)
                        AppendTypedGcFields(roots, checked(offset + field.Offset), field.FieldType);
                }
                _threadStaticRoots.AddRange(roots);
                return offset;
            }

            // The thread record sits in a TEB TLS slot on Windows and at the thread pointer elsewhere, its statics one pointer in
            private void EmitThreadStatics(X86Register destination)
            {
                int register = (int)destination;
                int low = register & 7;
                bool windows = _target.OperatingSystem == OperatingSystemKind.Windows;
                if (windows)
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(destination, 4), SymbolMemory(ResolveExternalObject("RhpTlsIndex"), size: 4)));

                var bytes = new List<byte>();
                if (_target.Is64Bit)
                {
                    bytes.Add(windows ? (byte)0x65 : (byte)0x64);
                    bytes.Add((byte)(0x48 | (register >= 8 ? (windows ? 0x06 : 0x04) : 0)));
                    bytes.Add(0x8b);
                    bytes.Add((byte)(0x04 | (low << 3)));
                    bytes.Add(windows ? (byte)(0xc5 | (low << 3)) : (byte)0x25);
                    bytes.AddRange(BitConverter.GetBytes(windows ? 0x1480 : _target.PointerSize));
                }
                else
                {
                    bytes.Add(windows ? (byte)0x64 : (byte)0x65);
                    bytes.Add(0x8b);
                    bytes.Add((byte)((windows ? 0x04 : 0x05) | (low << 3)));
                    if (windows)
                        bytes.Add((byte)(0x85 | (low << 3)));
                    bytes.AddRange(BitConverter.GetBytes(windows ? 0xe10 : _target.PointerSize));
                }
                Emit(X86Instruction.Raw(bytes));
                if (windows)
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(destination, _target.PointerSize), Mem(destination, _target.PointerSize, _target.PointerSize)));
            }

            private void EmitThreadStaticMetadata()
            {
                int pointerSize = _target.PointerSize;
                AddGlobalDataSymbol("RhpThreadStaticRoots", _rodata.Align(pointerSize), Math.Max(1, _threadStaticRoots.Count) * pointerSize * 2);
                for (int i = 0; i < _threadStaticRoots.Count; i++)
                {
                    _rodata.EmitPointer(_threadStaticRoots[i].Offset);
                    _rodata.EmitPointer(ToRuntimeRootKind(_threadStaticRoots[i].Kind));
                }
                if (_threadStaticRoots.Count == 0)
                {
                    _rodata.EmitPointer(0);
                    _rodata.EmitPointer(0);
                }
                AddGlobalDataSymbol("RhpThreadStaticRootCount", _rodata.ByteLength, pointerSize);
                _rodata.EmitPointer(_threadStaticRoots.Count);
                AddGlobalDataSymbol("RhpThreadStaticSize", _rodata.ByteLength, pointerSize);
                _rodata.EmitPointer(AlignUp(_threadStaticSize, pointerSize));
            }

            private void AddGlobalDataSymbol(string label, int offset, int size)
                => _symbols.Add(new X86ObjectSymbol(label, RodataSectionName, offset, size, X86ObjectSymbolBinding.Global, X86ObjectSymbolKind.Object));

            private void AppendObjectGcFields(ImmutableArray<TypeGcFieldDraft>.Builder fields, RuntimeType type)
            {
                var hierarchy = new List<RuntimeType>();
                for (RuntimeType? current = type; current is not null; current = current.BaseType)
                    hierarchy.Add(current);
                hierarchy.Reverse();

                for (int i = 0; i < hierarchy.Count; i++)
                {
                    RuntimeType current = hierarchy[i];
                    for (int f = 0; f < current.InstanceFields.Length; f++)
                    {
                        RuntimeField field = current.InstanceFields[f];
                        if (!field.IsStatic)
                            AppendTypedGcFields(fields, field.Offset, field.FieldType);
                    }
                }
            }

            private void AppendTypedGcFields(ImmutableArray<TypeGcFieldDraft>.Builder fields, int baseOffset, RuntimeType type)
            {
                if (type.IsReferenceType || type.Kind == RuntimeTypeKind.TypeParam)
                {
                    fields.Add(new TypeGcFieldDraft(baseOffset, RegisterGcRootKind.ObjectReference));
                    return;
                }
                if (type.Kind == RuntimeTypeKind.ByRef)
                {
                    fields.Add(new TypeGcFieldDraft(baseOffset, RegisterGcRootKind.InteriorPointer));
                    return;
                }
                if (type.Kind == RuntimeTypeKind.Pointer || !type.ContainsGcPointers)
                    return;

                for (int i = 0; i < type.InstanceFields.Length; i++)
                {
                    RuntimeField field = type.InstanceFields[i];
                    if (field.IsStatic)
                        continue;
                    int repeat = type.InlineArrayLength > 0 && ReferenceEquals(field, type.InlineArrayElementField)
                        ? type.InlineArrayLength
                        : 1;
                    int elementSize = Math.Max(1, field.FieldType.SizeOf);
                    for (int element = 0; element < repeat; element++)
                        AppendTypedGcFields(fields, checked(baseOffset + field.Offset + element * elementSize), field.FieldType);
                }
            }

            private SafePointDraft AddSafePoint(
                string methodLabel,
                string returnLabel,
                CodeRegionDraft region,
                ImmutableArray<SafePointRootDraft> roots,
                int stackAdjustment = 0)
            {
                var draft = new SafePointDraft(
                    CreateLocalLabel(methodLabel + "_gc_safe_point"),
                    returnLabel,
                    region,
                    roots,
                    stackAdjustment);
                _safePoints.Add(draft);
                return draft;
            }

            private static int ToRuntimeRootKind(RegisterGcRootKind kind)
                => kind == RegisterGcRootKind.ObjectReference ? 0 : 1;

            private static ImmutableArray<RuntimeType> CollectImplementedInterfaces(RuntimeType type)
            {
                var result = ImmutableArray.CreateBuilder<RuntimeType>();
                var seen = new HashSet<int>();

                void AddInterface(RuntimeType interfaceType)
                {
                    if (interfaceType.Kind == RuntimeTypeKind.TypeParam || !seen.Add(interfaceType.TypeId))
                        return;

                    result.Add(interfaceType);
                    for (int i = 0; i < interfaceType.Interfaces.Length; i++)
                        AddInterface(interfaceType.Interfaces[i]);
                }

                for (RuntimeType? current = type; current is not null; current = current.BaseType)
                {
                    for (int i = 0; i < current.Interfaces.Length; i++)
                        AddInterface(current.Interfaces[i]);
                }

                return result.ToImmutable();
            }

            private string GetStaticExceptionObjectLabel(string @namespace, string name)
            {
                if (_program.TypeSystem == null)
                    throw new InvalidOperationException("Code generation requires a runtime type system for exception metadata.");

                RuntimeType? type = null;
                RuntimeType[] knownTypes = _program.TypeSystem.SnapshotKnownTypes();
                for (int i = 0; i < knownTypes.Length; i++)
                {
                    RuntimeType candidate = knownTypes[i];
                    if (candidate.Namespace == @namespace &&
                        candidate.Name == name)
                    {
                        type = candidate;
                        break;
                    }
                }

                if (type is null)
                    throw new TypeLoadException($"Runtime type '{@namespace}.{name}' is required by x86 exception lowering.");
                if (_staticExceptionsByTypeId.TryGetValue(type.TypeId, out StaticExceptionDraft? existing))
                    return existing.ObjectLabel;

                var draft = new StaticExceptionDraft(
                    type,
                    CreateLocalLabel("static_exception_" + name),
                    GetTypeDescriptorLabel(type));
                _staticExceptionsByTypeId.Add(type.TypeId, draft);
                _staticExceptions.Add(draft);
                return draft.ObjectLabel;
            }

            private void EmitExceptionMetadata()
            {
                int pointerSize = _target.PointerSize;
                for (int i = 0; i < _ehMethods.Count; i++)
                {
                    EhMethodDraft method = _ehMethods[i];
                    int clausesOffset = _rodata.Align(pointerSize);
                    AddDataSymbol(method.ClausesLabel, clausesOffset, checked(method.Clauses.Length * pointerSize * 10));
                    for (int c = 0; c < method.Clauses.Length; c++)
                    {
                        EhClauseDraft clause = method.Clauses[c];
                        if (clause.TryStartLabel is null || clause.TryEndLabel is null || clause.HandlerLabel is null)
                            throw new InvalidOperationException($"x86 EH native ranges were not bound for {method.InfoLabel}.");

                        _rodata.EmitPointer(clause.Kind);
                        _rodata.EmitPointerRelocation(clause.TryStartLabel);
                        _rodata.EmitPointerRelocation(clause.TryEndLabel);
                        _rodata.EmitPointerRelocation(clause.HandlerLabel);
                        if ((clause.CatchTypeLabel ?? clause.FilterLabel) is string typeOrFilter)
                            _rodata.EmitPointerRelocation(typeOrFilter);
                        else
                            _rodata.EmitPointer(0);
                        _rodata.EmitPointer(clause.Region.TryStartPc);
                        _rodata.EmitPointer(clause.Region.TryEndPc);
                        _rodata.EmitPointer(clause.Region.HandlerStartPc);
                        _rodata.EmitPointer(clause.Region.HandlerEndPc);
                        _rodata.EmitPointer(clause.Region.SourceHandlerIndex);
                    }

                    int infoOffset = _rodata.Align(pointerSize);
                    AddDataSymbol(method.InfoLabel, infoOffset, pointerSize * 2);
                    _rodata.EmitPointer(method.Clauses.Length);
                    _rodata.EmitPointerRelocation(method.ClausesLabel);
                }
            }

            private string EmitCodeRegions()
            {
                int pointerSize = _target.PointerSize;
                for (int i = 0; i < _regions.Count; i++)
                {
                    CodeRegionDraft region = _regions[i];
                    if (region.Saved.Length == 0)
                        continue;
                    region.SavedLabel = CreateLocalLabel(region.DescriptorLabel + "_saved");
                    int offset = _rodata.Align(pointerSize);
                    AddDataSymbol(region.SavedLabel, offset, checked(region.Saved.Length * pointerSize * 3));
                    for (int r = 0; r < region.Saved.Length; r++)
                    {
                        _rodata.EmitPointer(region.Saved[r].Index);
                        _rodata.EmitPointer(region.Saved[r].Offset);
                        _rodata.EmitPointer(region.Saved[r].Size);
                    }
                }

                string table = CreateLocalLabel("code_regions");
                int tableOffset = _rodata.Align(pointerSize);
                AddDataSymbol(table, tableOffset, Math.Max(pointerSize, checked(_regions.Count * pointerSize * 10)));
                if (_regions.Count == 0)
                    _rodata.EmitPointer(0);
                for (int i = 0; i < _regions.Count; i++)
                {
                    CodeRegionDraft region = _regions[i];
                    if (region.StartLabel is null || region.EndLabel is null)
                        throw new InvalidOperationException($"x86 code region {region.DescriptorLabel} was not closed.");
                    AddDataSymbol(region.DescriptorLabel, _rodata.ByteLength, pointerSize * 10);
                    _rodata.EmitPointerRelocation(region.StartLabel);
                    _rodata.EmitPointerRelocation(region.EndLabel);
                    _rodata.EmitPointer(region.Kind);
                    _rodata.EmitPointer(region.FrameSize);
                    _rodata.EmitPointer(region.FramePointerOffset);
                    _rodata.EmitPointer(region.ReturnAddressOffset);
                    _rodata.EmitPointer(region.Saved.Length);
                    if (region.SavedLabel is null)
                        _rodata.EmitPointer(0);
                    else
                        _rodata.EmitPointerRelocation(region.SavedLabel);
                    if (region.EhInfoLabel is null)
                        _rodata.EmitPointer(0);
                    else
                        _rodata.EmitPointerRelocation(region.EhInfoLabel);
                    _rodata.EmitPointer(region.Clause);
                }

                return table;
            }

            private RuntimeMetadataLabels EmitRuntimeMetadata()
            {
                EmitExceptionMetadata();
                string regionTable = EmitCodeRegions();
                TypeDescriptorDraft[] descriptors = _typeDescriptors.Values.OrderBy(static d => d.Type.TypeId).ToArray();

                for (int i = 0; i < descriptors.Length; i++)
                {
                    TypeDescriptorDraft descriptor = descriptors[i];
                    if (descriptor.Fields.Length != 0)
                    {
                        descriptor.FieldsLabel = CreateLocalLabel(descriptor.Label + "_gc_fields");
                        int offset = _rodata.Align(_target.PointerSize);
                        AddDataSymbol(descriptor.FieldsLabel, offset, checked(descriptor.Fields.Length * _target.PointerSize * 2));
                        for (int f = 0; f < descriptor.Fields.Length; f++)
                        {
                            _rodata.EmitPointer(descriptor.Fields[f].Offset);
                            _rodata.EmitPointer(ToRuntimeRootKind(descriptor.Fields[f].Kind));
                        }
                    }

                    if (descriptor.ComponentFields.Length != 0)
                    {
                        descriptor.ComponentFieldsLabel = CreateLocalLabel(descriptor.Label + "_gc_component_fields");
                        int offset = _rodata.Align(_target.PointerSize);
                        AddDataSymbol(descriptor.ComponentFieldsLabel, offset, checked(descriptor.ComponentFields.Length * _target.PointerSize * 2));
                        for (int f = 0; f < descriptor.ComponentFields.Length; f++)
                        {
                            _rodata.EmitPointer(descriptor.ComponentFields[f].Offset);
                            _rodata.EmitPointer(ToRuntimeRootKind(descriptor.ComponentFields[f].Kind));
                        }
                    }
                }

                for (int i = 0; i < descriptors.Length; i++)
                {
                    TypeDescriptorDraft descriptor = descriptors[i];
                    string? variantCastTargetsLabel = null;
                    if (descriptor.VariantCastTargets.Length != 0)
                    {
                        variantCastTargetsLabel = CreateLocalLabel(descriptor.Label + "_variant_cast_targets");
                        AddDataSymbol(
                            variantCastTargetsLabel,
                            _rodata.Align(_target.PointerSize),
                            checked((descriptor.VariantCastTargets.Length + 1) * _target.PointerSize));
                        foreach (RuntimeType castTarget in descriptor.VariantCastTargets)
                            _rodata.EmitPointerOrNull(GetTypeDescriptorLabel(castTarget));
                        _rodata.EmitPointerOrNull(null);
                    }

                    EmitMethodTable(
                        descriptor.Type,
                        descriptor.Label,
                        variantCastTargetsLabel,
                        descriptor.RelatedTypeLabel,
                        descriptor.Fields.Length != 0 || descriptor.ComponentFields.Length != 0,
                        descriptor.VTableTargets,
                        descriptor.Interfaces);
                }

                foreach ((RuntimeType definition, string label) in _genericDefinitions.Values)
                    EmitMethodTable(definition, label, null, null, hasPointers: false, ImmutableArray<string>.Empty, ImmutableArray<RuntimeType>.Empty);

                for (int i = 0; i < _interfaceDispatchCells.Count; i++)
                {
                    InterfaceDispatchCellDraft cell = _interfaceDispatchCells[i];
                    int offset = _rodata.Align(_target.PointerSize);
                    AddDataSymbol(
                        cell.Label,
                        offset,
                        checked((1 + cell.Entries.Length * 2) * _target.PointerSize));
                    _rodata.EmitPointer(cell.Entries.Length);
                    for (int entry = 0; entry < cell.Entries.Length; entry++)
                    {
                        _rodata.EmitPointerRelocation(cell.Entries[entry].ReceiverTypeLabel);
                        _rodata.EmitPointerRelocation(cell.Entries[entry].TargetLabel);
                    }
                }

                string typeInfoTable = CreateLocalLabel("gc_type_infos");
                int typeInfoOffset = _rodata.Align(_target.PointerSize);
                int typeInfoSize = descriptors.Length == 0
                    ? _target.PointerSize
                    : checked(descriptors.Length * _target.PointerSize * 6);
                AddDataSymbol(typeInfoTable, typeInfoOffset, typeInfoSize);
                if (descriptors.Length == 0)
                {
                    _rodata.EmitPointer(0);
                }
                else
                {
                    for (int i = 0; i < descriptors.Length; i++)
                    {
                        TypeDescriptorDraft descriptor = descriptors[i];
                        _rodata.EmitPointerRelocation(descriptor.Label);
                        _rodata.EmitPointer(descriptor.Fields.Length);
                        if (descriptor.FieldsLabel is null)
                            _rodata.EmitPointer(0);
                        else
                            _rodata.EmitPointerRelocation(descriptor.FieldsLabel);
                        _rodata.EmitPointer(descriptor.ComponentFields.Length);
                        if (descriptor.ComponentFieldsLabel is null)
                            _rodata.EmitPointer(0);
                        else
                            _rodata.EmitPointerRelocation(descriptor.ComponentFieldsLabel);
                        _rodata.EmitPointer(GetRuntimeTypeInfoKind(descriptor.Type));
                    }
                }

                foreach (StringLiteralDraft literal in _stringLiterals.Values)
                {
                    byte[] chars = Encoding.Unicode.GetBytes(literal.Text);
                    _rodata.Align(_target.PointerSize);
                    _rodata.EmitPointer(0);
                    int offset = _rodata.ByteLength;
                    int objectSize = checked(_target.StringFirstCharOffset + chars.Length + 2);
                    AddDataSymbol(literal.Label, offset, objectSize);
                    _rodata.EmitPointerRelocation(literal.TypeDescriptorLabel);
                    _rodata.EmitInt32(literal.Text.Length);
                    _rodata.EmitBytes(chars);
                    _rodata.EmitUInt16(0);
                }

                for (int i = 0; i < _staticExceptions.Count; i++)
                {
                    StaticExceptionDraft exception = _staticExceptions[i];
                    int objectSize = Math.Max(_target.PointerSize, exception.Type.InstanceSize);
                    _rodata.Align(_target.PointerSize);
                    _rodata.EmitPointer(0);
                    int offset = _rodata.ByteLength;
                    AddDataSymbol(exception.ObjectLabel, offset, objectSize);
                    _rodata.EmitPointerRelocation(exception.TypeDescriptorLabel);
                    if (objectSize > _target.PointerSize)
                        _rodata.EmitBytes(new byte[objectSize - _target.PointerSize]);
                }

                for (int i = 0; i < _safePoints.Count; i++)
                {
                    SafePointDraft safePoint = _safePoints[i];
                    if (safePoint.Roots.Length == 0)
                        continue;
                    safePoint.RootsLabel = CreateLocalLabel(safePoint.DescriptorLabel + "_roots");
                    int offset = _rodata.Align(_target.PointerSize);
                    AddDataSymbol(safePoint.RootsLabel, offset, checked(safePoint.Roots.Length * _target.PointerSize * 2));
                    for (int r = 0; r < safePoint.Roots.Length; r++)
                    {
                        _rodata.EmitPointer(safePoint.Roots[r].Offset);
                        _rodata.EmitPointer(ToRuntimeRootKind(safePoint.Roots[r].Kind) | safePoint.Roots[r].Flags);
                    }
                }

                string safePoints = CreateLocalLabel("gc_safe_points");
                int safePointOffset = _rodata.Align(_target.PointerSize);
                int safePointSize = _safePoints.Count == 0
                    ? _target.PointerSize
                    : checked(_safePoints.Count * _target.PointerSize * 5);
                AddDataSymbol(safePoints, safePointOffset, safePointSize);
                if (_safePoints.Count == 0)
                {
                    _rodata.EmitPointer(0);
                }
                else
                {
                    for (int i = 0; i < _safePoints.Count; i++)
                    {
                        SafePointDraft safePoint = _safePoints[i];
                        int recordOffset = _rodata.ByteLength;
                        AddDataSymbol(safePoint.DescriptorLabel, recordOffset, _target.PointerSize * 5);
                        _rodata.EmitPointerRelocation(safePoint.ReturnLabel);
                        _rodata.EmitPointerRelocation(safePoint.Region.DescriptorLabel);
                        _rodata.EmitPointer(safePoint.Roots.Length);
                        if (safePoint.RootsLabel is null)
                            _rodata.EmitPointer(0);
                        else
                            _rodata.EmitPointerRelocation(safePoint.RootsLabel);
                        _rodata.EmitPointer(safePoint.StackAdjustment);
                    }
                }

                string staticRoots = CreateLocalLabel("gc_static_roots");
                int staticRootOffset = _rodata.Align(_target.PointerSize);
                int staticRootSize = _staticRoots.Count == 0
                    ? _target.PointerSize
                    : checked(_staticRoots.Count * _target.PointerSize * 2);
                AddDataSymbol(staticRoots, staticRootOffset, staticRootSize);
                if (_staticRoots.Count == 0)
                {
                    _rodata.EmitPointer(0);
                }
                else
                {
                    for (int i = 0; i < _staticRoots.Count; i++)
                    {
                        StaticRootDraft root = _staticRoots[i];
                        _rodata.EmitPointerRelocation(root.StorageLabel, root.Offset);
                        _rodata.EmitPointer(ToRuntimeRootKind(root.Kind));
                    }
                }

                EmitThreadStaticMetadata();
                return new RuntimeMetadataLabels(safePoints, typeInfoTable, staticRoots, regionTable);
            }

            private void EmitMethodTable(
                RuntimeType type,
                string label,
                string? variantCastTargetsLabel,
                string? relatedTypeLabel,
                bool hasPointers,
                ImmutableArray<string> vtable,
                ImmutableArray<RuntimeType> interfaces)
            {
                // Starts with the type manager and the writable data, which no type has
                var relativePointers = new List<string?> { null, null };
                if (type.IsGenericTypeDefinition)
                {
                    if (_program.TypeSystem?.HasGenericVariance(type) == true)
                        relativePointers.Add(EmitGenericVariance(type, _program.TypeSystem));
                }
                else if (_program.TypeSystem?.GetFinalizer(type) is RuntimeMethod finalizer)
                {
                    relativePointers.Add(GetVirtualDispatchTargetLabel(finalizer));
                }
                if (type.GenericTypeDefinition is RuntimeType definition)
                {
                    relativePointers.Add(GetGenericDefinitionLabel(definition));
                    relativePointers.Add(GetGenericCompositionLabel(type.GenericTypeArguments));
                }
                foreach (RuntimeType parameter in RuntimeMethodTables.FunctionPointerParameters(type, _program.TypeSystem))
                    relativePointers.Add(GetTypeDescriptorLabel(parameter));

                // Only typeof leads to the names of a generic definition
                bool hasTypeInfo = !type.IsGenericTypeDefinition || _reflectedGenericDefinitions.Contains(type.TypeId);
                string? infoLabel = _runtimeTypeInfoStringType is null || !hasTypeInfo ? null : EmitRuntimeTypeInfo(type, _runtimeTypeInfoStringType);
                _rodata.Align(_target.PointerSize);
                _rodata.EmitPointerOrNull(variantCastTargetsLabel);
                _rodata.EmitPointerOrNull(infoLabel);
                AddDataSymbol(
                    label,
                    _rodata.ByteLength,
                    checked(RuntimeMethodTables.VTableOffset(_target) + (vtable.Length + interfaces.Length) * _target.PointerSize + relativePointers.Count * sizeof(int)));
                _rodata.EmitUInt32(RuntimeMethodTables.Flags(type, _program.TypeSystem, _target, hasPointers));
                _rodata.EmitUInt32(RuntimeMethodTables.BaseSize(type, _target));
                _rodata.EmitPointerOrNull(relatedTypeLabel);
                _rodata.EmitUInt16(checked((ushort)vtable.Length));
                _rodata.EmitUInt16(checked((ushort)interfaces.Length));
                _rodata.EmitUInt32(unchecked((uint)type.TypeId));
                foreach (string target in vtable)
                    _rodata.EmitPointerOrNull(target);
                foreach (RuntimeType implemented in interfaces)
                    _rodata.EmitPointerOrNull(GetTypeDescriptorLabel(implemented));
                foreach (string? target in relativePointers)
                    _rodata.EmitRelativePointer(target);
            }

            // The argument itself if there is one, otherwise a list that types with the same arguments share
            private string GetGenericCompositionLabel(RuntimeType[] arguments)
            {
                if (arguments.Length == 1)
                    return GetTypeDescriptorLabel(arguments[0]);

                string key = string.Join(',', Array.ConvertAll(arguments, static argument => argument.TypeId));
                if (_genericCompositionLabels.TryGetValue(key, out string? existing))
                    return existing;

                string label = CreateLocalLabel("generic_composition");
                _genericCompositionLabels.Add(key, label);
                AddDataSymbol(label, _rodata.Align(sizeof(int)), arguments.Length * sizeof(int));
                foreach (RuntimeType argument in arguments)
                    _rodata.EmitRelativePointer(GetTypeDescriptorLabel(argument));
                return label;
            }

            private string EmitGenericVariance(RuntimeType definition, RuntimeTypeSystem typeSystem)
            {
                var variance = new byte[definition.GenericParameterNames.Length];
                for (int i = 0; i < variance.Length; i++)
                    variance[i] = (byte)typeSystem.GetGenericVariance(definition, i);

                string label = CreateLocalLabel($"type_{definition.TypeId}_variance");
                AddDataSymbol(label, _rodata.ByteLength, variance.Length);
                _rodata.EmitBytes(variance);
                return label;
            }

            private static int GetRuntimeTypeInfoKind(RuntimeType type)
            {
                if (IsSystemStringType(type))
                    return 1;
                if (type.Kind == RuntimeTypeKind.Array)
                    return type.IsSzArray ? 2 : 3;
                if (type.Kind is RuntimeTypeKind.Pointer or RuntimeTypeKind.FunctionPointer or RuntimeTypeKind.ByRef)
                    return 4;
                return 0;
            }

            private const int UnwindContextRegistersOffset = 24;
            private const int UnwindContextSize = 24 + 64 * 8;

            private void EmitExceptionHelpers()
            {
                if (_machineTarget.Is32Bit)
                {
                    EmitFailFastHelper(X86Runtime.ThrowSymbol);
                    EmitFailFastHelper(X86Runtime.RethrowSymbol);
                    EmitFailFastHelper(X86Runtime.CallFuncletSymbol);
                    EmitFailFastHelper(X86Runtime.CallFuncletReturnSymbol);
                    EmitFailFastHelper(X86Runtime.CallFuncletReturnFalseSymbol);
                    EmitFailFastHelper(X86Runtime.ResumeSymbol);
                    return;
                }

                EmitThrowHelper(X86Runtime.ThrowSymbol);
                EmitThrowHelper(X86Runtime.RethrowSymbol);
                EmitCallFuncletHelper();
                EmitResumeHelper();
            }

            private void EmitFailFastHelper(string label)
            {
                if (!_usedLabels.Add(label))
                    throw new InvalidOperationException($"Duplicate x86 runtime helper symbol: {label}.");
                int start = _text.ByteLength;
                DefineLabel(label);
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(AbiArgumentRegister(0), _target.PointerSize), Imm(150)));
                EmitCall(ResolveExternalFunction(X86Runtime.FailFastSymbol));
                Emit(new X86Instruction(X86InstrKind.Ud2));
                AddHelperSymbol(label, start);
            }

            private void AddHelperSymbol(string label, int start)
                => _symbols.Add(new X86ObjectSymbol(
                    label,
                    TextSectionName,
                    start,
                    _text.ByteLength - start,
                    X86ObjectSymbolBinding.Global,
                    X86ObjectSymbolKind.Function));

            private void EmitThrowHelper(string label)
            {
                if (!_usedLabels.Add(label))
                    throw new InvalidOperationException($"Duplicate x86 runtime helper symbol: {label}.");
                bool windows = _target.OperatingSystem == OperatingSystemKind.Windows;
                int shadow = windows ? 32 : 0;
                int frameSize = AlignUp(shadow + UnwindContextSize + 8, 16) - 8;
                int context = shadow;
                int start = _text.ByteLength;
                DefineLabel(label);
                Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rsp, 8), Imm(frameSize)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 8), Mem(X86Register.Rsp, frameSize, 8)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(X86Register.Rsp, context, 8), Reg(X86Register.Rax, 8)));
                Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(X86Register.Rax, 8), Mem(X86Register.Rsp, frameSize + 8, 8)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(X86Register.Rsp, context + 8, 8), Reg(X86Register.Rax, 8)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(X86Register.Rsp, context + 16, 8), Reg(X86Register.Rbp, 8)));
                EmitUnwindRegisterTransfer(X86Register.Rsp, context, store: true);
                Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(AbiArgumentRegister(1), 8), Mem(X86Register.Rsp, context, 8)));
                EmitCall(ResolveExternalFunction(X86Runtime.DispatchExceptionSymbol));
                Emit(new X86Instruction(X86InstrKind.Ud2));
                AddHelperSymbol(label, start);
            }

            private void EmitUnwindRegisterTransfer(X86Register context, int contextOffset, bool store)
            {
                ImmutableArray<X86Register> registers = UnwindRegisters();
                for (int i = 0; i < registers.Length; i++)
                {
                    X86Register register = registers[i];
                    bool vector = register >= X86Register.Xmm0;
                    int size = vector ? 16 : 8;
                    X86Operand memory = Mem(context, contextOffset + UnwindContextRegistersOffset + UnwindRegisterIndex(register) * 8, size);
                    Emit(store
                        ? X86Instruction.Binary(vector ? X86InstrKind.Movdqu : X86InstrKind.Mov, memory, Reg(register, size))
                        : X86Instruction.Binary(vector ? X86InstrKind.Movdqu : X86InstrKind.Mov, Reg(register, size), memory));
                }
            }

            // The context pointer sits at the funclet's call frame address, where stack walkers look for it
            private void EmitCallFuncletHelper()
            {
                string label = X86Runtime.CallFuncletSymbol;
                string returnLabel = X86Runtime.CallFuncletReturnSymbol;
                string returnFalseLabel = X86Runtime.CallFuncletReturnFalseSymbol;
                if (!_usedLabels.Add(label) || !_usedLabels.Add(returnLabel) || !_usedLabels.Add(returnFalseLabel))
                    throw new InvalidOperationException($"Duplicate x86 runtime helper symbol: {label}.");
                bool windows = _target.OperatingSystem == OperatingSystemKind.Windows;
                X86Register[] saved = windows
                    ? new[] { X86Register.Rbp, X86Register.Rbx, X86Register.Rsi, X86Register.Rdi, X86Register.R12, X86Register.R13, X86Register.R14, X86Register.R15 }
                    : new[] { X86Register.Rbp, X86Register.Rbx, X86Register.R12, X86Register.R13, X86Register.R14, X86Register.R15 };
                int vectorSaveSize = windows ? 160 : 0;
                X86Register handler = AbiArgumentRegister(0);
                X86Register context = AbiArgumentRegister(1);
                X86Register exception = AbiArgumentRegister(2);

                int start = _text.ByteLength;
                DefineLabel(label);
                for (int i = 0; i < saved.Length; i++)
                    Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(saved[i], 8)));
                if (vectorSaveSize != 0)
                {
                    Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rsp, 8), Imm(vectorSaveSize)));
                    for (int i = 0; i < 10; i++)
                        Emit(X86Instruction.Binary(X86InstrKind.Movdqu, Mem(X86Register.Rsp, i * 16, 16), Reg((X86Register)((int)X86Register.Xmm6 + i), 16)));
                }

                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 8), Reg(handler, 8)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(AbiArgumentRegister(0), 8), Reg(exception, 8)));
                Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(context, 8)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rbp, 8), Mem(context, 16, 8)));
                EmitUnwindRegisterTransfer(context, 0, store: false);
                Emit(X86Instruction.Branch(X86InstrKind.Call, Reg(X86Register.Rax, 8)));
                int returnStart = _text.ByteLength;
                DefineLabel(returnLabel);
                Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rsp, 8), Imm(8)));
                if (vectorSaveSize != 0)
                {
                    for (int i = 0; i < 10; i++)
                        Emit(X86Instruction.Binary(X86InstrKind.Movdqu, Reg((X86Register)((int)X86Register.Xmm6 + i), 16), Mem(X86Register.Rsp, i * 16, 16)));
                    Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rsp, 8), Imm(vectorSaveSize)));
                }
                for (int i = saved.Length - 1; i >= 0; i--)
                    Emit(X86Instruction.Unary(X86InstrKind.Pop, Reg(saved[i], 8)));
                Emit(X86Instruction.Ret());
                AddHelperSymbol(label, start);
                AddHelperSymbol(returnLabel, returnStart);

                int returnFalseStart = _text.ByteLength;
                DefineLabel(returnFalseLabel);
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 4)));
                Emit(X86Instruction.Branch(X86InstrKind.Jmp, X86Operand.SymbolOperand(returnLabel, 4, X86ObjectRelocationKind.Relative32)));
                AddHelperSymbol(returnFalseLabel, returnFalseStart);
            }

            private void EmitResumeHelper()
            {
                string label = X86Runtime.ResumeSymbol;
                if (!_usedLabels.Add(label))
                    throw new InvalidOperationException($"Duplicate x86 runtime helper symbol: {label}.");
                X86Register context = AbiArgumentRegister(0);
                X86Register target = AbiArgumentRegister(1);
                int start = _text.ByteLength;
                DefineLabel(label);
                EmitUnwindRegisterTransfer(context, 0, store: false);
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rbp, 8), Mem(context, 16, 8)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rsp, 8), Mem(context, 8, 8)));
                Emit(X86Instruction.Branch(X86InstrKind.Jmp, Reg(target, 8)));
                AddHelperSymbol(label, start);
            }

            private X86Register AbiArgumentRegister(int index)
            {
                if (_machineTarget.Is32Bit)
                {
                    return index switch
                    {
                        0 => X86Register.Rcx,
                        1 => X86Register.Rdx,
                        _ => throw new ArgumentOutOfRangeException(nameof(index)),
                    };
                }

                if (_target.OperatingSystem == OperatingSystemKind.Windows)
                {
                    return index switch
                    {
                        0 => X86Register.Rcx,
                        1 => X86Register.Rdx,
                        2 => X86Register.R8,
                        3 => X86Register.R9,
                        _ => throw new ArgumentOutOfRangeException(nameof(index)),
                    };
                }

                return index switch
                {
                    0 => X86Register.Rdi,
                    1 => X86Register.Rsi,
                    2 => X86Register.Rdx,
                    3 => X86Register.Rcx,
                    4 => X86Register.R8,
                    5 => X86Register.R9,
                    _ => throw new ArgumentOutOfRangeException(nameof(index)),
                };
            }

            private string EmitStartup(
                GenTreeMethod entryMethod,
                string entryMethodLabel,
                string safePointTableLabel,
                int safePointCount,
                string typeInfoTableLabel,
                int typeInfoCount,
                string staticRootTableLabel,
                int staticRootCount,
                string regionTableLabel,
                int regionCount,
                RuntimeMethod? entryTypeInitializer)
            {
                RuntimeMethod runtimeMethod = entryMethod.RuntimeMethod;
                if (!runtimeMethod.IsStatic)
                    throw new NotSupportedException("x86 startup requires a static entry method.");
                if (runtimeMethod.ParameterTypes.Length > 1 ||
                    (runtimeMethod.ParameterTypes.Length == 1 && !IsStringArray(runtimeMethod.ParameterTypes[0])))
                {
                    throw new NotSupportedException("x86 startup supports parameterless or string[] entry methods.");
                }
                if (!IsVoid(runtimeMethod.ReturnType) && !IsIntegerEntryReturn(runtimeMethod.ReturnType))
                    throw new NotSupportedException("x86 startup supports void or integer entry returns.");

                string label = CreateUniqueGlobalLabel("_start");
                int start = _text.ByteLength;
                _text.DefineLabel(label);
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rbp, 4), Reg(X86Register.Rbp, 4)));

                string initialize = ResolveExternalFunction(X86Runtime.InitializeSymbol);
                if (_machineTarget.Is32Bit)
                {
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rsi, 4), Reg(X86Register.Rsp, 4)));
                    Emit(X86Instruction.Binary(X86InstrKind.And, Reg(X86Register.Rsp, 4), Imm(-16)));
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rcx, 4), Reg(X86Register.Rsi, 4)));
                    EmitLea(X86Register.Rdx, safePointTableLabel);
                    Emit(X86Instruction.Unary(X86InstrKind.Push, Imm(regionCount)));
                    EmitLea(X86Register.Rax, regionTableLabel);
                    Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(X86Register.Rax, 4)));
                    Emit(X86Instruction.Unary(X86InstrKind.Push, Imm(staticRootCount)));
                    EmitLea(X86Register.Rax, staticRootTableLabel);
                    Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(X86Register.Rax, 4)));
                    Emit(X86Instruction.Unary(X86InstrKind.Push, Imm(typeInfoCount)));
                    EmitLea(X86Register.Rax, typeInfoTableLabel);
                    Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(X86Register.Rax, 4)));
                    Emit(X86Instruction.Unary(X86InstrKind.Push, Imm(safePointCount)));
                    EmitCall(initialize);
                    Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rsp, 4), Imm(28)));

                    if (entryTypeInitializer is not null)
                        EmitCall(GetTypeInitializationThunkLabel(entryTypeInitializer.DeclaringType));

                    if (runtimeMethod.ParameterTypes.Length == 1)
                        Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rcx, 4), Reg(X86Register.Rcx, 4)));
                    EmitCall(entryMethodLabel);
                    EmitForegroundWait();
                    if (IsVoid(runtimeMethod.ReturnType))
                        Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 4)));

                    if (_target.OperatingSystem == OperatingSystemKind.Windows)
                    {
                        string exitImport = ResolveExternalObject("__imp_ExitProcess");
                        Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(X86Register.Rax, 4)));
                        Emit(X86Instruction.Branch(X86InstrKind.Call, SymbolMemory(exitImport, size: 4)));
                    }
                    else
                    {
                        Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rbx, 4), Reg(X86Register.Rax, 4)));
                        Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 4), Imm(1)));
                        Emit(X86Instruction.Raw(new byte[] { 0xcd, 0x80 }));
                    }
                    Emit(new X86Instruction(X86InstrKind.Ud2));
                }
                else if (_target.OperatingSystem == OperatingSystemKind.Windows)
                {
                    string exitImport = ResolveExternalObject("__imp_ExitProcess");
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.R12, 8), Reg(X86Register.Rsp, 8)));
                    Emit(X86Instruction.Binary(X86InstrKind.And, Reg(X86Register.Rsp, 8), Imm(-16)));
                    Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rsp, 8), Imm(80)));
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rcx, 8), Reg(X86Register.R12, 8)));
                    EmitLea(X86Register.Rdx, safePointTableLabel);
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.R8, 8), Imm(safePointCount)));
                    EmitLea(X86Register.R9, typeInfoTableLabel);
                    EmitStoreImmediate(X86Register.Rsp, 32, typeInfoCount, 8);
                    EmitLea(X86Register.Rax, staticRootTableLabel);
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(X86Register.Rsp, 40, 8), Reg(X86Register.Rax, 8)));
                    EmitStoreImmediate(X86Register.Rsp, 48, staticRootCount, 8);
                    EmitLea(X86Register.Rax, regionTableLabel);
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(X86Register.Rsp, 56, 8), Reg(X86Register.Rax, 8)));
                    EmitStoreImmediate(X86Register.Rsp, 64, regionCount, 8);
                    EmitCall(initialize);
                    Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rsp, 8), Imm(80)));

                    if (entryTypeInitializer is not null)
                    {
                        Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rsp, 8), Imm(32)));
                        EmitCall(GetTypeInitializationThunkLabel(entryTypeInitializer.DeclaringType));
                        Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rsp, 8), Imm(32)));
                    }

                    Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rsp, 8), Imm(32)));
                    if (runtimeMethod.ParameterTypes.Length == 1)
                        Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rcx, 4), Reg(X86Register.Rcx, 4)));
                    EmitCall(entryMethodLabel);
                    EmitForegroundWait();
                    Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rsp, 8), Imm(32)));
                    if (IsVoid(runtimeMethod.ReturnType))
                        Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 4)));
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rcx, 4), Reg(X86Register.Rax, 4)));
                    Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rsp, 8), Imm(32)));
                    Emit(X86Instruction.Branch(X86InstrKind.Call, SymbolMemory(exitImport, size: 8)));
                    Emit(new X86Instruction(X86InstrKind.Ud2));
                }
                else
                {
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.R12, 8), Reg(X86Register.Rsp, 8)));
                    Emit(X86Instruction.Binary(X86InstrKind.And, Reg(X86Register.Rsp, 8), Imm(-16)));
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rdi, 8), Reg(X86Register.R12, 8)));
                    EmitLea(X86Register.Rsi, safePointTableLabel);
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rdx, 8), Imm(safePointCount)));
                    EmitLea(X86Register.Rcx, typeInfoTableLabel);
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.R8, 8), Imm(typeInfoCount)));
                    EmitLea(X86Register.R9, staticRootTableLabel);
                    Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rsp, 8), Imm(32)));
                    EmitStoreImmediate(X86Register.Rsp, 0, staticRootCount, 8);
                    EmitLea(X86Register.Rax, regionTableLabel);
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(X86Register.Rsp, 8, 8), Reg(X86Register.Rax, 8)));
                    EmitStoreImmediate(X86Register.Rsp, 16, regionCount, 8);
                    EmitCall(initialize);
                    Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rsp, 8), Imm(32)));
                    if (entryTypeInitializer is not null)
                        EmitCall(GetTypeInitializationThunkLabel(entryTypeInitializer.DeclaringType));
                    if (runtimeMethod.ParameterTypes.Length == 1)
                        Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rdi, 4), Reg(X86Register.Rdi, 4)));
                    EmitCall(entryMethodLabel);
                    EmitForegroundWait();
                    if (IsVoid(runtimeMethod.ReturnType))
                        Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 4)));
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rdi, 4), Reg(X86Register.Rax, 4)));
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 4), Imm(231)));
                    Emit(new X86Instruction(X86InstrKind.Syscall));
                    Emit(new X86Instruction(X86InstrKind.Ud2));
                }

                _symbols.Add(new X86ObjectSymbol(
                    label,
                    TextSectionName,
                    start,
                    _text.ByteLength - start,
                    X86ObjectSymbolBinding.Global,
                    X86ObjectSymbolKind.Function));
                return label;
            }

            private void EmitForegroundWait()
            {
                RuntimeMethod? wait = _program.ThreadExitMethod;
                if (wait is null)
                    return;
                int offset = RegisterInfo.IsWindowsX64(_target) ? 32 : 0;
                int size = offset + 16;
                Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rsp, _target.PointerSize), Imm(size)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(X86Register.Rsp, offset, _target.PointerSize), Reg(X86Register.Rax, _target.PointerSize)));
                EmitCall(ResolveMethodLabel(wait));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, _target.PointerSize), Mem(X86Register.Rsp, offset, _target.PointerSize)));
                Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rsp, _target.PointerSize), Imm(size)));
            }

            public void Emit(X86Instruction instruction)
                => _text.Emit(instruction);

            public void DefineLabel(string label)
                => _text.DefineLabel(label);

            public void EmitCall(string symbol)
                => Emit(X86Instruction.Branch(
                    X86InstrKind.Call,
                    X86Operand.SymbolOperand(symbol, 4, X86ObjectRelocationKind.Relative32)));

            public X86Operand SymbolMemory(string symbol, long addend = 0, int size = 0)
            {
                int operandSize = size == 0 ? _target.PointerSize : size;
                return _machineTarget.Is64Bit
                    ? X86Operand.RipRelative(symbol, addend, operandSize)
                    : X86Operand.Memory(X86Register.Invalid, 0, operandSize, symbol: symbol, relocationKind: X86ObjectRelocationKind.Absolute32, addend: addend);
            }

            public void EmitLea(X86Register destination, string symbol, long addend = 0)
                => Emit(X86Instruction.Binary(
                    X86InstrKind.Lea,
                    Reg(destination, _target.PointerSize),
                    SymbolMemory(symbol, addend, _target.PointerSize)));

            private void EmitStoreImmediate(X86Register baseRegister, int offset, long value, int size)
            {
                if (value >= int.MinValue && value <= int.MaxValue)
                {
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(baseRegister, offset, size), Imm(value)));
                    return;
                }
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, size), Imm(value)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(baseRegister, offset, size), Reg(X86Register.Rax, size)));
            }

            public string CreateLocalLabel(string prefix)
            {
                string baseName = ".L" + SanitizeSymbolName(prefix);
                string candidate;
                do
                {
                    candidate = baseName + "_" + (++_nextLocalLabel).ToString();
                }
                while (!_usedLabels.Add(candidate));
                return candidate;
            }

            private string CreateUniqueGlobalLabel(string name)
            {
                string baseName = SanitizeSymbolName(name);
                if (baseName.Length == 0)
                    baseName = "symbol";
                string candidate = baseName;
                int suffix = 0;
                while (!_usedLabels.Add(candidate))
                    candidate = baseName + "_" + (++suffix).ToString();
                return candidate;
            }

            private void AddDataSymbol(string label, int offset, int size)
                => AddDataSymbol(label, RodataSectionName, offset, size);

            private void AddDataSymbol(string label, string section, int offset, int size)
                => _symbols.Add(new X86ObjectSymbol(
                    label,
                    section,
                    offset,
                    size,
                    X86ObjectSymbolBinding.Local,
                    X86ObjectSymbolKind.Object));

            private static string FormatMethodSymbol(RuntimeMethod method)
            {
                var sb = new StringBuilder();
                sb.Append('M').Append(method.MethodId).Append('_');
                if (!string.IsNullOrEmpty(method.DeclaringType.Namespace))
                    sb.Append(method.DeclaringType.Namespace).Append('_');
                sb.Append(method.DeclaringType.Name).Append('_').Append(method.Name);
                return sb.ToString();
            }

            private static string SanitizeSymbolName(string value)
            {
                if (string.IsNullOrEmpty(value))
                    return string.Empty;
                var sb = new StringBuilder(value.Length);
                foreach (char c in value)
                    sb.Append(char.IsLetterOrDigit(c) || c is '_' or '$' or '.' ? c : '_');
                return sb.ToString();
            }

            private sealed partial class MethodEmitter
            {
                private readonly Generator _owner;
                private readonly GenTreeMethod _method;
                private readonly string _methodLabel;
                private readonly string[] _blockLabels;
                private readonly string[] _blockEndLabels;
                private readonly Dictionary<int, int> _nodePositions;
                private readonly Dictionary<(int Offset, int Length), string> _staticDataLabels =
                    new Dictionary<(int Offset, int Length), string>();
                private readonly EhMethodDraft? _ehMethod;
                private readonly FuncletPlan? _eh;
                private readonly CodeRegionDraft?[] _regions;
                private readonly List<GcPollStub> _gcPollStubs = new List<GcPollStub>();
                private readonly List<ThrowStub> _throwStubs = new List<ThrowStub>();
                private readonly Dictionary<string, string> _sharedThrowStubs = new Dictionary<string, string>(StringComparer.Ordinal);
                private HashSet<int>? _tryRangeBlocks;
                private int _nextBlockId = -1;
                private int _currentBlockId = -1;
                private bool _conditionalBranchTookFallthrough;
                private readonly bool _outgoingArgumentsFollowStackPointer;

                public MethodEmitter(Generator owner, GenTreeMethod method, string methodLabel)
                {
                    _owner = owner;
                    _method = method;
                    _methodLabel = methodLabel;
                    _nodePositions = BuildNodePositions(method);
                    _blockLabels = new string[method.Blocks.Length];
                    _blockEndLabels = new string[method.Blocks.Length];
                    for (int i = 0; i < method.Blocks.Length; i++)
                    {
                        _blockLabels[i] = owner.CreateLocalLabel(methodLabel + "_B" + i.ToString());
                        _blockEndLabels[i] = owner.CreateLocalLabel(methodLabel + "_B" + i.ToString() + "_end");
                    }
                    owner._ehMethodsByMethodId.TryGetValue(method.RuntimeMethod.MethodId, out _ehMethod);
                    _eh = _ehMethod?.Plan;
                    _regions = new CodeRegionDraft?[(_eh?.FuncletCount ?? 0) + 1];
                    _outgoingArgumentsFollowStackPointer = _eh is not null || MethodAllocatesOnStack(method);
                }

                private static bool MethodAllocatesOnStack(GenTreeMethod method)
                {
                    for (int i = 0; i < method.LinearNodes.Length; i++)
                    {
                        if (method.LinearNodes[i].TreeKind == GenTreeKind.StackAlloc)
                            return true;
                    }

                    return false;
                }

                private TargetInfo Target => _owner._target;

                public void Emit()
                {
                    ValidateMethodShape();
                    ImmutableArray<int> order = _method.LinearBlockOrder;
                    int funclet = 0;
                    BeginRegion(0, _methodLabel);
                    for (int i = 0; i < order.Length; i++)
                    {
                        int blockId = order[i];
                        int blockFunclet = FuncletIndexForBlock(blockId);
                        if (blockFunclet != funclet)
                        {
                            EndRegion(funclet);
                            funclet = blockFunclet;
                            string start = _owner.CreateLocalLabel(_methodLabel + "_funclet");
                            _owner.DefineLabel(start);
                            BeginRegion(funclet, start);
                        }

                        _nextBlockId = i + 1 < order.Length ? order[i + 1] : -1;
                        _currentBlockId = blockId;
                        _conditionalBranchTookFallthrough = false;
                        GenTreeBlock block = _method.Blocks[blockId];
                        int firstBodyNode = blockId == 0 ? GenTreeLirKinds.PrologPrefixLength(block.LinearNodes) : 0;
                        for (int n = 0; n < firstBodyNode; n++)
                            EmitNode(block.LinearNodes[n]);
                        _owner.DefineLabel(_blockLabels[blockId]);
                        for (int n = firstBodyNode; n < block.LinearNodes.Length; n++)
                            EmitNode(block.LinearNodes[n]);
                        EmitFallthroughFixup(blockId, _nextBlockId);
                        _owner.DefineLabel(_blockEndLabels[blockId]);
                    }
                    _currentBlockId = -1;
                    EndRegion(funclet);
                    EmitGcPollStubs();
                    EmitThrowStubs();
                    BindEhNativeRanges();
                    _nextBlockId = -1;
                }

                // Every stretch of one funclet's code gets its own entry; safe points name the first one
                private void BeginRegion(int funclet, string startLabel)
                {
                    StackFrameLayout frame = _method.StackFrame;
                    ImmutableArray<SavedRegisterDraft> saved = SavedRegisters();
                    string label = _owner.CreateLocalLabel(_methodLabel + "_region");
                    CodeRegionDraft region;
                    if (funclet != 0)
                    {
                        int funcletFrameSize = FuncletFrameSize;
                        region = new CodeRegionDraft(
                            label,
                            _eh!.IsFilterFunclet(funclet) ? RuntimeRegionKind.Filter : RuntimeRegionKind.Funclet,
                            funcletFrameSize + Target.PointerSize,
                            framePointerOffset: 0,
                            returnAddressOffset: funcletFrameSize,
                            saved,
                            _ehMethod!.InfoLabel,
                            _eh!.ClauseForFunclet(funclet));
                    }
                    else if (frame.UsesFramePointer)
                    {
                        if (!frame.TryGetCalleeSavedSlot(RegisterInfo.FramePointer(Target), out StackFrameSlot savedFramePointer))
                            throw new InvalidOperationException($"Method M{_method.RuntimeMethod.MethodId} has no saved frame-pointer slot.");
                        region = new CodeRegionDraft(
                            label,
                            RuntimeRegionKind.Frame,
                            frame.FrameSize + Target.PointerSize,
                            savedFramePointer.Offset,
                            frame.FrameSize,
                            saved,
                            _ehMethod?.InfoLabel,
                            clause: -1);
                    }
                    else
                    {
                        region = new CodeRegionDraft(
                            label,
                            RuntimeRegionKind.Frameless,
                            frame.FrameSize + Target.PointerSize,
                            framePointerOffset: 0,
                            frame.FrameSize,
                            saved,
                            _ehMethod?.InfoLabel,
                            clause: -1);
                    }

                    _regions[funclet] ??= region;
                    _owner.BeginRegion(region, startLabel);
                    _openRegion = region;
                }

                private CodeRegionDraft? _openRegion;

                private void EndRegion(int funclet)
                {
                    _owner.EndRegion(_openRegion ?? throw new InvalidOperationException("No code region is open."));
                    _openRegion = null;
                }

                private CodeRegionDraft RegionForFunclet(int funclet)
                    => _regions[funclet] ?? throw new InvalidOperationException($"Funclet {funclet} of M{_method.RuntimeMethod.MethodId} has no emitted code.");

                private ImmutableArray<SavedRegisterDraft> SavedRegisters()
                {
                    var saved = ImmutableArray.CreateBuilder<SavedRegisterDraft>();
                    foreach (StackFrameSlot slot in FuncletSavedSlots())
                    {
                        X86Register register = ToX86Register(slot.SavedRegister, Target);
                        int size = MachineRegisters.GetClass(slot.SavedRegister) == RegisterClass.Float ? 16 : Target.PointerSize;
                        saved.Add(new SavedRegisterDraft(_owner.UnwindRegisterIndex(register), slot.Offset, size));
                    }
                    return saved.ToImmutable();
                }

                private IEnumerable<StackFrameSlot> FuncletSavedSlots()
                {
                    foreach (StackFrameSlot slot in _method.StackFrame.CalleeSavedSlots)
                    {
                        if (slot.Kind == StackFrameSlotKind.ReturnAddress || slot.SavedRegister == RegisterInfo.FramePointer(Target))
                            continue;
                        yield return slot;
                    }
                }

                // Funclets reuse the root frame's callee-save layout, keeping the stack aligned past the return address
                private int FuncletFrameSize
                    => AlignUp(
                        checked(_method.StackFrame.CalleeSaveAreaOffset + _method.StackFrame.CalleeSaveAreaSize + Target.PointerSize),
                        Target.CallFrameAlignment) - Target.PointerSize;

                private void EmitFuncletProlog(GenTree node)
                {
                    int funclet = FuncletOf(node);
                    StackFrameLayout frame = _method.StackFrame;
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rsp, 8), Imm(FuncletFrameSize)));
                    foreach (StackFrameSlot slot in FuncletSavedSlots())
                        EmitCalleeSavedTransfer(slot, store: true);
                    if (_eh!.IsCatchFunclet(funclet))
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Mem(X86Register.Rbp, frame.FuncletExceptionSlotOffset(funclet, Target.PointerSize), 8),
                            Reg(RuntimeArgumentRegister(0), 8)));
                    }
                }

                private void EmitFuncletReturn()
                {
                    foreach (StackFrameSlot slot in FuncletSavedSlots())
                        EmitCalleeSavedTransfer(slot, store: false);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rsp, 8), Imm(FuncletFrameSize)));
                    _owner.Emit(X86Instruction.Ret());
                }

                private void EmitCalleeSavedTransfer(StackFrameSlot slot, bool store)
                {
                    X86Register register = ToX86Register(slot.SavedRegister, Target);
                    bool vector = MachineRegisters.GetClass(slot.SavedRegister) == RegisterClass.Float;
                    int size = vector ? 16 : Target.PointerSize;
                    X86InstrKind kind = vector ? X86InstrKind.Movdqu : X86InstrKind.Mov;
                    _owner.Emit(store
                        ? X86Instruction.Binary(kind, Mem(X86Register.Rsp, slot.Offset, size), Reg(register, size))
                        : X86Instruction.Binary(kind, Reg(register, size), Mem(X86Register.Rsp, slot.Offset, size)));
                }

                private void ValidateMethodShape()
                {
                    if (Target.Is32Bit)
                    {
                        if (_ehMethod is not null)
                            throw new NotSupportedException($"Exception handling is not supported by the minimal i386 backend for method M{_method.RuntimeMethod.MethodId} '{_method.RuntimeMethod.Name}'.");

                        for (int i = 0; i < _method.LinearNodes.Length; i++)
                        {
                            GenTree node = _method.LinearNodes[i];
                            if (ValueStackKind(node) == GenStackKind.I8 || node.TreeKind == GenTreeKind.ConstI8)
                                throw Unsupported(node, "64-bit integer values are not supported by the minimal i386 backend");
                            if (node.TreeKind is GenTreeKind.NewDelegate or GenTreeKind.DelegateInvoke or GenTreeKind.DelegateCombine or GenTreeKind.DelegateRemove)
                                throw Unsupported(node, "delegates are not supported by the minimal i386 backend");
                            if (node.TreeKind is GenTreeKind.NewArray or GenTreeKind.ArrayLength or GenTreeKind.ArrayElement or GenTreeKind.ArrayElementAddr or GenTreeKind.StoreArrayElement or GenTreeKind.ArrayDataRef)
                                throw Unsupported(node, "managed arrays are not supported by the minimal i386 backend");
                            if (node.TreeKind is GenTreeKind.CastClass or GenTreeKind.IsInst or GenTreeKind.Box or GenTreeKind.UnboxAny)
                                throw Unsupported(node, "runtime type operations are not supported by the minimal i386 backend");
                        }
                    }

                    if (!MethodHasGcSafePoint())
                        return;
                    if (!_method.StackFrame.UsesFramePointer)
                    {
                        throw new InvalidOperationException(
                            $"Method M{_method.RuntimeMethod.MethodId} '{_method.RuntimeMethod.Name}' must use a frame pointer for precise GC stack walking.");
                    }
                    if (!_method.StackFrame.TryGetCalleeSavedSlot(RegisterInfo.FramePointer(Target), out _))
                    {
                        throw new InvalidOperationException(
                            $"Method M{_method.RuntimeMethod.MethodId} '{_method.RuntimeMethod.Name}' has no saved frame-pointer slot for precise GC stack walking.");
                    }
                }

                private bool MethodHasGcSafePoint()
                {
                    for (int i = 0; i < _method.LinearNodes.Length; i++)
                    {
                        GenTree node = _method.LinearNodes[i];
                        if (node.TreeKind is
                            GenTreeKind.ClassInit or
                            GenTreeKind.GcPoll or
                            GenTreeKind.AllocObject or
                            GenTreeKind.NewArray or
                            GenTreeKind.NewDelegate or
                            GenTreeKind.DelegateCombine or
                            GenTreeKind.DelegateRemove or
                            GenTreeKind.Box)
                            return true;
                        if (node.TreeKind is GenTreeKind.DelegateInvoke or GenTreeKind.IndirectCall or GenTreeKind.VirtualCall)
                            return true;
                        if (node.TreeKind == GenTreeKind.Intrinsic)
                        {
                            if (!RuntimeIntrinsics.IsNoGcSafePoint(node.IntrinsicId))
                                return true;
                            continue;
                        }
                        if (node.TreeKind == GenTreeKind.Call)
                        {
                            RuntimeMethod? method = node.Method;
                            if (method is null)
                                return true;
                            if ((method.HasInternalCall != true && method.DllImportData?.SuppressGCTransition != true) || X86Runtime.IsGcSafePointInternalCall(method))
                                return true;
                        }
                    }
                    return false;
                }

                private static Dictionary<int, int> BuildNodePositions(GenTreeMethod method)
                {
                    var result = new Dictionary<int, int>();
                    int position = 0;
                    ImmutableArray<int> order = method.LinearBlockOrder.IsDefaultOrEmpty
                        ? LinearBlockOrder.Compute(method.Cfg)
                        : method.LinearBlockOrder;

                    for (int o = 0; o < order.Length; o++)
                    {
                        ImmutableArray<GenTree> nodes = method.Blocks[order[o]].LinearNodes;
                        for (int i = 0; i < nodes.Length; i++)
                        {
                            GenTree node = nodes[i];
                            result[node.LinearId] = position;
                            if (node.IsPhiCopy)
                            {
                                while (i + 1 < nodes.Length && SamePhiCopyGroup(node, nodes[i + 1]))
                                {
                                    i++;
                                    result[nodes[i].LinearId] = position;
                                }
                            }
                            position += 2;
                        }
                        position += 2;
                    }
                    return result;
                }

                private static bool SamePhiCopyGroup(GenTree left, GenTree right)
                    => left.IsPhiCopy &&
                       right.IsPhiCopy &&
                       left.LinearPhiCopyFromBlockId == right.LinearPhiCopyFromBlockId &&
                       left.LinearPhiCopyToBlockId == right.LinearPhiCopyToBlockId;

                private SafePointDraft PrepareSafePoint(
                    GenTree node,
                    RegisterOperand additionalRoot = default,
                    int dynamicStackAdjustment = 0,
                    IReadOnlyList<(MachineRegister Register, int Offset, int Size)>? savedRegisters = null)
                {
                    if (!_nodePositions.TryGetValue(node.LinearId, out int position))
                        throw Unsupported(node, "GC safe point has no final LIR position");
                    int funclet = FuncletOf(node);
                    StackFrameLayout frame = _method.StackFrame;
                    if (!frame.UsesFramePointer)
                        throw new InvalidOperationException($"GC safe point in M{_method.RuntimeMethod.MethodId} requires a frame pointer.");

                    List<RegisterGcLiveRoot> liveRoots = CollectLiveRoots(position);
                    int spilled = additionalRoot.IsNone || TryGetRootLocation(additionalRoot, 0, dynamicStackAdjustment, savedRegisters, out _, out _) ? 0 : 1;
                    foreach (RegisterGcLiveRoot root in liveRoots)
                        spilled += TryGetRootLocation(root.Location, root.Offset, dynamicStackAdjustment, savedRegisters, out _, out _) ? 0 : 1;
                    if (spilled > frame.GcRootSpillSlotCount)
                    {
                        throw new InvalidOperationException(
                            $"GC spill area of M{_method.RuntimeMethod.MethodId} has {frame.GcRootSpillSlotCount} slots but {spilled} roots are live.");
                    }

                    var roots = ImmutableArray.CreateBuilder<SafePointRootDraft>(liveRoots.Count + 2);
                    int rootIndex = 0;
                    void Report(RegisterOperand location, RegisterGcRootKind rootKind, int cellOffset)
                    {
                        if (TryGetRootLocation(location, cellOffset, dynamicStackAdjustment, savedRegisters, out int offset, out int flags))
                        {
                            roots.Add(new SafePointRootDraft(offset, rootKind, flags));
                            return;
                        }
                        SpillGcRoot(location, funclet, rootIndex);
                        roots.Add(new SafePointRootDraft(frame.GcRootSpillSlotOffset(funclet, rootIndex, Target.PointerSize), rootKind));
                        rootIndex++;
                    }

                    foreach (RegisterGcLiveRoot root in liveRoots)
                        Report(root.Location, root.RootKind, root.Offset);
                    if (!additionalRoot.IsNone)
                        Report(additionalRoot, RegisterGcRootKind.ObjectReference, 0);

                    if (_eh is not null && _eh.IsCatchFunclet(funclet))
                    {
                        roots.Add(new SafePointRootDraft(
                            frame.FuncletExceptionSlotOffset(funclet, Target.PointerSize),
                            RegisterGcRootKind.ObjectReference));
                    }

                    string returnLabel = _owner.CreateLocalLabel(_methodLabel + "_gc_return");
                    return _owner.AddSafePoint(_methodLabel, returnLabel, RegionForFunclet(funclet), roots.ToImmutable(), dynamicStackAdjustment);
                }

                private List<RegisterGcLiveRoot> CollectLiveRoots(int position)
                {
                    var liveRoots = new List<RegisterGcLiveRoot>();
                    for (int i = 0; i < _method.GcLiveRanges.Length; i++)
                    {
                        RegisterGcLiveRange range = _method.GcLiveRanges[i];
                        if (range.StartPosition > position || position >= range.EndPosition)
                            continue;
                        if (!ContainsRootCell(liveRoots, range.Root))
                            liveRoots.Add(range.Root);
                    }
                    return liveRoots;
                }

                private static bool ContainsRootCell(List<RegisterGcLiveRoot> roots, RegisterGcLiveRoot candidate)
                {
                    for (int i = 0; i < roots.Count; i++)
                    {
                        RegisterGcLiveRoot root = roots[i];
                        if (root.RootKind == candidate.RootKind &&
                            root.Offset == candidate.Offset &&
                            root.Location.Equals(candidate.Location))
                        {
                            return true;
                        }
                    }
                    return false;
                }

                private bool TryGetRootLocation(
                    RegisterOperand location,
                    int cellOffset,
                    int stackAdjustment,
                    IReadOnlyList<(MachineRegister Register, int Offset, int Size)>? savedRegisters,
                    out int offset,
                    out int flags)
                {
                    flags = 0;
                    offset = 0;
                    if (location.IsRegister)
                    {
                        if (cellOffset != 0 || location.RegisterClass != RegisterClass.General)
                            throw new InvalidOperationException("A register GC root has an unsupported shape");
                        if (!RegisterInfo.IsCalleeSaved(Target, location.Register))
                        {
                            if (savedRegisters is null)
                                return false;
                            foreach (var saved in savedRegisters)
                            {
                                if (saved.Register == location.Register)
                                {
                                    flags = SafePointRootDraft.StackPointerFlag;
                                    offset = saved.Offset;
                                    return true;
                                }
                            }
                            throw new InvalidOperationException("A volatile GC root is missing from the poll save area");
                        }
                        flags = SafePointRootDraft.RegisterFlag;
                        offset = _owner.UnwindRegisterIndex(ToX86Register(location.Register, Target));
                        return true;
                    }
                    if (!location.IsFrameSlot)
                        return false;
                    offset = checked(EffectiveFrameOffset(location) + cellOffset);
                    if (FrameBase(location) == X86Register.Rsp)
                    {
                        flags = SafePointRootDraft.StackPointerFlag;
                        offset = checked(offset + stackAdjustment);
                    }
                    return true;
                }

                private void SpillGcRoot(RegisterOperand location, int funclet, int rootIndex)
                {
                    if (!location.IsRegister)
                        throw new InvalidOperationException("GC root location is not final: " + location);
                    int spillOffset = _method.StackFrame.GcRootSpillSlotOffset(funclet, rootIndex, Target.PointerSize);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Mem(X86Register.Rbp, spillOffset, Target.PointerSize),
                        Reg(ToX86Register(location.Register, Target), Target.PointerSize)));
                }

                private int TypeOperationScratchOffset
                    => AlignUp(_method.StackFrame.GcRootSpillAreaEnd(Target.PointerSize), TypeOperationScratchAlignment);

                private int TypeOperationScratchSize
                {
                    get
                    {
                        int size = 0;
                        for (int i = 0; i < _method.LinearNodes.Length; i++)
                        {
                            GenTree node = _method.LinearNodes[i];
                            RuntimeType? type = TypeOperationScratchType(node);
                            if (type?.IsValueType == true)
                                size = Math.Max(size, Math.Max(1, type.SizeOf));
                            if (node.TreeKind == GenTreeKind.NewDelegate && node.Uses.Length != 0)
                                size = Math.Max(size, Target.PointerSize);
                            if (node.TreeKind is GenTreeKind.DelegateCombine or GenTreeKind.DelegateRemove)
                                size = Math.Max(size, checked(Target.PointerSize * 3));
                        }
                        return size == 0 ? 0 : AlignUp(size, TypeOperationScratchAlignment);
                    }
                }

                private int TypeOperationScratchAlignment
                {
                    get
                    {
                        int alignment = Target.PointerSize;
                        for (int i = 0; i < _method.LinearNodes.Length; i++)
                        {
                            RuntimeType? type = TypeOperationScratchType(_method.LinearNodes[i]);
                            if (type?.IsValueType == true)
                                alignment = Math.Max(alignment, Math.Max(1, type.AlignOf));
                        }
                        return alignment;
                    }
                }

                private RuntimeType? TypeOperationScratchType(GenTree node)
                {
                    if (node.TreeKind is not (GenTreeKind.Box or GenTreeKind.UnboxAny))
                        return null;
                    if (node.TreeKind == GenTreeKind.Box && !node.RegisterUses.IsDefaultOrEmpty)
                        return _method.GetValueInfo(node.RegisterUses[0]).Type ?? node.RuntimeType ?? node.Type;
                    return node.RuntimeType ?? node.Type;
                }

                private void EmitGcPoll(GenTree node)
                {
                    string slowLabel = _owner.CreateLocalLabel($"{_methodLabel}_gc_poll_slow_{node.LinearId}");
                    string continuationLabel = _owner.CreateLocalLabel($"{_methodLabel}_gc_poll_continue_{node.LinearId}");
                    string requested = _owner.ResolveExternalObject(X86Runtime.GcPollRequestedSymbol);

                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Cmp,
                        _owner.SymbolMemory(requested, size: 4),
                        Imm(0)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.Ne,
                        X86Operand.SymbolOperand(slowLabel, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.DefineLabel(continuationLabel);
                    _gcPollStubs.Add(new GcPollStub(node, slowLabel, continuationLabel));
                }

                private void EmitGcPollStubs()
                {
                    if (_gcPollStubs.Count == 0)
                        return;

                    string endLabel = _owner.CreateLocalLabel(_methodLabel + "_gc_poll_stubs_end");
                    EmitJump(endLabel);
                    for (int i = 0; i < _gcPollStubs.Count; i++)
                    {
                        GcPollStub stub = _gcPollStubs[i];
                        _owner.DefineLabel(stub.SlowLabel);

                        var saveLocations = BuildGcPollSaveLocations(stub.Node, out int saveAreaSize);
                        EmitSaveCallerSavedRegistersForGcPoll(saveLocations, saveAreaSize);
                        SafePointDraft safePoint = PrepareSafePoint(stub.Node, dynamicStackAdjustment: saveAreaSize, savedRegisters: saveLocations);
                        _owner.EmitCall(X86Runtime.CollectSymbol);
                        _owner.DefineLabel(safePoint.ReturnLabel);
                        EmitRestoreCallerSavedRegistersForGcPoll(saveLocations, saveAreaSize);
                        EmitJump(stub.ContinuationLabel);
                    }
                    _owner.DefineLabel(endLabel);
                }

                // The hot path is promised its caller-saved registers survive, so the stub preserves the
                // ones the allocator left a live value in across the poll
                private List<(MachineRegister Register, int Offset, int Size)> BuildGcPollSaveLocations(
                    GenTree node,
                    out int saveAreaSize)
                {
                    ulong live = node.SafePointLiveRegisters;
                    var registers = new List<MachineRegister>(RegisterInfo.CallerSavedScalarRegisters(Target));
                    UInt128 upperClobbered = RegisterInfo.CallClobberedVectorUpperMask(Target);
                    foreach (MachineRegister register in RegisterInfo.AllocatableFloatingRegisters(Target))
                    {
                        if ((upperClobbered & MachineRegisters.MaskOf(register)) != 0)
                            registers.Add(register);
                    }
                    int offset = checked(RegisterInfo.MinimumOutgoingArgumentSlots(Target) * Target.PointerSize);
                    var locations = new List<(MachineRegister Register, int Offset, int Size)>();
                    for (int i = 0; i < registers.Count; i++)
                    {
                        MachineRegister register = registers[i];
                        if (RegisterInfo.IsReserved(Target, register) || (live & MachineRegisters.MaskOf(register)) == 0)
                            continue;
                        int size = RegisterInfo.LiveRegisterSaveSize(Target, register);
                        int alignment = RegisterInfo.RegisterSaveAlignment(Target, register);
                        offset = AlignUp(offset, alignment);
                        locations.Add((register, offset, size));
                        offset = checked(offset + size);
                    }

                    saveAreaSize = locations.Count == 0
                        ? 0
                        : AlignUp(offset, Math.Max(Target.PointerSize, Target.CallFrameAlignment));
                    return locations;
                }

                private void EmitSaveCallerSavedRegistersForGcPoll(
                    List<(MachineRegister Register, int Offset, int Size)> locations,
                    int saveAreaSize)
                {
                    if (saveAreaSize != 0)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Sub,
                            Reg(X86Register.Rsp, Target.PointerSize),
                            Imm(saveAreaSize)));
                    }

                    for (int i = 0; i < locations.Count; i++)
                    {
                        var location = locations[i];
                        X86Register register = ToX86Register(location.Register, Target);
                        X86InstrKind kind = MachineRegisters.GetClass(location.Register) == RegisterClass.Float
                            ? VectorMoveOpcode(location.Size)
                            : X86InstrKind.Mov;
                        _owner.Emit(X86Instruction.Binary(
                            kind,
                            Mem(X86Register.Rsp, location.Offset, location.Size),
                            Reg(register, location.Size)));
                    }
                }

                private void EmitRestoreCallerSavedRegistersForGcPoll(
                    List<(MachineRegister Register, int Offset, int Size)> locations,
                    int saveAreaSize)
                {
                    for (int i = locations.Count - 1; i >= 0; i--)
                    {
                        var location = locations[i];
                        X86Register register = ToX86Register(location.Register, Target);
                        X86InstrKind kind = MachineRegisters.GetClass(location.Register) == RegisterClass.Float
                            ? VectorMoveOpcode(location.Size)
                            : X86InstrKind.Mov;
                        _owner.Emit(X86Instruction.Binary(
                            kind,
                            Reg(register, location.Size),
                            Mem(X86Register.Rsp, location.Offset, location.Size)));
                    }

                    if (saveAreaSize != 0)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Add,
                            Reg(X86Register.Rsp, Target.PointerSize),
                            Imm(saveAreaSize)));
                    }
                }

                private void BindEhNativeRanges()
                {
                    if (_ehMethod is null)
                        return;

                    for (int i = 0; i < _ehMethod.Clauses.Length; i++)
                    {
                        EhClauseDraft clause = _ehMethod.Clauses[i];
                        BindEhNativeRange(
                            EhFuncletLayout.BuildTryBlockIds(_method.Cfg, clause.Region),
                            clause.Region.TryStartBlockId,
                            clause.Region.TryEndBlockIdExclusive,
                            "EH try",
                            out string tryStart,
                            out string tryEnd);
                        clause.TryStartLabel = tryStart;
                        clause.TryEndLabel = tryEnd;
                        clause.HandlerLabel = BlockStartLabel(clause.Region.HandlerBodyStartBlockId);
                        if (clause.Region.HasFilter)
                            clause.FilterLabel = BlockStartLabel(clause.Region.HandlerStartBlockId);
                    }
                }

                private void BindEhNativeRange(
                    ImmutableArray<int> blocks,
                    int fallbackStartBlockId,
                    int fallbackEndBlockIdExclusive,
                    string rangeName,
                    out string startLabel,
                    out string endLabel)
                {
                    if (blocks.Length != 0)
                    {
                        EnsureContiguousNativeBlocks(blocks, rangeName);
                        startLabel = BlockStartLabel(blocks[0]);
                        endLabel = BlockEndLabel(blocks[blocks.Length - 1]);
                        return;
                    }

                    startLabel = BlockStartLabel(fallbackStartBlockId);
                    int lastBlockId = fallbackEndBlockIdExclusive - 1;
                    if (lastBlockId < fallbackStartBlockId)
                        lastBlockId = fallbackStartBlockId;
                    endLabel = BlockEndLabel(lastBlockId);
                }

                private void EnsureContiguousNativeBlocks(ImmutableArray<int> blocks, string rangeName)
                {
                    if (blocks.Length <= 1)
                        return;

                    var members = new HashSet<int>();
                    for (int i = 0; i < blocks.Length; i++)
                        members.Add(blocks[i]);

                    int firstIndex = -1;
                    int lastIndex = -1;
                    ImmutableArray<int> order = _method.LinearBlockOrder;
                    for (int i = 0; i < order.Length; i++)
                    {
                        if (!members.Contains(order[i]))
                            continue;
                        if (firstIndex < 0)
                            firstIndex = i;
                        lastIndex = i;
                    }

                    if (firstIndex < 0 || lastIndex < firstIndex)
                        throw new InvalidOperationException(rangeName + " range contains blocks that were not emitted.");

                    for (int i = firstIndex; i <= lastIndex; i++)
                    {
                        if (!members.Contains(order[i]))
                            throw new InvalidOperationException(rangeName + " native range is not contiguous in funclet layout.");
                    }
                }

                private string BlockStartLabel(int blockId)
                {
                    if ((uint)blockId >= (uint)_blockLabels.Length)
                        throw new InvalidOperationException($"Block B{blockId} was not emitted.");
                    return _blockLabels[blockId];
                }

                private string BlockEndLabel(int blockId)
                {
                    if ((uint)blockId >= (uint)_blockEndLabels.Length)
                        throw new InvalidOperationException($"Block B{blockId} was not emitted.");
                    return _blockEndLabels[blockId];
                }

                private void EmitExceptionObject(GenTree node)
                {
                    int funclet = FuncletOf(node);
                    if (_eh is null || !_eh.IsCatchFunclet(funclet))
                        throw Unsupported(node, "exception object outside a catch handler");
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(ToX86Register(RequireResultRegister(node), Target), Target.PointerSize),
                        Mem(X86Register.Rbp, _method.StackFrame.FuncletExceptionSlotOffset(funclet, Target.PointerSize), Target.PointerSize)));
                }

                private void EmitThrow(GenTree node)
                {
                    MachineRegister exception = RequireUseRegister(node, 0);
                    X86Register argument = RuntimeArgumentRegister(0);
                    X86Register source = ToX86Register(exception, Target);
                    if (argument != source)
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(argument, Target.PointerSize), Reg(source, Target.PointerSize)));

                    string nonNull = _owner.CreateLocalLabel($"{_methodLabel}_throw_non_null_{node.LinearId}");
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(argument, Target.PointerSize), Reg(argument, Target.PointerSize)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.Ne,
                        X86Operand.SymbolOperand(nonNull, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.EmitLea(argument, _owner.GetStaticExceptionObjectLabel("System", "NullReferenceException"));
                    _owner.DefineLabel(nonNull);
                    EmitThrowCall(node, X86Runtime.ThrowSymbol);
                }

                private void EmitRethrow(GenTree node)
                {
                    int funclet = FuncletOf(node);
                    if (_eh is null || !_eh.IsCatchFunclet(funclet))
                        throw Unsupported(node, "rethrow outside a catch handler");
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(RuntimeArgumentRegister(0), Target.PointerSize),
                        Mem(X86Register.Rbp, _method.StackFrame.FuncletExceptionSlotOffset(funclet, Target.PointerSize), Target.PointerSize)));
                    EmitThrowCall(node, X86Runtime.RethrowSymbol);
                }

                // Throw sites are safe points: dispatch walks the frame from there while its finallys run
                private void EmitThrowCall(GenTree node, string symbol)
                {
                    if (_eh is null)
                    {
                        _owner.EmitCall(_owner.ResolveExternalFunction(symbol));
                    }
                    else
                    {
                        SafePointDraft safePoint = PrepareSafePoint(node);
                        _owner.EmitCall(_owner.ResolveExternalFunction(symbol));
                        _owner.DefineLabel(safePoint.ReturnLabel);
                    }
                    EmitUnreachableTrap();
                }

                private void EmitCallFinally(GenTree node)
                {
                    SafePointDraft safePoint = PrepareSafePoint(node);
                    _owner.EmitCall(_blockLabels[RequireTargetBlock(node)]);
                    _owner.DefineLabel(safePoint.ReturnLabel);
                    EmitBlockJump(_currentBlockId + 1);
                }

                private void EmitCatchReturn(GenTree node)
                {
                    _owner.EmitLea(X86Register.Rax, _blockLabels[RequireTargetBlock(node)]);
                    EmitFuncletReturn();
                }

                private void EmitEndFinally(GenTree node)
                    => EmitFuncletReturn();

                private void EmitEndFilter(GenTree node)
                {
                    X86Register value = ToX86Register(RequireUseRegister(node, 0), Target);
                    if (value != X86Register.Rax)
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 4), Reg(value, 4)));
                    EmitFuncletReturn();
                }

                private void EmitRuntimeArgument(int index, long value)
                    => _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(RuntimeArgumentRegister(index), Target.PointerSize),
                        Imm(value)));

                private X86Register RuntimeArgumentRegister(int index)
                    => _owner.AbiArgumentRegister(index);

                private void EmitUnreachableTrap()
                    => _owner.Emit(new X86Instruction(X86InstrKind.Ud2));

                private void EmitReturn(GenTree node)
                {
                    if ((node.Flags & GenTreeFlags.AsyncSuspend) != 0)
                    {
                        EmitZeroRegister(RegisterInfo.GetIntegerReturnRegister(Target, 0));
                        if (RegisterInfo.GetIntegerReturnRegister(Target, 1) is MachineRegister second && second != MachineRegister.Invalid)
                            EmitZeroRegister(second);
                        _owner.Emit(X86Instruction.Ret());
                        return;
                    }

                    if (node.Uses.Length != 0 && MachineAbi.RequiresHiddenReturnBuffer(_method.RuntimeMethod, Target))
                    {
                        EmitHiddenReturnBufferCopy(node);
                        return;
                    }

                    if (_method.RuntimeMethod.IsAsyncCall)
                        EmitZeroRegister(RegisterInfo.AsyncContinuationRegister(Target));
                    _owner.Emit(X86Instruction.Ret());
                }

                private void EmitHiddenReturnBufferCopy(GenTree node)
                {
                    if (node.Uses.Length != 1 || !node.Uses[0].IsFrameSlot)
                        throw Unsupported(node, "hidden return-buffer copy requires one frame-resident source");

                    if (!_method.StackFrame.TryGetArgumentSlot(StackFrameSlot.HiddenReturnBufferIndex, out StackFrameSlot hiddenSlot))
                        throw Unsupported(node, "hidden return-buffer home is missing from the finalized frame");

                    RegisterOperand hiddenHome = RegisterOperand.ForFrameSlot(
                        RegisterClass.General,
                        hiddenSlot.Kind,
                        _method.StackFrame.UsesFramePointer ? RegisterFrameBase.FramePointer : RegisterFrameBase.StackPointer,
                        hiddenSlot.Index,
                        hiddenSlot.Offset,
                        hiddenSlot.Size);
                    X86Register returnBuffer = ToX86Register(RegisterInfo.GetIntegerReturnRegister(Target, 0), Target);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(returnBuffer, Target.PointerSize),
                        FrameMemory(hiddenHome, Target.PointerSize)));
                    EmitCopyFrameToAddress(
                        node,
                        returnBuffer,
                        0,
                        node.Uses[0],
                        StorageSize(_method.RuntimeMethod.ReturnType, MachineAbi.StackKindForType(_method.RuntimeMethod.ReturnType, Target)));
                }

                private int FuncletIndexForBlock(int blockId)
                    => _eh?.FuncletForBlock(blockId) ?? 0;

                private int FuncletOf(GenTree node)
                    => FuncletIndexForBlock(node.LinearBlockId);

                private void EmitNode(GenTree node)
                {
                    switch (node.TreeKind)
                    {
                        case GenTreeKind.Nop:
                        case GenTreeKind.Eval:
                            return;
                        case GenTreeKind.Copy:
                        case GenTreeKind.Reload:
                        case GenTreeKind.Spill:
                            EmitMove(node);
                            return;
                        case GenTreeKind.StackFrameOp:
                            EmitFrameOperation(node);
                            return;
                        case GenTreeKind.ConstI4:
                            EmitIntegerConstant(RequireResultRegister(node), node.Int32, 4);
                            return;
                        case GenTreeKind.ConstI8:
                            EmitIntegerConstant(RequireResultRegister(node), node.Int64, 8);
                            return;
                        case GenTreeKind.ConstR4Bits:
                            EmitFloatConstant(node, 4, BitConverter.GetBytes(node.Int32));
                            return;
                        case GenTreeKind.ConstR8Bits:
                            EmitFloatConstant(node, 8, BitConverter.GetBytes(node.Int64));
                            return;
                        case GenTreeKind.ConstNull:
                            EmitZeroRegister(RequireResultRegister(node));
                            return;
                        case GenTreeKind.ConstString:
                            _owner.EmitLea(
                                ToX86Register(RequireResultRegister(node), Target),
                                _owner.GetStringLiteralLabel(RequireRuntimeType(node), node.Text ?? string.Empty));
                            return;
                        case GenTreeKind.TypeHandle:
                            _owner.EmitLea(
                                ToX86Register(RequireResultRegister(node), Target),
                                _owner.GetTypeDescriptorLabel(RequireRuntimeType(node)));
                            return;
                        case GenTreeKind.DefaultValue:
                            EmitDefaultValue(node);
                            return;
                        case GenTreeKind.SizeOf:
                            EmitIntegerConstant(RequireResultRegister(node), RequireRuntimeType(node).SizeOf, 4);
                            return;
                        case GenTreeKind.Local:
                        case GenTreeKind.Arg:
                        case GenTreeKind.Temp:
                        case GenTreeKind.StoreLocal:
                        case GenTreeKind.StoreArg:
                        case GenTreeKind.StoreTemp:
                            EmitLocalLike(node);
                            return;
                        case GenTreeKind.LocalAddr:
                        case GenTreeKind.ArgAddr:
                        case GenTreeKind.TempAddr:
                            EmitAddressTree(node);
                            return;
                        case GenTreeKind.FunctionPointer:
                            EmitFunctionPointer(node);
                            return;
                        case GenTreeKind.Field:
                        case GenTreeKind.FieldAddr:
                        case GenTreeKind.StoreField:
                            EmitField(node);
                            return;
                        case GenTreeKind.StaticField:
                        case GenTreeKind.StaticFieldAddr:
                        case GenTreeKind.StoreStaticField:
                            EmitStaticField(node);
                            return;
                        case GenTreeKind.NullCheck:
                            EmitExplicitNullCheck(node);
                            return;
                        case GenTreeKind.BoundsCheck:
                            EmitBoundsCheck(node);
                            return;
                        case GenTreeKind.ArrayLength:
                        case GenTreeKind.ArrayElement:
                        case GenTreeKind.ArrayElementAddr:
                        case GenTreeKind.StoreArrayElement:
                        case GenTreeKind.ArrayDataRef:
                            EmitArray(node);
                            return;
                        case GenTreeKind.Unary:
                            EmitUnary(node);
                            return;
                        case GenTreeKind.Binary:
                            EmitBinary(node);
                            return;
                        case GenTreeKind.Conv:
                            EmitSimpleConversion(node);
                            return;
                        case GenTreeKind.PointerElementAddr:
                            EmitPointerElementAddress(node);
                            return;
                        case GenTreeKind.PointerDiff:
                            EmitPointerDifference(node);
                            return;
                        case GenTreeKind.LoadIndirect:
                        case GenTreeKind.StoreIndirect:
                            EmitIndirect(node);
                            return;
                        case GenTreeKind.Branch:
                            EmitBlockJump(ResolveBranchTarget(RequireTargetBlock(node)));
                            return;
                        case GenTreeKind.BranchTrue:
                        case GenTreeKind.BranchFalse:
                            EmitConditionalBranch(node);
                            return;
                        case GenTreeKind.Intrinsic:
                            EmitIntrinsic(node);
                            return;
                        case GenTreeKind.HWIntrinsic:
                            EmitHWIntrinsic(node);
                            return;
                        case GenTreeKind.Call:
                            EmitCall(node);
                            return;
                        case GenTreeKind.IndirectCall:
                            EmitIndirectCall(node);
                            return;
                        case GenTreeKind.VirtualCall:
                            EmitVirtualCall(node);
                            return;
                        case GenTreeKind.GcPoll:
                            EmitGcPoll(node);
                            return;
                        case GenTreeKind.ClassInit:
                            EmitClassInit(node);
                            return;
                        case GenTreeKind.AllocObject:
                            EmitAllocObject(node);
                            return;
                        case GenTreeKind.NewArray:
                            EmitNewArray(node);
                            return;
                        case GenTreeKind.Box:
                            EmitBox(node);
                            return;
                        case GenTreeKind.ExceptionObject:
                            EmitExceptionObject(node);
                            return;
                        case GenTreeKind.Throw:
                            EmitThrow(node);
                            return;
                        case GenTreeKind.Rethrow:
                            EmitRethrow(node);
                            return;
                        case GenTreeKind.EndFinally:
                            EmitEndFinally(node);
                            return;
                        case GenTreeKind.CallFinally:
                            EmitCallFinally(node);
                            return;
                        case GenTreeKind.CatchReturn:
                            EmitCatchReturn(node);
                            return;
                        case GenTreeKind.EndFilter:
                            EmitEndFilter(node);
                            return;
                        case GenTreeKind.Return:
                            EmitReturn(node);
                            return;
                        case GenTreeKind.StackAlloc:
                            EmitStackAlloc(node);
                            return;
                        case GenTreeKind.StaticData:
                            EmitStaticData(node);
                            return;
                        case GenTreeKind.CastClass:
                            EmitRuntimeTypeCheck(node, throwOnFailure: true);
                            return;
                        case GenTreeKind.IsInst:
                            EmitRuntimeTypeCheck(node, throwOnFailure: false);
                            return;
                        case GenTreeKind.UnboxAny:
                            EmitUnboxAny(node);
                            return;
                        case GenTreeKind.NewDelegate:
                            EmitNewDelegate(node);
                            return;
                        case GenTreeKind.DelegateInvoke:
                            EmitDelegateInvoke(node);
                            return;
                        case GenTreeKind.DelegateRemove:
                            EmitDelegateCombineOrRemove(node, remove: true);
                            return;
                        case GenTreeKind.DelegateCombine:
                            EmitDelegateCombineOrRemove(node, remove: false);
                            return;
                        default:
                            throw Unsupported(node, "tree kind is not implemented by the x86 backend");
                    }
                }

                private void EmitClassInit(GenTree node)
                {
                    RuntimeType type = node.RuntimeType ?? throw Unsupported(node, "ClassInit node has no runtime type");
                    string initialized = _owner.CreateLocalLabel($"{_methodLabel}_type_init_initialized");
                    string done = _owner.CreateLocalLabel($"{_methodLabel}_type_init_done");

                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R11, 4),
                        _owner.SymbolMemory(_owner.GetTypeInitializationStateLabel(type), size: 4)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Test,
                        Reg(X86Register.R11, 4),
                        Reg(X86Register.R11, 4)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(initialized, 4, X86ObjectRelocationKind.Relative32)));

                    SafePointDraft safePoint = PrepareSafePoint(node);
                    _owner.EmitCall(_owner.GetTypeInitializationThunkLabel(type));
                    _owner.DefineLabel(safePoint.ReturnLabel);
                    EmitJump(done);

                    _owner.DefineLabel(initialized);
                    _owner.DefineLabel(done);
                }

                private void EmitStackAlloc(GenTree node)
                {
                    if (node.Int32 <= 0)
                        throw Unsupported(node, "Stack allocation element size must be positive");

                    X86Register destination = ToX86Register(RequireResultRegister(node), Target);

                    // The outgoing argument area sits at the stack pointer so a callee can read its
                    // stack arguments from there, so it has to move down with every allocation. The
                    // block therefore starts one area above the new stack pointer
                    int outgoingSize = OutgoingArgumentAreaSize;

                    if (node.Operands.Length == 0)
                    {
                        if (node.Int64 <= 0)
                            throw Unsupported(node, "Constant stack allocation byte count must be positive");

                        ulong byteCount = (ulong)node.Int64;
                        ulong alignmentMask = (ulong)Target.CallFrameAlignment - 1;
                        ulong alignedByteCount = (byteCount + alignmentMask) & ~alignmentMask;

                        if (Target.Is32Bit && alignedByteCount > uint.MaxValue)
                        {
                            EmitStackAllocFailure();
                            return;
                        }

                        if (alignedByteCount < StackPageSize || !ProbesStack && alignedByteCount <= int.MaxValue)
                        {
                            _owner.Emit(X86Instruction.Binary(
                                X86InstrKind.Sub,
                                Reg(X86Register.Rsp, Target.PointerSize),
                                Imm((long)alignedByteCount)));
                        }
                        else
                        {
                            EmitIntegerConstant(RequireResultRegister(node), (long)alignedByteCount, Target.PointerSize);
                            if (ProbesStack)
                            {
                                EmitProbedStackAllocation(destination);
                            }
                            else
                            {
                                _owner.Emit(X86Instruction.Binary(
                                    X86InstrKind.Sub,
                                    Reg(X86Register.Rsp, Target.PointerSize),
                                    Reg(destination, Target.PointerSize)));
                            }
                        }

                        EmitStackAllocResult(destination, outgoingSize);
                        return;
                    }

                    if (node.Operands.Length != 1)
                        throw Unsupported(node, "Stack allocation must have zero or one operand");

                    X86Register count = ToX86Register(RequireUseRegister(node, 0), Target);
                    string nonNegative = _owner.CreateLocalLabel($"{_methodLabel}_stackalloc_nonnegative");

                    if (Target.Is32Bit)
                    {
                        if (destination != count)
                            _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(destination, 4), Reg(count, 4)));
                    }
                    else
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Movsxd,
                            Reg(destination, 8),
                            Reg(count, 4)));
                    }
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Test,
                        Reg(destination, Target.PointerSize),
                        Reg(destination, Target.PointerSize)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.Ns,
                        X86Operand.SymbolOperand(nonNegative, 4, X86ObjectRelocationKind.Relative32)));
                    EmitStackAllocFailure();
                    _owner.DefineLabel(nonNegative);

                    if (node.Int32 != 1)
                    {
                        _owner.Emit(X86Instruction.Ternary(
                            X86InstrKind.Imul,
                            Reg(destination, Target.PointerSize),
                            Reg(destination, Target.PointerSize),
                            Imm(node.Int32)));
                    }

                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Add,
                        Reg(destination, Target.PointerSize),
                        Imm(Target.CallFrameAlignment - 1)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.And,
                        Reg(destination, Target.PointerSize),
                        Imm(-Target.CallFrameAlignment)));
                    if (ProbesStack)
                    {
                        EmitProbedStackAllocation(destination);
                    }
                    else
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Sub,
                            Reg(X86Register.Rsp, Target.PointerSize),
                            Reg(destination, Target.PointerSize)));
                    }
                    EmitStackAllocResult(destination, outgoingSize);
                }

                // Windows commits the stack behind a guard page, so the stack pointer descends a page at a time, touching each
                private bool ProbesStack => Target.OperatingSystem == OperatingSystemKind.Windows;

                private const int StackPageSize = 4096;

                private void EmitProbedStackAllocation(X86Register byteCount)
                {
                    string loop = _owner.CreateLocalLabel($"{_methodLabel}_stackalloc_probe");
                    string last = _owner.CreateLocalLabel($"{_methodLabel}_stackalloc_last");
                    _owner.DefineLabel(loop);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(byteCount, Target.PointerSize), Imm(StackPageSize)));
                    EmitConditionalJump(X86Condition.B, last);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rsp, Target.PointerSize), Imm(StackPageSize)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Test, Mem(X86Register.Rsp, 0, 4), Reg(X86Register.Rax, 4)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(byteCount, Target.PointerSize), Imm(StackPageSize)));
                    EmitJump(loop);
                    _owner.DefineLabel(last);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rsp, Target.PointerSize), Reg(byteCount, Target.PointerSize)));
                }

                private int OutgoingArgumentAreaSize
                    => AlignUp(
                        _method.StackFrame.OutgoingArgumentAreaSize,
                        Math.Max(1, Target.CallFrameAlignment));

                private void EmitStackAllocResult(X86Register destination, int outgoingSize)
                {
                    if (outgoingSize == 0)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(destination, Target.PointerSize),
                            Reg(X86Register.Rsp, Target.PointerSize)));
                        return;
                    }

                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Lea,
                        Reg(destination, Target.PointerSize),
                        Mem(X86Register.Rsp, outgoingSize, Target.PointerSize)));
                }

                private void EmitStackAllocFailure()
                {
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(RuntimeArgumentRegister(0), Target.PointerSize),
                        Imm(134)));
                    if (RegisterInfo.IsWindowsX64(Target))
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Sub,
                            Reg(X86Register.Rsp, Target.PointerSize),
                            Imm(32)));
                    }
                    _owner.EmitCall(_owner.ResolveExternalFunction(X86Runtime.FailFastSymbol));
                    EmitUnreachableTrap();
                }

                private void EmitPointerElementAddress(GenTree node)
                {
                    if (node.Uses.Length is < 1 or > 2 || node.Results.Length != 1)
                        throw Unsupported(node, "Pointer element address requires base and index operands and one result");
                    if (node.Int32 <= 0)
                        throw Unsupported(node, "Pointer element size must be positive");

                    int baseUseIndex = RequireCodegenUseIndexForOperand(node, 0, "pointer base");
                    if (!node.Uses[baseUseIndex].IsRegister)
                        throw Unsupported(node, "Pointer element address requires a register base operand");

                    X86Register destination = ToX86Register(RequireResultRegister(node), Target);
                    X86Register baseRegister = ToX86Register(node.Uses[baseUseIndex].Register, Target);
                    X86Register scaledIndex = ToX86Register(RequireInternalGeneralRegister(node, 0), Target);
                    GenStackKind indexKind = OperandStackKind(node, 1);
                    int scale = node.Int32;

                    if (TryGetContainedIntegerImmediate(node, 1, out long immediateIndex))
                    {
                        if (indexKind == GenStackKind.I4)
                            immediateIndex = unchecked((int)immediateIndex);

                        long offset = Target.Is64Bit
                            ? unchecked(immediateIndex * scale)
                            : unchecked((int)(immediateIndex * scale));

                        if (Target.Is32Bit || (offset >= int.MinValue && offset <= int.MaxValue))
                        {
                            _owner.Emit(X86Instruction.Binary(
                                X86InstrKind.Lea,
                                Reg(destination, Target.PointerSize),
                                X86Operand.Memory(baseRegister, Target.Is32Bit ? unchecked((int)offset) : offset, Target.PointerSize)));
                            return;
                        }

                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(scaledIndex, Target.PointerSize),
                            Imm(offset)));
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Lea,
                            Reg(destination, Target.PointerSize),
                            X86Operand.Memory(baseRegister, 0, Target.PointerSize, scaledIndex, 1)));
                        return;
                    }

                    int indexUseIndex = RequireCodegenUseIndexForOperand(node, 1, "pointer index");
                    if (!node.Uses[indexUseIndex].IsRegister)
                        throw Unsupported(node, "Pointer element address requires a register index operand");

                    X86Register indexRegister = ToX86Register(node.Uses[indexUseIndex].Register, Target);
                    if (indexKind == GenStackKind.I4)
                    {
                        if (Target.Is32Bit)
                        {
                            if (scaledIndex != indexRegister)
                                _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(scaledIndex, 4), Reg(indexRegister, 4)));
                        }
                        else
                        {
                            _owner.Emit(X86Instruction.Binary(
                                X86InstrKind.Movsxd,
                                Reg(scaledIndex, 8),
                                Reg(indexRegister, 4)));
                        }
                    }
                    else
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(scaledIndex, Target.PointerSize),
                            Reg(indexRegister, Target.PointerSize)));
                    }

                    if (scale is 1 or 2 or 4 or 8)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Lea,
                            Reg(destination, Target.PointerSize),
                            X86Operand.Memory(baseRegister, 0, Target.PointerSize, scaledIndex, scale)));
                        return;
                    }

                    _owner.Emit(X86Instruction.Ternary(
                        X86InstrKind.Imul,
                        Reg(scaledIndex, Target.PointerSize),
                        Reg(scaledIndex, Target.PointerSize),
                        Imm(scale)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Lea,
                        Reg(destination, Target.PointerSize),
                        X86Operand.Memory(baseRegister, 0, Target.PointerSize, scaledIndex, 1)));
                }

                private void EmitPointerDifference(GenTree node)
                {
                    if (node.Uses.Length < 2 || node.Results.Length != 1)
                        throw Unsupported(node, "Pointer difference requires two operands and one result");

                    int leftUseIndex = RequireCodegenUseIndexForOperand(node, 0, "pointer difference left operand");
                    int rightUseIndex = RequireCodegenUseIndexForOperand(node, 1, "pointer difference right operand");
                    if (!node.Uses[leftUseIndex].IsRegister || !node.Uses[rightUseIndex].IsRegister)
                        throw Unsupported(node, "Pointer difference requires register operands");

                    int size = Target.PointerSize;
                    X86Register destination = ToX86Register(RequireResultRegister(node), Target);
                    X86Register left = ToX86Register(node.Uses[leftUseIndex].Register, Target);
                    X86Register right = ToX86Register(node.Uses[rightUseIndex].Register, Target);

                    if (destination == right && destination != left)
                    {
                        // Subtracting in place would give the operands the wrong way round
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(destination, size), Reg(left, size)));
                        _owner.Emit(X86Instruction.Unary(X86InstrKind.Neg, Reg(destination, size)));
                    }
                    else
                    {
                        if (destination != left)
                            _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(destination, size), Reg(left, size)));
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(destination, size), Reg(right, size)));
                    }

                    long scale = node.Int32 > 0 ? node.Int32 : 1;
                    if (scale == 1)
                        return;

                    int shift = 0;
                    while ((scale & 1) == 0)
                    {
                        scale >>= 1;
                        shift++;
                    }

                    // The byte difference is an exact multiple of the element size, so the power of two
                    // divides out arithmetically even when the difference is negative
                    if (shift != 0)
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Sar, Reg(destination, size), Imm(shift)));

                    if (scale == 1)
                        return;

                    // The rest is odd, so it divides out by multiplying with its modular inverse - exact
                    // for the same reason, and it needs no fixed accumulator or data register
                    X86Register scratch = ToX86Register(RequireInternalGeneralRegister(node, 0), Target);
                    if (scratch == destination)
                        throw Unsupported(node, "Pointer difference scratch register conflicts with the result register");

                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(scratch, size),
                        Imm(ModularInverse(scale, size))));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Imul,
                        Reg(destination, size),
                        Reg(scratch, size)));
                }

                private static long ModularInverse(long value, int size)
                {
                    ulong odd = unchecked((ulong)value);
                    ulong inverse = odd;
                    for (int i = 0; i < 6; i++)
                        inverse = unchecked(inverse * (2UL - odd * inverse));
                    return size == 8 ? unchecked((long)inverse) : unchecked((int)(uint)inverse);
                }

                private void EmitRuntimeTypeCheck(GenTree node, bool throwOnFailure)
                {
                    RuntimeType targetType = RequireRuntimeType(node);
                    if (throwOnFailure && !targetType.IsReferenceType)
                        throw Unsupported(node, "CastClass target must be a reference type");

                    X86Register source = ToX86Register(RequireUseRegister(node, 0), Target);
                    X86Register destination = ToX86Register(RequireResultRegister(node), Target);
                    string success = _owner.CreateLocalLabel($"{_methodLabel}_type_check_success");
                    string failure = _owner.CreateLocalLabel($"{_methodLabel}_type_check_failure");
                    string done = _owner.CreateLocalLabel($"{_methodLabel}_type_check_done");

                    _owner.Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(source, 8)));
                    PushTypeCheckScratch();
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R11, 8),
                        Mem(X86Register.Rsp, 24, 8)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Test,
                        Reg(X86Register.R11, 8),
                        Reg(X86Register.R11, 8)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(success, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, 8),
                        Mem(X86Register.R11, 0, 8)));
                    _owner.EmitLea(X86Register.Rax, _owner.GetTypeDescriptorLabel(targetType));
                    EmitLoadedTypeAssignabilityCheck(success, failure);

                    _owner.DefineLabel(failure);
                    PopTypeCheckScratch();
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Add,
                        Reg(X86Register.Rsp, Target.PointerSize),
                        Imm(8)));
                    if (throwOnFailure)
                    {
                        EmitManagedExceptionThrow(node, "InvalidCastException");
                    }
                    else
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Xor,
                            Reg(destination, 8),
                            Reg(destination, 8)));
                        EmitJump(done);
                    }

                    _owner.DefineLabel(success);
                    PopTypeCheckScratch();
                    _owner.Emit(X86Instruction.Unary(X86InstrKind.Pop, Reg(destination, 8)));
                    _owner.DefineLabel(done);
                }

                private void EmitFrameOperation(GenTree node)
                {
                    switch (node.FrameOperation)
                    {
                        case FrameOperation.AllocateFrame:
                            if (node.Immediate != 0)
                            {
                                if (ProbesStack)
                                {
                                    for (long offset = StackPageSize; offset <= node.Immediate; offset += StackPageSize)
                                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Test, Mem(X86Register.Rsp, -offset, 4), Reg(X86Register.Rax, 4)));
                                }
                                _owner.Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rsp, Target.PointerSize), Imm(node.Immediate)));
                            }
                            return;
                        case FrameOperation.FreeFrame:
                            if (node.Immediate != 0)
                                _owner.Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rsp, Target.PointerSize), Imm(node.Immediate)));
                            return;
                        case FrameOperation.EstablishFramePointer:
                            _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rbp, Target.PointerSize), Reg(X86Register.Rsp, Target.PointerSize)));
                            return;
                        case FrameOperation.RestoreStackPointerFromFramePointer:
                            _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rsp, Target.PointerSize), Reg(X86Register.Rbp, Target.PointerSize)));
                            return;
                        case FrameOperation.SaveCalleeSavedRegister:
                            if (node.Results.Length != 1 || !node.Results[0].IsFrameSlot ||
                                node.Uses.Length != 1 || !node.Uses[0].IsRegister)
                            {
                                throw Unsupported(node, "invalid callee-saved register save");
                            }
                            EmitStore(
                                node.Results[0],
                                node.Uses[0].Register,
                                node.Results[0].FrameSlotSize > 0 ? node.Results[0].FrameSlotSize : RegisterInfo.RegisterSaveSize(Target, node.Uses[0].Register));
                            return;
                        case FrameOperation.RestoreCalleeSavedRegister:
                            if (node.Results.Length != 1 || !node.Results[0].IsRegister ||
                                node.Uses.Length != 1 || !node.Uses[0].IsFrameSlot)
                            {
                                throw Unsupported(node, "invalid callee-saved register restore");
                            }
                            EmitLoad(
                                node.Results[0].Register,
                                node.Uses[0],
                                node.Uses[0].FrameSlotSize > 0 ? node.Uses[0].FrameSlotSize : RegisterInfo.RegisterSaveSize(Target, node.Results[0].Register));
                            return;
                        case FrameOperation.EnterFuncletFrame:
                            EmitFuncletProlog(node);
                            return;
                        case FrameOperation.LeaveFuncletFrame:
                            return;
                        case FrameOperation.SaveReturnAddress:
                        case FrameOperation.RestoreReturnAddress:
                            throw Unsupported(node, "return addresses are maintained by the hardware stack");
                        default:
                            throw Unsupported(node, $"unsupported frame operation {node.FrameOperation}");
                    }
                }

                private void EmitMove(GenTree node)
                {
                    if (node.Results.Length != 1 || node.Uses.Length != 1)
                        throw Unsupported(node, "move requires one source and one destination");
                    RegisterOperand destination = node.Results[0];
                    RegisterOperand source = node.Uses[0];
                    int size = StorageSize(ValueType(node), ValueStackKind(node), destination, source);

                    if (destination.Equals(source))
                        return;
                    if (source.IsAddress)
                    {
                        if (!destination.IsRegister)
                            throw Unsupported(node, "address move destination is not a register");
                        EmitLoadAddress(destination.Register, source);
                        return;
                    }
                    if (source.IsRegister && destination.IsRegister)
                    {
                        EmitRegisterMove(destination.Register, source.Register, size);
                        return;
                    }
                    if (!source.IsRegister && destination.IsRegister)
                    {
                        EmitLoad(destination.Register, source, size, IsSignedNarrowInteger(node));
                        return;
                    }
                    if (source.IsRegister && !destination.IsRegister)
                    {
                        EmitStore(destination, source.Register, size);
                        return;
                    }
                    EmitMemoryToMemory(destination, source, size);
                }

                private void EmitFloatConstant(GenTree node, int size, byte[] bytes)
                {
                    MachineRegister destination = RequireResultRegister(node);
                    if (MachineRegisters.GetClass(destination) != RegisterClass.Float)
                        throw Unsupported(node, "floating-point constant result is not in a floating-point register");

                    string label = _owner.AddConstantData(bytes, size, size == 4 ? "f32" : "f64");
                    _owner.Emit(X86Instruction.Binary(
                        size == 4 ? X86InstrKind.Movss : X86InstrKind.Movsd,
                        Reg(ToX86Register(destination, Target), size),
                        _owner.SymbolMemory(label, 0, size)));
                }

                private void EmitStaticData(GenTree node)
                {
                    MachineRegister result = RequireResultRegister(node);
                    if (MachineRegisters.GetClass(result) != RegisterClass.General)
                        throw Unsupported(node, "static data address result is not in an integer register");

                    int sourceOffset = node.Int32;
                    int sourceLength;
                    try
                    {
                        sourceLength = checked((int)node.Int64);
                    }
                    catch (OverflowException)
                    {
                        throw Unsupported(node, "static data length does not fit a native image blob");
                    }

                    ImmutableArray<byte> staticData = _method.StaticDataBlob;
                    if (sourceOffset < 0 || sourceLength < 0 || sourceOffset > staticData.Length || sourceLength > staticData.Length - sourceOffset)
                        throw Unsupported(node, "invalid static data blob range");

                    if (sourceLength == 0)
                    {
                        EmitZeroRegister(result);
                        return;
                    }

                    var key = (sourceOffset, sourceLength);
                    if (!_staticDataLabels.TryGetValue(key, out string? label))
                    {
                        byte[] bytes = staticData.AsSpan().Slice(sourceOffset, sourceLength).ToArray();
                        label = _owner.AddConstantData(bytes, 8, $"static_data_M{_method.RuntimeMethod.MethodId}");
                        _staticDataLabels.Add(key, label);
                    }

                    _owner.EmitLea(ToX86Register(result, Target), label);
                }

                private void EmitLocalLike(GenTree node)
                {
                    bool isLoad = node.TreeKind is GenTreeKind.Local or GenTreeKind.Arg or GenTreeKind.Temp;
                    bool isStore = node.TreeKind is GenTreeKind.StoreLocal or GenTreeKind.StoreArg or GenTreeKind.StoreTemp;
                    RuntimeType? type = node.LocalDescriptor?.Type ?? node.RuntimeType ?? node.Type;
                    GenStackKind kind = node.LocalDescriptor?.StackKind ?? node.StackKind;
                    int size = StorageSize(type, kind);

                    if (isStore && IsContainedDefaultValue(node, 0))
                    {
                        ZeroFrame(FrameSlotForLocalLike(node, size, RegisterClass.General), size);
                        return;
                    }

                    if (node.Results.Length > 1 || node.Uses.Length > 1)
                    {
                        if (isLoad && node.Uses.Length == 0)
                        {
                            EmitLocalLikeMultiLoad(node);
                            return;
                        }

                        if (isStore && node.Results.Length == 0)
                        {
                            EmitLocalLikeMultiStore(node);
                            return;
                        }

                        if (node.Results.Length == node.Uses.Length)
                        {
                            RuntimeType? valueType = LocalLikeLoadResultType(node) ?? LocalLikeStoreSourceType(node) ?? type;
                            GenStackKind valueKind = !node.RegisterResults.IsDefaultOrEmpty
                                ? LocalLikeLoadResultKind(node, valueType)
                                : LocalLikeStoreSourceKind(node, valueType);
                            var abi = MachineAbi.ClassifyStorageValue(valueType, valueKind, Target);
                            var segments = MachineAbi.GetRegisterSegments(abi, Target);
                            if (segments.Length != node.Results.Length)
                                throw Unsupported(node, "multi-register local, argument, or temp fragment count does not match its storage ABI");

                            for (int i = 0; i < segments.Length; i++)
                                EmitMoveBetween(node.Results[i], node.Uses[i], segments[i].Size, IsSignedNarrowInteger(node));
                            return;
                        }

                        throw Unsupported(node, "multi-register local, argument, or temp shape has mismatched source and destination fragment counts");
                    }

                    if (isLoad && node.Uses.Length == 0 && node.Results.Length == 1)
                    {
                        RegisterOperand home = FrameSlotForLocalLike(node, size, node.Results[0].RegisterClass);
                        if (node.Results[0].IsRegister)
                            EmitLoad(node.Results[0].Register, home, size, IsSignedNarrowInteger(node));
                        else
                            EmitMemoryToMemory(node.Results[0], home, size);
                        return;
                    }

                    if (isStore && node.Results.Length == 0 && node.Uses.Length == 1)
                    {
                        RegisterOperand home = FrameSlotForLocalLike(node, size, node.Uses[0].RegisterClass);
                        if (node.Uses[0].IsRegister)
                            EmitStore(home, node.Uses[0].Register, size);
                        else
                            EmitMemoryToMemory(home, node.Uses[0], size);
                        return;
                    }

                    if (node.Results.Length == 1 && node.Uses.Length == 1)
                    {
                        EmitMoveBetween(node.Results[0], node.Uses[0], size, IsSignedNarrowInteger(node));
                        return;
                    }

                    if (node.Results.Length == 0 && node.Uses.Length == 0)
                        return;

                    throw Unsupported(node, "unsupported local, argument, or temp operand shape");
                }

                private void EmitLocalLikeMultiLoad(GenTree node)
                {
                    RuntimeType? valueType = LocalLikeLoadResultType(node);
                    GenStackKind valueKind = LocalLikeLoadResultKind(node, valueType);
                    RuntimeType? slotType = node.LocalDescriptor?.Type ?? node.RuntimeType ?? node.Type ?? valueType;
                    GenStackKind slotKind = node.LocalDescriptor?.StackKind ?? node.StackKind;
                    RegisterOperand slot = FrameSlotForLocalLike(node, StorageSize(slotType, slotKind), RegisterClass.General);
                    var abi = MachineAbi.ClassifyStorageValue(valueType, valueKind, Target);
                    var segments = MachineAbi.GetRegisterSegments(abi, Target);
                    if (segments.Length != node.Results.Length)
                        throw Unsupported(node, "multi-register local, argument, or temp load fragment count does not match result ABI");

                    for (int i = 0; i < segments.Length; i++)
                    {
                        AbiRegisterSegment segment = segments[i];
                        RegisterOperand source = FrameSlotFragment(slot, segment);
                        RegisterOperand destination = node.Results[i];
                        if (destination.IsRegister)
                        {
                            EmitAggregateSegmentLoad(destination.Register, FrameBase(source), EffectiveFrameOffset(source), segment);
                            continue;
                        }
                        if (destination.IsFrameSlot)
                        {
                            EmitMemoryToMemory(destination, source, segment.Size);
                            continue;
                        }
                        throw Unsupported(node, "multi-register local, argument, or temp load destination is not addressable");
                    }
                }

                private void EmitLocalLikeMultiStore(GenTree node)
                {
                    RuntimeType? valueType = LocalLikeStoreSourceType(node);
                    GenStackKind valueKind = LocalLikeStoreSourceKind(node, valueType);
                    RuntimeType? slotType = node.LocalDescriptor?.Type ?? node.RuntimeType ?? node.Type ?? valueType;
                    GenStackKind slotKind = node.LocalDescriptor?.StackKind ?? node.StackKind;
                    RegisterOperand slot = FrameSlotForLocalLike(node, StorageSize(slotType, slotKind), RegisterClass.General);
                    var abi = MachineAbi.ClassifyStorageValue(valueType, valueKind, Target);
                    var segments = MachineAbi.GetRegisterSegments(abi, Target);
                    if (segments.Length != node.Uses.Length)
                        throw Unsupported(node, "multi-register local, argument, or temp store fragment count does not match source ABI");

                    for (int i = 0; i < segments.Length; i++)
                    {
                        AbiRegisterSegment segment = segments[i];
                        RegisterOperand destination = FrameSlotFragment(slot, segment);
                        RegisterOperand source = node.Uses[i];
                        if (source.IsRegister)
                        {
                            EmitAggregateSegmentStore(source.Register, FrameBase(destination), EffectiveFrameOffset(destination), segment);
                            continue;
                        }
                        if (source.IsFrameSlot)
                        {
                            EmitMemoryToMemory(destination, source, segment.Size);
                            continue;
                        }
                        throw Unsupported(node, "multi-register local, argument, or temp store source is not addressable");
                    }
                }

                private void EmitAddressTree(GenTree node)
                {
                    MachineRegister destination = RequireResultRegister(node);
                    if (node.Uses.Length == 1)
                    {
                        EmitLoadAddress(destination, node.Uses[0]);
                        return;
                    }
                    if (node.Uses.Length == 0)
                    {
                        EmitLoadAddress(destination, FrameSlotForAddress(node));
                        return;
                    }
                    throw Unsupported(node, "address tree has an invalid operand shape");
                }

                // A store to a promoted field of a local struct defines the field's own value rather than writing memory
                private bool TryEmitSsaPromotedFieldDefinition(GenTree node, RuntimeField field)
                {
                    if (!node.SsaStoreTargetName.HasValue || node.LocalDescriptor?.IsStructField != true)
                        return false;
                    if (node.Results.Length == 0 && node.Uses.Length == 0)
                        return true;

                    RuntimeType fieldType = field.FieldType;
                    GenStackKind fieldKind = MachineAbi.StackKindForType(fieldType, Target);
                    var segments = MachineAbi.GetRegisterSegments(MachineAbi.ClassifyStorageValue(fieldType, fieldKind, Target), Target);
                    if (node.Results.Length > 1 && segments.Length != node.Results.Length)
                        throw Unsupported(node, "SSA promoted field definition fragment count does not match storage ABI");

                    if (node.Uses.Length == 0 && node.Operands.Length > 1 && node.Operands[1].Kind == GenTreeKind.DefaultValue)
                    {
                        for (int i = 0; i < node.Results.Length; i++)
                            EmitZeroOperand(node, node.Results[i], node.Results.Length > 1 ? segments[i].Size : StorageSize(fieldType, fieldKind));
                        return true;
                    }

                    if (node.Results.Length != node.Uses.Length)
                        throw Unsupported(node, "SSA promoted field definition has mismatched source and destination fragment counts");
                    bool signed = !IsUnsigned(fieldType);
                    for (int i = 0; i < node.Results.Length; i++)
                    {
                        int size = node.Results.Length > 1 ? segments[i].Size : StorageSize(fieldType, fieldKind, node.Results[i], node.Uses[i]);
                        EmitMoveBetween(node.Results[i], node.Uses[i], size, signed);
                    }
                    return true;
                }

                private void EmitFunctionPointer(GenTree node)
                {
                    RuntimeMethod method = node.Method ?? throw Unsupported(node, "function pointer has no target method");
                    _owner.EmitLea(ToX86Register(RequireResultRegister(node), Target), _owner.ResolveMethodLabel(method));
                }

                private void EmitField(GenTree node)
                {
                    RuntimeField field = node.Field ?? throw Unsupported(node, "Field node has no field metadata");
                    if (field.IsStatic)
                        throw Unsupported(node, "Instance field node references a static field");

                    if (node.TreeKind == GenTreeKind.StoreField && TryEmitSsaPromotedFieldDefinition(node, field))
                        return;

                    RuntimeType fieldType = field.FieldType;
                    GenStackKind kind = MachineAbi.StackKindForType(fieldType, Target);
                    int instanceUseIndex = RequireCodegenUseIndexForOperand(node, 0, "field instance");
                    if (!node.Uses[instanceUseIndex].IsRegister)
                        throw Unsupported(node, "Instance field operation has no instance register");

                    X86Register instance = ToX86Register(node.Uses[instanceUseIndex].Register, Target);
                    if ((node.Flags & GenTreeFlags.NullCheckEliminated) == 0)
                        EmitNullCheck(node, instance, "field");

                    switch (node.TreeKind)
                    {
                        case GenTreeKind.FieldAddr:
                            if (node.Results.Length != 1 || !node.Results[0].IsRegister)
                                throw Unsupported(node, "Field address requires one register result");
                            _owner.Emit(X86Instruction.Binary(
                                X86InstrKind.Lea,
                                Reg(ToX86Register(node.Results[0].Register, Target), Target.PointerSize),
                                Mem(instance, field.Offset, Target.PointerSize)));
                            return;

                        case GenTreeKind.Field:
                            EmitValueFromAddress(node, fieldType, kind, instance, field.Offset);
                            return;

                        case GenTreeKind.StoreField:
                            {
                                if (IsContainedDefaultValue(node, 1))
                                {
                                    EmitZeroAddress(node, instance, field.Offset, StorageSize(fieldType, kind));
                                    return;
                                }
                                EmitValueToAddress(
                                    node,
                                    RequireCodegenUseIndexForOperand(node, 1, "field store value"),
                                    fieldType,
                                    kind,
                                    instance,
                                    field.Offset);
                                return;
                            }

                        default:
                            throw Unsupported(node, "Unsupported instance field operation");
                    }
                }

                private void EmitStaticField(GenTree node)
                {
                    RuntimeField field = node.Field ?? throw Unsupported(node, "Static field node has no field metadata");
                    if (!field.IsStatic)
                        throw Unsupported(node, "Static field node references an instance field");

                    RuntimeType fieldType = field.FieldType;
                    GenStackKind kind = MachineAbi.StackKindForType(fieldType, Target);
                    switch (node.TreeKind)
                    {
                        case GenTreeKind.StaticFieldAddr:
                            if (node.Results.Length != 1 || !node.Results[0].IsRegister)
                                throw Unsupported(node, "Static field address requires one register result");
                            EmitStaticFieldAddress(ToX86Register(node.Results[0].Register, Target), field);
                            return;

                        case GenTreeKind.StaticField:
                            {
                                X86Register address = SelectAddressScratch(node, X86Register.Invalid);
                                EmitStaticFieldAddress(address, field);
                                EmitValueFromAddress(node, fieldType, kind, address);
                                return;
                            }

                        case GenTreeKind.StoreStaticField:
                            {
                                X86Register address = SelectAddressScratch(node, X86Register.Invalid);
                                EmitStaticFieldAddress(address, field);
                                if (IsContainedDefaultValue(node, 0))
                                {
                                    EmitZeroAddress(node, address, StorageSize(fieldType, kind));
                                    return;
                                }
                                EmitValueToAddress(
                                    node,
                                    RequireCodegenUseIndexForOperand(node, 0, "static field store value"),
                                    fieldType,
                                    kind,
                                    address);
                                return;
                            }

                        default:
                            throw Unsupported(node, "Unsupported static field operation");
                    }
                }

                private void EmitStaticFieldAddress(X86Register destination, RuntimeField field)
                {
                    if (!field.IsThreadStatic)
                    {
                        _owner.EmitLea(destination, _owner.GetStaticStorageLabel(field.DeclaringType), field.Offset);
                        return;
                    }

                    int offset = checked(_owner.GetThreadStaticOffset(field.DeclaringType) + field.Offset);
                    _owner.EmitThreadStatics(destination);
                    if (offset != 0)
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(destination, Target.PointerSize), Imm(offset)));
                }

                private void EmitExplicitNullCheck(GenTree node)
                {
                    if (node.Uses.Length != 1 || node.Results.Length != 0 || !node.Uses[0].IsRegister)
                        throw Unsupported(node, "Null check requires one register use and no result");
                    if ((node.Flags & GenTreeFlags.NullCheckEliminated) != 0)
                        return;

                    EmitNullCheck(node, ToX86Register(node.Uses[0].Register, Target), "explicit_nullcheck");
                }

                private void EmitBoundsCheck(GenTree node)
                {
                    if (node.Uses.Length != 2 || node.Results.Length != 0 || !node.Uses[0].IsRegister || !node.Uses[1].IsRegister)
                        throw Unsupported(node, "Bounds check requires index and length registers and no result");

                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Cmp,
                        Reg(ToX86Register(node.Uses[0].Register, Target), 4),
                        Reg(ToX86Register(node.Uses[1].Register, Target), 4)));
                    EmitThrowIf(node, X86Condition.Ae, "IndexOutOfRangeException", "index_in_range");
                }

                private void EmitArray(GenTree node)
                {
                    if (node.TreeKind == GenTreeKind.ArrayLength)
                    {
                        EmitArrayLength(node);
                        return;
                    }

                    if (node.TreeKind == GenTreeKind.ArrayDataRef)
                    {
                        EmitArrayDataReference(node);
                        return;
                    }

                    RuntimeType elementType = node.RuntimeType ?? node.Type ??
                        throw Unsupported(node, "Typed array operation has no element runtime type");

                    switch (node.TreeKind)
                    {
                        case GenTreeKind.ArrayElement:
                            EmitArrayElementLoad(node, elementType);
                            return;
                        case GenTreeKind.ArrayElementAddr:
                            EmitArrayElementAddressResult(node, elementType);
                            return;
                        case GenTreeKind.StoreArrayElement:
                            EmitArrayElementStore(node, elementType);
                            return;
                        default:
                            throw Unsupported(node, "Unsupported array operation");
                    }
                }

                private void EmitArrayLength(GenTree node)
                {
                    if (node.Results.Length != 1 || !node.Results[0].IsRegister)
                        throw Unsupported(node, "Array length requires one register result");

                    int arrayUseIndex = RequireCodegenUseIndexForOperand(node, 0, "array length");
                    if (!node.Uses[arrayUseIndex].IsRegister)
                        throw Unsupported(node, "Array length requires a register array operand");

                    X86Register array = ToX86Register(node.Uses[arrayUseIndex].Register, Target);
                    X86Register result = ToX86Register(node.Results[0].Register, Target);
                    if ((node.Flags & GenTreeFlags.NullCheckEliminated) == 0)
                        EmitNullCheck(node, array, "array_length");

                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(result, 4),
                        Mem(array, Target.ArrayLengthOffset, 4)));
                }

                private void EmitArrayDataReference(GenTree node)
                {
                    if (node.Results.Length != 1 || !node.Results[0].IsRegister)
                        throw Unsupported(node, "Array data reference requires one register result");

                    int arrayUseIndex = RequireCodegenUseIndexForOperand(node, 0, "array data reference");
                    if (!node.Uses[arrayUseIndex].IsRegister)
                        throw Unsupported(node, "Array data reference requires a register array operand");

                    X86Register array = ToX86Register(node.Uses[arrayUseIndex].Register, Target);
                    if ((node.Flags & GenTreeFlags.NullCheckEliminated) == 0)
                        EmitNullCheck(node, array, "array_data");

                    _owner.Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(X86Register.R10, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(X86Register.R11, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, 8),
                        PreservedScratchSource(array, 8)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, 8),
                        Mem(X86Register.R10, 0, 8)));
                    EmitMethodTableElementType(X86Register.R11, X86Register.R10);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.R11, 4), Imm(0x18)));
                    _owner.Emit(X86Instruction.Unary(X86InstrKind.Pop, Reg(X86Register.R11, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Unary(X86InstrKind.Pop, Reg(X86Register.R10, Target.PointerSize)));
                    EmitThrowIf(node, X86Condition.Ne, "ArrayTypeMismatchException", "array_data_valid");

                    X86Register destination = ToX86Register(node.Results[0].Register, Target);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Lea,
                        Reg(destination, 8),
                        Mem(array, Target.ArrayDataOffset, 8)));
                }

                private void EmitArrayElementAddressResult(GenTree node, RuntimeType elementType)
                {
                    if (node.Results.Length != 1 || !node.Results[0].IsRegister)
                        throw Unsupported(node, "Array element address requires one register result");

                    EmitArrayElementAccessChecks(node, elementType, requireExact: true);
                    X86Register address = ToX86Register(node.Results[0].Register, Target);
                    X86Register scaledIndex = SelectAddressScratch(node, address);
                    ComputeArrayElementAddress(node, elementType, scaledIndex, address, nullChecked: true);
                }

                private void EmitArrayElementLoad(GenTree node, RuntimeType elementType)
                {
                    int size = ArrayElementSize(elementType);
                    EmitArrayElementAccessChecks(node, elementType, requireExact: false);

                    if (IsAggregate(elementType, MachineAbi.StackKindForType(elementType, Target)) || size is not (1 or 2 or 4 or 8))
                    {
                        X86Register address = SelectAddressScratch(node, X86Register.Invalid);
                        ComputeArrayElementAddress(node, elementType, address, address, nullChecked: true);
                        EmitValueFromAddress(node, elementType, MachineAbi.StackKindForType(elementType, Target), address);
                        return;
                    }

                    if (node.Results.Length != 1 || !node.Results[0].IsRegister)
                        throw Unsupported(node, "Array element load requires one register result");

                    EmitScalarLoad(
                        ToX86Register(node.Results[0].Register, Target),
                        ArrayElementMemory(node, elementType, nullChecked: true, size: size),
                        elementType,
                        size);
                }

                private void EmitArrayElementStore(GenTree node, RuntimeType elementType)
                {
                    int arrayUseIndex = RequireCodegenUseIndexForOperand(node, 0, "array-element store array");
                    if (!node.Uses[arrayUseIndex].IsRegister)
                        throw Unsupported(node, "Array-element store requires a register array operand");

                    int size = ArrayElementSize(elementType);
                    X86Register array = ToX86Register(node.Uses[arrayUseIndex].Register, Target);
                    EmitArrayElementAccessChecks(node, elementType, requireExact: false, arrayUseIndex: arrayUseIndex);

                    if (IsAggregate(elementType, MachineAbi.StackKindForType(elementType, Target)) || size is not (1 or 2 or 4 or 8))
                    {
                        X86Register address = SelectAddressScratch(node, X86Register.Invalid);
                        ComputeArrayElementAddress(node, elementType, address, address, arrayUseIndex, nullChecked: true);
                        if (IsContainedDefaultValue(node, 2))
                        {
                            EmitZeroAddress(node, address, size);
                            return;
                        }
                        EmitValueToAddress(
                            node,
                            RequireCodegenUseIndexForOperand(node, 2, "array-element store value"),
                            elementType,
                            MachineAbi.StackKindForType(elementType, Target),
                            address);
                        return;
                    }

                    X86Operand addressOperand = ArrayElementMemory(
                        node,
                        elementType,
                        arrayUseIndex: arrayUseIndex,
                        nullChecked: true,
                        size: size);
                    if (IsContainedDefaultValue(node, 2))
                    {
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, addressOperand, Imm(0)));
                        return;
                    }

                    int valueUseIndex = RequireCodegenUseIndexForOperand(node, 2, "array-element store value");
                    if (!node.Uses[valueUseIndex].IsRegister)
                        throw Unsupported(node, "Array-element scalar store requires a register value operand");

                    X86Register value = ToX86Register(node.Uses[valueUseIndex].Register, Target);
                    if (elementType.IsReferenceType)
                        EmitArrayReferenceStoreCheck(node, array, value);

                    EmitScalarStore(addressOperand, value, size);
                }

                private void ComputeArrayElementAddress(
                    GenTree node,
                    RuntimeType elementType,
                    X86Register scaledIndex,
                    X86Register destination,
                    int arrayUseIndex = -1,
                    bool nullChecked = false)
                {
                    if (arrayUseIndex < 0)
                        arrayUseIndex = RequireCodegenUseIndexForOperand(node, 0, "array operand");
                    int indexUseIndex = RequireCodegenUseIndexForOperand(node, 1, "array index");
                    if (!node.Uses[arrayUseIndex].IsRegister || !node.Uses[indexUseIndex].IsRegister)
                        throw Unsupported(node, "Array element access requires register operands");

                    X86Register array = ToX86Register(node.Uses[arrayUseIndex].Register, Target);
                    X86Register index = ToX86Register(node.Uses[indexUseIndex].Register, Target);
                    if (OperandStackKind(node, 1) != GenStackKind.I4)
                        throw Unsupported(node, "x86 indexed array access currently requires an Int32 index");
                    if (!nullChecked && (node.Flags & GenTreeFlags.NullCheckEliminated) == 0)
                        EmitNullCheck(node, array, "array");

                    if ((node.Flags & GenTreeFlags.BoundsCheckEliminated) == 0)
                        EmitArrayBoundsCheck(node, array, index);

                    int elementSize = ArrayElementSize(elementType);
                    if (elementSize <= 0)
                        throw Unsupported(node, "Array element size is not positive");
                    if (scaledIndex != index)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(scaledIndex, 4),
                            Reg(index, 4)));
                    }
                    if (elementSize != 1)
                    {
                        _owner.Emit(X86Instruction.Ternary(
                            X86InstrKind.Imul,
                            Reg(scaledIndex, Target.PointerSize),
                            Reg(scaledIndex, Target.PointerSize),
                            Imm(elementSize)));
                    }
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Lea,
                        Reg(destination, Target.PointerSize),
                        X86Operand.Memory(array, (Target.ArrayDataOffset + node.Int32), Target.PointerSize, scaledIndex, 1)));
                }

                private X86Operand ArrayElementMemory(
                    GenTree node,
                    RuntimeType elementType,
                    int arrayUseIndex = -1,
                    bool nullChecked = false,
                    int size = 0)
                {
                    if (arrayUseIndex < 0)
                        arrayUseIndex = RequireCodegenUseIndexForOperand(node, 0, "array operand");
                    int indexUseIndex = RequireCodegenUseIndexForOperand(node, 1, "array index");
                    if (!node.Uses[arrayUseIndex].IsRegister || !node.Uses[indexUseIndex].IsRegister)
                        throw Unsupported(node, "Array element access requires register operands");

                    X86Register array = ToX86Register(node.Uses[arrayUseIndex].Register, Target);
                    X86Register index = ToX86Register(node.Uses[indexUseIndex].Register, Target);
                    if (OperandStackKind(node, 1) != GenStackKind.I4)
                        throw Unsupported(node, "x86 indexed array access currently requires an Int32 index");
                    if (!nullChecked && (node.Flags & GenTreeFlags.NullCheckEliminated) == 0)
                        EmitNullCheck(node, array, "array");

                    if ((node.Flags & GenTreeFlags.BoundsCheckEliminated) == 0)
                        EmitArrayBoundsCheck(node, array, index);

                    int elementSize = ArrayElementSize(elementType);
                    if (elementSize is not (1 or 2 or 4 or 8))
                        throw Unsupported(node, "x86 indexed array addressing requires a 1, 2, 4, or 8 byte element");
                    return X86Operand.Memory(
                        array,
                        (Target.ArrayDataOffset + node.Int32),
                        size == 0 ? elementSize : size,
                        index,
                        elementSize);
                }

                private void EmitArrayBoundsCheck(GenTree node, X86Register array, X86Register index)
                {
                    if (node.HasBoundsCheckIndexOverride)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Cmp,
                            Mem(array, Target.ArrayLengthOffset, 4),
                            Imm(node.BoundsCheckIndexOverride)));
                        EmitThrowIf(node, X86Condition.Be, "IndexOutOfRangeException", "array_index_in_range");
                        return;
                    }

                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Cmp,
                        Reg(index, 4),
                        Mem(array, Target.ArrayLengthOffset, 4)));
                    EmitThrowIf(node, X86Condition.Ae, "IndexOutOfRangeException", "array_index_in_range");
                }

                /// <summary>Emits the null check every array access owes, and the element type check only where covariance can break it</summary>
                private void EmitArrayElementAccessChecks(
                    GenTree node,
                    RuntimeType elementType,
                    bool requireExact,
                    int arrayUseIndex = -1)
                {
                    if (arrayUseIndex < 0)
                        arrayUseIndex = RequireCodegenUseIndexForOperand(node, 0, "array operand");
                    if (!node.Uses[arrayUseIndex].IsRegister)
                        throw Unsupported(node, "Array type check requires a register array operand");

                    X86Register array = ToX86Register(node.Uses[arrayUseIndex].Register, Target);
                    if ((node.Flags & GenTreeFlags.NullCheckEliminated) == 0)
                        EmitNullCheck(node, array, "array_type");

                    if (!GenTree.RequiresArrayElementTypeCheck(node.Kind, elementType))
                        return;

                    string done = _owner.CreateLocalLabel($"{_methodLabel}_array_element_type_ok_{node.LinearId}");
                    string fail = _owner.CreateLocalLabel($"{_methodLabel}_array_element_type_fail_{node.LinearId}");
                    string cleanupDone = _owner.CreateLocalLabel($"{_methodLabel}_array_element_type_cleanup_ok_{node.LinearId}");
                    string cleanupFail = _owner.CreateLocalLabel($"{_methodLabel}_array_element_type_cleanup_fail_{node.LinearId}");

                    PushTypeCheckScratch();
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, 8),
                        PreservedTypeCheckScratchSource(array, 8)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, 8),
                        Mem(X86Register.R10, 0, 8)));
                    EmitMethodTableElementType(X86Register.R11, X86Register.R10);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.R11, 4), Imm(node.Int32 == 0 ? 0x18 : 0x17)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.Ne,
                        X86Operand.SymbolOperand(cleanupFail, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, 8),
                        Mem(X86Register.R10, 8, 8)));
                    _owner.EmitLea(X86Register.Rax, _owner.GetTypeDescriptorLabel(elementType));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Cmp,
                        Reg(X86Register.R10, 8),
                        Reg(X86Register.Rax, 8)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(cleanupDone, 4, X86ObjectRelocationKind.Relative32)));

                    if (!requireExact && elementType.IsReferenceType)
                        EmitLoadedTypeAssignabilityCheck(cleanupDone, cleanupFail);
                    else
                        EmitJump(cleanupFail);

                    _owner.DefineLabel(cleanupDone);
                    PopTypeCheckScratch();
                    EmitJump(done);
                    _owner.DefineLabel(cleanupFail);
                    PopTypeCheckScratch();
                    EmitJump(fail);

                    _owner.DefineLabel(fail);
                    EmitManagedExceptionThrow(node, "ArrayTypeMismatchException");
                    _owner.DefineLabel(done);
                }

                private void EmitArrayReferenceStoreCheck(GenTree node, X86Register array, X86Register value)
                {
                    string done = _owner.CreateLocalLabel($"{_methodLabel}_array_store_type_ok_{node.LinearId}");
                    string fail = _owner.CreateLocalLabel($"{_methodLabel}_array_store_type_fail_{node.LinearId}");
                    string cleanupDone = _owner.CreateLocalLabel($"{_methodLabel}_array_store_type_cleanup_ok_{node.LinearId}");
                    string cleanupFail = _owner.CreateLocalLabel($"{_methodLabel}_array_store_type_cleanup_fail_{node.LinearId}");

                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(value, 8), Reg(value, 8)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(done, 4, X86ObjectRelocationKind.Relative32)));

                    PushTypeCheckScratch();
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.Rax, 8),
                        PreservedTypeCheckScratchSource(array, 8)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.Rax, 8),
                        Mem(X86Register.Rax, 0, 8)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.Rax, 8),
                        Mem(X86Register.Rax, 8, 8)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, 8),
                        PreservedTypeCheckScratchSource(value, 8)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, 8),
                        Mem(X86Register.R10, 0, 8)));
                    EmitLoadedTypeAssignabilityCheck(cleanupDone, cleanupFail);

                    _owner.DefineLabel(cleanupDone);
                    PopTypeCheckScratch();
                    EmitJump(done);
                    _owner.DefineLabel(cleanupFail);
                    PopTypeCheckScratch();
                    EmitJump(fail);

                    _owner.DefineLabel(fail);
                    EmitManagedExceptionThrow(node, "ArrayTypeMismatchException");
                    _owner.DefineLabel(done);
                }

                private void EmitLoadedTypeAssignabilityCheck(string success, string failure)
                {
                    const int methodTableRelatedTypeOffset = 8;
                    const int elementTypeFirstInteger = 0x04;
                    const int elementTypeLastInteger = 0x0d;
                    const int elementTypeClass = 0x14;
                    const int elementTypeInterface = 0x15;
                    const int elementTypeSystemArray = 0x16;
                    const int elementTypeArray = 0x17;
                    const int elementTypeSzArray = 0x18;

                    string loop = _owner.CreateLocalLabel($"{_methodLabel}_type_assignability_loop");
                    string targetClass = _owner.CreateLocalLabel($"{_methodLabel}_type_assignability_target_class");
                    string targetInterface = _owner.CreateLocalLabel($"{_methodLabel}_type_assignability_target_interface");
                    string targetSystemArray = _owner.CreateLocalLabel($"{_methodLabel}_type_assignability_target_system_array");
                    string targetSzArray = _owner.CreateLocalLabel($"{_methodLabel}_type_assignability_target_szarray");
                    string targetMdArray = _owner.CreateLocalLabel($"{_methodLabel}_type_assignability_target_mdarray");
                    string arrayElements = _owner.CreateLocalLabel($"{_methodLabel}_type_assignability_array_elements");
                    string referenceElements = _owner.CreateLocalLabel($"{_methodLabel}_type_assignability_reference_elements");
                    string sourceBase = _owner.CreateLocalLabel($"{_methodLabel}_type_assignability_source_base");
                    string variantLoop = _owner.CreateLocalLabel($"{_methodLabel}_type_assignability_variant_loop");
                    string interfaceMap = _owner.CreateLocalLabel($"{_methodLabel}_type_assignability_interface_map");
                    string interfaceLoop = _owner.CreateLocalLabel($"{_methodLabel}_type_assignability_interface_loop");

                    _owner.DefineLabel(loop);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Cmp,
                        Reg(X86Register.R10, 8),
                        Reg(X86Register.Rax, 8)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(success, 4, X86ObjectRelocationKind.Relative32)));
                    EmitMethodTableElementType(X86Register.R11, X86Register.Rax);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.R11, 4), Imm(elementTypeClass)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(targetClass, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.R11, 4), Imm(elementTypeInterface)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(targetInterface, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.R11, 4), Imm(elementTypeSystemArray)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(targetSystemArray, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.R11, 4), Imm(elementTypeSzArray)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(targetSzArray, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.R11, 4), Imm(elementTypeArray)));
                    _owner.Emit(X86Instruction.ConditionalBranch(X86Condition.E,
                        X86Operand.SymbolOperand(targetMdArray, 4, X86ObjectRelocationKind.Relative32)));
                    EmitJump(failure);

                    // The instances a variant delegate converts from list it among their variant cast targets
                    _owner.DefineLabel(targetClass);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.R11, 4), Mem(X86Register.Rax, 0, 4)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(X86Register.R11, 4), Imm((long)RuntimeMethodTables.GenericVarianceFlag)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.Ne,
                        X86Operand.SymbolOperand(targetInterface, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R11, 8),
                        Mem(X86Register.Rax, methodTableRelatedTypeOffset, 8)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(X86Register.R11, 8), Reg(X86Register.R11, 8)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(success, 4, X86ObjectRelocationKind.Relative32)));
                    EmitMethodTableElementType(X86Register.R11, X86Register.R10);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.R11, 4), Imm(elementTypeArray)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(failure, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.R11, 4), Imm(elementTypeSzArray)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(failure, 4, X86ObjectRelocationKind.Relative32)));
                    EmitJump(sourceBase);

                    _owner.DefineLabel(targetSystemArray);
                    EmitMethodTableElementType(X86Register.R11, X86Register.R10);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.R11, 4), Imm(elementTypeArray)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(success, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.R11, 4), Imm(elementTypeSzArray)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(success, 4, X86ObjectRelocationKind.Relative32)));
                    EmitJump(failure);

                    _owner.DefineLabel(targetMdArray);
                    EmitMethodTableElementType(X86Register.R11, X86Register.R10);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.R11, 4), Imm(elementTypeArray)));
                    _owner.Emit(X86Instruction.ConditionalBranch(X86Condition.Ne,
                        X86Operand.SymbolOperand(failure, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.R11, 4), Mem(X86Register.Rax, 4, 4)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.R11, 4), Mem(X86Register.R10, 4, 4)));
                    _owner.Emit(X86Instruction.ConditionalBranch(X86Condition.Ne,
                        X86Operand.SymbolOperand(failure, 4, X86ObjectRelocationKind.Relative32)));
                    EmitJump(arrayElements);
                    _owner.DefineLabel(targetSzArray);
                    EmitMethodTableElementType(X86Register.R11, X86Register.R10);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.R11, 4), Imm(elementTypeSzArray)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.Ne,
                        X86Operand.SymbolOperand(failure, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.DefineLabel(arrayElements);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.Rax, 8),
                        Mem(X86Register.Rax, methodTableRelatedTypeOffset, 8)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, 8),
                        Mem(X86Register.R10, methodTableRelatedTypeOffset, 8)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Cmp,
                        Reg(X86Register.R10, 8),
                        Reg(X86Register.Rax, 8)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(success, 4, X86ObjectRelocationKind.Relative32)));
                    // Integer elements of one size convert, from sbyte up the signed and unsigned element types alternate
                    EmitMethodTableElementType(X86Register.R11, X86Register.Rax);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.R11, 4), Imm(elementTypeFirstInteger)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.R11, 4), Imm(elementTypeLastInteger - elementTypeFirstInteger)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.A,
                        X86Operand.SymbolOperand(referenceElements, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Shr, Reg(X86Register.R11, 4), Imm(1)));
                    EmitMethodTableElementType(X86Register.R10, X86Register.R10);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.R10, 4), Imm(elementTypeFirstInteger)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Shr, Reg(X86Register.R10, 4), Imm(1)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.R10, 4), Reg(X86Register.R11, 4)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(success, 4, X86ObjectRelocationKind.Relative32)));
                    EmitJump(failure);

                    _owner.DefineLabel(referenceElements);
                    EmitMethodTableElementType(X86Register.R11, X86Register.Rax);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.R11, 4), Imm(elementTypeClass)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Cmp,
                        Reg(X86Register.R11, 4),
                        Imm(elementTypeSzArray - elementTypeClass)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.A,
                        X86Operand.SymbolOperand(failure, 4, X86ObjectRelocationKind.Relative32)));
                    EmitMethodTableElementType(X86Register.R11, X86Register.R10);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.R11, 4), Imm(elementTypeClass)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Cmp,
                        Reg(X86Register.R11, 4),
                        Imm(elementTypeSzArray - elementTypeClass)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.A,
                        X86Operand.SymbolOperand(failure, 4, X86ObjectRelocationKind.Relative32)));
                    EmitJump(loop);

                    _owner.DefineLabel(targetInterface);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.R11, 8), Mem(X86Register.R10, RuntimeMethodTables.VariantCastTargetsOffset(Target), 8)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(X86Register.R11, 8), Reg(X86Register.R11, 8)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(interfaceMap, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.DefineLabel(variantLoop);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Mem(X86Register.R11, 0, 8), Reg(X86Register.Rax, 8)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(success, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.R11, 8), Imm(Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Mem(X86Register.R11, 0, 8), Imm(0)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.Ne,
                        X86Operand.SymbolOperand(variantLoop, 4, X86ObjectRelocationKind.Relative32)));

                    _owner.DefineLabel(interfaceMap);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(X86Register.R11, 4), Mem(X86Register.R10, RuntimeMethodTables.VTableSlotCountOffset(Target), 2)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Lea,
                        Reg(X86Register.R11, 8),
                        X86Operand.Memory(X86Register.R10, RuntimeMethodTables.VTableOffset(Target), 8, X86Register.R11, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(X86Register.R10, 4), Mem(X86Register.R10, RuntimeMethodTables.InterfaceCountOffset(Target), 2)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Lea,
                        Reg(X86Register.R10, 8),
                        X86Operand.Memory(X86Register.R11, 0, 8, X86Register.R10, Target.PointerSize)));
                    _owner.DefineLabel(interfaceLoop);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.R11, 8), Reg(X86Register.R10, 8)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(failure, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.R11, 8), Imm(Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Mem(X86Register.R11, -Target.PointerSize, 8), Reg(X86Register.Rax, 8)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.Ne,
                        X86Operand.SymbolOperand(interfaceLoop, 4, X86ObjectRelocationKind.Relative32)));
                    EmitJump(success);

                    _owner.DefineLabel(sourceBase);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, 8),
                        Mem(X86Register.R10, methodTableRelatedTypeOffset, 8)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(X86Register.R10, 8), Reg(X86Register.R10, 8)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(failure, 4, X86ObjectRelocationKind.Relative32)));
                    EmitJump(loop);
                }

                private void EmitMethodTableElementType(X86Register destination, X86Register methodTable)
                {
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(destination, 4),
                        Mem(methodTable, 0, 4)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Shr, Reg(destination, 4), Imm(26)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.And, Reg(destination, 4), Imm(0x1f)));
                }

                private void PushTypeCheckScratch()
                {
                    _owner.Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(X86Register.Rax, 8)));
                    _owner.Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(X86Register.R10, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(X86Register.R11, Target.PointerSize)));
                }

                private void PopTypeCheckScratch()
                {
                    _owner.Emit(X86Instruction.Unary(X86InstrKind.Pop, Reg(X86Register.R11, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Unary(X86InstrKind.Pop, Reg(X86Register.R10, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Unary(X86InstrKind.Pop, Reg(X86Register.Rax, 8)));
                }

                private static X86Operand PreservedTypeCheckScratchSource(X86Register register, int size)
                {
                    return register switch
                    {
                        X86Register.R11 => Mem(X86Register.Rsp, 0, size),
                        X86Register.R10 => Mem(X86Register.Rsp, 8, size),
                        X86Register.Rax => Mem(X86Register.Rsp, 16, size),
                        _ => Reg(register, size),
                    };
                }

                private static X86Operand PreservedScratchSource(X86Register register, int size)
                {
                    return register switch
                    {
                        X86Register.R11 => Mem(X86Register.Rsp, 0, size),
                        X86Register.R10 => Mem(X86Register.Rsp, 8, size),
                        _ => Reg(register, size),
                    };
                }

                private int ArrayElementSize(RuntimeType elementType)
                {
                    if (elementType.IsReferenceType || elementType.Kind is RuntimeTypeKind.ByRef or RuntimeTypeKind.TypeParam)
                        return Target.PointerSize;
                    int size = elementType.SizeOf;
                    if (size <= 0)
                        throw new InvalidOperationException($"Array element type T{elementType.TypeId} has invalid size {size}.");
                    return size;
                }

                private void EmitScalarLoad(X86Register destination, X86Operand source, RuntimeType? type, int size)
                {
                    if (X86Registers.IsVector(destination))
                    {
                        _owner.EmitVectorMemoryLoad(destination, source, size);
                        return;
                    }

                    if (size == 1 || size == 2)
                    {
                        bool signed = type?.PrimitiveKind is RuntimePrimitiveKind.Int8 or RuntimePrimitiveKind.Int16;
                        _owner.Emit(X86Instruction.Binary(
                            signed ? X86InstrKind.Movsx : X86InstrKind.Movzx,
                            Reg(destination, 4),
                            source));
                        return;
                    }
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(destination, size),
                        source));
                }

                private void EmitScalarStore(X86Operand destination, X86Register source, int size)
                {
                    if (X86Registers.IsVector(source))
                    {
                        _owner.EmitVectorMemoryStore(destination, source, size);
                        return;
                    }

                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        destination,
                        Reg(source, size)));
                }

                private void EmitIntrinsic(GenTree node)
                {
                    RuntimeMethod method = node.Method ?? throw Unsupported(node, "intrinsic has no runtime method");
                    if (!RuntimeIntrinsics.TryResolve(method, Target, out RuntimeIntrinsicInfo intrinsic) || intrinsic.Id != node.IntrinsicId)
                        throw Unsupported(node, $"unrecognized runtime intrinsic {node.IntrinsicId}");

                    switch (intrinsic.Id)
                    {
                        case RuntimeIntrinsicId.InterlockedCompareExchange:
                            EmitInterlockedCompareExchange(node, intrinsic.CompareExchange);
                            return;
                        case RuntimeIntrinsicId.InterlockedExchangeAdd:
                            EmitInterlockedExchangeAdd(node, intrinsic.ExchangeAdd);
                            return;
                        case RuntimeIntrinsicId.InterlockedExchange:
                            EmitInterlockedExchange(node, intrinsic.Exchange);
                            return;
                        case RuntimeIntrinsicId.InterlockedOr:
                            EmitInterlockedBitwise(node, intrinsic.Bitwise, X86InstrKind.Or);
                            return;
                        case RuntimeIntrinsicId.InterlockedAnd:
                            EmitInterlockedBitwise(node, intrinsic.Bitwise, X86InstrKind.And);
                            return;
                        case RuntimeIntrinsicId.MemoryBarrier:
                            _owner.Emit(new X86Instruction(X86InstrKind.Mfence));
                            return;
                        case RuntimeIntrinsicId.AsyncCallContinuation:
                            EmitRegisterMove(RequireResultRegister(node), RegisterInfo.AsyncContinuationRegister(Target), Target.PointerSize);
                            return;
                        case RuntimeIntrinsicId.VolatileRead:
                        case RuntimeIntrinsicId.VolatileWrite:
                            // x86 keeps loads acquire and stores release; the node only stops the compiler reordering
                            return;
                        default:
                            throw Unsupported(node, $"unsupported runtime intrinsic {intrinsic.Id}");
                    }
                }

                private void EmitCall(GenTree node)
                {
                    RuntimeMethod method = node.Method ?? throw Unsupported(node, "call has no runtime method");
                    if (method.HasInternalCall)
                    {
                        if (X86Runtime.TryEvaluateIsReferenceOrContainsReferences(method, out bool result))
                        {
                            EmitIntegerConstant(MachineRegister.X0, result ? 1 : 0, 4);
                            return;
                        }
                        if (X86Runtime.IsAllocateNewArrayInternalCall(method))
                        {
                            EmitAllocateNewArray(node, method);
                            return;
                        }
                        if (X86Runtime.IsFastAllocateStringInternalCall(method))
                        {
                            EmitFastAllocateString(node, method);
                            return;
                        }

                        if (!X86Runtime.IsGcSafePointInternalCall(method))
                        {
                            _owner.EmitCall(_owner.ResolveMethodLabel(method));
                            return;
                        }
                    }
                    else if (method.DllImportData?.SuppressGCTransition == true)
                    {
                        _owner.EmitCall(_owner.ResolveMethodLabel(method));
                        return;
                    }

                    SafePointDraft safePoint = PrepareSafePoint(node);
                    _owner.EmitCall(_owner.ResolveMethodLabel(method));
                    _owner.DefineLabel(safePoint.ReturnLabel);
                }

                private void EmitInterlockedCompareExchange(GenTree node, InterlockedCompareExchangeIntrinsic intrinsic)
                {
                    if (Target.PointerSize == 4 && intrinsic.Size == 8)
                    {
                        EmitI386InterlockedCompareExchange64(node);
                        return;
                    }

                    if (node.Uses.Length != 3)
                        throw Unsupported(node, $"Interlocked.CompareExchange requires three ABI operands, actual count: {node.Uses.Length}");
                    if (!node.Uses[0].IsRegister || !node.Uses[1].IsRegister)
                        throw Unsupported(node, "Interlocked.CompareExchange location and value must be in ABI registers");

                    X86Register location = ToX86Register(node.Uses[0].Register, Target);
                    X86Register value = ToX86Register(node.Uses[1].Register, Target);
                    if ((node.Flags & GenTreeFlags.NullCheckEliminated) == 0)
                        EmitNullCheck(node, location, "interlocked_compare_exchange");
                    RegisterOperand comparand = node.Uses[2];
                    X86Operand comparandOperand;
                    if (comparand.IsRegister)
                    {
                        comparandOperand = Reg(ToX86Register(comparand.Register, Target), intrinsic.Size);
                    }
                    else if (comparand.IsFrameSlot)
                    {
                        comparandOperand = FrameMemory(comparand, intrinsic.Size);
                    }
                    else
                    {
                        throw Unsupported(node, "Interlocked.CompareExchange comparand has an unsupported ABI location");
                    }

                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.Rax, intrinsic.Size),
                        comparandOperand));
                    _owner.Emit(X86Instruction.Raw(new byte[] { 0xF0 }));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Cmpxchg,
                        Mem(location, 0, intrinsic.Size),
                        Reg(value, intrinsic.Size)));

                    if (intrinsic.Size is 1 or 2)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            intrinsic.IsSigned ? X86InstrKind.Movsx : X86InstrKind.Movzx,
                            Reg(X86Register.Rax, 4),
                            Reg(X86Register.Rax, intrinsic.Size)));
                    }
                }

                private void EmitInterlockedExchangeAdd(GenTree node, InterlockedExchangeAddIntrinsic intrinsic)
                {
                    if (intrinsic.Size == 8 && Target.PointerSize == 4)
                        throw Unsupported(node, "64-bit Interlocked.ExchangeAdd is not supported on i386");
                    if (node.Uses.Length != 2 || !node.Uses[0].IsRegister || !node.Uses[1].IsRegister)
                        throw Unsupported(node, "Interlocked.ExchangeAdd requires two scalar ABI register operands");

                    X86Register location = ToX86Register(node.Uses[0].Register, Target);
                    X86Register value = ToX86Register(node.Uses[1].Register, Target);
                    if ((node.Flags & GenTreeFlags.NullCheckEliminated) == 0)
                        EmitNullCheck(node, location, "interlocked_exchange_add");

                    _owner.Emit(X86Instruction.Raw(new byte[] { 0xF0 }));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Xadd,
                        Mem(location, 0, intrinsic.Size),
                        Reg(value, intrinsic.Size)));

                    if (value != X86Register.Rax)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(X86Register.Rax, intrinsic.Size),
                            Reg(value, intrinsic.Size)));
                    }
                }

                private void EmitInterlockedExchange(GenTree node, InterlockedExchangeIntrinsic intrinsic)
                {
                    if (intrinsic.Size == 8 && Target.PointerSize == 4)
                        throw Unsupported(node, "64-bit Interlocked.Exchange is not supported on i386");
                    if (node.Uses.Length != 2 || !node.Uses[0].IsRegister || !node.Uses[1].IsRegister)
                        throw Unsupported(node, "Interlocked.Exchange requires two scalar ABI register operands");

                    X86Register location = ToX86Register(node.Uses[0].Register, Target);
                    X86Register value = ToX86Register(node.Uses[1].Register, Target);
                    if ((node.Flags & GenTreeFlags.NullCheckEliminated) == 0)
                        EmitNullCheck(node, location, "interlocked_exchange");

                    // xchg with a memory operand is locked without the prefix
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Xchg,
                        Mem(location, 0, intrinsic.Size),
                        Reg(value, intrinsic.Size)));

                    if (value != X86Register.Rax)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(X86Register.Rax, intrinsic.Size),
                            Reg(value, intrinsic.Size)));
                    }

                    if (intrinsic.Size is 1 or 2)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            intrinsic.IsSigned ? X86InstrKind.Movsx : X86InstrKind.Movzx,
                            Reg(X86Register.Rax, 4),
                            Reg(X86Register.Rax, intrinsic.Size)));
                    }
                }

                // Only a discarded result can use the locked instruction directly
                private void EmitInterlockedBitwise(GenTree node, InterlockedBitwiseIntrinsic intrinsic, X86InstrKind operation)
                {
                    if (node.Uses.Length != 2 || !node.Uses[0].IsRegister || !node.Uses[1].IsRegister)
                        throw Unsupported(node, "Interlocked.Or and Interlocked.And require two scalar ABI register operands");

                    X86Register location = ToX86Register(node.Uses[0].Register, Target);
                    X86Register value = ToX86Register(node.Uses[1].Register, Target);
                    if ((node.Flags & GenTreeFlags.NullCheckEliminated) == 0)
                        EmitNullCheck(node, location, "interlocked_bitwise");

                    if (node.Results.Length == 0)
                    {
                        _owner.Emit(X86Instruction.Raw(new byte[] { 0xF0 }));
                        _owner.Emit(X86Instruction.Binary(
                            operation,
                            Mem(location, 0, intrinsic.Size),
                            Reg(value, intrinsic.Size)));
                        return;
                    }

                    string retry = _owner.CreateLocalLabel($"{_methodLabel}_interlocked_bitwise_retry_{node.LinearId}");
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.Rax, intrinsic.Size),
                        Mem(location, 0, intrinsic.Size)));
                    _owner.DefineLabel(retry);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R11, intrinsic.Size),
                        Reg(X86Register.Rax, intrinsic.Size)));
                    _owner.Emit(X86Instruction.Binary(
                        operation,
                        Reg(X86Register.R11, intrinsic.Size),
                        Reg(value, intrinsic.Size)));
                    _owner.Emit(X86Instruction.Raw(new byte[] { 0xF0 }));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Cmpxchg,
                        Mem(location, 0, intrinsic.Size),
                        Reg(X86Register.R11, intrinsic.Size)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.Ne,
                        X86Operand.SymbolOperand(retry, 4, X86ObjectRelocationKind.Relative32)));
                }

                private void EmitI386InterlockedCompareExchange64(GenTree node)
                {
                    if (node.Uses.Length != 3 || !node.Uses[0].IsRegister || !node.Uses[1].IsFrameSlot || !node.Uses[2].IsFrameSlot)
                        throw Unsupported(node, $"64-bit Interlocked.CompareExchange on i386 requires one register and two stack ABI operands, actual count: {node.Uses.Length}");

                    X86Register location = ToX86Register(node.Uses[0].Register, Target);
                    if ((node.Flags & GenTreeFlags.NullCheckEliminated) == 0)
                        EmitNullCheck(node, location, "interlocked_compare_exchange");

                    X86Operand valueLow = InterlockedAbiOperand(node.Uses[1], 0, 4);
                    X86Operand valueHigh = InterlockedAbiOperand(node.Uses[1], 4, 4);
                    X86Operand comparandLow = InterlockedAbiOperand(node.Uses[2], 0, 4);
                    X86Operand comparandHigh = InterlockedAbiOperand(node.Uses[2], 4, 4);

                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 4), comparandLow));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rdx, 4), comparandHigh));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, comparandLow, Reg(X86Register.Rbx, 4)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, comparandHigh, Reg(X86Register.Rsi, 4)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.Rsi, 4),
                        Reg(location, 4)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rbx, 4), valueLow));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rcx, 4), valueHigh));
                    _owner.Emit(X86Instruction.Raw(new byte[] { 0xF0, 0x0F, 0xC7, 0x0E }));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rsi, 4), comparandHigh));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rbx, 4), comparandLow));
                }

                private X86Operand InterlockedAbiOperand(RegisterOperand operand, int operandOffset, int size)
                {
                    if (operand.IsRegister)
                    {
                        if (operandOffset != 0)
                            throw new InvalidOperationException("Register Interlocked.CompareExchange ABI operands cannot be sliced.");
                        return Reg(ToX86Register(operand.Register, Target), size);
                    }
                    if (!operand.IsFrameSlot)
                        throw new InvalidOperationException("Interlocked.CompareExchange ABI operand is neither a register nor a frame slot.");

                    return Mem(FrameBase(operand), checked(EffectiveFrameOffset(operand) + operandOffset), size);
                }

                private void EmitIndirectCall(GenTree node)
                {
                    int targetIndex = -1;
                    for (int i = 0; i < node.UseRoles.Length; i++)
                    {
                        if (node.UseRoles[i] == OperandRole.IndirectCallTarget)
                        {
                            targetIndex = i;
                            break;
                        }
                    }
                    if (targetIndex < 0)
                        targetIndex = node.Uses.Length - 1;
                    if ((uint)targetIndex >= (uint)node.Uses.Length || !node.Uses[targetIndex].IsRegister)
                        throw Unsupported(node, "indirect call has no target register");

                    SafePointDraft safePoint = PrepareSafePoint(node);
                    _owner.Emit(X86Instruction.Branch(
                        X86InstrKind.Call,
                        Reg(ToX86Register(node.Uses[targetIndex].Register, Target), Target.PointerSize)));
                    _owner.DefineLabel(safePoint.ReturnLabel);
                }

                private void EmitVirtualCall(GenTree node)
                {
                    RuntimeMethod method = node.Method ?? throw Unsupported(node, "VirtualCall node has no runtime method");
                    if (!method.HasThis)
                        throw Unsupported(node, "VirtualCall target has no implicit this parameter");

                    MachineRegister receiverRegister = RequireVirtualCallReceiverRegister(node);
                    X86Register receiver = ToX86Register(receiverRegister, Target);
                    if (receiver != RuntimeArgumentRegister(0))
                        throw Unsupported(node, "VirtualCall receiver is not in the first integer argument register");

                    if ((node.Flags & GenTreeFlags.NullCheckEliminated) == 0)
                        EmitNullCheck(node, receiver, "virtual_call");

                    if (method.DeclaringType.Kind != RuntimeTypeKind.Interface)
                        _owner.EnsureVirtualTable(method.DeclaringType);

                    if (method.DeclaringType.Kind != RuntimeTypeKind.Interface &&
                        (method.DeclaringType.IsValueType || method.VTableSlot < 0))
                    {
                        EmitCall(node);
                        return;
                    }

                    SafePointDraft safePoint = PrepareSafePoint(node);

                    if (method.DeclaringType.Kind == RuntimeTypeKind.Interface)
                    {
                        EmitInterfaceVirtualCall(node, method, receiver, safePoint);
                        return;
                    }

                    if (method.VTableSlot < 0)
                        throw Unsupported(node, "Class virtual call target has no vtable slot");

                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, Target.PointerSize),
                        Mem(receiver, 0, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Branch(
                        X86InstrKind.Call,
                        Mem(
                            X86Register.R10,
                            checked(RuntimeMethodTables.VTableOffset(Target) + method.VTableSlot * Target.PointerSize),
                            Target.PointerSize)));
                    _owner.DefineLabel(safePoint.ReturnLabel);
                }

                private void EmitInterfaceVirtualCall(
                    GenTree node,
                    RuntimeMethod method,
                    X86Register receiver,
                    SafePointDraft safePoint)
                {
                    string cellLabel = _owner.CreateInterfaceDispatchCell(method);
                    string loop = _owner.CreateLocalLabel($"{_methodLabel}_interface_dispatch_loop_{node.LinearId}");
                    string found = _owner.CreateLocalLabel($"{_methodLabel}_interface_dispatch_found_{node.LinearId}");
                    string missing = _owner.CreateLocalLabel($"{_methodLabel}_interface_dispatch_missing_{node.LinearId}");

                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, Target.PointerSize),
                        Mem(receiver, 0, Target.PointerSize)));
                    _owner.EmitLea(X86Register.R11, cellLabel);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.Rax, Target.PointerSize),
                        Mem(X86Register.R11, 0, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Add,
                        Reg(X86Register.R11, Target.PointerSize),
                        Imm(Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Test,
                        Reg(X86Register.Rax, Target.PointerSize),
                        Reg(X86Register.Rax, Target.PointerSize)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(missing, 4, X86ObjectRelocationKind.Relative32)));

                    _owner.DefineLabel(loop);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Cmp,
                        Reg(X86Register.R10, Target.PointerSize),
                        Mem(X86Register.R11, 0, Target.PointerSize)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(found, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Add,
                        Reg(X86Register.R11, Target.PointerSize),
                        Imm(checked(Target.PointerSize * 2))));
                    _owner.Emit(X86Instruction.Unary(
                        X86InstrKind.Dec,
                        Reg(X86Register.Rax, Target.PointerSize)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.Ne,
                        X86Operand.SymbolOperand(loop, 4, X86ObjectRelocationKind.Relative32)));

                    _owner.DefineLabel(missing);
                    _owner.EmitCall(_owner.GetVirtualDispatchFailureStubLabel());
                    EmitUnreachableTrap();

                    _owner.DefineLabel(found);
                    _owner.Emit(X86Instruction.Branch(
                        X86InstrKind.Call,
                        Mem(X86Register.R11, Target.PointerSize, Target.PointerSize)));
                    _owner.DefineLabel(safePoint.ReturnLabel);
                }

                private MachineRegister RequireVirtualCallReceiverRegister(GenTree node)
                {
                    for (int i = 0; i < node.Uses.Length; i++)
                    {
                        if (i < node.UseRoles.Length && node.UseRoles[i] == OperandRole.HiddenReturnBuffer)
                            continue;
                        return RequireUseRegister(node, i);
                    }

                    throw Unsupported(node, "VirtualCall node has no receiver ABI operand");
                }

                private void EmitAllocateNewArray(GenTree node, RuntimeMethod method)
                {
                    RuntimeType arrayType = method.ReturnType;
                    if (arrayType.Kind != RuntimeTypeKind.Array || !arrayType.IsSzArray)
                        throw Unsupported(node, "RhAllocateNewArray return type is not an SZ array");

                    SafePointDraft safePoint = PrepareSafePoint(node);
                    X86Register typeArgument = RuntimeArgumentRegister(0);
                    X86Register lengthArgument = RuntimeArgumentRegister(1);
                    if (lengthArgument != typeArgument)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(lengthArgument, 4),
                            Reg(typeArgument, 4)));
                    }
                    _owner.EmitLea(typeArgument, _owner.GetTypeDescriptorLabel(arrayType));
                    _owner.EmitCall(_owner.ResolveExternalFunction(X86Runtime.NewUninitializedArraySymbol));
                    _owner.DefineLabel(safePoint.ReturnLabel);
                    MoveAllocationResult(node);
                }

                private void EmitFastAllocateString(GenTree node, RuntimeMethod method)
                {
                    SafePointDraft safePoint = PrepareSafePoint(node);
                    X86Register typeArgument = RuntimeArgumentRegister(0);
                    X86Register lengthArgument = RuntimeArgumentRegister(1);
                    if (lengthArgument != typeArgument)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(lengthArgument, 4),
                            Reg(typeArgument, 4)));
                    }
                    _owner.EmitLea(typeArgument, _owner.GetTypeDescriptorLabel(method.DeclaringType));
                    _owner.EmitCall(_owner.ResolveExternalFunction(X86Runtime.NewArraySymbol));
                    _owner.DefineLabel(safePoint.ReturnLabel);
                    MoveAllocationResult(node);
                }

                private void EmitAllocObject(GenTree node)
                {
                    RuntimeType objectType = node.RuntimeType ?? throw Unsupported(node, "AllocObject node has no runtime type");
                    if (node.Results.Length != 1 || !node.Results[0].IsRegister)
                        throw Unsupported(node, "AllocObject must have one register result");

                    SafePointDraft safePoint = PrepareSafePoint(node);
                    _owner.EmitLea(RuntimeArgumentRegister(0), _owner.GetTypeDescriptorLabel(objectType));
                    _owner.EmitCall(_owner.ResolveExternalFunction(
                        _owner._program.TypeSystem?.HasFinalizer(objectType) == true ? X86Runtime.NewFinalizableSymbol : X86Runtime.NewFastSymbol));
                    _owner.DefineLabel(safePoint.ReturnLabel);
                    MoveAllocationResult(node);
                }

                private void EmitNewArray(GenTree node)
                {
                    RuntimeType arrayType = node.Type ?? node.RuntimeType ?? throw Unsupported(node, "NewArray node has no array runtime type");
                    if (arrayType.Kind != RuntimeTypeKind.Array)
                        throw Unsupported(node, "NewArray node has a non-array runtime type");
                    if (node.Uses.Length != 1 || node.Results.Length != 1 || !node.Results[0].IsRegister)
                        throw Unsupported(node, "NewArray must have one register length operand and one register result");

                    MachineRegister length = RequireUseRegister(node, 0);
                    X86Register lengthRegister = ToX86Register(length, Target);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(lengthRegister, 4), Imm(0)));
                    EmitThrowIf(node, X86Condition.L, "OverflowException", "array_length_non_negative");

                    SafePointDraft safePoint = PrepareSafePoint(node);
                    X86Register typeArgument = RuntimeArgumentRegister(0);
                    X86Register lengthArgument = RuntimeArgumentRegister(1);
                    if (lengthArgument != lengthRegister)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(lengthArgument, 4),
                            Reg(lengthRegister, 4)));
                    }
                    _owner.EmitLea(typeArgument, _owner.GetTypeDescriptorLabel(arrayType));
                    _owner.EmitCall(_owner.ResolveExternalFunction(X86Runtime.NewArraySymbol));
                    _owner.DefineLabel(safePoint.ReturnLabel);
                    MoveAllocationResult(node);
                }

                private void EmitBox(GenTree node)
                {
                    RuntimeType boxedType = BoxSourceRuntimeType(node);
                    GenStackKind boxedKind = BoxSourceStackKind(node, boxedType);
                    if (node.Results.Length != 1 || !node.Results[0].IsRegister)
                        throw Unsupported(node, "Box requires one register result");

                    MachineRegister destination = node.Results[0].Register;
                    if (boxedType.IsReferenceType)
                    {
                        if (IsContainedDefaultValue(node, 0))
                            EmitZeroRegister(destination);
                        else
                            EmitRegisterMove(destination, RequireUseRegister(node, 0), Target.PointerSize);
                        return;
                    }
                    if (!boxedType.IsValueType)
                        throw Unsupported(node, "Box source must be a value type or reference type");

                    int size = Math.Max(1, boxedType.SizeOf);
                    if (TypeOperationScratchSize < size)
                        throw Unsupported(node, "Type-operation scratch area is smaller than the box source");

                    X86Register scratchAddress = SelectAddressScratch(node, X86Register.Rbp);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Lea,
                        Reg(scratchAddress, Target.PointerSize),
                        Mem(X86Register.Rbp, TypeOperationScratchOffset, Target.PointerSize)));
                    if (IsContainedDefaultValue(node, 0))
                        EmitZeroAddress(node, scratchAddress, size);
                    else
                        EmitValueToAddress(
                            node,
                            RequireCodegenUseIndexForOperand(node, 0, "box source"),
                            boxedType,
                            boxedKind,
                            scratchAddress);

                    RuntimeType allocationType = boxedType;
                    int sourceOffset = 0;
                    string done = _owner.CreateLocalLabel($"{_methodLabel}_box_done");
                    if (TryGetNullableInfo(boxedType, out RuntimeType underlyingType, out RuntimeField hasValueField, out RuntimeField valueField))
                    {
                        string hasValue = _owner.CreateLocalLabel($"{_methodLabel}_box_nullable_has_value");
                        int hasValueSize = Math.Max(1, hasValueField.FieldType.SizeOf);
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Cmp,
                            Mem(X86Register.Rbp, checked(TypeOperationScratchOffset + hasValueField.Offset), hasValueSize),
                            Imm(0)));
                        _owner.Emit(X86Instruction.ConditionalBranch(
                            X86Condition.Ne,
                            X86Operand.SymbolOperand(hasValue, 4, X86ObjectRelocationKind.Relative32)));
                        EmitZeroRegister(destination);
                        EmitJump(done);
                        _owner.DefineLabel(hasValue);
                        allocationType = underlyingType;
                        sourceOffset = valueField.Offset;
                    }

                    SafePointDraft safePoint = PrepareSafePoint(node);
                    _owner.EmitLea(RuntimeArgumentRegister(0), _owner.GetTypeDescriptorLabel(allocationType));
                    _owner.EmitCall(_owner.ResolveExternalFunction(X86Runtime.NewFastSymbol));
                    _owner.DefineLabel(safePoint.ReturnLabel);

                    EmitCopyAddressToAddress(
                        node,
                        X86Register.Rax,
                        Target.ManagedObjectHeaderSize,
                        X86Register.Rbp,
                        checked(TypeOperationScratchOffset + sourceOffset),
                        Math.Max(1, allocationType.SizeOf));
                    EmitRegisterMove(destination, MachineRegister.X0, Target.PointerSize);
                    _owner.DefineLabel(done);
                }

                private void EmitUnboxAny(GenTree node)
                {
                    RuntimeType targetType = RequireRuntimeType(node);
                    if (!targetType.IsValueType)
                    {
                        EmitRuntimeTypeCheck(node, throwOnFailure: true);
                        return;
                    }

                    X86Register source = ToX86Register(RequireUseRegister(node, 0), Target);
                    if (TryGetNullableInfo(targetType, out RuntimeType underlyingType, out RuntimeField hasValueField, out RuntimeField valueField))
                    {
                        EmitNullableUnboxAny(node, targetType, underlyingType, hasValueField, valueField, source);
                        return;
                    }

                    EmitNullCheck(node, source, "unbox");

                    string typeMatch = _owner.CreateLocalLabel($"{_methodLabel}_unbox_type_match_{node.LinearId}");
                    string typeFail = _owner.CreateLocalLabel($"{_methodLabel}_unbox_type_fail_{node.LinearId}");
                    EmitBoxedTypeCheck(node, source, targetType, typeMatch, typeFail, "exact");
                    _owner.DefineLabel(typeFail);
                    EmitManagedExceptionThrow(node, "InvalidCastException");
                    _owner.DefineLabel(typeMatch);
                    EmitValueFromAddress(node, targetType, node.StackKind, source, Target.ManagedObjectHeaderSize);
                }

                private void EmitNullableUnboxAny(
                    GenTree node,
                    RuntimeType nullableType,
                    RuntimeType underlyingType,
                    RuntimeField hasValueField,
                    RuntimeField valueField,
                    X86Register source)
                {
                    int size = Math.Max(1, nullableType.SizeOf);
                    if (TypeOperationScratchSize < size)
                        throw Unsupported(node, "Type-operation scratch area is smaller than the nullable result");

                    string nullValue = _owner.CreateLocalLabel($"{_methodLabel}_unbox_nullable_null_{node.LinearId}");
                    string underlyingValue = _owner.CreateLocalLabel($"{_methodLabel}_unbox_nullable_underlying_{node.LinearId}");
                    string typeFail = _owner.CreateLocalLabel($"{_methodLabel}_unbox_nullable_fail_{node.LinearId}");
                    string done = _owner.CreateLocalLabel($"{_methodLabel}_unbox_nullable_done_{node.LinearId}");

                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(source, 8), Reg(source, 8)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(nullValue, 4, X86ObjectRelocationKind.Relative32)));
                    EmitBoxedTypeCheck(node, source, underlyingType, underlyingValue, typeFail, "nullable");

                    _owner.DefineLabel(typeFail);
                    EmitManagedExceptionThrow(node, "InvalidCastException");

                    _owner.DefineLabel(nullValue);
                    EmitDefaultValue(node);
                    EmitJump(done);

                    _owner.DefineLabel(underlyingValue);
                    for (int offset = 0; offset < size; offset++)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Mem(X86Register.Rbp, checked(TypeOperationScratchOffset + offset), 1),
                            Imm(0)));
                    }
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Mem(X86Register.Rbp, checked(TypeOperationScratchOffset + hasValueField.Offset), Math.Max(1, hasValueField.FieldType.SizeOf)),
                        Imm(1)));
                    EmitCopyAddressToAddress(
                        node,
                        X86Register.Rbp,
                        checked(TypeOperationScratchOffset + valueField.Offset),
                        source,
                        Target.ManagedObjectHeaderSize,
                        Math.Max(1, underlyingType.SizeOf));
                    EmitValueFromAddress(node, nullableType, node.StackKind, X86Register.Rbp, TypeOperationScratchOffset);
                    _owner.DefineLabel(done);
                }

                private void EmitBoxedTypeCheck(
                    GenTree node,
                    X86Register objectRegister,
                    RuntimeType type,
                    string match,
                    string mismatch,
                    string suffix)
                {
                    string cleanupMatch = _owner.CreateLocalLabel($"{_methodLabel}_unbox_{suffix}_cleanup_ok_{node.LinearId}");
                    string cleanupMismatch = _owner.CreateLocalLabel($"{_methodLabel}_unbox_{suffix}_cleanup_fail_{node.LinearId}");

                    PushTypeCheckScratch();
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, 8),
                        PreservedTypeCheckScratchSource(objectRegister, 8)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, 8),
                        Mem(X86Register.R10, 0, 8)));
                    _owner.EmitLea(X86Register.Rax, _owner.GetTypeDescriptorLabel(type));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Cmp,
                        Reg(X86Register.R10, 8),
                        Reg(X86Register.Rax, 8)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(cleanupMatch, 4, X86ObjectRelocationKind.Relative32)));
                    EmitJump(cleanupMismatch);

                    _owner.DefineLabel(cleanupMatch);
                    PopTypeCheckScratch();
                    EmitJump(match);
                    _owner.DefineLabel(cleanupMismatch);
                    PopTypeCheckScratch();
                    EmitJump(mismatch);
                }

                private RuntimeType BoxSourceRuntimeType(GenTree node)
                {
                    if (node.RuntimeType is not null)
                        return node.RuntimeType;
                    if (!node.RegisterUses.IsDefaultOrEmpty)
                    {
                        RuntimeType? type = _method.GetValueInfo(node.RegisterUses[0]).Type;
                        if (type is not null)
                            return type;
                    }
                    return RequireRuntimeType(node);
                }

                private GenStackKind BoxSourceStackKind(GenTree node, RuntimeType boxedType)
                {
                    if (!node.RegisterUses.IsDefaultOrEmpty)
                        return _method.GetValueInfo(node.RegisterUses[0]).StackKind;
                    return MachineAbi.StackKindForType(boxedType, Target);
                }

                private static bool TryGetNullableInfo(
                    RuntimeType type,
                    out RuntimeType underlyingType,
                    out RuntimeField hasValueField,
                    out RuntimeField valueField)
                {
                    underlyingType = null!;
                    hasValueField = null!;
                    valueField = null!;

                    if (!type.IsValueType)
                        return false;
                    RuntimeType definition = type.GenericTypeDefinition ?? type;
                    if (definition.Namespace != "System" ||
                        !definition.Name.StartsWith("Nullable", StringComparison.Ordinal) ||
                        type.GenericTypeArguments.Length != 1)
                    {
                        return false;
                    }

                    RuntimeField? hasValue = null;
                    RuntimeField? value = null;
                    for (int i = 0; i < type.InstanceFields.Length; i++)
                    {
                        RuntimeField field = type.InstanceFields[i];
                        if (field.Name == "hasValue")
                            hasValue = field;
                        else if (field.Name == "value")
                            value = field;
                    }

                    RuntimeType underlying = type.GenericTypeArguments[0];
                    if (hasValue is null || value is null ||
                        hasValue.FieldType.PrimitiveKind != RuntimePrimitiveKind.Boolean ||
                        value.FieldType.TypeId != underlying.TypeId)
                    {
                        return false;
                    }

                    underlyingType = underlying;
                    hasValueField = hasValue;
                    valueField = value;
                    return true;
                }

                private void EmitNewDelegate(GenTree node)
                {
                    RuntimeType delegateType = node.RuntimeType ?? node.Type ??
                        throw Unsupported(node, "NewDelegate node has no delegate runtime type");
                    RuntimeMethod targetMethod = node.Method ??
                        throw Unsupported(node, "NewDelegate node has no target method");
                    if (node.Results.Length != 1)
                        throw Unsupported(node, "NewDelegate requires one result");

                    bool inPlace = node.IsNewDelegateInPlace;
                    bool closed = node.IsClosedNewDelegate;
                    if (node.Uses.Length != (closed ? 1 : 0) + (inPlace ? 1 : 0))
                        throw Unsupported(node, "NewDelegate has an unexpected operand count");

                    if (closed)
                    {
                        // The target goes through memory, so the operand registers may overlap any scratch
                        X86Register target = node.Uses[0].IsRegister
                            ? ToX86Register(node.Uses[0].Register, Target)
                            : inPlace && node.Uses[1].IsRegister && ToX86Register(node.Uses[1].Register, Target) == X86Register.R10
                                ? X86Register.R11
                                : X86Register.R10;
                        LoadDelegatePointerOperand(node.Uses[0], target, dynamicStackAdjustment: 0);
                        EmitNullCheck(node, target, "new_delegate_target");
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Mem(X86Register.Rbp, TypeOperationScratchOffset, Target.PointerSize),
                            Reg(target, Target.PointerSize)));
                    }

                    if (inPlace)
                    {
                        LoadDelegatePointerOperand(node.Uses[^1], X86Register.Rax, dynamicStackAdjustment: 0);
                        _owner.EmitLea(X86Register.R11, _owner.GetTypeDescriptorLabel(delegateType));
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Mem(X86Register.Rax, 0, Target.PointerSize),
                            Reg(X86Register.R11, Target.PointerSize)));
                    }
                    else
                    {
                        EmitNewDelegateAllocation(node, delegateType);
                    }

                    EmitNewDelegateFields(node, delegateType, targetMethod, closed);
                }

                private void EmitNewDelegateAllocation(GenTree node, RuntimeType delegateType)
                {
                    int runtimeFrameSize = DelegateRuntimeCallFrameSize(argumentCount: 1);
                    if (runtimeFrameSize != 0)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Sub,
                            Reg(X86Register.Rsp, Target.PointerSize),
                            Imm(runtimeFrameSize)));
                    }
                    SafePointDraft safePoint = PrepareSafePoint(
                        node,
                        dynamicStackAdjustment: runtimeFrameSize);
                    _owner.EmitLea(RuntimeArgumentRegister(0), _owner.GetTypeDescriptorLabel(delegateType));
                    _owner.EmitCall(_owner.ResolveExternalFunction(X86Runtime.NewFastSymbol));
                    _owner.DefineLabel(safePoint.ReturnLabel);
                    if (runtimeFrameSize != 0)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Add,
                            Reg(X86Register.Rsp, Target.PointerSize),
                            Imm(runtimeFrameSize)));
                    }
                }

                private void EmitNewDelegateFields(GenTree node, RuntimeType delegateType, RuntimeMethod targetMethod, bool closed)
                {
                    int targetOffset = _owner.FindDelegateFieldOffset(delegateType, "_target");
                    int methodPtrOffset = _owner.FindDelegateFieldOffset(delegateType, "_methodPtr");
                    int invocationListOffset = _owner.FindDelegateFieldOffset(delegateType, "_invocationList");
                    int invocationCountOffset = _owner.FindDelegateFieldOffset(delegateType, "_invocationCount");
                    string thunkLabel = _owner.GetDelegateTargetThunkLabel(delegateType, targetMethod, closed);
                    if (closed)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(X86Register.R10, Target.PointerSize),
                            Mem(X86Register.Rbp, TypeOperationScratchOffset, Target.PointerSize)));
                    }
                    else
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Xor,
                            Reg(X86Register.R10, 4),
                            Reg(X86Register.R10, 4)));
                    }
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Mem(X86Register.Rax, targetOffset, Target.PointerSize),
                        Reg(X86Register.R10, Target.PointerSize)));
                    _owner.EmitLea(X86Register.R11, thunkLabel);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Mem(X86Register.Rax, methodPtrOffset, Target.PointerSize),
                        Reg(X86Register.R11, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Mem(X86Register.Rax, invocationListOffset, Target.PointerSize),
                        Imm(0)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Mem(X86Register.Rax, invocationCountOffset, Target.PointerSize),
                        Imm(1)));
                    StoreDelegatePointerResult(node, X86Register.Rax);
                }

                private void EmitDelegateInvoke(GenTree node)
                {
                    RuntimeMethod invokeMethod = node.Method ??
                        throw Unsupported(node, "DelegateInvoke node has no Invoke method");
                    RuntimeType delegateType = invokeMethod.DeclaringType;
                    DelegateAbiBundle abi = _owner.GetDelegateInvokeAbi(invokeMethod);
                    if (abi.OrderedSlices.Length != node.Uses.Length)
                    {
                        throw Unsupported(
                            node,
                            $"DelegateInvoke ABI has {abi.OrderedSlices.Length} slices but the node has {node.Uses.Length} uses");
                    }

                    int receiverUseIndex = -1;
                    for (int i = 0; i < node.Uses.Length; i++)
                    {
                        if (i < node.UseRoles.Length && node.UseRoles[i] == OperandRole.HiddenReturnBuffer)
                            continue;
                        receiverUseIndex = i;
                        break;
                    }
                    if (receiverUseIndex < 0)
                        throw Unsupported(node, "DelegateInvoke has no receiver operand");

                    LoadDelegatePointerOperand(node.Uses[receiverUseIndex], X86Register.R10, dynamicStackAdjustment: 0);
                    if ((node.Flags & GenTreeFlags.NullCheckEliminated) == 0)
                        EmitNullCheck(node, X86Register.R10, "delegate_invoke");

                    int methodPtrOffset = _owner.FindDelegateFieldOffset(delegateType, "_methodPtr");
                    int invocationListOffset = _owner.FindDelegateFieldOffset(delegateType, "_invocationList");
                    int invocationCountOffset = _owner.FindDelegateFieldOffset(delegateType, "_invocationCount");
                    int outgoingSize = AlignUp(abi.OutgoingStackSize, Math.Max(1, Target.StackSlotSize));
                    int saveOffset = outgoingSize;
                    int saveSize = AlignUp(abi.TotalSaveSize, Target.PointerSize);
                    int listOffset = checked(saveOffset + saveSize);
                    int countOffset = checked(listOffset + Target.PointerSize);
                    int indexOffset = checked(countOffset + Target.PointerSize);
                    int frameSize = AlignUp(
                        checked(indexOffset + Target.PointerSize),
                        Target.CallFrameAlignment);
                    int receiverSaveOffset = checked(saveOffset + abi.OrderedSlices[receiverUseIndex].SaveOffset);

                    if (frameSize != 0)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Sub,
                            Reg(X86Register.Rsp, Target.PointerSize),
                            Imm(frameSize)));
                    }
                    for (int i = 0; i < node.Uses.Length; i++)
                        SaveDelegateInvokeOperand(node.Uses[i], abi.OrderedSlices[i], saveOffset, frameSize);

                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, Target.PointerSize),
                        Mem(X86Register.Rsp, receiverSaveOffset, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R11, Target.PointerSize),
                        Mem(X86Register.R10, invocationCountOffset, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Cmp,
                        Reg(X86Register.R11, Target.PointerSize),
                        Imm(1)));
                    string multicastLabel = _owner.CreateLocalLabel($"{_methodLabel}_delegate_multicast_{node.LinearId}");
                    string doneLabel = _owner.CreateLocalLabel($"{_methodLabel}_delegate_done_{node.LinearId}");
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.A,
                        X86Operand.SymbolOperand(multicastLabel, 4, X86ObjectRelocationKind.Relative32)));

                    RestoreDelegateInvokeAbi(abi, saveOffset);
                    SafePointDraft singleSafePoint = PrepareSafePoint(
                        node,
                        dynamicStackAdjustment: frameSize);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, Target.PointerSize),
                        Mem(X86Register.Rsp, receiverSaveOffset, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R11, Target.PointerSize),
                        Mem(X86Register.R10, methodPtrOffset, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Branch(X86InstrKind.Call, Reg(X86Register.R11, Target.PointerSize)));
                    _owner.DefineLabel(singleSafePoint.ReturnLabel);
                    EmitJump(doneLabel);

                    _owner.DefineLabel(multicastLabel);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, Target.PointerSize),
                        Mem(X86Register.Rsp, receiverSaveOffset, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, Target.PointerSize),
                        Mem(X86Register.R10, invocationListOffset, Target.PointerSize)));
                    string listValidLabel = _owner.CreateLocalLabel($"{_methodLabel}_delegate_list_valid_{node.LinearId}");
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Test,
                        Reg(X86Register.R10, Target.PointerSize),
                        Reg(X86Register.R10, Target.PointerSize)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.Ne,
                        X86Operand.SymbolOperand(listValidLabel, 4, X86ObjectRelocationKind.Relative32)));
                    EmitDelegateFailFast(152);
                    _owner.DefineLabel(listValidLabel);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Mem(X86Register.Rsp, listOffset, Target.PointerSize),
                        Reg(X86Register.R10, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Mem(X86Register.Rsp, countOffset, Target.PointerSize),
                        Reg(X86Register.R11, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Mem(X86Register.Rsp, indexOffset, Target.PointerSize),
                        Imm(0)));

                    string loopLabel = _owner.CreateLocalLabel($"{_methodLabel}_delegate_loop_{node.LinearId}");
                    _owner.DefineLabel(loopLabel);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R11, Target.PointerSize),
                        Mem(X86Register.Rsp, indexOffset, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Cmp,
                        Reg(X86Register.R11, Target.PointerSize),
                        Mem(X86Register.Rsp, countOffset, Target.PointerSize)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.Ae,
                        X86Operand.SymbolOperand(doneLabel, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, Target.PointerSize),
                        Mem(X86Register.Rsp, listOffset, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, Target.PointerSize),
                        X86Operand.Memory(
                            X86Register.R10,
                            Target.ArrayDataOffset,
                            Target.PointerSize,
                            X86Register.R11,
                            Target.PointerSize)));
                    string leafValidLabel = _owner.CreateLocalLabel($"{_methodLabel}_delegate_leaf_valid_{node.LinearId}");
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Test,
                        Reg(X86Register.R10, Target.PointerSize),
                        Reg(X86Register.R10, Target.PointerSize)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.Ne,
                        X86Operand.SymbolOperand(leafValidLabel, 4, X86ObjectRelocationKind.Relative32)));
                    EmitDelegateFailFast(152);
                    _owner.DefineLabel(leafValidLabel);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Mem(X86Register.Rsp, receiverSaveOffset, Target.PointerSize),
                        Reg(X86Register.R10, Target.PointerSize)));

                    RestoreDelegateInvokeAbi(abi, saveOffset);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, Target.PointerSize),
                        Mem(X86Register.Rsp, listOffset, Target.PointerSize)));
                    SafePointDraft multicastSafePoint = PrepareSafePoint(
                        node,
                        RegisterOperand.ForRegister(
                            Target.OperatingSystem == OperatingSystemKind.Windows
                                ? MachineRegister.X5
                                : MachineRegister.X7),
                        dynamicStackAdjustment: frameSize);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, Target.PointerSize),
                        Mem(X86Register.Rsp, receiverSaveOffset, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R11, Target.PointerSize),
                        Mem(X86Register.R10, methodPtrOffset, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Branch(X86InstrKind.Call, Reg(X86Register.R11, Target.PointerSize)));
                    _owner.DefineLabel(multicastSafePoint.ReturnLabel);
                    _owner.Emit(X86Instruction.Unary(
                        X86InstrKind.Inc,
                        Mem(X86Register.Rsp, indexOffset, Target.PointerSize)));
                    EmitJump(loopLabel);

                    _owner.DefineLabel(doneLabel);
                    if (frameSize != 0)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Add,
                            Reg(X86Register.Rsp, Target.PointerSize),
                            Imm(frameSize)));
                    }
                }

                private void SaveDelegateInvokeOperand(
                    RegisterOperand operand,
                    DelegateAbiSlice slice,
                    int saveBase,
                    int dynamicStackAdjustment)
                {
                    int destinationOffset = checked(saveBase + slice.SaveOffset);
                    if (operand.IsRegister)
                    {
                        _owner.EmitDelegateMemoryStore(operand.Register, X86Register.Rsp, destinationOffset, slice.Size);
                        return;
                    }
                    if (!operand.IsFrameSlot)
                        throw new InvalidOperationException($"Delegate ABI operand is not finalized: {operand}.");

                    X86Register sourceBase = FrameBase(operand);
                    int sourceOffset = EffectiveFrameOffset(operand);
                    if (sourceBase == X86Register.Rsp)
                        sourceOffset = checked(sourceOffset + dynamicStackAdjustment);
                    EmitDelegateBlockCopy(
                        sourceBase,
                        sourceOffset,
                        X86Register.Rsp,
                        destinationOffset,
                        slice.Size);
                }

                private void RestoreDelegateInvokeAbi(DelegateAbiBundle abi, int saveBase)
                {
                    for (int i = 0; i < abi.OrderedSlices.Length; i++)
                    {
                        DelegateAbiSlice slice = abi.OrderedSlices[i];
                        int sourceOffset = checked(saveBase + slice.SaveOffset);
                        if (slice.Location.IsRegister)
                        {
                            _owner.EmitDelegateMemoryLoad(slice.Location.Register, X86Register.Rsp, sourceOffset, slice.Size);
                            continue;
                        }

                        int destinationOffset = checked(
                            slice.Location.StackSlotIndex * Target.StackSlotSize +
                            slice.Location.StackOffset);
                        EmitDelegateBlockCopy(
                            X86Register.Rsp,
                            sourceOffset,
                            X86Register.Rsp,
                            destinationOffset,
                            slice.Size);
                    }
                }

                private void EmitDelegateCombineOrRemove(GenTree node, bool remove)
                {
                    if (node.Uses.Length != 2 || node.Results.Length != 1)
                        throw Unsupported(node, "Delegate combine/remove requires two operands and one result");

                    RuntimeType delegateLayoutType = _owner.FindSystemType("MulticastDelegate");
                    RuntimeType delegateArrayType = _owner.GetDelegateInvocationListArrayType();
                    string leftNull = _owner.CreateLocalLabel($"{_methodLabel}_delegate_left_null_{node.LinearId}");
                    string rightNull = _owner.CreateLocalLabel($"{_methodLabel}_delegate_right_null_{node.LinearId}");
                    string typesMatch = _owner.CreateLocalLabel($"{_methodLabel}_delegate_types_match_{node.LinearId}");
                    string done = _owner.CreateLocalLabel($"{_methodLabel}_delegate_combine_done_{node.LinearId}");
                    if (!node.Uses[0].IsRegister || !node.Uses[1].IsRegister)
                        throw Unsupported(node, "Delegate combine/remove operands must be registers");

                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Mem(X86Register.Rbp, TypeOperationScratchOffset, Target.PointerSize),
                        Reg(ToX86Register(node.Uses[0].Register, Target), Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Mem(X86Register.Rbp, checked(TypeOperationScratchOffset + Target.PointerSize), Target.PointerSize),
                        Reg(ToX86Register(node.Uses[1].Register, Target), Target.PointerSize)));
                    SafePointDraft safePoint = PrepareSafePoint(node);

                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, Target.PointerSize),
                        Mem(X86Register.Rbp, TypeOperationScratchOffset, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(X86Register.R10, 8), Reg(X86Register.R10, 8)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(leftNull, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R11, Target.PointerSize),
                        Mem(X86Register.Rbp, checked(TypeOperationScratchOffset + Target.PointerSize), Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(X86Register.R11, 8), Reg(X86Register.R11, 8)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(rightNull, 4, X86ObjectRelocationKind.Relative32)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.R10, Target.PointerSize),
                        Mem(X86Register.R10, 0, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Cmp,
                        Reg(X86Register.R10, Target.PointerSize),
                        Mem(X86Register.R11, 0, Target.PointerSize)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        X86Condition.E,
                        X86Operand.SymbolOperand(typesMatch, 4, X86ObjectRelocationKind.Relative32)));
                    EmitManagedExceptionThrow(node, "ArgumentException");

                    _owner.DefineLabel(typesMatch);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Mem(X86Register.Rbp, checked(TypeOperationScratchOffset + Target.PointerSize * 2), Target.PointerSize),
                        Reg(X86Register.R10, Target.PointerSize)));
                    int runtimeFrameSize = DelegateRuntimeCallFrameSize(argumentCount: 8);
                    if (runtimeFrameSize != 0)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Sub,
                            Reg(X86Register.Rsp, Target.PointerSize),
                            Imm(runtimeFrameSize)));
                    }
                    EmitDelegateRuntimePointerArgumentFromFrame(0, TypeOperationScratchOffset);
                    EmitDelegateRuntimePointerArgumentFromFrame(1, checked(TypeOperationScratchOffset + Target.PointerSize));
                    EmitDelegateRuntimePointerArgumentFromFrame(2, checked(TypeOperationScratchOffset + Target.PointerSize * 2));
                    EmitDelegateRuntimeLabelArgument(3, _owner.GetTypeDescriptorLabel(delegateArrayType));
                    EmitDelegateRuntimeImmediateArgument(4, _owner.FindDelegateFieldOffset(delegateLayoutType, "_target"));
                    EmitDelegateRuntimeImmediateArgument(5, _owner.FindDelegateFieldOffset(delegateLayoutType, "_methodPtr"));
                    EmitDelegateRuntimeImmediateArgument(6, _owner.FindDelegateFieldOffset(delegateLayoutType, "_invocationList"));
                    EmitDelegateRuntimeImmediateArgument(7, _owner.FindDelegateFieldOffset(delegateLayoutType, "_invocationCount"));
                    _owner.EmitCall(_owner.ResolveExternalFunction(
                        remove ? X86Runtime.DelegateRemoveSymbol : X86Runtime.DelegateCombineSymbol));
                    _owner.DefineLabel(safePoint.ReturnLabel);
                    if (runtimeFrameSize != 0)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Add,
                            Reg(X86Register.Rsp, Target.PointerSize),
                            Imm(runtimeFrameSize)));
                    }
                    StoreDelegatePointerResult(node, X86Register.Rax);
                    EmitJump(done);

                    _owner.DefineLabel(leftNull);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.Rax, Target.PointerSize),
                        Mem(
                            X86Register.Rbp,
                            checked(TypeOperationScratchOffset + (remove ? 0 : Target.PointerSize)),
                            Target.PointerSize)));
                    StoreDelegatePointerResult(node, X86Register.Rax);
                    EmitJump(done);
                    _owner.DefineLabel(rightNull);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(X86Register.Rax, Target.PointerSize),
                        Mem(X86Register.Rbp, TypeOperationScratchOffset, Target.PointerSize)));
                    StoreDelegatePointerResult(node, X86Register.Rax);
                    _owner.DefineLabel(done);
                }

                private int DelegateRuntimeCallFrameSize(int argumentCount)
                {
                    int registerCount = Target.OperatingSystem == OperatingSystemKind.Windows ? 4 : 6;
                    int stackArgumentCount = Math.Max(0, argumentCount - registerCount);
                    int shadowSize = Target.OperatingSystem == OperatingSystemKind.Windows
                        ? checked(registerCount * Target.StackSlotSize)
                        : 0;
                    return AlignUp(
                        checked(shadowSize + stackArgumentCount * Target.StackSlotSize),
                        Target.CallFrameAlignment);
                }

                private void EmitDelegateRuntimePointerArgumentFromFrame(int index, int frameOffset)
                {
                    if (TryGetDelegateRuntimeArgumentRegister(index, out X86Register register))
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(register, Target.PointerSize),
                            Mem(X86Register.Rbp, frameOffset, Target.PointerSize)));
                    }
                    else
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(X86Register.R10, Target.PointerSize),
                            Mem(X86Register.Rbp, frameOffset, Target.PointerSize)));
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Mem(X86Register.Rsp, DelegateRuntimeStackArgumentOffset(index), Target.PointerSize),
                            Reg(X86Register.R10, Target.PointerSize)));
                    }
                }

                private void EmitDelegateRuntimeLabelArgument(int index, string label)
                {
                    if (TryGetDelegateRuntimeArgumentRegister(index, out X86Register register))
                    {
                        _owner.EmitLea(register, label);
                    }
                    else
                    {
                        _owner.EmitLea(X86Register.R10, label);
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Mem(X86Register.Rsp, DelegateRuntimeStackArgumentOffset(index), Target.PointerSize),
                            Reg(X86Register.R10, Target.PointerSize)));
                    }
                }

                private void EmitDelegateRuntimeImmediateArgument(int index, long value)
                {
                    if (TryGetDelegateRuntimeArgumentRegister(index, out X86Register register))
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(register, Target.PointerSize),
                            Imm(value)));
                    }
                    else
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Mem(X86Register.Rsp, DelegateRuntimeStackArgumentOffset(index), Target.PointerSize),
                            Imm(value)));
                    }
                }

                private bool TryGetDelegateRuntimeArgumentRegister(int index, out X86Register register)
                {
                    int count = Target.OperatingSystem == OperatingSystemKind.Windows ? 4 : 6;
                    if ((uint)index < (uint)count)
                    {
                        register = RuntimeArgumentRegister(index);
                        return true;
                    }
                    register = X86Register.Invalid;
                    return false;
                }

                private int DelegateRuntimeStackArgumentOffset(int index)
                {
                    int registerCount = Target.OperatingSystem == OperatingSystemKind.Windows ? 4 : 6;
                    if (index < registerCount)
                        throw new ArgumentOutOfRangeException(nameof(index));
                    return Target.OperatingSystem == OperatingSystemKind.Windows
                        ? checked(index * Target.StackSlotSize)
                        : checked((index - registerCount) * Target.StackSlotSize);
                }

                private void EmitDelegateFailFast(int code)
                {
                    EmitDelegateRuntimeImmediateArgument(0, code);
                    _owner.EmitCall(_owner.ResolveExternalFunction(X86Runtime.FailFastSymbol));
                    EmitUnreachableTrap();
                }

                private void LoadDelegatePointerOperand(
                    RegisterOperand operand,
                    X86Register destination,
                    int dynamicStackAdjustment)
                {
                    if (operand.IsRegister)
                    {
                        X86Register source = ToX86Register(operand.Register, Target);
                        if (source != destination)
                        {
                            _owner.Emit(X86Instruction.Binary(
                                X86InstrKind.Mov,
                                Reg(destination, Target.PointerSize),
                                Reg(source, Target.PointerSize)));
                        }
                        return;
                    }
                    if (!operand.IsFrameSlot)
                        throw new InvalidOperationException($"Delegate pointer operand is not finalized: {operand}.");
                    X86Register sourceBase = FrameBase(operand);
                    int sourceOffset = EffectiveFrameOffset(operand);
                    if (sourceBase == X86Register.Rsp)
                        sourceOffset = checked(sourceOffset + dynamicStackAdjustment);
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Mov,
                        Reg(destination, Target.PointerSize),
                        Mem(sourceBase, sourceOffset, Target.PointerSize)));
                }

                private void StoreDelegatePointerResult(GenTree node, X86Register source)
                {
                    if (node.Results.Length != 1)
                        throw Unsupported(node, "Delegate operation requires one result");
                    RegisterOperand result = node.Results[0];
                    if (result.IsRegister)
                    {
                        X86Register destination = ToX86Register(result.Register, Target);
                        if (destination != source)
                        {
                            _owner.Emit(X86Instruction.Binary(
                                X86InstrKind.Mov,
                                Reg(destination, Target.PointerSize),
                                Reg(source, Target.PointerSize)));
                        }
                        return;
                    }
                    if (result.IsFrameSlot)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            FrameMemory(result, Target.PointerSize),
                            Reg(source, Target.PointerSize)));
                        return;
                    }
                    throw Unsupported(node, "Delegate result is not finalized");
                }

                private void EmitDelegateBlockCopy(
                    X86Register sourceBase,
                    int sourceOffset,
                    X86Register destinationBase,
                    int destinationOffset,
                    int size)
                {
                    int copied = 0;
                    while (copied < size)
                    {
                        int remaining = size - copied;
                        int chunk = remaining >= 8 ? 8 : remaining >= 4 ? 4 : remaining >= 2 ? 2 : 1;
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(X86Register.R11, chunk),
                            Mem(sourceBase, checked(sourceOffset + copied), chunk)));
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Mem(destinationBase, checked(destinationOffset + copied), chunk),
                            Reg(X86Register.R11, chunk)));
                        copied += chunk;
                    }
                }

                private void MoveAllocationResult(GenTree node)
                {
                    if (node.Results.Length != 1 || !node.Results[0].IsRegister)
                        return;
                    MachineRegister destination = node.Results[0].Register;
                    if (destination != MachineRegister.X0)
                        EmitRegisterMove(destination, MachineRegister.X0, Target.PointerSize);
                }

                private void EmitUnary(GenTree node)
                {
                    MachineRegister destination = RequireResultRegister(node);
                    MachineRegister source = RequireUseRegister(node, 0);
                    RuntimeType? type = OperandType(node, 0);
                    GenStackKind kind = OperandStackKind(node, 0);
                    int size = OperationSize(type, kind);

                    if (IsFloating(type, kind))
                    {
                        if (node.Operator != GenTreeOperator.Neg)
                            throw Unsupported(node, $"unsupported floating unary opcode {node.Operator}");
                        if (MachineRegisters.GetClass(destination) != RegisterClass.Float ||
                            MachineRegisters.GetClass(source) != RegisterClass.Float)
                        {
                            throw Unsupported(node, "floating-point unary operands are not in floating-point registers");
                        }

                        EmitRegisterMove(destination, source, size);
                        byte[] mask = size == 4
                            ? new byte[] { 0, 0, 0, 0x80, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }
                            : new byte[] { 0, 0, 0, 0, 0, 0, 0, 0x80, 0, 0, 0, 0, 0, 0, 0, 0 };
                        string label = _owner.AddConstantData(mask, 16, size == 4 ? "f32_sign" : "f64_sign");
                        _owner.Emit(X86Instruction.Binary(
                            size == 4 ? X86InstrKind.Xorps : X86InstrKind.Xorpd,
                            Reg(ToX86Register(destination, Target), 16),
                            _owner.SymbolMemory(label, 0, 16)));
                        return;
                    }

                    EmitRegisterMove(destination, source, size);
                    switch (node.Operator)
                    {
                        case GenTreeOperator.Neg:
                            _owner.Emit(X86Instruction.Unary(X86InstrKind.Neg, Reg(ToX86Register(destination, Target), size)));
                            return;
                        case GenTreeOperator.Not:
                            _owner.Emit(X86Instruction.Unary(X86InstrKind.Not, Reg(ToX86Register(destination, Target), size)));
                            return;
                        case GenTreeOperator.FnPtrToPtr:
                        case GenTreeOperator.PtrToFnPtr:
                        case GenTreeOperator.PtrToByRef:
                            return;
                        default:
                            throw Unsupported(node, $"unsupported unary opcode {node.Operator}");
                    }
                }

                private void EmitBinary(GenTree node)
                {
                    MachineRegister destination = RequireResultRegister(node);
                    MachineRegister left = RequireUseRegister(node, 0);
                    RuntimeType? type = OperandType(node, 0);
                    GenStackKind kind = OperandStackKind(node, 0);
                    int size = OperationSize(type, kind);

                    if (IsFloating(type, kind))
                    {
                        EmitFloatingBinary(node, destination, left, RequireUseRegister(node, 1), size);
                        return;
                    }

                    if (TryGetContainedIntegerImmediate(node, 1, out long immediate))
                    {
                        EmitBinaryImmediate(node, destination, left, immediate, size);
                        return;
                    }

                    MachineRegister right = RequireUseRegister(node, 1);
                    X86Register dst = ToX86Register(destination, Target);
                    X86Register lhs = ToX86Register(left, Target);
                    X86Register rhs = ToX86Register(right, Target);

                    if (node.Operator is GenTreeOperator.Ceq or GenTreeOperator.Clt or GenTreeOperator.CltUn or GenTreeOperator.Cgt or GenTreeOperator.CgtUn)
                    {
                        EmitComparison(node, dst, Reg(lhs, size), Reg(rhs, size));
                        return;
                    }

                    if (node.Operator is GenTreeOperator.Div or GenTreeOperator.DivUn or GenTreeOperator.Rem or GenTreeOperator.RemUn)
                    {
                        EmitIntegerDivRem(node, destination, left, right, type, size);
                        return;
                    }

                    if (node.Operator is GenTreeOperator.MulHi or GenTreeOperator.MulHiUn)
                    {
                        if (left != RegisterInfo.AccumulatorRegister(Target) || destination != RegisterInfo.DataRegister(Target))
                            throw Unsupported(node, "multiply-high does not satisfy the fixed accumulator/data-register constraints");
                        _owner.Emit(X86Instruction.Unary(node.Operator == GenTreeOperator.MulHiUn ? X86InstrKind.Mul : X86InstrKind.Imul, Reg(rhs, size)));
                        return;
                    }

                    if (IsCheckedIntegerBinary(node))
                    {
                        EmitCheckedIntegerBinary(node, dst, lhs, rhs, size);
                        return;
                    }

                    if (node.Operator is GenTreeOperator.Min or GenTreeOperator.Max or GenTreeOperator.MinUn or GenTreeOperator.MaxUn)
                    {
                        EmitMinMax(node, dst, lhs, rhs, size);
                        return;
                    }

                    bool isShift = node.Operator is GenTreeOperator.Shl or GenTreeOperator.Shr or GenTreeOperator.ShrUn;
                    if (isShift && rhs != X86Register.Rcx)
                        throw Unsupported(node, "variable shift count was not allocated to RCX");
                    if (isShift && dst == rhs && dst != lhs)
                        throw Unsupported(node, "shift result conflicts with the fixed RCX count register");

                    bool isCommutative = node.Operator is GenTreeOperator.Add or GenTreeOperator.Mul or GenTreeOperator.And or GenTreeOperator.Or or GenTreeOperator.Xor;
                    X86Register sourceForOperation = rhs;
                    bool destinationContainsLeft = dst == lhs;
                    if (dst == rhs && dst != lhs)
                    {
                        if (isCommutative)
                        {
                            sourceForOperation = lhs;
                            destinationContainsLeft = true;
                        }
                        else if (node.Operator == GenTreeOperator.Sub)
                        {
                            _owner.Emit(X86Instruction.Unary(X86InstrKind.Neg, Reg(dst, size)));
                            _owner.Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(dst, size), Reg(lhs, size)));
                            return;
                        }
                    }
                    if (!destinationContainsLeft && node.Operator == GenTreeOperator.Add)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Lea,
                            Reg(dst, size),
                            X86Operand.Memory(lhs, 0, Target.PointerSize, rhs, 1)));
                        return;
                    }
                    if (!destinationContainsLeft)
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(dst, size), Reg(lhs, size)));

                    X86InstrKind opcode = BinaryOpcode(node);
                    _owner.Emit(X86Instruction.Binary(opcode, Reg(dst, size), Reg(sourceForOperation, isShift ? 1 : size)));
                }

                // Either operand can seed the destination, and the other replaces it when it compares past it
                private void EmitMinMax(GenTree node, X86Register dst, X86Register lhs, X86Register rhs, int size)
                {
                    (X86Register kept, X86Register other) = dst == rhs ? (rhs, lhs) : (lhs, rhs);
                    if (dst != kept)
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(dst, size), Reg(kept, size)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(dst, size), Reg(other, size)));
                    X86Condition takeOther = node.Operator switch
                    {
                        GenTreeOperator.Min => X86Condition.G,
                        GenTreeOperator.Max => X86Condition.L,
                        GenTreeOperator.MinUn => X86Condition.A,
                        _ => X86Condition.B,
                    };
                    _owner.Emit(X86Instruction.Cmovcc(takeOther, Reg(dst, size), Reg(other, size)));
                }

                private void EmitFloatingBinary(
                    GenTree node,
                    MachineRegister destination,
                    MachineRegister left,
                    MachineRegister right,
                    int size)
                {
                    if (MachineRegisters.GetClass(left) != RegisterClass.Float ||
                        MachineRegisters.GetClass(right) != RegisterClass.Float)
                    {
                        throw Unsupported(node, "floating-point operands are not in floating-point registers");
                    }

                    if (node.Operator is GenTreeOperator.Ceq or GenTreeOperator.Clt or GenTreeOperator.CltUn or GenTreeOperator.Cgt or GenTreeOperator.CgtUn)
                    {
                        if (MachineRegisters.GetClass(destination) != RegisterClass.General)
                            throw Unsupported(node, "floating-point comparison result is not in a general register");
                        EmitFloatingComparison(node, destination, left, right, size);
                        return;
                    }

                    if (MachineRegisters.GetClass(destination) != RegisterClass.Float)
                        throw Unsupported(node, "floating-point arithmetic result is not in a floating-point register");

                    if (node.Operator == GenTreeOperator.Rem)
                    {
                        EmitFloatingRemainder(node, destination, left, right, size);
                        return;
                    }

                    X86InstrKind opcode = node.Operator switch
                    {
                        GenTreeOperator.Add => size == 4 ? X86InstrKind.Addss : X86InstrKind.Addsd,
                        GenTreeOperator.Sub => size == 4 ? X86InstrKind.Subss : X86InstrKind.Subsd,
                        GenTreeOperator.Mul => size == 4 ? X86InstrKind.Mulss : X86InstrKind.Mulsd,
                        GenTreeOperator.Div => size == 4 ? X86InstrKind.Divss : X86InstrKind.Divsd,
                        _ => throw Unsupported(node, "unsupported floating binary opcode " + node.Operator)
                    };

                    X86Register dst = ToX86Register(destination, Target);
                    X86Register lhs = ToX86Register(left, Target);
                    X86Register rhs = ToX86Register(right, Target);
                    bool commutative = node.Operator is GenTreeOperator.Add or GenTreeOperator.Mul;
                    if (dst == rhs && dst != lhs && commutative)
                    {
                        _owner.Emit(X86Instruction.Binary(opcode, Reg(dst, size), Reg(lhs, size)));
                        return;
                    }

                    if (dst == rhs && dst != lhs)
                    {
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rsp, Target.PointerSize), Imm(16)));
                        _owner.Emit(X86Instruction.Binary(
                            size == 4 ? X86InstrKind.Movss : X86InstrKind.Movsd,
                            Mem(X86Register.Rsp, 0, size),
                            Reg(rhs, size)));
                        _owner.Emit(X86Instruction.Binary(
                            size == 4 ? X86InstrKind.Movss : X86InstrKind.Movsd,
                            Reg(dst, size),
                            Reg(lhs, size)));
                        _owner.Emit(X86Instruction.Binary(opcode, Reg(dst, size), Mem(X86Register.Rsp, 0, size)));
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rsp, Target.PointerSize), Imm(16)));
                        return;
                    }

                    if (dst != lhs)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            size == 4 ? X86InstrKind.Movss : X86InstrKind.Movsd,
                            Reg(dst, size),
                            Reg(lhs, size)));
                    }
                    _owner.Emit(X86Instruction.Binary(opcode, Reg(dst, size), Reg(rhs, size)));
                }

                // There is no instruction for a floating remainder, so it goes to the runtime helper.
                // The node reports itself as clobbering caller-saved registers, which is what keeps a
                // live value out of them and gives the frame its outgoing argument area
                private void EmitFloatingRemainder(
                    GenTree node,
                    MachineRegister destination,
                    MachineRegister left,
                    MachineRegister right,
                    int size)
                {
                    if (Target.Architecture != TargetArchitectureKind.X86_64)
                        throw Unsupported(node, "floating remainder is implemented for x86-64 only");

                    X86Register argument0 = ToX86Register(RegisterInfo.GetFloatArgumentRegister(Target, 0), Target);
                    X86Register argument1 = ToX86Register(RegisterInfo.GetFloatArgumentRegister(Target, 1), Target);
                    X86Register dst = ToX86Register(destination, Target);
                    X86Register lhs = ToX86Register(left, Target);
                    X86Register rhs = ToX86Register(right, Target);
                    X86InstrKind move = size == 4 ? X86InstrKind.Movss : X86InstrKind.Movsd;

                    if (lhs == argument1 && rhs == argument0)
                    {
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rsp, Target.PointerSize), Imm(16)));
                        _owner.Emit(X86Instruction.Binary(move, Mem(X86Register.Rsp, 0, size), Reg(lhs, size)));
                        _owner.Emit(X86Instruction.Binary(move, Reg(argument1, size), Reg(rhs, size)));
                        _owner.Emit(X86Instruction.Binary(move, Reg(argument0, size), Mem(X86Register.Rsp, 0, size)));
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rsp, Target.PointerSize), Imm(16)));
                    }
                    else if (rhs == argument0 && lhs != argument0)
                    {
                        _owner.Emit(X86Instruction.Binary(move, Reg(argument1, size), Reg(rhs, size)));
                        _owner.Emit(X86Instruction.Binary(move, Reg(argument0, size), Reg(lhs, size)));
                    }
                    else
                    {
                        if (lhs != argument0)
                            _owner.Emit(X86Instruction.Binary(move, Reg(argument0, size), Reg(lhs, size)));
                        if (rhs != argument1)
                            _owner.Emit(X86Instruction.Binary(move, Reg(argument1, size), Reg(rhs, size)));
                    }

                    _owner.EmitCall(_owner.ResolveExternalFunction(size == 4
                        ? X86Runtime.FloatingRemainderSingleSymbol
                        : X86Runtime.FloatingRemainderDoubleSymbol));

                    X86Register returnRegister = ToX86Register(RegisterInfo.GetFloatReturnRegister(Target, 0), Target);
                    if (dst != returnRegister)
                        _owner.Emit(X86Instruction.Binary(move, Reg(dst, size), Reg(returnRegister, size)));
                }

                private void EmitFloatingComparison(
                    GenTree node,
                    MachineRegister destination,
                    MachineRegister left,
                    MachineRegister right,
                    int size)
                {
                    X86Register dst = ToX86Register(destination, Target);
                    EmitFloatingCompareFlags(node, left, right, size);

                    string trueLabel = _owner.CreateLocalLabel($"{_methodLabel}_fcmp_true_{node.LinearId}");
                    string falseLabel = _owner.CreateLocalLabel($"{_methodLabel}_fcmp_false_{node.LinearId}");
                    string doneLabel = _owner.CreateLocalLabel($"{_methodLabel}_fcmp_done_{node.LinearId}");
                    EmitFloatingComparisonBranches(node.Operator, trueLabel, falseLabel);

                    _owner.DefineLabel(falseLabel);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(dst, 4), Reg(dst, 4)));
                    EmitJump(doneLabel);
                    _owner.DefineLabel(trueLabel);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(dst, 4), Imm(1)));
                    _owner.DefineLabel(doneLabel);
                }

                private void EmitFloatingCompareFlags(GenTree node, MachineRegister left, MachineRegister right, int size)
                {
                    if (size is not (4 or 8) ||
                        MachineRegisters.GetClass(left) != RegisterClass.Float ||
                        MachineRegisters.GetClass(right) != RegisterClass.Float)
                    {
                        throw Unsupported(node, "floating-point comparison operands are invalid");
                    }

                    _owner.Emit(X86Instruction.Binary(
                        size == 4 ? X86InstrKind.Ucomiss : X86InstrKind.Ucomisd,
                        Reg(ToX86Register(left, Target), size),
                        Reg(ToX86Register(right, Target), size)));
                }

                private void EmitFloatingComparisonBranches(GenTreeOperator op, string trueLabel, string falseLabel)
                {
                    switch (op)
                    {
                        case GenTreeOperator.Ceq:
                            EmitConditionalJump(X86Condition.P, falseLabel);
                            EmitConditionalJump(X86Condition.E, trueLabel);
                            EmitJump(falseLabel);
                            return;
                        case GenTreeOperator.Clt:
                            EmitConditionalJump(X86Condition.P, falseLabel);
                            EmitConditionalJump(X86Condition.B, trueLabel);
                            EmitJump(falseLabel);
                            return;
                        case GenTreeOperator.CltUn:
                            EmitConditionalJump(X86Condition.B, trueLabel);
                            EmitJump(falseLabel);
                            return;
                        case GenTreeOperator.Cgt:
                            EmitConditionalJump(X86Condition.A, trueLabel);
                            EmitJump(falseLabel);
                            return;
                        case GenTreeOperator.CgtUn:
                            EmitConditionalJump(X86Condition.P, trueLabel);
                            EmitConditionalJump(X86Condition.A, trueLabel);
                            EmitJump(falseLabel);
                            return;
                        default:
                            throw new ArgumentOutOfRangeException(nameof(op));
                    }
                }

                private void EmitConditionalJump(X86Condition condition, string target)
                {
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        condition,
                        X86Operand.SymbolOperand(target, 4, X86ObjectRelocationKind.Relative32)));
                }

                private void EmitBinaryImmediate(
                    GenTree node,
                    MachineRegister destination,
                    MachineRegister left,
                    long immediate,
                    int size)
                {
                    X86Register dst = ToX86Register(destination, Target);
                    X86Register lhs = ToX86Register(left, Target);

                    if (node.Operator is GenTreeOperator.Ceq or GenTreeOperator.Clt or GenTreeOperator.CltUn or GenTreeOperator.Cgt or GenTreeOperator.CgtUn)
                    {
                        EmitComparison(node, dst, Reg(lhs, size), Imm(immediate));
                        return;
                    }

                    if (node.Operator is GenTreeOperator.Div or GenTreeOperator.DivUn or GenTreeOperator.Rem or GenTreeOperator.RemUn)
                        throw Unsupported(node, "integer division cannot use a contained immediate operand");

                    if (IsCheckedIntegerBinary(node))
                    {
                        X86Register staged = ToX86Register(RequireInternalGeneralRegister(node, 0), Target);
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(staged, size), Imm(immediate)));
                        EmitCheckedIntegerBinary(node, dst, lhs, staged, size);
                        return;
                    }

                    if (node.Operator == GenTreeOperator.Mul)
                    {
                        if (immediate is 3 or 5 or 9)
                        {
                            _owner.Emit(X86Instruction.Binary(
                                X86InstrKind.Lea,
                                Reg(dst, size),
                                X86Operand.Memory(lhs, 0, Target.PointerSize, lhs, (int)(immediate - 1))));
                            return;
                        }

                        _owner.Emit(X86Instruction.Ternary(
                            X86InstrKind.Imul,
                            Reg(dst, size),
                            Reg(lhs, size),
                            Imm(immediate)));
                        return;
                    }

                    if (dst != lhs &&
                        node.Operator is GenTreeOperator.Add or GenTreeOperator.Sub &&
                        (node.Operator == GenTreeOperator.Add ? immediate : -immediate) is >= int.MinValue and <= int.MaxValue)
                    {
                        long displacement = node.Operator == GenTreeOperator.Add ? immediate : -immediate;
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Lea,
                            Reg(dst, size),
                            X86Operand.Memory(lhs, (int)displacement, Target.PointerSize)));
                        return;
                    }

                    if (dst != lhs)
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(dst, size), Reg(lhs, size)));

                    bool isShift = node.Operator is GenTreeOperator.Shl or GenTreeOperator.Shr or GenTreeOperator.ShrUn;
                    long encodedImmediate = isShift ? immediate & (size == 8 ? 63 : 31) : immediate;
                    _owner.Emit(X86Instruction.Binary(
                        BinaryOpcode(node),
                        Reg(dst, size),
                        Imm(encodedImmediate)));
                }

                private void EmitComparison(GenTree node, X86Register destination, X86Operand left, X86Operand right)
                {
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, left, right));
                    X86Condition condition = node.Operator switch
                    {
                        GenTreeOperator.Ceq => X86Condition.E,
                        GenTreeOperator.Clt => X86Condition.L,
                        GenTreeOperator.CltUn => X86Condition.B,
                        GenTreeOperator.Cgt => X86Condition.G,
                        GenTreeOperator.CgtUn => X86Condition.A,
                        _ => throw Unsupported(node, $"unsupported comparison opcode {node.Operator}"),
                    };
                    EmitBooleanResult(condition, destination);
                }

                private void EmitBooleanResult(X86Condition condition, X86Register destination)
                {
                    if (!Target.Is32Bit)
                    {
                        _owner.Emit(X86Instruction.Setcc(condition, Reg(destination, 1)));
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(destination, 4), Reg(destination, 1)));
                        return;
                    }

                    string trueLabel = _owner.CreateLocalLabel($"{_methodLabel}_bool_true");
                    string doneLabel = _owner.CreateLocalLabel($"{_methodLabel}_bool_done");
                    EmitConditionalJump(condition, trueLabel);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(destination, 4), Reg(destination, 4)));
                    EmitJump(doneLabel);
                    _owner.DefineLabel(trueLabel);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(destination, 4), Imm(1)));
                    _owner.DefineLabel(doneLabel);
                }

                private X86InstrKind BinaryOpcode(GenTree node)
                {
                    X86InstrKind opcode = node.Operator switch
                    {
                        GenTreeOperator.Add => X86InstrKind.Add,
                        GenTreeOperator.Sub => X86InstrKind.Sub,
                        GenTreeOperator.Mul => X86InstrKind.Imul,
                        GenTreeOperator.And => X86InstrKind.And,
                        GenTreeOperator.Or => X86InstrKind.Or,
                        GenTreeOperator.Xor => X86InstrKind.Xor,
                        GenTreeOperator.Shl => X86InstrKind.Shl,
                        GenTreeOperator.Shr => X86InstrKind.Sar,
                        GenTreeOperator.ShrUn => X86InstrKind.Shr,
                        _ => X86InstrKind.Invalid,
                    };
                    if (opcode == X86InstrKind.Invalid)
                        throw Unsupported(node, $"unsupported binary opcode {node.Operator}");
                    return opcode;
                }

                private static bool IsCheckedIntegerBinary(GenTree node)
                    => node.Operator is GenTreeOperator.AddOvf or GenTreeOperator.AddOvfUn or
                        GenTreeOperator.SubOvf or GenTreeOperator.SubOvfUn or
                        GenTreeOperator.MulOvf or GenTreeOperator.MulOvfUn;

                private void EmitCheckedIntegerBinary(GenTree node, X86Register dst, X86Register lhs, X86Register rhs, int size)
                {
                    if (size is not (4 or 8))
                        throw Unsupported(node, "checked arithmetic requires a 32-bit or 64-bit operand");
                    if (size == 8 && Target.Is32Bit)
                        throw Unsupported(node, "64-bit checked arithmetic on i386 requires a soft-long lowering pass");

                    bool unsigned = node.Operator is GenTreeOperator.AddOvfUn or GenTreeOperator.SubOvfUn or GenTreeOperator.MulOvfUn;
                    if (node.Operator == GenTreeOperator.MulOvfUn)
                    {
                        EmitCheckedUnsignedMultiply(node, dst, lhs, rhs, size);
                        return;
                    }

                    X86InstrKind opcode = node.Operator switch
                    {
                        GenTreeOperator.AddOvf or GenTreeOperator.AddOvfUn => X86InstrKind.Add,
                        GenTreeOperator.SubOvf or GenTreeOperator.SubOvfUn => X86InstrKind.Sub,
                        _ => X86InstrKind.Imul,
                    };

                    X86Register source = rhs;
                    if (dst == rhs && dst != lhs)
                    {
                        if (opcode == X86InstrKind.Sub)
                        {
                            // The overflow flag has to come from the subtraction itself, so the negate and
                            // add the unchecked path uses here would report the wrong thing
                            X86Register staged = ToX86Register(RequireInternalGeneralRegister(node, 0), Target);
                            _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(staged, size), Reg(lhs, size)));
                            _owner.Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(staged, size), Reg(rhs, size)));
                            _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(dst, size), Reg(staged, size)));
                            EmitOverflowGuard(node, unsigned ? X86Condition.C : X86Condition.O);
                            return;
                        }

                        source = lhs;
                    }
                    else if (dst != lhs)
                    {
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(dst, size), Reg(lhs, size)));
                    }

                    _owner.Emit(X86Instruction.Binary(opcode, Reg(dst, size), Reg(source, size)));
                    EmitOverflowGuard(node, unsigned ? X86Condition.C : X86Condition.O);
                }

                private void EmitCheckedUnsignedMultiply(GenTree node, X86Register dst, X86Register lhs, X86Register rhs, int size)
                {
                    // The one-operand form is the only unsigned multiply that reports the high half, and it
                    // reads and writes the accumulator and data registers the allocator pinned for it
                    X86Register accumulator = ToX86Register(RegisterInfo.AccumulatorRegister(Target), Target);
                    if (lhs != accumulator || dst != accumulator)
                        throw Unsupported(node, "checked unsigned multiply does not satisfy the fixed accumulator constraint");

                    _owner.Emit(X86Instruction.Unary(X86InstrKind.Mul, Reg(rhs, size)));
                    EmitOverflowGuard(node, X86Condition.C);
                }

                private void EmitOverflowGuard(GenTree node, X86Condition overflowCondition)
                    => EmitThrowIf(node, overflowCondition, "OverflowException", "ovf_ok");

                private void EmitIntegerDivRem(
                    GenTree node,
                    MachineRegister destination,
                    MachineRegister left,
                    MachineRegister right,
                    RuntimeType? type,
                    int size)
                {
                    if (size is not (4 or 8))
                        throw Unsupported(node, "integer division requires a 32-bit or 64-bit operand");

                    MachineRegister expectedLeft = RegisterInfo.AccumulatorRegister(Target);
                    MachineRegister expectedResult = node.Operator is GenTreeOperator.Rem or GenTreeOperator.RemUn
                        ? RegisterInfo.DataRegister(Target)
                        : expectedLeft;
                    if (left != expectedLeft || destination != expectedResult)
                        throw Unsupported(node, "integer division does not satisfy the fixed accumulator/data-register constraints");

                    MachineRegister scratch = RequireInternalGeneralRegister(node, 0);
                    if (scratch == RegisterInfo.AccumulatorRegister(Target) || scratch == RegisterInfo.DataRegister(Target))
                        throw Unsupported(node, "integer division scratch register conflicts with an implicit operand");

                    X86Register divisor = ToX86Register(scratch, Target);
                    X86Register source = ToX86Register(right, Target);
                    if (divisor != source)
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(divisor, size), Reg(source, size)));

                    if ((node.Flags & GenTreeFlags.DivModNoByZero) == 0)
                    {
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(divisor, size), Reg(divisor, size)));
                        EmitThrowIf(node, X86Condition.E, "DivideByZeroException", "div_nonzero");
                    }

                    bool unsigned = node.Operator is GenTreeOperator.DivUn or GenTreeOperator.RemUn;
                    if (!unsigned && (node.Flags & GenTreeFlags.DivModNoOverflow) == 0)
                    {
                        string perform = _owner.CreateLocalLabel($"{_methodLabel}_div_perform_{node.LinearId}");
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(divisor, size), Imm(-1)));
                        _owner.Emit(X86Instruction.ConditionalBranch(
                            X86Condition.Ne,
                            X86Operand.SymbolOperand(perform, 4, X86ObjectRelocationKind.Relative32)));
                        if (size == 4)
                        {
                            _owner.Emit(X86Instruction.Binary(
                                X86InstrKind.Cmp,
                                Reg(X86Register.Rax, 4),
                                Imm(int.MinValue)));
                        }
                        else
                        {
                            _owner.Emit(X86Instruction.Binary(
                                X86InstrKind.Mov,
                                Reg(X86Register.Rdx, 8),
                                Imm(long.MinValue)));
                            _owner.Emit(X86Instruction.Binary(
                                X86InstrKind.Cmp,
                                Reg(X86Register.Rax, 8),
                                Reg(X86Register.Rdx, 8)));
                        }
                        EmitThrowIf(node, X86Condition.E, "OverflowException", "div_no_overflow");
                        _owner.DefineLabel(perform);
                    }

                    if (unsigned)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Xor,
                            Reg(X86Register.Rdx, size),
                            Reg(X86Register.Rdx, size)));
                    }
                    else
                    {
                        _owner.Emit(new X86Instruction(size == 4 ? X86InstrKind.Cdq : X86InstrKind.Cqo));
                    }

                    _owner.Emit(X86Instruction.Unary(
                        unsigned ? X86InstrKind.Div : X86InstrKind.Idiv,
                        Reg(divisor, size)));
                }

                private void EmitManagedExceptionThrow(GenTree node, string exceptionTypeName)
                {
                    if (TryGetThrowStub(node, exceptionTypeName, out string stub))
                    {
                        EmitJump(stub);
                        return;
                    }

                    EmitInlineManagedExceptionThrow(node, exceptionTypeName);
                }

                private void EmitThrowIf(GenTree node, X86Condition failure, string exceptionTypeName, string passLabelName)
                {
                    if (TryGetThrowStub(node, exceptionTypeName, out string stub))
                    {
                        EmitConditionalJump(failure, stub);
                        return;
                    }

                    string pass = _owner.CreateLocalLabel($"{_methodLabel}_{passLabelName}_{node.LinearId}");
                    EmitConditionalJump((X86Condition)((int)failure ^ 1), pass);
                    EmitInlineManagedExceptionThrow(node, exceptionTypeName);
                    _owner.DefineLabel(pass);
                }

                private void EmitInlineManagedExceptionThrow(GenTree node, string exceptionTypeName)
                {
                    _owner.EmitLea(
                        RuntimeArgumentRegister(0),
                        _owner.GetStaticExceptionObjectLabel("System", exceptionTypeName));
                    EmitThrowCall(node, X86Runtime.ThrowSymbol);
                }

                // Dispatch finds the protecting clause by the throw call's address: a site in a try range must throw in place
                private bool TryGetThrowStub(GenTree node, string exceptionTypeName, out string label)
                {
                    label = string.Empty;
                    if (IsInTryRange(node.LinearBlockId))
                        return false;

                    int funclet = FuncletOf(node);
                    if (funclet != 0)
                    {
                        label = _owner.CreateLocalLabel($"{_methodLabel}_throw_{exceptionTypeName}_{node.LinearId}");
                        _throwStubs.Add(new ThrowStub(label, exceptionTypeName, funclet, node));
                        return true;
                    }

                    // No handler of this frame runs after an unprotected main-body throw, hence no roots
                    if (!_sharedThrowStubs.TryGetValue(exceptionTypeName, out string? shared))
                    {
                        shared = _owner.CreateLocalLabel($"{_methodLabel}_throw_{exceptionTypeName}");
                        _sharedThrowStubs.Add(exceptionTypeName, shared);
                        _throwStubs.Add(new ThrowStub(shared, exceptionTypeName, funclet: 0, safePointNode: null));
                    }

                    label = shared;
                    return true;
                }

                private bool IsInTryRange(int blockId)
                {
                    if (_eh is null)
                        return false;

                    _tryRangeBlocks ??= EhFuncletLayout.BuildTryRangeBlockSet(_method.Cfg, _eh.Clauses, _method.LinearBlockOrder);
                    return _tryRangeBlocks.Contains(blockId);
                }

                private void EmitThrowStubs()
                {
                    foreach (IGrouping<int, ThrowStub> group in _throwStubs.GroupBy(static stub => stub.Funclet))
                    {
                        string start = _owner.CreateLocalLabel(_methodLabel + "_throw_stubs");
                        _owner.DefineLabel(start);
                        BeginRegion(group.Key, start);
                        foreach (ThrowStub stub in group)
                        {
                            _owner.DefineLabel(stub.Label);
                            SafePointDraft? safePoint = stub.SafePointNode is null ? null : PrepareSafePoint(stub.SafePointNode);
                            _owner.EmitLea(
                                RuntimeArgumentRegister(0),
                                _owner.GetStaticExceptionObjectLabel("System", stub.ExceptionTypeName));
                            _owner.EmitCall(_owner.ResolveExternalFunction(X86Runtime.ThrowSymbol));
                            if (safePoint is not null)
                                _owner.DefineLabel(safePoint.ReturnLabel);
                            EmitUnreachableTrap();
                        }
                        EndRegion(group.Key);
                    }
                }

                private MachineRegister RequireInternalGeneralRegister(GenTree node, int index)
                {
                    int seen = 0;
                    for (int i = 0; i < node.InternalRegisters.Length; i++)
                    {
                        GenTreeInternalRegister register = node.InternalRegisters[i];
                        if (register.RegisterClass != RegisterClass.General)
                            continue;
                        if (seen++ == index)
                            return register.Register;
                    }

                    throw Unsupported(node, "required internal general register was not allocated");
                }

                private void EmitSimpleConversion(GenTree node)
                {
                    if (node.Results.Length != 1 || node.Uses.Length != 1 ||
                        !node.Results[0].IsRegister || !node.Uses[0].IsRegister)
                    {
                        throw Unsupported(node, "conversion requires one register source and result");
                    }

                    MachineRegister destination = node.Results[0].Register;
                    MachineRegister source = node.Uses[0].Register;

                    RuntimeType? sourceType = OperandType(node, 0);
                    GenStackKind sourceKind = OperandStackKind(node, 0);
                    bool sourceFloat = IsFloating(sourceType, sourceKind);
                    bool sourceUnsigned = (node.ConvFlags & NumericConvFlags.SourceUnsigned) != 0;
                    bool targetFloat = node.ConvKind is NumericConvKind.R4 or NumericConvKind.R8;
                    bool checkedConversion = (node.ConvFlags & NumericConvFlags.Checked) != 0;
                    RegisterClass expectedSourceClass = sourceFloat ? RegisterClass.Float : RegisterClass.General;
                    RegisterClass expectedDestinationClass = targetFloat ? RegisterClass.Float : RegisterClass.General;
                    if (MachineRegisters.GetClass(source) != expectedSourceClass ||
                        MachineRegisters.GetClass(destination) != expectedDestinationClass)
                    {
                        throw Unsupported(node, "numeric conversion operands are in invalid register classes");
                    }

                    if (checkedConversion && sourceFloat && !targetFloat && node.ConvKind != NumericConvKind.Bool)
                        EmitCheckedFloatConversionGuard(node, source, sourceType, sourceKind);
                    else if (checkedConversion && !sourceFloat && !targetFloat && node.ConvKind != NumericConvKind.Bool)
                        EmitCheckedIntegerConversionGuard(node, source, sourceType, sourceKind, sourceUnsigned);

                    switch (node.ConvKind)
                    {
                        case NumericConvKind.Bool:
                            EmitBoolConversion(destination, source, sourceType, sourceKind);
                            return;
                        case NumericConvKind.R4:
                            EmitToFloat(destination, source, sourceType, sourceKind, sourceUnsigned, 4);
                            return;
                        case NumericConvKind.R8:
                            EmitToFloat(destination, source, sourceType, sourceKind, sourceUnsigned, 8);
                            return;
                        case NumericConvKind.I1:
                            if (sourceFloat)
                                EmitFloatToInteger(destination, source, sourceType, sourceKind, 8, false);
                            else
                                EmitIntegerNarrow(destination, source, 1, true);
                            return;
                        case NumericConvKind.U1:
                            if (sourceFloat)
                                EmitFloatToInteger(destination, source, sourceType, sourceKind, 8, true);
                            else
                                EmitIntegerNarrow(destination, source, 1, false);
                            return;
                        case NumericConvKind.I2:
                            if (sourceFloat)
                                EmitFloatToInteger(destination, source, sourceType, sourceKind, 16, false);
                            else
                                EmitIntegerNarrow(destination, source, 2, true);
                            return;
                        case NumericConvKind.U2:
                        case NumericConvKind.Char:
                            if (sourceFloat)
                                EmitFloatToInteger(destination, source, sourceType, sourceKind, 16, true);
                            else
                                EmitIntegerNarrow(destination, source, 2, false);
                            return;
                        case NumericConvKind.I4:
                            if (sourceFloat)
                                EmitFloatToInteger(destination, source, sourceType, sourceKind, 32, false);
                            else
                                _owner.Emit(X86Instruction.Binary(
                                    X86InstrKind.Mov,
                                    Reg(ToX86Register(destination, Target), 4),
                                    Reg(ToX86Register(source, Target), 4)));
                            return;
                        case NumericConvKind.U4:
                            if (sourceFloat)
                                EmitFloatToInteger(destination, source, sourceType, sourceKind, 32, true);
                            else
                                _owner.Emit(X86Instruction.Binary(
                                    X86InstrKind.Mov,
                                    Reg(ToX86Register(destination, Target), 4),
                                    Reg(ToX86Register(source, Target), 4)));
                            return;
                        case NumericConvKind.I8:
                            if (sourceFloat)
                            {
                                EmitFloatToInteger(destination, source, sourceType, sourceKind, 64, false);
                                return;
                            }
                            EmitIntegerTo64(destination, source, sourceType, sourceKind, sourceUnsigned);
                            return;
                        case NumericConvKind.U8:
                            if (sourceFloat)
                            {
                                EmitFloatToInteger(destination, source, sourceType, sourceKind, 64, true);
                                return;
                            }
                            EmitIntegerTo64(destination, source, sourceType, sourceKind, sourceUnsigned);
                            return;
                        case NumericConvKind.NativeInt:
                            if (Target.Is32Bit)
                            {
                                if (sourceFloat)
                                    EmitFloatToInteger(destination, source, sourceType, sourceKind, 32, false);
                                else
                                    EmitRegisterMove(destination, source, 4);
                                return;
                            }
                            if (sourceFloat)
                            {
                                EmitFloatToInteger(destination, source, sourceType, sourceKind, 64, false);
                                return;
                            }
                            EmitIntegerTo64(destination, source, sourceType, sourceKind, sourceUnsigned);
                            return;
                        case NumericConvKind.NativeUInt:
                            if (Target.Is32Bit)
                            {
                                if (sourceFloat)
                                    EmitFloatToInteger(destination, source, sourceType, sourceKind, 32, true);
                                else
                                    EmitRegisterMove(destination, source, 4);
                                return;
                            }
                            if (sourceFloat)
                            {
                                EmitFloatToInteger(destination, source, sourceType, sourceKind, 64, true);
                                return;
                            }
                            EmitIntegerTo64(destination, source, sourceType, sourceKind, sourceUnsigned);
                            return;
                        default:
                            throw Unsupported(node, $"unsupported numeric conversion {node.ConvKind}");
                    }
                }

                private void EmitBoolConversion(
                    MachineRegister destination,
                    MachineRegister source,
                    RuntimeType? sourceType,
                    GenStackKind sourceKind)
                {
                    X86Register dst = ToX86Register(destination, Target);
                    if (!IsFloating(sourceType, sourceKind))
                    {
                        int sourceSize = StorageSize(sourceType, sourceKind);
                        X86Register src = ToX86Register(source, Target);
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(src, sourceSize), Reg(src, sourceSize)));
                        EmitBooleanResult(X86Condition.Ne, dst);
                        return;
                    }

                    int size = StorageSize(sourceType, sourceKind);
                    X86Operand zero = FloatingConstantOperand(0.0, size, size == 4 ? "f32_zero" : "f64_zero");
                    _owner.Emit(X86Instruction.Binary(
                        size == 4 ? X86InstrKind.Ucomiss : X86InstrKind.Ucomisd,
                        Reg(ToX86Register(source, Target), size),
                        zero));

                    string trueLabel = _owner.CreateLocalLabel($"{_methodLabel}_conv_bool_true");
                    string doneLabel = _owner.CreateLocalLabel($"{_methodLabel}_conv_bool_done");
                    EmitConditionalJump(X86Condition.P, trueLabel);
                    EmitConditionalJump(X86Condition.Ne, trueLabel);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(dst, 4), Reg(dst, 4)));
                    EmitJump(doneLabel);
                    _owner.DefineLabel(trueLabel);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(dst, 4), Imm(1)));
                    _owner.DefineLabel(doneLabel);
                }

                private void EmitIntegerNarrow(MachineRegister destination, MachineRegister source, int size, bool signed)
                {
                    X86Register dst = ToX86Register(destination, Target);
                    X86Register src = ToX86Register(source, Target);
                    _owner.Emit(X86Instruction.Binary(
                        signed ? X86InstrKind.Movsx : X86InstrKind.Movzx,
                        Reg(dst, 4),
                        Reg(src, size)));
                }

                private void EmitIntegerTo64(
                    MachineRegister destination,
                    MachineRegister source,
                    RuntimeType? sourceType,
                    GenStackKind sourceKind,
                    bool sourceUnsigned)
                {
                    X86Register dst = ToX86Register(destination, Target);
                    X86Register src = ToX86Register(source, Target);
                    bool source64 = sourceKind == GenStackKind.I8 ||
                        sourceKind is GenStackKind.NativeInt or GenStackKind.NativeUInt ||
                        sourceType?.SizeOf == 8;
                    if (source64)
                    {
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(dst, 8), Reg(src, 8)));
                        return;
                    }

                    _owner.Emit(sourceUnsigned
                        ? X86Instruction.Binary(X86InstrKind.Mov, Reg(dst, 4), Reg(src, 4))
                        : X86Instruction.Binary(X86InstrKind.Movsxd, Reg(dst, 8), Reg(src, 4)));
                }

                private void EmitToFloat(
                    MachineRegister destination,
                    MachineRegister source,
                    RuntimeType? sourceType,
                    GenStackKind sourceKind,
                    bool sourceUnsigned,
                    int destinationSize)
                {
                    int sourceSize = StorageSize(sourceType, sourceKind);
                    if (IsFloating(sourceType, sourceKind))
                    {
                        if (sourceSize == destinationSize)
                        {
                            EmitRegisterMove(destination, source, destinationSize);
                            return;
                        }

                        _owner.Emit(X86Instruction.Binary(
                            destinationSize == 4 ? X86InstrKind.Cvtsd2ss : X86InstrKind.Cvtss2sd,
                            Reg(ToX86Register(destination, Target), destinationSize),
                            Reg(ToX86Register(source, Target), sourceSize)));
                        return;
                    }

                    bool source64 = sourceKind == GenStackKind.I8 ||
                        sourceKind is GenStackKind.NativeInt or GenStackKind.NativeUInt ||
                        sourceType?.SizeOf == 8;
                    if (sourceUnsigned)
                    {
                        EmitUnsignedIntegerToFloat(destination, source, source64, destinationSize);
                        return;
                    }

                    _owner.Emit(X86Instruction.Binary(
                        destinationSize == 4 ? X86InstrKind.Cvtsi2ss : X86InstrKind.Cvtsi2sd,
                        Reg(ToX86Register(destination, Target), destinationSize),
                        Reg(ToX86Register(source, Target), source64 ? 8 : 4)));
                }

                private void EmitUnsignedIntegerToFloat(
                    MachineRegister destination,
                    MachineRegister source,
                    bool source64,
                    int destinationSize)
                {
                    X86Register dst = ToX86Register(destination, Target);
                    X86Register src = ToX86Register(source, Target);
                    X86InstrKind convert = destinationSize == 4 ? X86InstrKind.Cvtsi2ss : X86InstrKind.Cvtsi2sd;
                    X86InstrKind add = destinationSize == 4 ? X86InstrKind.Addss : X86InstrKind.Addsd;

                    _owner.Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(X86Register.R10, Target.PointerSize)));
                    if (!source64)
                    {
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.R10, 4), Reg(src, 4)));
                        _owner.Emit(X86Instruction.Binary(convert, Reg(dst, destinationSize), Reg(X86Register.R10, 8)));
                        _owner.Emit(X86Instruction.Unary(X86InstrKind.Pop, Reg(X86Register.R10, Target.PointerSize)));
                        return;
                    }

                    _owner.Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(X86Register.R11, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.R10, 8), Reg(src, 8)));
                    string nonNegative = _owner.CreateLocalLabel($"{_methodLabel}_u64_to_float_non_negative");
                    string done = _owner.CreateLocalLabel($"{_methodLabel}_u64_to_float_done");
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(X86Register.R10, 8), Reg(X86Register.R10, 8)));
                    EmitConditionalJump(X86Condition.Ns, nonNegative);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.R11, 8), Reg(X86Register.R10, 8)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.And, Reg(X86Register.R11, 8), Imm(1)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Shr, Reg(X86Register.R10, 8), Imm(1)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Or, Reg(X86Register.R10, 8), Reg(X86Register.R11, 8)));
                    _owner.Emit(X86Instruction.Binary(convert, Reg(dst, destinationSize), Reg(X86Register.R10, 8)));
                    _owner.Emit(X86Instruction.Binary(add, Reg(dst, destinationSize), Reg(dst, destinationSize)));
                    EmitJump(done);
                    _owner.DefineLabel(nonNegative);
                    _owner.Emit(X86Instruction.Binary(convert, Reg(dst, destinationSize), Reg(X86Register.R10, 8)));
                    _owner.DefineLabel(done);
                    _owner.Emit(X86Instruction.Unary(X86InstrKind.Pop, Reg(X86Register.R11, Target.PointerSize)));
                    _owner.Emit(X86Instruction.Unary(X86InstrKind.Pop, Reg(X86Register.R10, Target.PointerSize)));
                }

                private void EmitFloatToInteger(
                    MachineRegister destination,
                    MachineRegister source,
                    RuntimeType? sourceType,
                    GenStackKind sourceKind,
                    int targetBits,
                    bool targetUnsigned)
                {
                    int sourceSize = StorageSize(sourceType, sourceKind);
                    if (targetUnsigned && targetBits == 64)
                    {
                        EmitFloatToUInt64(destination, source, sourceSize);
                        return;
                    }

                    X86Register dst = ToX86Register(destination, Target);
                    X86Register src = ToX86Register(source, Target);
                    int conversionSize = targetBits == 64 || (targetUnsigned && targetBits == 32) ? 8 : 4;
                    _owner.Emit(X86Instruction.Binary(
                        sourceSize == 4 ? X86InstrKind.Cvttss2si : X86InstrKind.Cvttsd2si,
                        Reg(dst, conversionSize),
                        Reg(src, sourceSize)));

                    if (targetBits == 8)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            targetUnsigned ? X86InstrKind.Movzx : X86InstrKind.Movsx,
                            Reg(dst, 4),
                            Reg(dst, 1)));
                    }
                    else if (targetBits == 16)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            targetUnsigned ? X86InstrKind.Movzx : X86InstrKind.Movsx,
                            Reg(dst, 4),
                            Reg(dst, 2)));
                    }
                    else if (targetUnsigned && targetBits == 32)
                    {
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(dst, 4), Reg(dst, 4)));
                    }
                }

                private void EmitFloatToUInt64(MachineRegister destination, MachineRegister source, int sourceSize)
                {
                    X86Register dst = ToX86Register(destination, Target);
                    X86Register src = ToX86Register(source, Target);
                    X86Operand threshold = FloatingConstantOperand(
                        9223372036854775808.0,
                        sourceSize,
                        sourceSize == 4 ? "f32_two63" : "f64_two63");
                    string below = _owner.CreateLocalLabel($"{_methodLabel}_float_to_u64_below_two63");
                    string done = _owner.CreateLocalLabel($"{_methodLabel}_float_to_u64_done");

                    _owner.Emit(X86Instruction.Binary(
                        sourceSize == 4 ? X86InstrKind.Ucomiss : X86InstrKind.Ucomisd,
                        Reg(src, sourceSize),
                        threshold));
                    EmitConditionalJump(X86Condition.B, below);

                    int saveSize = RegisterInfo.LiveRegisterSaveSize(Target, MachineRegister.Xmm15);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rsp, Target.PointerSize), Imm(saveSize)));
                    _owner.Emit(X86Instruction.Binary(
                        VectorMoveOpcode(saveSize),
                        Mem(X86Register.Rsp, 0, saveSize),
                        Reg(X86Register.Xmm15, saveSize)));
                    _owner.Emit(X86Instruction.Binary(
                        sourceSize == 4 ? X86InstrKind.Movss : X86InstrKind.Movsd,
                        Reg(X86Register.Xmm15, sourceSize),
                        Reg(src, sourceSize)));
                    _owner.Emit(X86Instruction.Binary(
                        sourceSize == 4 ? X86InstrKind.Subss : X86InstrKind.Subsd,
                        Reg(X86Register.Xmm15, sourceSize),
                        threshold));
                    _owner.Emit(X86Instruction.Binary(
                        sourceSize == 4 ? X86InstrKind.Cvttss2si : X86InstrKind.Cvttsd2si,
                        Reg(dst, 8),
                        Reg(X86Register.Xmm15, sourceSize)));
                    _owner.Emit(X86Instruction.Binary(
                        VectorMoveOpcode(saveSize),
                        Reg(X86Register.Xmm15, saveSize),
                        Mem(X86Register.Rsp, 0, saveSize)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rsp, Target.PointerSize), Imm(saveSize)));

                    X86Register scratch = dst == X86Register.R10 ? X86Register.R11 : X86Register.R10;
                    _owner.Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(scratch, 8)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(scratch, 8), Imm(long.MinValue)));
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Or, Reg(dst, 8), Reg(scratch, 8)));
                    _owner.Emit(X86Instruction.Unary(X86InstrKind.Pop, Reg(scratch, 8)));
                    EmitJump(done);

                    _owner.DefineLabel(below);
                    _owner.Emit(X86Instruction.Binary(
                        sourceSize == 4 ? X86InstrKind.Cvttss2si : X86InstrKind.Cvttsd2si,
                        Reg(dst, 8),
                        Reg(src, sourceSize)));
                    _owner.DefineLabel(done);
                }

                private void EmitCheckedFloatConversionGuard(
                    GenTree node,
                    MachineRegister source,
                    RuntimeType? sourceType,
                    GenStackKind sourceKind)
                {
                    int bits;
                    bool unsigned;
                    switch (node.ConvKind)
                    {
                        case NumericConvKind.I1: bits = 8; unsigned = false; break;
                        case NumericConvKind.U1: bits = 8; unsigned = true; break;
                        case NumericConvKind.I2: bits = 16; unsigned = false; break;
                        case NumericConvKind.U2:
                        case NumericConvKind.Char: bits = 16; unsigned = true; break;
                        case NumericConvKind.I4: bits = 32; unsigned = false; break;
                        case NumericConvKind.U4: bits = 32; unsigned = true; break;
                        case NumericConvKind.I8:
                        case NumericConvKind.NativeInt: bits = 64; unsigned = false; break;
                        case NumericConvKind.U8:
                        case NumericConvKind.NativeUInt: bits = 64; unsigned = true; break;
                        default: return;
                    }

                    int size = StorageSize(sourceType, sourceKind);
                    double minimum = -Math.Pow(2.0, bits - 1);
                    double lowerBoundary;
                    X86Condition lowerOverflowCondition;
                    if (unsigned)
                    {
                        lowerBoundary = -1.0;
                        lowerOverflowCondition = X86Condition.Be;
                    }
                    else if (bits == 64 || (bits == 32 && size == 4))
                    {
                        lowerBoundary = minimum;
                        lowerOverflowCondition = X86Condition.B;
                    }
                    else
                    {
                        lowerBoundary = minimum - 1.0;
                        lowerOverflowCondition = X86Condition.Be;
                    }

                    double maximumExclusive = bits == 64
                        ? unsigned ? 18446744073709551616.0 : 9223372036854775808.0
                        : Math.Pow(2.0, unsigned ? bits : bits - 1);
                    X86Register src = ToX86Register(source, Target);
                    X86Operand lowerOperand = FloatingConstantOperand(lowerBoundary, size, "conv_min");
                    X86Operand maximumOperand = FloatingConstantOperand(maximumExclusive, size, "conv_max");
                    string overflow = BeginThrowTarget(node, "OverflowException", "conv_overflow", out bool inlineThrow);

                    _owner.Emit(X86Instruction.Binary(
                        size == 4 ? X86InstrKind.Ucomiss : X86InstrKind.Ucomisd,
                        Reg(src, size),
                        lowerOperand));
                    EmitConditionalJump(X86Condition.P, overflow);
                    EmitConditionalJump(lowerOverflowCondition, overflow);
                    _owner.Emit(X86Instruction.Binary(
                        size == 4 ? X86InstrKind.Ucomiss : X86InstrKind.Ucomisd,
                        Reg(src, size),
                        maximumOperand));
                    EmitConditionalJump(X86Condition.P, overflow);
                    EmitConditionalJump(X86Condition.Ae, overflow);
                    EndThrowTarget(node, "OverflowException", overflow, inlineThrow);
                }

                // Only explicit branches may reach the returned label: with a stub it is the stub itself
                private string BeginThrowTarget(GenTree node, string exceptionTypeName, string labelName, out bool inlineThrow)
                {
                    inlineThrow = !TryGetThrowStub(node, exceptionTypeName, out string stub);
                    return inlineThrow ? _owner.CreateLocalLabel($"{_methodLabel}_{labelName}_{node.LinearId}") : stub;
                }

                private void EndThrowTarget(GenTree node, string exceptionTypeName, string target, bool inlineThrow)
                {
                    if (!inlineThrow)
                        return;

                    string valid = _owner.CreateLocalLabel($"{target}_skip");
                    EmitJump(valid);
                    _owner.DefineLabel(target);
                    EmitInlineManagedExceptionThrow(node, exceptionTypeName);
                    _owner.DefineLabel(valid);
                }

                private void EmitCheckedIntegerConversionGuard(
                    GenTree node,
                    MachineRegister source,
                    RuntimeType? sourceType,
                    GenStackKind sourceKind,
                    bool sourceUnsigned)
                {
                    int targetBits;
                    bool targetUnsigned;
                    switch (node.ConvKind)
                    {
                        case NumericConvKind.I1: targetBits = 8; targetUnsigned = false; break;
                        case NumericConvKind.U1: targetBits = 8; targetUnsigned = true; break;
                        case NumericConvKind.I2: targetBits = 16; targetUnsigned = false; break;
                        case NumericConvKind.U2:
                        case NumericConvKind.Char: targetBits = 16; targetUnsigned = true; break;
                        case NumericConvKind.I4: targetBits = 32; targetUnsigned = false; break;
                        case NumericConvKind.U4: targetBits = 32; targetUnsigned = true; break;
                        case NumericConvKind.I8: targetBits = 64; targetUnsigned = false; break;
                        case NumericConvKind.U8: targetBits = 64; targetUnsigned = true; break;
                        case NumericConvKind.NativeInt: targetBits = Target.PointerSize * 8; targetUnsigned = false; break;
                        case NumericConvKind.NativeUInt: targetBits = Target.PointerSize * 8; targetUnsigned = true; break;
                        default: return;
                    }

                    int sourceSize = Math.Max(4, StorageSize(sourceType, sourceKind));
                    if (sourceSize is not (4 or 8))
                        throw Unsupported(node, "checked integer conversion requires a 32-bit or 64-bit source");
                    if ((sourceSize == 8 || targetBits == 64) && Target.Is32Bit)
                        throw Unsupported(node, "64-bit checked conversions on i386 require a soft-long lowering pass");

                    int sourceBits = sourceSize * 8;
                    X86Register src = ToX86Register(source, Target);
                    // Widening only loses a value when the sign bit means different things on the two
                    // sides, and then it is exactly the sign bit that decides
                    if (targetBits >= sourceBits && (sourceUnsigned == targetUnsigned || (targetBits > sourceBits && sourceUnsigned)))
                        return;

                    string overflow = BeginThrowTarget(node, "OverflowException", "conv_overflow", out bool inlineThrow);
                    if (targetBits >= sourceBits)
                    {
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(src, sourceSize), Reg(src, sourceSize)));
                        EmitConditionalJump(X86Condition.S, overflow);
                    }
                    else
                    {
                        // Narrowing round-trips exactly when re-extending the truncated value reproduces it
                        X86Register staged = ToX86Register(RequireInternalGeneralRegister(node, 0), Target);
                        if (targetUnsigned)
                        {
                            if (targetBits == 32)
                                _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(staged, 4), Reg(src, 4)));
                            else
                                _owner.Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(staged, sourceSize), Reg(src, targetBits / 8)));
                        }
                        else if (targetBits == 32)
                        {
                            _owner.Emit(X86Instruction.Binary(X86InstrKind.Movsxd, Reg(staged, 8), Reg(src, 4)));
                        }
                        else
                        {
                            _owner.Emit(X86Instruction.Binary(X86InstrKind.Movsx, Reg(staged, sourceSize), Reg(src, targetBits / 8)));
                        }

                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(staged, sourceSize), Reg(src, sourceSize)));
                        EmitConditionalJump(X86Condition.Ne, overflow);
                    }

                    EndThrowTarget(node, "OverflowException", overflow, inlineThrow);
                }

                private X86Operand FloatingConstantOperand(double value, int size, string prefix)
                {
                    byte[] bytes = size == 4
                        ? BitConverter.GetBytes((float)value)
                        : BitConverter.GetBytes(value);
                    string label = _owner.AddConstantData(bytes, size, prefix);
                    return _owner.SymbolMemory(label, 0, size);
                }

                private void EmitValueFromAddress(
                    GenTree node,
                    RuntimeType? type,
                    GenStackKind kind,
                    X86Register address,
                    int displacement = 0)
                {
                    var abi = MachineAbi.ClassifyStorageValue(type, kind, Target);
                    var segments = MachineAbi.GetRegisterSegments(abi, Target);

                    if (node.Results.Length == 0)
                        return;

                    if (abi.PassingKind == AbiValuePassingKind.MultiRegister)
                    {
                        address = PreserveAggregateAddress(node, address, ref displacement);
                        EmitMultiRegisterLoadFromAddress(node, address, displacement, segments);
                        return;
                    }

                    if (node.Results.Length != 1)
                        throw Unsupported(node, "load result count does not match its storage ABI");

                    RegisterOperand result = node.Results[0];
                    if (abi.PassingKind is AbiValuePassingKind.Stack or AbiValuePassingKind.Indirect ||
                        (IsAggregate(type, kind) && result.IsFrameSlot))
                    {
                        if (!result.IsFrameSlot)
                            throw Unsupported(node, "stack-resident load has no frame result");
                        EmitCopyAddressToFrame(node, result, address, displacement, StorageSize(type, kind));
                        return;
                    }

                    if (result.IsRegister)
                    {
                        if (IsAggregate(type, kind) && segments.Length == 1)
                            EmitAggregateSegmentLoad(result.Register, address, checked(displacement + segments[0].Offset), segments[0]);
                        else
                            EmitScalarLoad(ToX86Register(result.Register, Target), Mem(address, displacement, StorageSize(type, kind)), type, StorageSize(type, kind));
                        return;
                    }

                    if (result.IsFrameSlot)
                    {
                        int size = segments.Length == 1 ? segments[0].Size : StorageSize(type, kind);
                        RegisterClass registerClass = segments.Length == 1 ? segments[0].RegisterClass : result.RegisterClass;
                        X86Register scratch = SelectValueScratch(node, registerClass, address);
                        if (IsAggregate(type, kind) && segments.Length == 1)
                            EmitAggregateSegmentLoad(scratch, address, checked(displacement + segments[0].Offset), segments[0]);
                        else
                            EmitScalarLoad(scratch, Mem(address, displacement, size), type, size);
                        EmitFrameRegisterStore(result, scratch, registerClass, size);
                        return;
                    }

                    throw Unsupported(node, "load result is not addressable");
                }

                private void EmitValueToAddress(
                    GenTree node,
                    int firstUseIndex,
                    RuntimeType type,
                    GenStackKind kind,
                    X86Register address,
                    int displacement = 0)
                {
                    var abi = MachineAbi.ClassifyStorageValue(type, kind, Target);
                    var segments = MachineAbi.GetRegisterSegments(abi, Target);

                    if (abi.PassingKind == AbiValuePassingKind.MultiRegister)
                    {
                        address = PreserveAggregateAddress(node, address, ref displacement);
                        EmitMultiRegisterStoreToAddress(node, firstUseIndex, address, displacement, segments);
                        return;
                    }

                    if ((uint)firstUseIndex >= (uint)node.Uses.Length)
                        throw Unsupported(node, "store has no value operand");

                    RegisterOperand source = node.Uses[firstUseIndex];
                    if (abi.PassingKind is AbiValuePassingKind.Stack or AbiValuePassingKind.Indirect ||
                        (IsAggregate(type, kind) && source.IsFrameSlot))
                    {
                        if (!source.IsFrameSlot)
                            throw Unsupported(node, "stack-resident store value has no addressable home");
                        EmitCopyFrameToAddress(node, address, displacement, source, StorageSize(type, kind));
                        return;
                    }

                    if (source.IsRegister)
                    {
                        if (IsAggregate(type, kind) && segments.Length == 1)
                            EmitAggregateSegmentStore(source.Register, address, checked(displacement + segments[0].Offset), segments[0]);
                        else
                            EmitScalarStore(Mem(address, displacement, StorageSize(type, kind)), ToX86Register(source.Register, Target), StorageSize(type, kind));
                        return;
                    }

                    if (source.IsFrameSlot)
                    {
                        int size = segments.Length == 1 ? segments[0].Size : StorageSize(type, kind);
                        RegisterClass registerClass = segments.Length == 1 ? segments[0].RegisterClass : source.RegisterClass;
                        X86Register scratch = SelectValueScratch(node, registerClass, address);
                        EmitFrameRegisterLoad(scratch, source, registerClass, size);
                        if (IsAggregate(type, kind) && segments.Length == 1)
                            EmitAggregateSegmentStore(scratch, address, checked(displacement + segments[0].Offset), segments[0]);
                        else
                            EmitScalarStore(Mem(address, displacement, size), scratch, size);
                        return;
                    }

                    throw Unsupported(node, "store value is not addressable");
                }

                private void EmitMultiRegisterLoadFromAddress(
                    GenTree node,
                    X86Register address,
                    int displacement,
                    ImmutableArray<AbiRegisterSegment> segments)
                {
                    if (segments.Length <= 1 || node.Results.Length != segments.Length)
                        throw Unsupported(node, "multi-register load result count does not match ABI storage segments");

                    for (int i = 0; i < segments.Length; i++)
                    {
                        AbiRegisterSegment segment = segments[i];
                        RegisterOperand destination = node.Results[i];
                        if (destination.IsRegister)
                        {
                            EmitAggregateSegmentLoad(destination.Register, address, checked(displacement + segment.Offset), segment);
                            continue;
                        }

                        if (destination.IsFrameSlot)
                        {
                            X86Register scratch = SelectValueScratch(node, segment.RegisterClass, address);
                            EmitAggregateSegmentLoad(scratch, address, checked(displacement + segment.Offset), segment);
                            EmitFrameRegisterStore(destination, scratch, segment.RegisterClass, segment.Size);
                            continue;
                        }

                        throw Unsupported(node, "multi-register load fragment has no destination");
                    }
                }

                private void EmitMultiRegisterStoreToAddress(
                    GenTree node,
                    int firstUseIndex,
                    X86Register address,
                    int displacement,
                    ImmutableArray<AbiRegisterSegment> segments)
                {
                    if (segments.Length <= 1 || firstUseIndex + segments.Length > node.Uses.Length)
                        throw Unsupported(node, "multi-register store source count does not match ABI storage segments");

                    for (int i = 0; i < segments.Length; i++)
                    {
                        AbiRegisterSegment segment = segments[i];
                        RegisterOperand source = node.Uses[firstUseIndex + i];
                        if (source.IsRegister)
                        {
                            EmitAggregateSegmentStore(source.Register, address, checked(displacement + segment.Offset), segment);
                            continue;
                        }

                        if (source.IsFrameSlot)
                        {
                            X86Register scratch = SelectValueScratch(node, segment.RegisterClass, address);
                            EmitFrameRegisterLoad(scratch, source, segment.RegisterClass, segment.Size);
                            EmitAggregateSegmentStore(scratch, address, checked(displacement + segment.Offset), segment);
                            continue;
                        }

                        throw Unsupported(node, "multi-register store fragment has no source");
                    }
                }

                private void EmitAggregateSegmentLoad(
                    MachineRegister destination,
                    X86Register baseRegister,
                    AbiRegisterSegment segment)
                    => EmitAggregateSegmentLoad(ToX86Register(destination, Target), baseRegister, segment);

                private void EmitAggregateSegmentLoad(
                    MachineRegister destination,
                    X86Register baseRegister,
                    int offset,
                    AbiRegisterSegment segment)
                    => EmitAggregateSegmentLoad(ToX86Register(destination, Target), baseRegister, offset, segment);

                private void EmitAggregateSegmentLoad(
                    X86Register destination,
                    X86Register baseRegister,
                    AbiRegisterSegment segment)
                    => EmitAggregateSegmentLoad(destination, baseRegister, segment.Offset, segment);

                private void EmitAggregateSegmentLoad(
                    X86Register destination,
                    X86Register baseRegister,
                    int offset,
                    AbiRegisterSegment segment)
                {
                    if (segment.RegisterClass == RegisterClass.Float)
                    {
                        if (!X86Registers.IsVector(destination))
                            throw new InvalidOperationException("Aggregate load destination register class does not match its ABI segment.");
                        if (segment.Size is not (4 or 8))
                            throw new NotSupportedException($"Unsupported x86 floating-point ABI fragment load size {segment.Size}.");
                        _owner.Emit(X86Instruction.Binary(
                            segment.Size == 4 ? X86InstrKind.Movss : X86InstrKind.Movsd,
                            Reg(destination, segment.Size),
                            Mem(baseRegister, offset, segment.Size)));
                        return;
                    }

                    if (X86Registers.IsVector(destination))
                        throw new InvalidOperationException("Aggregate load destination register class does not match its ABI segment.");
                    EmitIntegerFragmentLoad(destination, baseRegister, offset, segment.Size);
                }

                private void EmitAggregateSegmentStore(
                    MachineRegister source,
                    X86Register baseRegister,
                    AbiRegisterSegment segment)
                    => EmitAggregateSegmentStore(ToX86Register(source, Target), baseRegister, segment);

                private void EmitAggregateSegmentStore(
                    MachineRegister source,
                    X86Register baseRegister,
                    int offset,
                    AbiRegisterSegment segment)
                    => EmitAggregateSegmentStore(ToX86Register(source, Target), baseRegister, offset, segment);

                private void EmitAggregateSegmentStore(
                    X86Register source,
                    X86Register baseRegister,
                    AbiRegisterSegment segment)
                    => EmitAggregateSegmentStore(source, baseRegister, segment.Offset, segment);

                private void EmitAggregateSegmentStore(
                    X86Register source,
                    X86Register baseRegister,
                    int offset,
                    AbiRegisterSegment segment)
                {
                    if (segment.RegisterClass == RegisterClass.Float)
                    {
                        if (!X86Registers.IsVector(source))
                            throw new InvalidOperationException("Aggregate store source register class does not match its ABI segment.");
                        if (segment.Size is not (4 or 8))
                            throw new NotSupportedException($"Unsupported x86 floating-point ABI fragment store size {segment.Size}.");
                        _owner.Emit(X86Instruction.Binary(
                            segment.Size == 4 ? X86InstrKind.Movss : X86InstrKind.Movsd,
                            Mem(baseRegister, offset, segment.Size),
                            Reg(source, segment.Size)));
                        return;
                    }

                    if (X86Registers.IsVector(source))
                        throw new InvalidOperationException("Aggregate store source register class does not match its ABI segment.");
                    EmitIntegerFragmentStore(source, baseRegister, offset, segment.Size);
                }

                private void EmitIntegerFragmentLoad(
                    X86Register destination,
                    X86Register baseRegister,
                    int offset,
                    int size)
                {
                    if (size <= 0 || size > Target.GeneralRegisterSize)
                        throw new NotSupportedException($"Unsupported x86 integer fragment load size {size}.");

                    if (size == 1 || size == 2)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Movzx,
                            Reg(destination, 4),
                            Mem(baseRegister, offset, size)));
                        return;
                    }
                    if (size == 4 || size == 8)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(destination, size),
                            Mem(baseRegister, offset, size)));
                        return;
                    }

                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(destination, 4), Reg(destination, 4)));
                    for (int i = size - 1; i >= 0; i--)
                    {
                        if (i != size - 1)
                        {
                            _owner.Emit(X86Instruction.Binary(
                                X86InstrKind.Shl,
                                Reg(destination, Target.GeneralRegisterSize),
                                Imm(8)));
                        }
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(destination, 1),
                            Mem(baseRegister, checked(offset + i), 1)));
                    }
                }

                private void EmitIntegerFragmentStore(
                    X86Register source,
                    X86Register baseRegister,
                    int offset,
                    int size)
                {
                    if (size <= 0 || size > Target.GeneralRegisterSize)
                        throw new NotSupportedException($"Unsupported x86 integer fragment store size {size}.");

                    if (size is 1 or 2 or 4 or 8)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Mem(baseRegister, offset, size),
                            Reg(source, size)));
                        return;
                    }

                    for (int i = 0; i < size; i++)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Mem(baseRegister, checked(offset + i), 1),
                            Reg(source, 1)));
                        if (i != size - 1)
                        {
                            _owner.Emit(X86Instruction.Binary(
                                X86InstrKind.Ror,
                                Reg(source, Target.GeneralRegisterSize),
                                Imm(8)));
                        }
                    }
                    if (size > 1)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Rol,
                            Reg(source, Target.GeneralRegisterSize),
                            Imm((size - 1) * 8)));
                    }
                }

                private void EmitCopyAddressToFrame(
                    GenTree node,
                    RegisterOperand destination,
                    X86Register sourceAddress,
                    int sourceDisplacement,
                    int size)
                {
                    if (!destination.IsFrameSlot)
                        throw Unsupported(node, "block-copy destination is not a frame slot");
                    if (size < 0)
                        throw Unsupported(node, "block-copy size is negative");

                    X86Register scratch = SelectValueScratch(node, RegisterClass.General, sourceAddress);
                    int destinationOffset = EffectiveFrameOffset(destination);
                    X86Register destinationBase = FrameBase(destination);
                    for (int offset = 0; offset < size;)
                    {
                        int chunk = BlockCopyChunk(size - offset);
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(scratch, chunk),
                            Mem(sourceAddress, checked(sourceDisplacement + offset), chunk)));
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Mem(destinationBase, checked(destinationOffset + offset), chunk),
                            Reg(scratch, chunk)));
                        offset += chunk;
                    }
                }

                private void EmitCopyFrameToAddress(
                    GenTree node,
                    X86Register destinationAddress,
                    int destinationDisplacement,
                    RegisterOperand source,
                    int size)
                {
                    if (!source.IsFrameSlot)
                        throw Unsupported(node, "block-copy source is not a frame slot");
                    if (size < 0)
                        throw Unsupported(node, "block-copy size is negative");

                    X86Register scratch = SelectValueScratch(node, RegisterClass.General, destinationAddress);
                    int sourceOffset = EffectiveFrameOffset(source);
                    X86Register sourceBase = FrameBase(source);
                    for (int offset = 0; offset < size;)
                    {
                        int chunk = BlockCopyChunk(size - offset);
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(scratch, chunk),
                            Mem(sourceBase, checked(sourceOffset + offset), chunk)));
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Mem(destinationAddress, checked(destinationDisplacement + offset), chunk),
                            Reg(scratch, chunk)));
                        offset += chunk;
                    }
                }

                private void EmitCopyAddressToAddress(
                    GenTree node,
                    X86Register destinationBase,
                    int destinationOffset,
                    X86Register sourceBase,
                    int sourceOffset,
                    int size)
                {
                    if (size < 0)
                        throw new InvalidOperationException("Block-copy size is negative.");
                    if (size == 0 || (destinationBase == sourceBase && destinationOffset == sourceOffset))
                        return;

                    X86Register scratch = X86Register.Invalid;
                    foreach (X86Register candidate in GeneralScratchCandidates(node))
                    {
                        if (candidate != destinationBase && candidate != sourceBase)
                        {
                            scratch = candidate;
                            break;
                        }
                    }
                    if (scratch == X86Register.Invalid)
                        throw new InvalidOperationException("No x86 block-copy scratch register is available.");

                    bool copyBackward = destinationBase == sourceBase &&
                        destinationOffset > sourceOffset &&
                        destinationOffset < checked(sourceOffset + size);
                    if (copyBackward)
                    {
                        for (int offset = size; offset > 0;)
                        {
                            int chunk = BlockCopyChunk(offset);
                            offset -= chunk;
                            _owner.Emit(X86Instruction.Binary(
                                X86InstrKind.Mov,
                                Reg(scratch, chunk),
                                Mem(sourceBase, checked(sourceOffset + offset), chunk)));
                            _owner.Emit(X86Instruction.Binary(
                                X86InstrKind.Mov,
                                Mem(destinationBase, checked(destinationOffset + offset), chunk),
                                Reg(scratch, chunk)));
                        }
                        return;
                    }

                    for (int offset = 0; offset < size;)
                    {
                        int chunk = BlockCopyChunk(size - offset);
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(scratch, chunk),
                            Mem(sourceBase, checked(sourceOffset + offset), chunk)));
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Mem(destinationBase, checked(destinationOffset + offset), chunk),
                            Reg(scratch, chunk)));
                        offset += chunk;
                    }
                }

                private void EmitZeroAddress(GenTree node, X86Register address, int size)
                    => EmitZeroAddress(node, address, 0, size);

                private void EmitZeroAddress(GenTree node, X86Register address, int displacement, int size)
                {
                    if (size < 0)
                        throw Unsupported(node, "zero-initialization size is negative");
                    for (int offset = 0; offset < size;)
                    {
                        int remaining = size - offset;
                        int chunk = remaining >= Target.PointerSize ? Target.PointerSize : remaining >= 4 ? 4 : remaining >= 2 ? 2 : 1;
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Mem(address, checked(displacement + offset), chunk),
                            Imm(0)));
                        offset += chunk;
                    }
                }

                private void EmitFrameRegisterLoad(
                    X86Register destination,
                    RegisterOperand source,
                    RegisterClass registerClass,
                    int size)
                {
                    if (registerClass == RegisterClass.General)
                    {
                        EmitIntegerFragmentLoad(destination, FrameBase(source), EffectiveFrameOffset(source), size);
                        return;
                    }

                    X86InstrKind opcode = size switch
                    {
                        4 => X86InstrKind.Movss,
                        8 => X86InstrKind.Movsd,
                        _ => throw new NotSupportedException($"Unsupported x86 frame fragment load class {registerClass} with size {size}.")
                    };
                    _owner.Emit(X86Instruction.Binary(opcode, Reg(destination, size), FrameMemory(source, size)));
                }

                private void EmitFrameRegisterStore(
                    RegisterOperand destination,
                    X86Register source,
                    RegisterClass registerClass,
                    int size)
                {
                    if (registerClass == RegisterClass.General)
                    {
                        EmitIntegerFragmentStore(source, FrameBase(destination), EffectiveFrameOffset(destination), size);
                        return;
                    }

                    X86InstrKind opcode = size switch
                    {
                        4 => X86InstrKind.Movss,
                        8 => X86InstrKind.Movsd,
                        _ => throw new NotSupportedException($"Unsupported x86 frame fragment store class {registerClass} with size {size}.")
                    };
                    _owner.Emit(X86Instruction.Binary(opcode, FrameMemory(destination, size), Reg(source, size)));
                }

                private X86Register PreserveAggregateAddress(GenTree node, X86Register address, ref int displacement)
                {
                    if (!TryGetInternalRegister(node, RegisterClass.General, 0, out MachineRegister scratchRegister))
                        return address;

                    X86Register scratch = ToX86Register(scratchRegister, Target);
                    if (scratch != address || displacement != 0)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Lea,
                            Reg(scratch, Target.PointerSize),
                            Mem(address, displacement, Target.PointerSize)));
                    }
                    displacement = 0;
                    return scratch;
                }

                private X86Register SelectAddressScratch(GenTree node, X86Register avoid)
                {
                    if (TryGetInternalRegister(node, RegisterClass.General, 0, out MachineRegister allocated))
                        return ToX86Register(allocated, Target);

                    foreach (X86Register candidate in GeneralScratchCandidates(node))
                    {
                        if (candidate != avoid && !NodeUsesRegister(node, candidate))
                            return candidate;
                    }
                    throw Unsupported(node, "no address scratch register is available");
                }

                private X86Register SelectValueScratch(GenTree node, RegisterClass registerClass, X86Register avoid)
                {
                    int index = registerClass == RegisterClass.General ? 1 : 0;
                    if (TryGetInternalRegister(node, registerClass, index, out MachineRegister allocated))
                        return ToX86Register(allocated, Target);
                    if (registerClass == RegisterClass.General &&
                        TryGetInternalRegister(node, registerClass, 0, out allocated) &&
                        ToX86Register(allocated, Target) != avoid)
                    {
                        return ToX86Register(allocated, Target);
                    }

                    if (registerClass == RegisterClass.Float)
                    {
                        ReadOnlySpan<X86Register> floatScratchCandidates =
                            [X86Register.Xmm5, X86Register.Xmm4, X86Register.Xmm3, X86Register.Xmm2, X86Register.Xmm1, X86Register.Xmm0];
                        for (int i = 0; i < floatScratchCandidates.Length; i++)
                        {
                            if (!NodeUsesRegister(node, floatScratchCandidates[i]))
                                return floatScratchCandidates[i];
                        }
                        throw Unsupported(node, "no floating-point scratch register is available");
                    }

                    foreach (X86Register candidate in GeneralScratchCandidates(node))
                    {
                        if (candidate != avoid && !NodeUsesRegister(node, candidate))
                            return candidate;
                    }
                    throw Unsupported(node, "no value scratch register is available");
                }

                // Only the pair the allocator keeps free across this node may be taken without asking.
                // A node reaching here whose kind is not declared in UsesX86CodegenScratch would be
                // clobbering a live value, so it fails loudly rather than silently
                private ReadOnlySpan<X86Register> GeneralScratchCandidates(GenTree node)
                {
                    if (Target.Architecture == TargetArchitectureKind.I386)
                        return [X86Register.Rdx, X86Register.Rcx, X86Register.Rax];

                    return GenTreeLinearLoweringClassifier.UsesX86CodegenScratch(node, Target)
                        ? [X86Register.R11, X86Register.R10]
                        : ReadOnlySpan<X86Register>.Empty;
                }


                private static bool TryGetInternalRegister(GenTree node, RegisterClass registerClass, int index, out MachineRegister result)
                {
                    int seen = 0;
                    for (int i = 0; i < node.InternalRegisters.Length; i++)
                    {
                        GenTreeInternalRegister register = node.InternalRegisters[i];
                        if (register.RegisterClass != registerClass)
                            continue;
                        if (seen++ == index)
                        {
                            result = register.Register;
                            return true;
                        }
                    }

                    result = MachineRegister.Invalid;
                    return false;
                }

                private bool NodeUsesRegister(GenTree node, X86Register register)
                {
                    for (int i = 0; i < node.Results.Length; i++)
                    {
                        RegisterOperand operand = node.Results[i];
                        if (operand.IsRegister && ToX86Register(operand.Register, Target) == register)
                            return true;
                    }
                    for (int i = 0; i < node.Uses.Length; i++)
                    {
                        RegisterOperand operand = node.Uses[i];
                        if (operand.IsRegister && ToX86Register(operand.Register, Target) == register)
                            return true;
                    }
                    return false;
                }

                private int BlockCopyChunk(int remaining)
                {
                    if (Target.GeneralRegisterSize >= 8 && remaining >= 8)
                        return 8;
                    if (remaining >= 4)
                        return 4;
                    if (remaining >= 2)
                        return 2;
                    return 1;
                }

                private void EmitIndirect(GenTree node)
                {
                    RuntimeType? type = node.RuntimeType ?? node.Type;
                    GenStackKind kind = node.StackKind;
                    int addressUseIndex = RequireCodegenUseIndexForOperand(node, 0, "indirect address");
                    if (!node.Uses[addressUseIndex].IsRegister)
                        throw Unsupported(node, "indirect operation requires a register address");

                    X86Register address = ToX86Register(node.Uses[addressUseIndex].Register, Target);
                    if ((node.Flags & GenTreeFlags.NullCheckEliminated) == 0)
                        EmitNullCheck(node, address, node.TreeKind == GenTreeKind.LoadIndirect ? "indirect_load" : "indirect_store");

                    if (node.TreeKind == GenTreeKind.LoadIndirect)
                    {
                        EmitValueFromAddress(node, type, kind, address);
                        return;
                    }

                    if (IsContainedDefaultValue(node, 1))
                    {
                        EmitZeroAddress(node, address, StorageSize(type, kind));
                        return;
                    }

                    EmitValueToAddress(
                        node,
                        RequireCodegenUseIndexForOperand(node, 1, "indirect store value"),
                        type ?? throw Unsupported(node, "indirect store has no runtime type"),
                        OperandStackKind(node, 1),
                        address);
                }

                private void EmitNullCheck(GenTree node, X86Register value, string suffix)
                {
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(value, 8), Reg(value, 8)));
                    EmitThrowIf(node, X86Condition.E, "NullReferenceException", suffix + "_non_null");
                }

                private void EmitConditionalBranch(GenTree node)
                {
                    bool branchWhenTrue = node.TreeKind == GenTreeKind.BranchTrue;
                    bool inverted = TryInvertConditionalBranch(node, out int invertedTarget);
                    if (inverted)
                        branchWhenTrue = !branchWhenTrue;

                    if (node.Operator is GenTreeOperator.Ceq or GenTreeOperator.Clt or GenTreeOperator.CltUn or GenTreeOperator.Cgt or GenTreeOperator.CgtUn)
                    {
                        MachineRegister left = RequireUseRegister(node, 0);
                        RuntimeType? type = OperandType(node, 0);
                        GenStackKind kind = OperandStackKind(node, 0);
                        if (IsFloating(type, kind))
                        {
                            MachineRegister right = RequireUseRegister(node, 1);
                            // The unordered cases need a scratch label of their own, so this path keeps the
                            // branch as written rather than folding it into the layout
                            if (inverted)
                            {
                                _conditionalBranchTookFallthrough = false;
                                branchWhenTrue = node.TreeKind == GenTreeKind.BranchTrue;
                            }

                            EmitFloatingConditionalBranch(node, left, right, StorageSize(type, kind), branchWhenTrue);
                            return;
                        }

                        int size = OperationSize(type, kind);
                        X86Operand rightOperand = TryGetContainedIntegerImmediate(node, 1, out long immediate)
                            ? Imm(immediate)
                            : Reg(ToX86Register(RequireUseRegister(node, 1), Target), size);
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Cmp,
                            Reg(ToX86Register(left, Target), size),
                            rightOperand));
                        _owner.Emit(X86Instruction.ConditionalBranch(
                            ComparisonBranchCondition(node.Operator, branchWhenTrue),
                            X86Operand.SymbolOperand(BranchTargetLabel(node, inverted, invertedTarget), 4, X86ObjectRelocationKind.Relative32)));
                        return;
                    }
                    MachineRegister condition = RequireUseRegister(node, 0);
                    int conditionSize = OperationSize(OperandType(node, 0), OperandStackKind(node, 0));
                    X86Register register = ToX86Register(condition, Target);
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(register, conditionSize), Reg(register, conditionSize)));
                    _owner.Emit(X86Instruction.ConditionalBranch(
                        branchWhenTrue ? X86Condition.Ne : X86Condition.E,
                        X86Operand.SymbolOperand(BranchTargetLabel(node, inverted, invertedTarget), 4, X86ObjectRelocationKind.Relative32)));
                }

                private string BranchTargetLabel(GenTree node, bool inverted, int invertedTarget)
                    => _blockLabels[inverted ? invertedTarget : ResolveBranchTarget(RequireTargetBlock(node))];

                private void EmitFloatingConditionalBranch(
                    GenTree node,
                    MachineRegister left,
                    MachineRegister right,
                    int size,
                    bool branchWhenTrue)
                {
                    EmitFloatingCompareFlags(node, left, right, size);
                    string target = LabelForTarget(node);
                    string fallthrough = _owner.CreateLocalLabel($"{_methodLabel}_fcmp_fallthrough_{node.LinearId}");

                    switch (node.Operator)
                    {
                        case GenTreeOperator.Ceq:
                            if (branchWhenTrue)
                            {
                                EmitConditionalJump(X86Condition.P, fallthrough);
                                EmitConditionalJump(X86Condition.E, target);
                            }
                            else
                            {
                                EmitConditionalJump(X86Condition.P, target);
                                EmitConditionalJump(X86Condition.Ne, target);
                            }
                            break;
                        case GenTreeOperator.Clt:
                            if (branchWhenTrue)
                            {
                                EmitConditionalJump(X86Condition.P, fallthrough);
                                EmitConditionalJump(X86Condition.B, target);
                            }
                            else
                            {
                                EmitConditionalJump(X86Condition.P, target);
                                EmitConditionalJump(X86Condition.Ae, target);
                            }
                            break;
                        case GenTreeOperator.CltUn:
                            EmitConditionalJump(branchWhenTrue ? X86Condition.B : X86Condition.Ae, target);
                            break;
                        case GenTreeOperator.Cgt:
                            EmitConditionalJump(branchWhenTrue ? X86Condition.A : X86Condition.Be, target);
                            break;
                        case GenTreeOperator.CgtUn:
                            if (branchWhenTrue)
                            {
                                EmitConditionalJump(X86Condition.P, target);
                                EmitConditionalJump(X86Condition.A, target);
                            }
                            else
                            {
                                EmitConditionalJump(X86Condition.P, fallthrough);
                                EmitConditionalJump(X86Condition.Be, target);
                            }
                            break;
                        default:
                            throw Unsupported(node, $"unsupported floating branch comparison {node.Operator}");
                    }

                    _owner.DefineLabel(fallthrough);
                }

                private static X86Condition ComparisonBranchCondition(GenTreeOperator op, bool branchWhenTrue)
                {
                    if (branchWhenTrue)
                    {
                        return op switch
                        {
                            GenTreeOperator.Ceq => X86Condition.E,
                            GenTreeOperator.Clt => X86Condition.L,
                            GenTreeOperator.CltUn => X86Condition.B,
                            GenTreeOperator.Cgt => X86Condition.G,
                            GenTreeOperator.CgtUn => X86Condition.A,
                            _ => throw new ArgumentOutOfRangeException(nameof(op))
                        };
                    }

                    return op switch
                    {
                        GenTreeOperator.Ceq => X86Condition.Ne,
                        GenTreeOperator.Clt => X86Condition.Ge,
                        GenTreeOperator.CltUn => X86Condition.Ae,
                        GenTreeOperator.Cgt => X86Condition.Le,
                        GenTreeOperator.CgtUn => X86Condition.Be,
                        _ => throw new ArgumentOutOfRangeException(nameof(op))
                    };
                }

                private void EmitDefaultValue(GenTree node)
                {
                    if (node.Results.Length == 0)
                        return;

                    RuntimeType? type = node.RuntimeType ?? node.Type;
                    GenStackKind kind = node.StackKind;
                    if (node.Results.Length > 1)
                    {
                        var abi = MachineAbi.ClassifyStorageValue(type, kind, Target);
                        var segments = MachineAbi.GetRegisterSegments(abi, Target);
                        if (segments.Length != node.Results.Length)
                            throw Unsupported(node, "default value fragment count does not match its storage ABI");

                        for (int i = 0; i < segments.Length; i++)
                            EmitZeroOperand(node, node.Results[i], segments[i].Size);
                        return;
                    }

                    EmitZeroOperand(node, node.Results[0], StorageSize(type, kind));
                }

                private void EmitZeroOperand(GenTree node, RegisterOperand destination, int size)
                {
                    if (destination.IsRegister)
                    {
                        EmitZeroRegister(destination.Register);
                        return;
                    }
                    if (destination.IsFrameSlot)
                    {
                        ZeroFrame(destination, size);
                        return;
                    }
                    throw Unsupported(node, "default-value destination is not addressable");
                }

                private void EmitMoveBetween(RegisterOperand destination, RegisterOperand source, int size, bool signedInteger = false)
                {
                    if (destination.Equals(source))
                        return;
                    if (source.IsAddress)
                    {
                        if (!destination.IsRegister)
                            throw new InvalidOperationException("Address move destination must be a register.");
                        EmitLoadAddress(destination.Register, source);
                    }
                    else if (source.IsRegister && destination.IsRegister)
                        EmitRegisterMove(destination.Register, source.Register, size);
                    else if (!source.IsRegister && destination.IsRegister)
                        EmitLoad(destination.Register, source, size, signedInteger);
                    else if (source.IsRegister)
                        EmitStore(destination, source.Register, size);
                    else
                        EmitMemoryToMemory(destination, source, size);
                }

                private void EmitRegisterMove(MachineRegister destination, MachineRegister source, int size)
                {
                    if (destination == source)
                        return;

                    RegisterClass destinationClass = MachineRegisters.GetClass(destination);
                    RegisterClass sourceClass = MachineRegisters.GetClass(source);
                    if (destinationClass != sourceClass)
                    {
                        if (size is not (4 or 8) ||
                            destinationClass is not (RegisterClass.General or RegisterClass.Float) ||
                            sourceClass is not (RegisterClass.General or RegisterClass.Float))
                        {
                            throw new NotSupportedException(
                                $"Unsupported cross-class register move from {sourceClass} to {destinationClass} with size {size}.");
                        }

                        X86Register destinationRegister = ToX86Register(destination, Target);
                        X86Register sourceRegister = ToX86Register(source, Target);
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rsp, Target.PointerSize), Imm(16)));
                        if (sourceClass == RegisterClass.Float)
                        {
                            _owner.Emit(X86Instruction.Binary(
                                size == 4 ? X86InstrKind.Movss : X86InstrKind.Movsd,
                                Mem(X86Register.Rsp, 0, size),
                                Reg(sourceRegister, size)));
                            _owner.Emit(X86Instruction.Binary(
                                X86InstrKind.Mov,
                                Reg(destinationRegister, size),
                                Mem(X86Register.Rsp, 0, size)));
                        }
                        else
                        {
                            _owner.Emit(X86Instruction.Binary(
                                X86InstrKind.Mov,
                                Mem(X86Register.Rsp, 0, size),
                                Reg(sourceRegister, size)));
                            _owner.Emit(X86Instruction.Binary(
                                size == 4 ? X86InstrKind.Movss : X86InstrKind.Movsd,
                                Reg(destinationRegister, size),
                                Mem(X86Register.Rsp, 0, size)));
                        }
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rsp, Target.PointerSize), Imm(16)));
                        return;
                    }

                    // A byte or word move writes only part of the register and leaves the rest of the
                    // normalized value behind, so anything narrower than a word travels full width
                    int moveSize = destinationClass == RegisterClass.General
                        ? (size <= 4 ? 4 : Target.GeneralRegisterSize)
                        : size == 12 ? 16 : size;
                    X86InstrKind opcode = destinationClass switch
                    {
                        RegisterClass.General => X86InstrKind.Mov,
                        RegisterClass.Float when moveSize == 4 => X86InstrKind.Movss,
                        RegisterClass.Float when moveSize == 8 => X86InstrKind.Movsd,
                        RegisterClass.Float when moveSize is 16 or 32 or 64 => X86InstrKind.Movaps,
                        _ => throw new NotSupportedException($"Unsupported register move class {destinationClass} with size {size}.")
                    };
                    _owner.Emit(X86Instruction.Binary(
                        opcode,
                        Reg(ToX86Register(destination, Target), moveSize),
                        Reg(ToX86Register(source, Target), moveSize)));
                }

                private void EmitLoad(MachineRegister destination, RegisterOperand source, int size, bool signedInteger = false)
                {
                    if (!source.IsFrameSlot)
                        throw new InvalidOperationException($"Load source is not a finalized frame slot: {source}.");

                    RegisterClass registerClass = MachineRegisters.GetClass(destination);

                    // A narrow integer is stored as its own bytes but lives sign or zero extended in a
                    // word-wide register, so reading one back has to widen it again rather than write
                    // part of the register and leave the rest of the previous value in place
                    if (registerClass == RegisterClass.General && size is 1 or 2)
                    {
                        _owner.Emit(X86Instruction.Binary(
                            signedInteger ? X86InstrKind.Movsx : X86InstrKind.Movzx,
                            Reg(ToX86Register(destination, Target), 4),
                            Mem(FrameBase(source), EffectiveFrameOffset(source), size)));
                        return;
                    }
                    if (registerClass == RegisterClass.General && size is not (1 or 2 or 4 or 8))
                    {
                        EmitIntegerFragmentLoad(
                            ToX86Register(destination, Target),
                            FrameBase(source),
                            EffectiveFrameOffset(source),
                            size);
                        return;
                    }

                    if (registerClass == RegisterClass.Float)
                    {
                        _owner.EmitVectorMemoryLoad(ToX86Register(destination, Target), FrameMemory(source, size), size);
                        return;
                    }
                    X86InstrKind opcode = registerClass switch
                    {
                        RegisterClass.General => X86InstrKind.Mov,
                        _ => throw new NotSupportedException($"Unsupported x86 frame load class {registerClass} with size {size}.")
                    };
                    _owner.Emit(X86Instruction.Binary(
                        opcode,
                        Reg(ToX86Register(destination, Target), size),
                        FrameMemory(source, size)));
                }

                private void EmitStore(RegisterOperand destination, MachineRegister source, int size)
                {
                    if (!destination.IsFrameSlot)
                        throw new InvalidOperationException($"Store destination is not a finalized frame slot: {destination}.");

                    RegisterClass registerClass = MachineRegisters.GetClass(source);
                    if (registerClass == RegisterClass.General && size is not (1 or 2 or 4 or 8))
                    {
                        EmitIntegerFragmentStore(
                            ToX86Register(source, Target),
                            FrameBase(destination),
                            EffectiveFrameOffset(destination),
                            size);
                        return;
                    }

                    if (registerClass == RegisterClass.Float)
                    {
                        _owner.EmitVectorMemoryStore(FrameMemory(destination, size), ToX86Register(source, Target), size);
                        return;
                    }
                    X86InstrKind opcode = registerClass switch
                    {
                        RegisterClass.General => X86InstrKind.Mov,
                        _ => throw new NotSupportedException($"Unsupported frame store class {registerClass} with size {size}.")
                    };
                    _owner.Emit(X86Instruction.Binary(
                        opcode,
                        FrameMemory(destination, size),
                        Reg(ToX86Register(source, Target), size)));
                }

                private void EmitMemoryToMemory(RegisterOperand destination, RegisterOperand source, int size)
                {
                    if (!destination.IsFrameSlot || !source.IsFrameSlot)
                        throw new InvalidOperationException("Memory move operands must be finalized frame slots.");
                    if (size < 0)
                        throw new InvalidOperationException("Memory move size is negative.");
                    if (size == 0 || destination.Equals(source))
                        return;

                    // Moves the allocator synthesises sit between nodes, with no node to carry an internal
                    // register, so this is the one place that uses the register held back for exactly that
                    X86Register scratch = Target.Architecture == TargetArchitectureKind.I386
                        ? X86Register.Rax
                        : ToX86Register(RegisterInfo.ParallelCopyScratch(Target, RegisterClass.General), Target);
                    X86Register destinationBase = FrameBase(destination);
                    X86Register sourceBase = FrameBase(source);
                    int destinationOffset = EffectiveFrameOffset(destination);
                    int sourceOffset = EffectiveFrameOffset(source);
                    bool copyBackward = destinationBase == sourceBase &&
                        destinationOffset > sourceOffset &&
                        destinationOffset < checked(sourceOffset + size);

                    if (copyBackward)
                    {
                        for (int offset = size; offset > 0;)
                        {
                            int chunk = BlockCopyChunk(offset);
                            offset -= chunk;
                            _owner.Emit(X86Instruction.Binary(
                                X86InstrKind.Mov,
                                Reg(scratch, chunk),
                                Mem(sourceBase, checked(sourceOffset + offset), chunk)));
                            _owner.Emit(X86Instruction.Binary(
                                X86InstrKind.Mov,
                                Mem(destinationBase, checked(destinationOffset + offset), chunk),
                                Reg(scratch, chunk)));
                        }
                        return;
                    }

                    for (int offset = 0; offset < size;)
                    {
                        int chunk = BlockCopyChunk(size - offset);
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Reg(scratch, chunk),
                            Mem(sourceBase, checked(sourceOffset + offset), chunk)));
                        _owner.Emit(X86Instruction.Binary(
                            X86InstrKind.Mov,
                            Mem(destinationBase, checked(destinationOffset + offset), chunk),
                            Reg(scratch, chunk)));
                        offset += chunk;
                    }
                }

                private void EmitLoadAddress(MachineRegister destination, RegisterOperand source)
                {
                    if (!source.IsFrameSlot)
                        throw new InvalidOperationException($"Address source is not a finalized frame slot: {source}.");
                    _owner.Emit(X86Instruction.Binary(
                        X86InstrKind.Lea,
                        Reg(ToX86Register(destination, Target), Target.PointerSize),
                        FrameMemory(source, Target.PointerSize)));
                }

                private void EmitIntegerConstant(MachineRegister destination, long value, int size)
                {
                    X86Register register = ToX86Register(destination, Target);
                    if (value == 0)
                    {
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(register, 4), Reg(register, 4)));
                        return;
                    }
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(register, size), Imm(value)));
                }

                private void EmitZeroRegister(MachineRegister destination)
                {
                    X86Register register = ToX86Register(destination, Target);
                    if (MachineRegisters.GetClass(destination) == RegisterClass.Float)
                    {
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Xorps, Reg(register, 16), Reg(register, 16)));
                        return;
                    }
                    _owner.Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(register, 4), Reg(register, 4)));
                }

                private void ZeroFrame(RegisterOperand destination, int size)
                {
                    int baseOffset = EffectiveFrameOffset(destination);
                    for (int offset = 0; offset < size;)
                    {
                        int remaining = size - offset;
                        int chunk = remaining >= Target.PointerSize ? Target.PointerSize : remaining >= 4 ? 4 : remaining >= 2 ? 2 : 1;
                        X86Operand memory = FrameMemory(destination, chunk).WithDisplacement(checked(baseOffset + offset));
                        _owner.Emit(X86Instruction.Binary(X86InstrKind.Mov, memory, Imm(0)));
                        offset += chunk;
                    }
                }

                private RegisterOperand FrameSlotForLocalLike(GenTree node, int size, RegisterClass registerClass)
                {
                    StackFrameSlot slot;
                    switch (node.TreeKind)
                    {
                        case GenTreeKind.Local:
                        case GenTreeKind.StoreLocal:
                        case GenTreeKind.LocalAddr:
                            if (!_method.StackFrame.TryGetLocalSlot(node.Int32, out slot))
                                throw new InvalidOperationException($"No finalized frame slot for local {node.Int32}.");
                            break;
                        case GenTreeKind.Arg:
                        case GenTreeKind.StoreArg:
                        case GenTreeKind.ArgAddr:
                            if (!_method.StackFrame.TryGetArgumentSlot(node.Int32, out slot))
                                throw new InvalidOperationException($"No finalized frame slot for argument {node.Int32}.");
                            break;
                        case GenTreeKind.Temp:
                        case GenTreeKind.StoreTemp:
                        case GenTreeKind.TempAddr:
                            if (!_method.StackFrame.TryGetTempSlot(node.Int32, out slot))
                                throw new InvalidOperationException($"No finalized frame slot for temp {node.Int32}.");
                            break;
                        default:
                            throw new InvalidOperationException($"Unsupported local-like tree {node.TreeKind}.");
                    }

                    if (registerClass == RegisterClass.Invalid)
                        registerClass = RegisterClass.General;
                    return RegisterOperand.ForFrameSlot(
                        registerClass,
                        slot.Kind,
                        _method.StackFrame.UsesFramePointer ? RegisterFrameBase.FramePointer : RegisterFrameBase.StackPointer,
                        slot.Index,
                        slot.Offset,
                        slot.Size > 0 ? slot.Size : size);
                }

                private RegisterOperand FrameSlotForAddress(GenTree node)
                    => FrameSlotForLocalLike(node, Target.PointerSize, RegisterClass.General).AsAddress();

                private X86Operand FrameMemory(RegisterOperand operand, int size)
                    => Mem(FrameBase(operand), EffectiveFrameOffset(operand), size);

                private X86Register FrameBase(RegisterOperand operand)
                {
                    // A stack allocation lowers the stack pointer for the rest of the method, a funclet
                    // runs on a stack pointer of its own, and a callee reads its stack arguments from
                    // wherever the stack pointer sits when the call executes. The outgoing argument area
                    // therefore travels with the stack pointer, while every other slot stays anchored
                    // to the frame pointer
                    if (_outgoingArgumentsFollowStackPointer &&
                        operand.IsFrameSlot &&
                        operand.FrameSlotKind == StackFrameSlotKind.OutgoingArgument)
                    {
                        return X86Register.Rsp;
                    }

                    return operand.FrameBase switch
                    {
                        RegisterFrameBase.StackPointer => X86Register.Rsp,
                        RegisterFrameBase.FramePointer => X86Register.Rbp,
                        RegisterFrameBase.IncomingArgumentBase => _method.StackFrame.UsesFramePointer ? X86Register.Rbp : X86Register.Rsp,
                        _ => throw new InvalidOperationException($"Invalid frame base {operand.FrameBase}."),
                    };
                }

                private int EffectiveFrameOffset(RegisterOperand operand)
                    // The call pushes the return address between the caller outgoing argument area
                    // and this frame, so incoming stack arguments start one slot above the frame.
                    => operand.FrameBase == RegisterFrameBase.IncomingArgumentBase
                        ? checked(operand.FrameOffset + _method.StackFrame.FrameSize + Target.PointerSize)
                        : operand.FrameOffset;

                private void EmitFallthroughFixup(int blockId, int nextBlockId)
                {
                    // An inverted conditional branch already jumped to the fall-through successor and left
                    // its own target to fall through, so the roles are swapped and no fixup is due
                    if (_conditionalBranchTookFallthrough)
                        return;

                    foreach (CfgEdge edge in _method.Cfg.Blocks[blockId].Successors)
                    {
                        if (edge.Kind == CfgEdgeKind.FallThrough)
                        {
                            EmitBlockJump(ResolveBranchTarget(edge.ToBlockId), nextBlockId);
                            return;
                        }
                    }
                }

                // Blocks that only forward control - an empty one, or one holding a single unconditional
                // branch - would cost a jump into a jump, so branches are pointed at the real target instead
                private int ResolveBranchTarget(int blockId)
                {
                    for (int step = 0; step < _method.Blocks.Length; step++)
                    {
                        if (blockId == 0 || !TryGetForwardedBlock(blockId, out int next) ||
                            (_eh is not null && _eh.FuncletForBlock(next) != _eh.FuncletForBlock(blockId)))
                        {
                            return blockId;
                        }

                        blockId = next;
                    }

                    return blockId;
                }

                private bool TryGetForwardedBlock(int blockId, out int forwarded)
                {
                    forwarded = -1;
                    foreach (GenTree node in _method.Blocks[blockId].LinearNodes)
                    {
                        if (EmitsNothing(node))
                            continue;

                        if (forwarded >= 0 ||
                            node.TreeKind != GenTreeKind.Branch ||
                            (uint)node.TargetBlockId >= (uint)_method.Blocks.Length)
                        {
                            forwarded = -1;
                            return false;
                        }

                        forwarded = node.TargetBlockId;
                    }

                    return forwarded >= 0 || TryGetForwardingSuccessor(blockId, out forwarded);
                }

                // Mirrors what EmitNode does with these kinds. Phi copies that the allocator resolved onto
                // one register are the common case: the block carries them but emits no instruction, so
                // branching past it is exact
                private static bool EmitsNothing(GenTree node)
                {
                    // A poll is a Nop by tree kind, but branching past it drops the loop's safe point
                    if (node.LinearKind == GenTreeLinearKind.GcPoll)
                        return false;

                    switch (node.TreeKind)
                    {
                        case GenTreeKind.Nop:
                        case GenTreeKind.Eval:
                            return true;
                        case GenTreeKind.Copy:
                        case GenTreeKind.Reload:
                        case GenTreeKind.Spill:
                            return node.Results.Length == 1 &&
                                node.Uses.Length == 1 &&
                                node.Results[0].Equals(node.Uses[0]);
                        default:
                            return false;
                    }
                }

                private bool TryGetForwardingSuccessor(int blockId, out int successor)
                {
                    successor = -1;
                    foreach (CfgEdge edge in _method.Cfg.Blocks[blockId].Successors)
                    {
                        if (edge.Kind == CfgEdgeKind.Exception)
                            return false;
                        if (successor >= 0 && successor != edge.ToBlockId)
                            return false;
                        successor = edge.ToBlockId;
                    }

                    return successor >= 0;
                }

                private void EmitBlockJump(int targetBlockId)
                    => EmitBlockJump(targetBlockId, _nextBlockId);

                private void EmitBlockJump(int targetBlockId, int nextBlockId)
                {
                    if (nextBlockId >= 0 && targetBlockId == ResolveBranchTarget(nextBlockId))
                        return;

                    EmitJump(_blockLabels[targetBlockId]);
                }

                private int RequireTargetBlock(GenTree node)
                {
                    if ((uint)node.TargetBlockId >= (uint)_blockLabels.Length)
                        throw Unsupported(node, $"invalid branch target block {node.TargetBlockId}");
                    return node.TargetBlockId;
                }

                // A conditional branch onto the next block is a branch over nothing. Negating it and
                // targeting the fall-through successor instead turns a taken jump plus a fixup jump into
                // one instruction
                private bool TryInvertConditionalBranch(GenTree node, out int target)
                {
                    target = -1;
                    if (_ehMethod is not null || _currentBlockId < 0 || _nextBlockId < 0)
                        return false;

                    ImmutableArray<GenTree> nodes = _method.Blocks[_currentBlockId].LinearNodes;
                    if (nodes.Length == 0 || !ReferenceEquals(nodes[nodes.Length - 1], node))
                        return false;

                    int taken = ResolveBranchTarget(RequireTargetBlock(node));
                    if (taken != ResolveBranchTarget(_nextBlockId))
                        return false;

                    foreach (CfgEdge edge in _method.Cfg.Blocks[_currentBlockId].Successors)
                    {
                        if (edge.Kind != CfgEdgeKind.FallThrough)
                            continue;

                        int notTaken = ResolveBranchTarget(edge.ToBlockId);
                        if (notTaken == taken)
                            return false;

                        target = notTaken;
                        _conditionalBranchTookFallthrough = true;
                        return true;
                    }

                    return false;
                }

                private void EmitJump(string target)
                    => _owner.Emit(X86Instruction.Branch(
                        X86InstrKind.Jmp,
                        X86Operand.SymbolOperand(target, 4, X86ObjectRelocationKind.Relative32)));

                private string LabelForTarget(GenTree node)
                {
                    if ((uint)node.TargetBlockId >= (uint)_blockLabels.Length)
                        throw Unsupported(node, $"invalid branch target block {node.TargetBlockId}");
                    return _blockLabels[node.TargetBlockId];
                }

                private int RequireCodegenUseIndexForOperand(GenTree node, int operandIndex, string context)
                {
                    if (TryGetCodegenUseIndexForOperand(node, operandIndex, out int useIndex) &&
                        (uint)useIndex < (uint)node.Uses.Length)
                    {
                        return useIndex;
                    }

                    throw Unsupported(node, $"{context} has no codegen use for operand {operandIndex}");
                }

                private bool TryGetCodegenUseIndexForOperand(GenTree node, int operandIndex, out int useIndex)
                {
                    useIndex = -1;
                    if (operandIndex < 0)
                        return false;

                    if (node.Operands.IsDefaultOrEmpty)
                    {
                        if ((uint)operandIndex < (uint)node.RegisterUses.Length &&
                            (uint)operandIndex < (uint)node.Uses.Length)
                        {
                            useIndex = operandIndex;
                            return true;
                        }

                        return false;
                    }

                    if ((uint)operandIndex >= (uint)node.Operands.Length)
                        return false;

                    int flagCount = node.OperandFlags.IsDefaultOrEmpty ? 0 : node.OperandFlags.Length;
                    int codegenUseCursor = 0;
                    for (int i = 0; i < node.Operands.Length; i++)
                    {
                        LirOperandFlags flags = i < flagCount ? node.OperandFlags[i] : LirOperandFlags.None;
                        if ((flags & LirOperandFlags.Contained) != 0)
                            continue;

                        GenTree operand = node.Operands[i];
                        GenTree value = operand.RegisterResult ?? operand;
                        int slot = FindCodegenUseSlot(node, value.LinearValueKey, codegenUseCursor);
                        if (slot < 0)
                        {
                            if (i == operandIndex)
                                return false;
                            continue;
                        }

                        if (i == operandIndex)
                        {
                            useIndex = slot;
                            return true;
                        }

                        codegenUseCursor = slot + CodegenUseSlotCountForOperand(value);
                    }

                    return false;
                }

                private static int FindCodegenUseSlot(GenTree node, GenTreeValueKey operandValueKey, int startIndex)
                {
                    var useValues = node.LsraInfo.CodegenUseValues;
                    for (int i = Math.Max(0, startIndex); i < useValues.Length && i < node.Uses.Length; i++)
                    {
                        if (useValues[i].Equals(operandValueKey))
                            return i;
                    }

                    return -1;
                }

                private int CodegenUseSlotCountForOperand(GenTree value)
                {
                    if (_method.ValueInfoByNode.TryGetValue(value.LinearValueKey, out GenTreeValueInfo info))
                    {
                        var abi = MachineAbi.ClassifyStorageValue(info.Type, info.StackKind, _method.Target);
                        if (abi.PassingKind == AbiValuePassingKind.MultiRegister)
                            return MachineAbi.GetRegisterSegments(abi, _method.Target).Length;
                    }

                    return 1;
                }

                private static bool IsContainedDefaultValue(GenTree node, int operandIndex)
                {
                    if ((uint)operandIndex >= (uint)node.Operands.Length)
                        return false;
                    if (node.OperandFlags.IsDefaultOrEmpty || operandIndex >= node.OperandFlags.Length ||
                        (node.OperandFlags[operandIndex] & LirOperandFlags.Contained) == 0)
                    {
                        return false;
                    }
                    return node.Operands[operandIndex].Kind == GenTreeKind.DefaultValue;
                }

                private RuntimeType? LocalLikeLoadResultType(GenTree node)
                {
                    if (!node.RegisterResults.IsDefaultOrEmpty)
                    {
                        RuntimeType? type = _method.GetValueInfo(node.RegisterResults[0]).Type;
                        if (type is not null)
                            return type;
                    }
                    return node.RuntimeType ?? node.Type ?? node.LocalDescriptor?.Type;
                }

                private GenStackKind LocalLikeLoadResultKind(GenTree node, RuntimeType? type)
                {
                    if (!node.RegisterResults.IsDefaultOrEmpty)
                        return _method.GetValueInfo(node.RegisterResults[0]).StackKind;
                    return type is not null ? MachineAbi.StackKindForType(type, Target) : node.StackKind;
                }

                private RuntimeType? LocalLikeStoreSourceType(GenTree node)
                {
                    if (!node.RegisterUses.IsDefaultOrEmpty)
                    {
                        RuntimeType? type = _method.GetValueInfo(node.RegisterUses[0]).Type;
                        if (type is not null)
                            return type;
                    }
                    return OperandType(node, 0) ?? node.RuntimeType ?? node.Type ?? node.LocalDescriptor?.Type;
                }

                private GenStackKind LocalLikeStoreSourceKind(GenTree node, RuntimeType? type)
                {
                    if (!node.RegisterUses.IsDefaultOrEmpty)
                        return _method.GetValueInfo(node.RegisterUses[0]).StackKind;
                    return type is not null ? MachineAbi.StackKindForType(type, Target) : OperandStackKind(node, 0);
                }

                private static RegisterOperand FrameSlotFragment(RegisterOperand slot, AbiRegisterSegment segment)
                {
                    if (!slot.IsFrameSlot)
                        throw new InvalidOperationException($"ABI fragment source is not a finalized frame slot: {slot}.");
                    return RegisterOperand.ForFrameSlot(
                        segment.RegisterClass,
                        slot.FrameSlotKind,
                        slot.FrameBase,
                        slot.FrameSlotIndex,
                        checked(slot.FrameOffset + segment.Offset),
                        segment.Size,
                        slot.IsAddress);
                }

                private static bool IsAggregate(RuntimeType? type, GenStackKind kind)
                    => kind == GenStackKind.Value ||
                       (!SimdTypes.IsSimdKind(kind) && type is not null && type.IsValueType &&
                        type.PrimitiveKind == RuntimePrimitiveKind.None &&
                        type.Kind != RuntimeTypeKind.Enum);

                private RuntimeType? OperandType(GenTree node, int operandIndex)
                {
                    if (TryGetCodegenUseIndexForOperand(node, operandIndex, out int useIndex) &&
                        (uint)useIndex < (uint)node.RegisterUses.Length)
                    {
                        return OperandValueType(node.RegisterUses[useIndex]);
                    }
                    if ((uint)operandIndex < (uint)node.Operands.Length)
                        return OperandValueType(node.Operands[operandIndex]);
                    return node.RuntimeType ?? node.Type;
                }

                // A type handle's RuntimeType is the type it identifies, not the type of the handle
                private static RuntimeType? OperandValueType(GenTree value)
                    => value.Kind == GenTreeKind.TypeHandle ? value.Type : value.RuntimeType ?? value.Type;

                private GenStackKind OperandStackKind(GenTree node, int operandIndex)
                {
                    if (TryGetCodegenUseIndexForOperand(node, operandIndex, out int useIndex) &&
                        (uint)useIndex < (uint)node.RegisterUses.Length)
                    {
                        return node.RegisterUses[useIndex].StackKind;
                    }
                    if ((uint)operandIndex < (uint)node.Operands.Length)
                        return node.Operands[operandIndex].StackKind;
                    return node.StackKind;
                }

                private static RuntimeType? ValueType(GenTree node)
                    => node.RegisterResult?.RuntimeType ?? node.RegisterResult?.Type ??
                       (node.RegisterUses.Length != 0 ? node.RegisterUses[0].RuntimeType ?? node.RegisterUses[0].Type : null) ??
                       node.RuntimeType ?? node.Type;

                private static GenStackKind ValueStackKind(GenTree node)
                    => node.RegisterResult?.StackKind ??
                       (node.RegisterUses.Length != 0 ? node.RegisterUses[0].StackKind : node.StackKind);

                private static RuntimeType RequireRuntimeType(GenTree node)
                    => node.RuntimeType ?? node.Type ?? throw new InvalidOperationException("GenTree has no runtime type.");

                private static MachineRegister RequireResultRegister(GenTree node)
                {
                    if (node.Results.Length != 1 || !node.Results[0].IsRegister)
                        throw new InvalidOperationException($"GenTree requires one register result: {node.TreeKind}.");
                    return node.Results[0].Register;
                }

                private static MachineRegister RequireUseRegister(GenTree node, int index)
                {
                    if ((uint)index >= (uint)node.Uses.Length || !node.Uses[index].IsRegister)
                        throw new InvalidOperationException($"GenTree use is not a register: {node.TreeKind} use {index}.");
                    return node.Uses[index].Register;
                }

                private int StorageSize(RuntimeType? type, GenStackKind kind, RegisterOperand destination, RegisterOperand source)
                {
                    int explicitSize = Math.Max(destination.FrameSlotSize, source.FrameSlotSize);
                    return explicitSize > 0 ? explicitSize : StorageSize(type, kind);
                }

                // Arithmetic runs at the evaluation-stack width; a narrow type only describes memory.
                private int OperationSize(RuntimeType? type, GenStackKind kind)
                    => kind == GenStackKind.I4 ? 4 : StorageSize(type, kind);

                private int StorageSize(RuntimeType? type, GenStackKind kind)
                {
                    if (kind is GenStackKind.Ref or GenStackKind.Ptr or GenStackKind.ByRef or GenStackKind.NativeInt or GenStackKind.NativeUInt or GenStackKind.Null)
                        return Target.PointerSize;
                    // The memory width comes from the type: a byte or short lives on the evaluation
                    // stack as an Int32 but occupies one or two bytes in memory.
                    if (type is not null)
                    {
                        if (type.IsReferenceType || type.Kind is RuntimeTypeKind.Pointer or RuntimeTypeKind.FunctionPointer or RuntimeTypeKind.ByRef)
                            return Target.PointerSize;
                        if (type.SizeOf > 0)
                            return type.SizeOf;
                    }
                    if (kind == GenStackKind.I8)
                        return 8;
                    if (kind == GenStackKind.I4)
                        return 4;
                    if (kind == GenStackKind.R4)
                        return 4;
                    if (kind == GenStackKind.R8)
                        return 8;
                    return Target.PointerSize;
                }

                private static bool TryGetContainedIntegerImmediate(GenTree node, int operandIndex, out long value)
                {
                    value = 0;
                    if ((uint)operandIndex >= (uint)node.Operands.Length)
                        return false;
                    if (node.OperandFlags.IsDefaultOrEmpty || operandIndex >= node.OperandFlags.Length ||
                        (node.OperandFlags[operandIndex] & LirOperandFlags.Contained) == 0)
                    {
                        return false;
                    }

                    GenTree operand = node.Operands[operandIndex];
                    if (operand.Kind == GenTreeKind.ConstI4)
                    {
                        value = operand.Int32;
                        return true;
                    }
                    if (operand.Kind == GenTreeKind.ConstI8)
                    {
                        value = operand.Int64;
                        return true;
                    }
                    return false;
                }

                private bool IsSignedNarrowInteger(GenTree node)
                    => !IsUnsigned(ValueType(node));

                private static bool IsUnsigned(RuntimeType? type)
                    => type?.PrimitiveKind is
                        RuntimePrimitiveKind.Boolean or RuntimePrimitiveKind.Char or
                        RuntimePrimitiveKind.UInt8 or RuntimePrimitiveKind.UInt16 or
                        RuntimePrimitiveKind.UInt32 or RuntimePrimitiveKind.UInt64 or
                        RuntimePrimitiveKind.NativeUInt;

                private static bool IsFloating(RuntimeType? type, GenStackKind kind)
                    => kind is GenStackKind.R4 or GenStackKind.R8 ||
                       kind is not (GenStackKind.Ptr or GenStackKind.ByRef or GenStackKind.NativeInt or GenStackKind.NativeUInt) &&
                       type?.PrimitiveKind is RuntimePrimitiveKind.Single or RuntimePrimitiveKind.Double;

                private NotSupportedException Unsupported(GenTree node, string message)
                    => new NotSupportedException(
                        $"Code generation failed for {node.TreeKind} at IL_{node.Pc:X4}, LIR {node.LinearId} in " +
                        $"{_method.RuntimeMethod.DeclaringType.Namespace}.{_method.RuntimeMethod.DeclaringType.Name}.{_method.RuntimeMethod.Name}: {message}.");
            }

            private readonly struct RuntimeMetadataLabels
            {
                public readonly string SafePointTableLabel;
                public readonly string TypeInfoTableLabel;
                public readonly string StaticRootTableLabel;
                public readonly string RegionTableLabel;

                public RuntimeMetadataLabels(string safePointTableLabel, string typeInfoTableLabel, string staticRootTableLabel, string regionTableLabel)
                {
                    SafePointTableLabel = safePointTableLabel;
                    TypeInfoTableLabel = typeInfoTableLabel;
                    StaticRootTableLabel = staticRootTableLabel;
                    RegionTableLabel = regionTableLabel;
                }
            }

            private sealed class EhMethodDraft
            {
                public FuncletPlan Plan { get; }
                public string InfoLabel { get; }
                public string ClausesLabel { get; }
                public ImmutableArray<EhClauseDraft> Clauses { get; }

                public EhMethodDraft(
                    FuncletPlan plan,
                    string infoLabel,
                    string clausesLabel,
                    ImmutableArray<EhClauseDraft> clauses)
                {
                    Plan = plan;
                    InfoLabel = infoLabel;
                    ClausesLabel = clausesLabel;
                    Clauses = clauses;
                }
            }

            private sealed class CodeRegionDraft
            {
                public string DescriptorLabel { get; }
                public int Kind { get; }
                public int FrameSize { get; }
                public int FramePointerOffset { get; }
                public int ReturnAddressOffset { get; }
                public ImmutableArray<SavedRegisterDraft> Saved { get; }
                public string? EhInfoLabel { get; }
                public int Clause { get; }
                public string? StartLabel { get; set; }
                public string? EndLabel { get; set; }
                public string? SavedLabel { get; set; }

                public CodeRegionDraft(
                    string descriptorLabel,
                    int kind,
                    int frameSize,
                    int framePointerOffset,
                    int returnAddressOffset,
                    ImmutableArray<SavedRegisterDraft> saved,
                    string? ehInfoLabel,
                    int clause)
                {
                    DescriptorLabel = descriptorLabel;
                    Kind = kind;
                    FrameSize = frameSize;
                    FramePointerOffset = framePointerOffset;
                    ReturnAddressOffset = returnAddressOffset;
                    Saved = saved;
                    EhInfoLabel = ehInfoLabel;
                    Clause = clause;
                }
            }

            private readonly struct SavedRegisterDraft
            {
                public readonly int Index;
                public readonly int Offset;
                public readonly int Size;

                public SavedRegisterDraft(int index, int offset, int size)
                {
                    Index = index;
                    Offset = offset;
                    Size = size;
                }
            }

            private sealed class StaticExceptionDraft
            {
                public RuntimeType Type { get; }
                public string ObjectLabel { get; }
                public string TypeDescriptorLabel { get; }

                public StaticExceptionDraft(RuntimeType type, string objectLabel, string typeDescriptorLabel)
                {
                    Type = type;
                    ObjectLabel = objectLabel;
                    TypeDescriptorLabel = typeDescriptorLabel;
                }
            }

            private sealed class EhClauseDraft
            {
                public CfgExceptionRegion Region { get; }
                public int Kind { get; }
                public string? CatchTypeLabel { get; }
                public string? TryStartLabel { get; set; }
                public string? TryEndLabel { get; set; }
                public string? HandlerLabel { get; set; }
                public string? FilterLabel { get; set; }

                public EhClauseDraft(CfgExceptionRegion region, int kind, string? catchTypeLabel)
                {
                    Region = region;
                    Kind = kind;
                    CatchTypeLabel = catchTypeLabel;
                }
            }

            private readonly struct DelegateTargetThunkKey : IEquatable<DelegateTargetThunkKey>
            {
                public readonly int DelegateTypeId;
                public readonly int TargetMethodId;
                public readonly bool Closed;

                public DelegateTargetThunkKey(int delegateTypeId, int targetMethodId, bool closed)
                {
                    DelegateTypeId = delegateTypeId;
                    TargetMethodId = targetMethodId;
                    Closed = closed;
                }

                public bool Equals(DelegateTargetThunkKey other)
                    => DelegateTypeId == other.DelegateTypeId &&
                       TargetMethodId == other.TargetMethodId &&
                       Closed == other.Closed;

                public override bool Equals(object? obj)
                    => obj is DelegateTargetThunkKey other && Equals(other);

                public override int GetHashCode()
                    => HashCode.Combine(DelegateTypeId, TargetMethodId, Closed);
            }

            private sealed class DelegateTargetThunkDraft
            {
                public RuntimeType DelegateType { get; }
                public RuntimeMethod InvokeMethod { get; }
                public RuntimeMethod TargetMethod { get; }
                public bool Closed { get; }
                public string Label { get; }

                public DelegateTargetThunkDraft(
                    RuntimeType delegateType,
                    RuntimeMethod invokeMethod,
                    RuntimeMethod targetMethod,
                    bool closed,
                    string label)
                {
                    DelegateType = delegateType;
                    InvokeMethod = invokeMethod;
                    TargetMethod = targetMethod;
                    Closed = closed;
                    Label = label;
                }
            }

            private readonly struct DelegateAbiSlice
            {
                public readonly AbiArgumentLocation Location;
                public readonly RegisterClass RegisterClass;
                public readonly int ValueOffset;
                public readonly int Size;
                public readonly int SaveOffset;

                public DelegateAbiSlice(
                    AbiArgumentLocation location,
                    RegisterClass registerClass,
                    int valueOffset,
                    int size,
                    int saveOffset)
                {
                    Location = location;
                    RegisterClass = registerClass;
                    ValueOffset = valueOffset;
                    Size = size;
                    SaveOffset = saveOffset;
                }
            }

            private readonly struct DelegateAbiEntity
            {
                public readonly RuntimeType? Type;
                public readonly int SaveBase;
                public readonly ImmutableArray<DelegateAbiSlice> Slices;

                public DelegateAbiEntity(RuntimeType? type, int saveBase, ImmutableArray<DelegateAbiSlice> slices)
                {
                    Type = type;
                    SaveBase = saveBase;
                    Slices = slices;
                }
            }

            private readonly struct DelegateAbiBundle
            {
                public readonly RuntimeMethod Method;
                public readonly DelegateAbiEntity? HiddenReturnBuffer;
                public readonly ImmutableArray<DelegateAbiEntity> LogicalArguments;
                public readonly ImmutableArray<DelegateAbiSlice> OrderedSlices;
                public readonly int TotalSaveSize;
                public readonly int OutgoingStackSize;

                public DelegateAbiBundle(
                    RuntimeMethod method,
                    DelegateAbiEntity? hiddenReturnBuffer,
                    ImmutableArray<DelegateAbiEntity> logicalArguments,
                    ImmutableArray<DelegateAbiSlice> orderedSlices,
                    int totalSaveSize,
                    int outgoingStackSize)
                {
                    Method = method;
                    HiddenReturnBuffer = hiddenReturnBuffer;
                    LogicalArguments = logicalArguments;
                    OrderedSlices = orderedSlices;
                    TotalSaveSize = totalSaveSize;
                    OutgoingStackSize = outgoingStackSize;
                }
            }

            private sealed class StringLiteralDraft
            {
                public string Text { get; }
                public string Label { get; }
                public string TypeDescriptorLabel { get; }

                public StringLiteralDraft(string text, string label, string typeDescriptorLabel)
                {
                    Text = text;
                    Label = label;
                    TypeDescriptorLabel = typeDescriptorLabel;
                }
            }

            private sealed class TypeInitializationThunkDraft
            {
                public RuntimeMethod Initializer { get; }
                public string StateLabel { get; }
                public string Label { get; }

                public TypeInitializationThunkDraft(RuntimeMethod initializer, string stateLabel, string label)
                {
                    Initializer = initializer;
                    StateLabel = stateLabel;
                    Label = label;
                }
            }

            private sealed class StaticStorageDraft
            {
                public RuntimeType Type { get; }
                public string StorageLabel { get; }
                public string? InitializationStateLabel { get; set; }

                public StaticStorageDraft(RuntimeType type, string storageLabel)
                {
                    Type = type;
                    StorageLabel = storageLabel;
                }
            }

            private readonly struct StaticRootDraft
            {
                public readonly string StorageLabel;
                public readonly int Offset;
                public readonly RegisterGcRootKind Kind;

                public StaticRootDraft(string storageLabel, int offset, RegisterGcRootKind kind)
                {
                    StorageLabel = storageLabel;
                    Offset = offset;
                    Kind = kind;
                }
            }

            private sealed class TypeDescriptorDraft
            {
                public RuntimeType Type { get; }
                public string Label { get; }
                public ImmutableArray<RuntimeType> Interfaces { get; }
                public ImmutableArray<RuntimeType> VariantCastTargets { get; set; } = ImmutableArray<RuntimeType>.Empty;
                public ImmutableArray<TypeGcFieldDraft> Fields { get; set; }
                public ImmutableArray<TypeGcFieldDraft> ComponentFields { get; set; }
                public string? RelatedTypeLabel { get; set; }
                public ImmutableArray<string> VTableTargets { get; set; }
                public string? FieldsLabel { get; set; }
                public string? ComponentFieldsLabel { get; set; }

                public TypeDescriptorDraft(RuntimeType type, string label, ImmutableArray<RuntimeType> interfaces)
                {
                    Type = type;
                    Label = label;
                    Interfaces = interfaces;
                    Fields = ImmutableArray<TypeGcFieldDraft>.Empty;
                    ComponentFields = ImmutableArray<TypeGcFieldDraft>.Empty;
                    VTableTargets = ImmutableArray<string>.Empty;
                }
            }

            private sealed class InterfaceDispatchCellDraft
            {
                public RuntimeMethod DeclaredMethod { get; }
                public string Label { get; }
                public ImmutableArray<InterfaceDispatchEntryDraft> Entries { get; set; }

                public InterfaceDispatchCellDraft(RuntimeMethod declaredMethod, string label)
                {
                    DeclaredMethod = declaredMethod;
                    Label = label;
                    Entries = ImmutableArray<InterfaceDispatchEntryDraft>.Empty;
                }
            }

            private readonly struct InterfaceDispatchEntryDraft
            {
                public readonly string ReceiverTypeLabel;
                public readonly string TargetLabel;

                public InterfaceDispatchEntryDraft(string receiverTypeLabel, string targetLabel)
                {
                    ReceiverTypeLabel = receiverTypeLabel;
                    TargetLabel = targetLabel;
                }
            }

            private sealed class UnboxingStubDraft
            {
                public string TargetLabel { get; }
                public string Label { get; }

                public UnboxingStubDraft(string targetLabel, string label)
                {
                    TargetLabel = targetLabel;
                    Label = label;
                }
            }

            private readonly struct TypeGcFieldDraft
            {
                public readonly int Offset;
                public readonly RegisterGcRootKind Kind;

                public TypeGcFieldDraft(int offset, RegisterGcRootKind kind)
                {
                    Offset = offset;
                    Kind = kind;
                }
            }

            private readonly struct GcPollStub
            {
                public readonly GenTree Node;
                public readonly string SlowLabel;
                public readonly string ContinuationLabel;

                public GcPollStub(GenTree node, string slowLabel, string continuationLabel)
                {
                    Node = node;
                    SlowLabel = slowLabel;
                    ContinuationLabel = continuationLabel;
                }
            }

            private readonly struct ThrowStub
            {
                public readonly string Label;
                public readonly string ExceptionTypeName;
                public readonly int Funclet;
                public readonly GenTree? SafePointNode;

                public ThrowStub(string label, string exceptionTypeName, int funclet, GenTree? safePointNode)
                {
                    Label = label;
                    ExceptionTypeName = exceptionTypeName;
                    Funclet = funclet;
                    SafePointNode = safePointNode;
                }
            }

            private sealed class SafePointDraft
            {
                public string DescriptorLabel { get; }
                public string ReturnLabel { get; }
                public CodeRegionDraft Region { get; }
                public ImmutableArray<SafePointRootDraft> Roots { get; }
                public int StackAdjustment { get; }
                public string? RootsLabel { get; set; }

                public SafePointDraft(
                    string descriptorLabel,
                    string returnLabel,
                    CodeRegionDraft region,
                    ImmutableArray<SafePointRootDraft> roots,
                    int stackAdjustment)
                {
                    DescriptorLabel = descriptorLabel;
                    ReturnLabel = returnLabel;
                    Region = region;
                    Roots = roots;
                    StackAdjustment = stackAdjustment;
                }
            }

            private readonly struct SafePointRootDraft
            {
                public const int RegisterFlag = 2;
                public const int StackPointerFlag = 4;
                public readonly int Offset;
                public readonly RegisterGcRootKind Kind;
                public readonly int Flags;

                public SafePointRootDraft(int offset, RegisterGcRootKind kind, int flags = 0)
                {
                    Offset = offset;
                    Kind = kind;
                    Flags = flags;
                }
            }
        }

        private sealed class TextSectionBuilder
        {
            private readonly X86InstructionBuilder _builder;
            private readonly List<X86ObjectRelocation> _relocations = new List<X86ObjectRelocation>();

            public string Name { get; }
            public int ByteLength => _builder.Position;

            public TextSectionBuilder(X86Target target, string name)
            {
                _builder = new X86InstructionBuilder(target);
                Name = name;
            }

            public void DefineLabel(string label)
                => _builder.DefineLabel(label);

            public void Emit(X86Instruction instruction)
                => _builder.Emit(instruction);

            public X86TextSection ToSection()
            {
                X86TextSection section = _builder.ToTextSection();
                return new X86TextSection(section.Instructions, section.Labels, _relocations.ToImmutableArray());
            }
        }

        private sealed class DataSectionBuilder
        {
            private readonly List<byte> _data = new List<byte>();
            private readonly List<X86ObjectRelocation> _relocations = new List<X86ObjectRelocation>();
            private readonly X86Target _target;

            public string Name { get; }
            public X86ObjectSectionKind Kind { get; }
            public int Alignment { get; private set; } = 1;
            public int ByteLength => _data.Count;

            public DataSectionBuilder(string name, X86ObjectSectionKind kind, X86Target target)
            {
                Name = name;
                Kind = kind;
                _target = target;
            }

            public int Align(int alignment)
            {
                Alignment = Math.Max(Alignment, alignment);
                int aligned = AlignUp(_data.Count, alignment);
                while (_data.Count < aligned)
                    _data.Add(0);
                return aligned;
            }

            public void EmitBytes(IEnumerable<byte> bytes)
                => _data.AddRange(bytes);

            public void EmitUInt16(ushort value)
            {
                _data.Add((byte)value);
                _data.Add((byte)(value >> 8));
            }

            public void EmitInt32(int value)
                => EmitUInt32(unchecked((uint)value));

            public void EmitUInt32(uint value)
            {
                for (int i = 0; i < 4; i++)
                    _data.Add((byte)(value >> (i * 8)));
            }

            public void EmitPointer(long value)
            {
                ulong bits = unchecked((ulong)value);
                for (int i = 0; i < _target.XLen / 8; i++)
                    _data.Add((byte)(bits >> (i * 8)));
            }

            public void EmitPointerRelocation(string symbol, long addend = 0)
            {
                int offset = _data.Count;
                EmitPointer(0);
                _relocations.Add(new X86ObjectRelocation(
                    Name,
                    offset,
                    symbol,
                    addend,
                    X86ObjectRelocationKind.AbsolutePointer));
            }

            public void EmitPointerOrNull(string? symbol)
            {
                if (symbol is null)
                    EmitPointer(0);
                else
                    EmitPointerRelocation(symbol);
            }

            public void EmitRelativePointer(string? symbol)
            {
                int offset = _data.Count;
                EmitInt32(0);
                if (symbol is not null)
                    _relocations.Add(new X86ObjectRelocation(Name, offset, symbol, 0, X86ObjectRelocationKind.PcRelative32));
            }

            public X86DataSection ToSection()
                => new X86DataSection(
                    Name,
                    Kind,
                    Alignment,
                    _data.ToImmutableArray(),
                    0,
                    _relocations.ToImmutableArray());
        }

        private static X86Register ToX86Register(MachineRegister register, TargetInfo target)
        {
            if (register >= MachineRegister.F0 && register <= MachineRegister.F15)
                return (X86Register)((int)X86Register.Xmm0 + ((int)register - (int)MachineRegister.F0));

            if (target.Architecture == TargetArchitectureKind.I386)
            {
                return register switch
                {
                    MachineRegister.X0 => X86Register.Rax,
                    MachineRegister.X1 => X86Register.Rcx,
                    MachineRegister.X2 => X86Register.Rdx,
                    MachineRegister.X3 => X86Register.Rbx,
                    MachineRegister.X4 => X86Register.Rsi,
                    MachineRegister.X5 => X86Register.Rdi,
                    MachineRegister.X6 => X86Register.Rsp,
                    MachineRegister.X7 => X86Register.Rbp,
                    _ => throw new NotSupportedException($"Unsupported i386 machine register: {register}."),
                };
            }

            if (register == MachineRegister.X10)
                return X86Register.Rbp;
            if (register == MachineRegister.X15)
                return X86Register.Rsp;

            if (target.OperatingSystem == OperatingSystemKind.Windows)
            {
                return register switch
                {
                    MachineRegister.X0 => X86Register.Rax,
                    MachineRegister.X1 => X86Register.Rcx,
                    MachineRegister.X2 => X86Register.Rdx,
                    MachineRegister.X3 => X86Register.R8,
                    MachineRegister.X4 => X86Register.R9,
                    MachineRegister.X5 => X86Register.R10,
                    MachineRegister.X6 => X86Register.R11,
                    MachineRegister.X7 => X86Register.Rbx,
                    MachineRegister.X8 => X86Register.Rsi,
                    MachineRegister.X9 => X86Register.Rdi,
                    MachineRegister.X11 => X86Register.R12,
                    MachineRegister.X12 => X86Register.R13,
                    MachineRegister.X13 => X86Register.R14,
                    MachineRegister.X14 => X86Register.R15,
                    _ => throw new NotSupportedException($"Unsupported Windows x86 machine register: {register}."),
                };
            }

            return register switch
            {
                MachineRegister.X0 => X86Register.Rax,
                MachineRegister.X1 => X86Register.Rdi,
                MachineRegister.X2 => X86Register.Rsi,
                MachineRegister.X3 => X86Register.Rdx,
                MachineRegister.X4 => X86Register.Rcx,
                MachineRegister.X5 => X86Register.R8,
                MachineRegister.X6 => X86Register.R9,
                MachineRegister.X7 => X86Register.R10,
                MachineRegister.X8 => X86Register.R11,
                MachineRegister.X9 => X86Register.Rbx,
                MachineRegister.X11 => X86Register.R12,
                MachineRegister.X12 => X86Register.R13,
                MachineRegister.X13 => X86Register.R14,
                MachineRegister.X14 => X86Register.R15,
                _ => throw new NotSupportedException($"Unsupported SysV x86 machine register: {register}."),
            };
        }

        private static bool IsStringArray(RuntimeType type)
            => type.Kind == RuntimeTypeKind.Array &&
               type.IsSzArray &&
               type.ElementType is not null &&
               type.ElementType.Namespace == "System" &&
               type.ElementType.Name == "String";

        private static bool IsSystemStringType(RuntimeType type)
            => type.Namespace == "System" &&
               type.Name == "String";

        private static bool IsVoid(RuntimeType type)
            => type.PrimitiveKind == RuntimePrimitiveKind.Void ||
               (type.Namespace == "System" && type.Name == "Void");

        private static bool IsIntegerEntryReturn(RuntimeType type)
            => type.PrimitiveKind is RuntimePrimitiveKind.Boolean or RuntimePrimitiveKind.Char or
               RuntimePrimitiveKind.Int8 or RuntimePrimitiveKind.UInt8 or RuntimePrimitiveKind.Int16 or RuntimePrimitiveKind.UInt16 or
               RuntimePrimitiveKind.Int32 or RuntimePrimitiveKind.UInt32 or RuntimePrimitiveKind.Int64 or RuntimePrimitiveKind.UInt64 or
               RuntimePrimitiveKind.NativeInt or RuntimePrimitiveKind.NativeUInt;

        private static X86Operand Reg(X86Register register, int size)
            => X86Operand.RegisterOperand(
                X86Registers.IsVector(register) ? X86Registers.Vector(X86Registers.Index(register), Math.Max(size, 16)) : register,
                size);

        private static X86Operand Mem(X86Register register, long displacement, int size)
            => X86Operand.Memory(register, displacement, size);

        private static X86Operand Imm(long value)
            => X86Operand.ImmediateOperand(value);

        private static int AlignUp(int value, int alignment)
        {
            if (alignment <= 1)
                return value;
            int remainder = value % alignment;
            return remainder == 0 ? value : checked(value + alignment - remainder);
        }
    }
}
