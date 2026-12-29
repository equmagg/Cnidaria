using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.IO;
using System.Text;

namespace Cnidaria.Cs
{
    public sealed class RegisterBasedVm
    {
        public sealed class VmUnhandledException : Exception
        {
            public string ManagedStackTrace { get; }
            public VmUnhandledException(string message) : base(message)
            {
                ManagedStackTrace = string.Empty;
            }
            public VmUnhandledException(string message, string managedStackTrace)
                : base(string.IsNullOrEmpty(managedStackTrace) ? message : message + Environment.NewLine + managedStackTrace)
            {
                ManagedStackTrace = managedStackTrace ?? string.Empty;
            }
        }

        private enum PendingContinuationKind : byte
        {
            None,
            Filter,
            CallFinally,
            Throw,
            ReturnVoid,
            ReturnInteger,
            ReturnFloat,
            ReturnReference,
            ReturnValueAddress,
        }

        private enum ReturnPayloadKind : byte
        {
            None,
            Integer,
            Float,
            Reference,
            ValueAddress,
        }

        private const int GprCount = 32;
        private const int FprCount = 32;
        private const int HeapBlockAlignment = 8;
        private const int BlockHeaderSize = 8;
        private const int BlockSizeOffset = 0;
        private const int BlockMetaOffset = 4;
        private const int BlockMetaObject = 1;
        private const int BlockMetaRaw = 2;
        private const int ObjectHeaderSize = 8;
        private const int GcFlagMark = 1 << 0;
        private const int GcFlagAllocated = 1 << 1;
        private const int GcFlagFinalizerRun = 1 << 2;
        private const int IdentityHashShift = 3;
        private uint _identityHashState = 0x9E3779B9u;
        private const int ArrayLengthOffset = ObjectHeaderSize;
        private const int ArrayDataOffset = ArrayLengthOffset + TargetArchitecture.PointerSize;
        private const int StringLengthOffset = ObjectHeaderSize;
        private const int StringFirstCharOffset = ObjectHeaderSize + 4;
        private const int MaxCallFramesHard = 4096;

        private const int ShadowFrameSize = 64;
        private const int ShadowFrameCallerSp = 0;
        private const int ShadowFrameCallerFp = 8;
        private const int ShadowFrameAllocaSp = 16;
        private const int ShadowFrameIncomingStackArgBase = 24;
        private const int ShadowFrameMethodIndex = 32;
        private const int ShadowFrameReturnPc = 36;
        private const int ShadowFramePackedFlags = 40;
        private const int ShadowFrameRegisterSnapshotIndex = 44;
        private const int ShadowFrameSafePointPc = 48;
        private const int ShadowFrameCallerGp = 56;
        private const int ShadowFrameCallFlagsMask = 0x0000FFFF;
        private const int ShadowFrameFilterFlag = 0x00010000;

        private byte[] _mem;
        private readonly int _staticEnd;
        private int _stackBase;
        private int _stackEnd;
        private readonly int _heapBase;
        private readonly int _heapEnd;
        private readonly RuntimeTypeSystem _rts;
        private readonly Dictionary<string, RuntimeModule> _modules;
        private readonly TextWriter _textWriter;
        private readonly CodeImage _image;
        [InlineArray(GprCount)]
        private struct GeneralRegisters
        {
            private long _element0;
        }

        [InlineArray(FprCount)]
        private struct FloatRegisters
        {
            private long _element0;
        }

        private GeneralRegisters _x;
        private FloatRegisters _f;
        private int _frameStackTop;
        private int _frameStackPeakTop;
        private int _frameCount;
        private readonly Dictionary<int, RuntimeField> _fieldById;
        private readonly Dictionary<int, int> _staticBaseByTypeId = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _staticDataByPc = new Dictionary<int, int>();
        private readonly Dictionary<long, int> _globalData = new Dictionary<long, int>();
        private readonly HashSet<long> _initializedGlobalData = new HashSet<long>();
        private readonly Dictionary<int, int> _staticDataHeapObjectByPc = new Dictionary<int, int>();
        private readonly Dictionary<string, int> _internPool = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<int, string> _stringLiterals = new Dictionary<int, string>();
        private readonly Dictionary<int, byte> _typeInitState = new Dictionary<int, byte>();
        private List<RegisterSnapshot?> _registerSnapshots = new List<RegisterSnapshot?>();
        private readonly Dictionary<int, HostOverride> _hostOverrides = new Dictionary<int, HostOverride>();
        private readonly VmCallContext _hostCtx;
        private int _gcMarkHead;

        private int _heapPtr;
        private int _heapFloor;
        private int _staticAllocPtr;
        private int _allocDebtBytes;
        private bool _gcRunning;
        private int _pc;
        private int _currentMethodIndex = -1;
        private int _currentSafePointPc = -1;
        private long _fuel;
        private int _tick;
        private long _instructionsElapsed;
        private int _stackLowWatermark;
        private int _heapPeakAbs;
        private int _staticDataRegionBytes;
        private int _currentExceptionRef;
        private List<ActiveHandler> _activeHandlers = new List<ActiveHandler>();
        private List<FilterSearch> _filterSearches = new List<FilterSearch>();
        // References host code holds across an allocation; the collector marks them and rewrites them when it compacts
        private List<int> _hostRoots = new List<int>();

        private enum GcHandleKind
        {
            Weak = 0,
            WeakTrackResurrection = 1,
            Normal = 2,
            Pinned = 3,
            Dependent = 6,
            Free = 7,
        }

        // A free slot links to the next one through Secondary
        private struct GcHandleSlot
        {
            public int Object;
            public int Secondary;
            public GcHandleKind Kind;
        }

        private readonly List<GcHandleSlot> _gcHandles = new List<GcHandleSlot>();
        private int _gcHandleFree = -1;
        private readonly List<int> _finalizerQueue = new List<int>();
        private readonly List<int> _finalizerReady = new List<int>();
        private int _finalizerReadyHead;
        private int? _finalizerDrainMethodIndex;
        private bool _finalizersRunning;
        private int _monitorsHeld;
        private int _currentExceptionThrowMethodIndex = -1;
        private int _currentExceptionThrowPc = -1;
        private CallFlags _activeCallFlags;
        private RuntimeMethod? _activeCallTargetMethod;
        private CancellationToken _executionCancellationToken;
        private ExecutionLimits? _executionLimits;

        // A running handler of a frame; Payload is the exception for catches and throws, or the pending return value
        private struct ActiveHandler
        {
            public int Frame;
            public int HandlerStartPc;
            public int HandlerEndPc;
            public PendingContinuationKind Continuation;
            public int TargetPc;
            public long Payload;
            public DispatchTarget Dispatch;
        }

        // A frame with region -1 is the boundary of an escaping filter exception.
        private readonly record struct DispatchTarget(int Frame, int Region)
        {
            public static DispatchTarget None => new DispatchTarget(-1, -1);
        }

        private sealed class FilterSearch
        {
            public int ExceptionRef;
            public readonly int ThrowPc;
            public readonly int ThrowMethodIndex;
            public readonly int ThrowSitePc;
            public int Frame;
            public int Pc;
            public int Next;
            public int Region;
            public int FilterFrame;

            public FilterSearch(int exceptionRef, int throwPc, int frame, int throwMethodIndex, int throwSitePc)
            {
                ExceptionRef = exceptionRef;
                ThrowPc = throwPc;
                Frame = frame;
                Pc = throwPc;
                ThrowMethodIndex = throwMethodIndex;
                ThrowSitePc = throwSitePc;
            }
        }

        private sealed class RegisterSnapshot
        {
            public GeneralRegisters General;
            public FloatRegisters Float;

            public RegisterSnapshot(GeneralRegisters general, FloatRegisters @float)
            {
                General = general;
                Float = @float;
            }
        }

        private readonly struct GprStorageLocation
        {
            public const byte CurrentRegister = 0;
            public const byte StackSlot = 1;
            public const byte Snapshot = 2;
            public const byte Unavailable = 3;

            public readonly byte Kind;
            public readonly int Address;
            public readonly int SnapshotIndex;

            public GprStorageLocation(byte kind, int address = 0, int snapshotIndex = -1)
            {
                Kind = kind;
                Address = address;
                SnapshotIndex = snapshotIndex;
            }
        }

        public long InstructionsElapsed => _instructionsElapsed;
        public int StackPeakBytes => (_stackEnd - _stackLowWatermark) + (_frameStackPeakTop - _staticEnd);
        public int HeapPeakBytes => _heapPeakAbs - _heapBase;
        public int StaticDataRegionBytes => _staticDataRegionBytes;
        public RegisterBasedVm(
            byte[] memory,
            int staticEnd,
            int stackEnd,
            RuntimeTypeSystem rts,
            Dictionary<string, RuntimeModule> modules,
            CodeImage image,
            TextWriter? textWriter = null)
        {
            _mem = memory ?? throw new ArgumentNullException(nameof(memory));
            _staticEnd = staticEnd;
            _stackBase = staticEnd;
            _stackEnd = stackEnd;
            _rts = rts ?? throw new ArgumentNullException(nameof(rts));
            _modules = modules ?? throw new ArgumentNullException(nameof(modules));
            _image = image ?? throw new ArgumentNullException(nameof(image));
            RegisterBytecodeLinker.RegisterRuntimeImports(_image, _rts);
            _textWriter = textWriter ?? TextWriter.Null;
            _hostCtx = new VmCallContext(this);

            if (!(0 <= staticEnd && staticEnd <= _stackBase && _stackBase < stackEnd && stackEnd <= memory.Length))
                throw new ArgumentOutOfRangeException(nameof(stackEnd), "Bad VM memory layout.");

            _stackBase = InitializeGlobalData();

            _heapBase = AlignBlockStart(stackEnd);
            _heapEnd = memory.Length;
            if (_heapBase > _heapEnd)
                throw new ArgumentOutOfRangeException(nameof(memory), "Heap region is empty or invalid.");

            _heapPtr = _heapBase;
            _heapFloor = _heapBase;
            _staticAllocPtr = Math.Min(AlignUp(TargetArchitecture.PointerSize, 8), staticEnd);
            _heapPeakAbs = _heapBase;
            _stackLowWatermark = stackEnd;
            _frameStackTop = _stackBase;
            _frameStackPeakTop = _stackBase;
            X(MachineRegister.X0, 0);
            X(MachineRegisters.StackPointer, stackEnd);
            X(MachineRegisters.FramePointer, stackEnd);
            X(MachineRegisters.ThreadPointer, 0);
            _fieldById = new Dictionary<int, RuntimeField>();
        }

        public void Execute(int entryPc, CancellationToken ct, ExecutionLimits limits, ReadOnlySpan<VmValue> initialArgs = default)
        {
            if (limits is null) throw new ArgumentNullException(nameof(limits));
            ArgumentOutOfRangeException.ThrowIfLessThan(limits.MaxThreads, 1);
            ArgumentOutOfRangeException.ThrowIfNegative(limits.MaxAdditionalMemoryBytes);
            if (!_image.MethodIndexByEntryPc.TryGetValue(entryPc, out int entryIndex))
                throw new MissingMethodException($"Entry PC is not present in register code image: {entryPc}");

            MethodRecord entryRecord = _image.Methods[entryIndex];
            RuntimeMethod? entryRuntimeMethod = null;
            if (initialArgs.Length != 0)
            {
                if (entryRecord.RuntimeMethodId < 0)
                    throw new MissingMethodException($"Entry method has no runtime method id for entry argument marshalling at PC {entryPc}");
                entryRuntimeMethod = _rts.GetMethodById(entryRecord.RuntimeMethodId);
            }

            _fuel = limits.MaxInstructions;
            _tick = 0;
            _instructionsElapsed = 0;
            _stackLowWatermark = _stackEnd;
            _frameStackPeakTop = _stackBase;
            _heapPeakAbs = _heapPtr;
            _currentExceptionRef = 0;
            _activeHandlers.Clear();
            _filterSearches.Clear();
            _hostRoots.Clear();
            _currentExceptionThrowMethodIndex = -1;
            _currentExceptionThrowPc = -1;
            _currentSafePointPc = -1;
            _frameCount = 0;
            _frameStackTop = _stackBase;
            _frameStackPeakTop = _stackBase;
            _registerSnapshots.Clear();
            _executionCancellationToken = ct;
            _executionLimits = limits;
            _gcMarkHead = 0;
            _allocDebtBytes = 0;
            _gcRunning = false;
            _x = default;
            _f = default;
            X(MachineRegisters.StackPointer, _stackEnd);
            X(MachineRegisters.FramePointer, _stackEnd);
            X(MachineRegisters.ThreadPointer, 0);
            X(MachineRegisters.ReturnAddress, -1);

            int incomingStackArgBase = PrepareEntryArguments(entryRuntimeMethod, initialArgs);

            _pc = entryRecord.EntryPc;
            _currentMethodIndex = entryIndex;
            PushFrame(
                entryIndex,
                -1,
                X(MachineRegisters.StackPointer),
                X(MachineRegisters.FramePointer),
                CallFlags.None,
                incomingStackArgBase);
            X(MachineRegisters.ThreadPointer, incomingStackArgBase);

            ExecuteThreads(ct, limits);
        }

        private int PrepareEntryArguments(RuntimeMethod? method, ReadOnlySpan<VmValue> initialArgs)
        {
            if (initialArgs.Length == 0)
                return 0;
            if (method is null)
                throw new ArgumentNullException(nameof(method));
            if (method.HasThis)
                throw new InvalidOperationException("Instance entrypoints are not supported by the register VM entry adapter.");
            if (initialArgs.Length != LogicalArgumentCount(method))
                throw new InvalidOperationException("Initial argument count does not match entrypoint signature.");

            int stackAreaSize = ComputeEntryArgumentStackAreaSize(method);
            int incomingStackArgBase = 0;
            if (stackAreaSize != 0)
            {
                incomingStackArgBase = checked((int)AlignDown(_stackEnd - stackAreaSize, MachineAbi.StackArgumentSlotSize));
                if (incomingStackArgBase < _stackBase || incomingStackArgBase < _frameStackTop + ShadowFrameSize)
                    throw new StackOverflowException();
                Array.Clear(_mem, incomingStackArgBase, stackAreaSize);
                X(MachineRegisters.StackPointer, incomingStackArgBase);
                X(MachineRegisters.FramePointer, incomingStackArgBase);
                TrackStackPeak(incomingStackArgBase);
            }

            for (int i = 0; i < initialArgs.Length; i++)
                WriteEntryArgument(method, i, initialArgs[i], incomingStackArgBase);

            return incomingStackArgBase;
        }

        private int ComputeEntryArgumentStackAreaSize(RuntimeMethod method)
        {
            int argumentCount = LogicalArgumentCount(method);
            int max = 0;
            for (int i = 0; i < argumentCount; i++)
            {
                var slices = GetAbiArgumentSlices(method, i);
                for (int s = 0; s < slices.Length; s++)
                {
                    AbiArgumentLocation loc = slices[s].Location;
                    if (loc.IsStack)
                    {
                        int end = checked(loc.StackSlotIndex * MachineAbi.StackArgumentSlotSize + loc.StackOffset + Math.Max(1, loc.Size));
                        max = Math.Max(max, end);
                    }
                }
            }
            return max == 0 ? 0 : checked((int)AlignUp(max, MachineAbi.StackArgumentSlotSize));
        }

        private void WriteEntryArgument(RuntimeMethod method, int logicalIndex, VmValue value, int incomingStackArgBase)
        {
            int argumentCount = LogicalArgumentCount(method);
            if ((uint)logicalIndex >= (uint)argumentCount)
                throw new ArgumentOutOfRangeException(nameof(logicalIndex));

            RuntimeType argType = GetLogicalArgumentType(method, logicalIndex);
            TypeLayoutRecord type = TypeLayout(TypeLayoutIndexForRuntimeType(argType));
            var slices = GetAbiArgumentSlices(method, logicalIndex);
            if (slices.Length == 0)
                return;

            if (slices.Length != 1 || !IsSingleScalarAbiArgument(type, slices[0]))
            {
                if (value.Kind == VmValueKind.Value)
                {
                    int source = checked((int)value.Payload);
                    int size = value.Aux != 0 ? value.Aux : type.Size;
                    for (int i = 0; i < slices.Length; i++)
                    {
                        AbiArgumentSlice slice = slices[i];
                        int count = Math.Min(slice.Size, size - slice.Offset);
                        if (count <= 0)
                            continue;

                        if (slice.Location.IsRegister)
                        {
                            long rawBits = ReadRawBits(checked(source + slice.Offset), count);
                            if (slice.RegisterClass == RegisterClass.Float)
                                SetFpr((byte)slice.Location.Register, rawBits);
                            else
                                SetGpr(slice.Location.Register, rawBits);
                        }
                        else
                        {
                            if (incomingStackArgBase == 0)
                                throw new InvalidOperationException("Entry stack argument area was not allocated.");
                            int target = checked(incomingStackArgBase + slice.Location.StackSlotIndex * MachineAbi.StackArgumentSlotSize + slice.Location.StackOffset);
                            CopyBlock(target, checked(source + slice.Offset), count);
                        }
                    }
                    return;
                }

                throw new NotSupportedException("Only scalar and address-like entry arguments are supported by the register VM entry adapter.");
            }

            AbiArgumentSlice scalar = slices[0];
            long bits = ConvertEntryArgumentToAbiBits(type, value, scalar.Size, scalar.RegisterClass);
            if (scalar.Location.IsRegister)
            {
                if (scalar.RegisterClass == RegisterClass.Float)
                    SetFpr((byte)scalar.Location.Register, bits);
                else
                    SetGpr(scalar.Location.Register, bits);
            }
            else
            {
                if (incomingStackArgBase == 0)
                    throw new InvalidOperationException("Entry stack argument area was not allocated.");
                int target = checked(incomingStackArgBase + scalar.Location.StackSlotIndex * MachineAbi.StackArgumentSlotSize + scalar.Location.StackOffset);
                WriteRawBits(target, bits, scalar.Size);
            }
        }

        private static bool IsSingleScalarAbiArgument(TypeLayoutRecord type, AbiArgumentSlice slice)
            => slice.Offset == 0 && slice.Size <= Math.Max(type.Size, TargetArchitecture.PointerSize);

        private static long ConvertEntryArgumentToAbiBits(TypeLayoutRecord type, VmValue value, int size, RegisterClass registerClass)
        {
            if (type.IsReferenceType || type.IsPointerLike)
                return value.Kind == VmValueKind.Null ? 0 : value.Payload;

            if (registerClass == RegisterClass.Float)
            {
                double number = value.AsDouble();
                return size <= 4
                    ? unchecked((uint)BitConverter.SingleToInt32Bits((float)number))
                    : BitConverter.DoubleToInt64Bits(number);
            }

            if (value.Kind == VmValueKind.I4 || size <= 4)
                return unchecked((uint)value.AsInt32());
            if (value.Kind == VmValueKind.I8)
                return value.AsInt64();

            throw new NotSupportedException($"Unsupported register VM entry argument layout: typeId={type.RuntimeTypeId}, size={size}");
        }

        private void Run(CancellationToken ct, ExecutionLimits limits)
        {
            int tokenCheckPeriod = Math.Max(1, limits.TokenCheckPeriod);
            var code = _image.Code;

            while (_currentMethodIndex >= 0 && !_yieldRequested)
            {
                if (--_fuel < 0)
                    throw new OperationCanceledException("Instruction budget exceeded.");

                _instructionsElapsed++;
                if (++_tick >= tokenCheckPeriod)
                {
                    _tick = 0;
                    ct.ThrowIfCancellationRequested();
                }

                int executingPc = _pc;
                InstrDesc ins = code[executingPc];
                _pc = executingPc + 1;
                _currentSafePointPc = executingPc;

                if ((ins.Op == Op.LiStaticBase || ins.Op == Op.AllocObj) &&
                    TryDeferRequiredTypeInitializationBeforeInstruction(ins, executingPc, ct, limits))
                    continue;

                switch (ins.Op)
                {
                    case Op.Nop:
                        break;
                    case Op.Break:
                        break;
                    case Op.Trap:
                        throw new InvalidOperationException($"Register VM trap at PC {executingPc}");
                    case Op.GcPoll:
                        ct.ThrowIfCancellationRequested();
                        MaybeCollectGarbage();
                        if (_finalizerReadyHead != _finalizerReady.Count && _monitorsHeld == 0 && !_finalizersRunning)
                            EnterFinalizerDrain();
                        else
                            YieldVmThread();
                        break;

                    case Op.J:
                        _pc = unchecked((int)ins.Imm);
                        break;
                    case Op.JIndirect:
                        {
                            long targetPc = GetGpr(ins.Rs1);
                            if (targetPc < _image.Methods[_currentMethodIndex].EntryPc || targetPc >= _image.GetMethodEndPc(_currentMethodIndex))
                                throw new InvalidOperationException($"Indirect jump target PC {targetPc} lies outside the method at PC {executingPc}");
                            _pc = (int)targetPc;
                        }
                        break;
                    case Op.Leave:
                        Leave(unchecked((int)ins.Imm));
                        break;
                    case Op.CallFinally:
                        CallFinally(unchecked((int)ins.Imm), executingPc + 1);
                        break;
                    case Op.EndFinally:
                        EndFinally();
                        break;
                    case Op.EndFilter:
                        FinishFilter(GetGpr(ins.Rs1) != 0);
                        break;
                    case Op.Throw:
                        ThrowManaged(GetGpr(ins.Rs1), executingPc, preserveExistingThrowSite: false);
                        break;
                    case Op.Rethrow:
                        ThrowManaged(CaughtException(), executingPc, preserveExistingThrowSite: true);
                        break;
                    case Op.LdExceptionRef:
                        SetGpr(ins.Rd, CaughtException());
                        break;

                    case Op.RetVoid:
                        ReturnFromCurrentFrame(ReturnPayloadKind.None);
                        break;
                    case Op.RetI:
                        SetGpr(MachineRegisters.ReturnValue0, GetGpr(ins.Rs1));
                        ReturnFromCurrentFrame(ReturnPayloadKind.Integer);
                        break;
                    case Op.RetF:
                        SetFpr(MachineRegisters.FloatReturnValue0, GetFpr(ins.Rs1));
                        ReturnFromCurrentFrame(ReturnPayloadKind.Float);
                        break;
                    case Op.RetRef:
                        SetGpr(MachineRegisters.ReturnValue0, GetGpr(ins.Rs1));
                        ReturnFromCurrentFrame(ReturnPayloadKind.Reference);
                        break;
                    case Op.RetValue:
                        SetGpr(MachineRegisters.ReturnValue0, GetGpr(ins.Rs1));
                        ReturnFromCurrentFrame(ReturnPayloadKind.ValueAddress, checked((int)ins.Imm));
                        break;

                    case Op.SwitchI32:
                        Switch((int)GetGpr(ins.Rs1), ins);
                        break;
                    case Op.SwitchI64:
                        Switch(GetGpr(ins.Rs1), ins);
                        break;

                    case Op.BrTrueI32:
                        if ((int)GetGpr(ins.Rs1) != 0) _pc = unchecked((int)ins.Imm);
                        break;
                    case Op.BrFalseI32:
                        if ((int)GetGpr(ins.Rs1) == 0) _pc = unchecked((int)ins.Imm);
                        break;
                    case Op.BrTrueI64:
                    case Op.BrTrueRef:
                        if (GetGpr(ins.Rs1) != 0) _pc = unchecked((int)ins.Imm);
                        break;
                    case Op.BrFalseI64:
                    case Op.BrFalseRef:
                        if (GetGpr(ins.Rs1) == 0) _pc = unchecked((int)ins.Imm);
                        break;

                    case Op.BrI32Eq: if ((int)GetGpr(ins.Rs1) == (int)GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrI32Ne: if ((int)GetGpr(ins.Rs1) != (int)GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrI32Lt: if ((int)GetGpr(ins.Rs1) < (int)GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrI32Le: if ((int)GetGpr(ins.Rs1) <= (int)GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrI32Gt: if ((int)GetGpr(ins.Rs1) > (int)GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrI32Ge: if ((int)GetGpr(ins.Rs1) >= (int)GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrU32Lt: if ((uint)GetGpr(ins.Rs1) < (uint)GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrU32Le: if ((uint)GetGpr(ins.Rs1) <= (uint)GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrU32Gt: if ((uint)GetGpr(ins.Rs1) > (uint)GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrU32Ge: if ((uint)GetGpr(ins.Rs1) >= (uint)GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrI64Eq: if (GetGpr(ins.Rs1) == GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrI64Ne: if (GetGpr(ins.Rs1) != GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrI64Lt: if (GetGpr(ins.Rs1) < GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrI64Le: if (GetGpr(ins.Rs1) <= GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrI64Gt: if (GetGpr(ins.Rs1) > GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrI64Ge: if (GetGpr(ins.Rs1) >= GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrU64Lt: if ((ulong)GetGpr(ins.Rs1) < (ulong)GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrU64Le: if ((ulong)GetGpr(ins.Rs1) <= (ulong)GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrU64Gt: if ((ulong)GetGpr(ins.Rs1) > (ulong)GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrU64Ge: if ((ulong)GetGpr(ins.Rs1) >= (ulong)GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrRefEq: if (GetGpr(ins.Rs1) == GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrRefNe: if (GetGpr(ins.Rs1) != GetGpr(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrF32Eq: if (F32(ins.Rs1) == F32(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrF32Ne: if (F32(ins.Rs1) != F32(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrF32Lt: if (F32(ins.Rs1) < F32(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrF32Le: if (F32(ins.Rs1) <= F32(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrF32Gt: if (F32(ins.Rs1) > F32(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrF32Ge: if (F32(ins.Rs1) >= F32(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrF64Eq: if (F64(ins.Rs1) == F64(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrF64Ne: if (F64(ins.Rs1) != F64(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrF64Lt: if (F64(ins.Rs1) < F64(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrF64Le: if (F64(ins.Rs1) <= F64(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrF64Gt: if (F64(ins.Rs1) > F64(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrF64Ge: if (F64(ins.Rs1) >= F64(ins.Rs2)) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrF32LtUn: if (!(F32(ins.Rs1) >= F32(ins.Rs2))) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrF32LeUn: if (!(F32(ins.Rs1) > F32(ins.Rs2))) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrF32GtUn: if (!(F32(ins.Rs1) <= F32(ins.Rs2))) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrF32GeUn: if (!(F32(ins.Rs1) < F32(ins.Rs2))) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrF64LtUn: if (!(F64(ins.Rs1) >= F64(ins.Rs2))) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrF64LeUn: if (!(F64(ins.Rs1) > F64(ins.Rs2))) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrF64GtUn: if (!(F64(ins.Rs1) <= F64(ins.Rs2))) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrF64GeUn: if (!(F64(ins.Rs1) < F64(ins.Rs2))) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrI32EqImm: if ((int)GetGpr(ins.Rs1) == ins.BranchImmediate) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrI32NeImm: if ((int)GetGpr(ins.Rs1) != ins.BranchImmediate) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrI32LtImm: if ((int)GetGpr(ins.Rs1) < ins.BranchImmediate) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrI32GeImm: if ((int)GetGpr(ins.Rs1) >= ins.BranchImmediate) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrU32LtImm: if ((uint)GetGpr(ins.Rs1) < (uint)ins.BranchImmediate) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrU32GeImm: if ((uint)GetGpr(ins.Rs1) >= (uint)ins.BranchImmediate) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrI64EqImm: if (GetGpr(ins.Rs1) == ins.BranchImmediate) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrI64NeImm: if (GetGpr(ins.Rs1) != ins.BranchImmediate) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrI64LtImm: if (GetGpr(ins.Rs1) < ins.BranchImmediate) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrI64GeImm: if (GetGpr(ins.Rs1) >= ins.BranchImmediate) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrU64LtImm: if ((ulong)GetGpr(ins.Rs1) < (ulong)(long)ins.BranchImmediate) _pc = unchecked((int)ins.Imm); break;
                    case Op.BrU64GeImm: if ((ulong)GetGpr(ins.Rs1) >= (ulong)(long)ins.BranchImmediate) _pc = unchecked((int)ins.Imm); break;

                    case Op.MovI:
                    case Op.MovRef:
                    case Op.MovPtr:
                        SetGpr(ins.Rd, GetGpr(ins.Rs1));
                        break;
                    case Op.MovF:
                        SetFpr(ins.Rd, GetFpr(ins.Rs1));
                        break;
                    case Op.LiI32:
                        SetGpr(ins.Rd, (int)ins.Imm);
                        break;
                    case Op.LiI64:
                        SetGpr(ins.Rd, ins.Imm);
                        break;
                    case Op.LiF32Bits:
                        SetFpr(ins.Rd, (uint)(int)ins.Imm);
                        break;
                    case Op.LiF64Bits:
                        SetFpr(ins.Rd, ins.Imm);
                        break;
                    case Op.LiNull:
                        SetGpr(ins.Rd, 0);
                        break;
                    case Op.LiString:
                        SetGpr(ins.Rd, InternString(ReadStringLiteral(checked((int)ins.Imm))));
                        break;
                    case Op.LiTypeHandle:
                    case Op.LiMethodHandle:
                    case Op.LiFieldHandle:
                        SetGpr(ins.Rd, ins.Imm);
                        break;
                    case Op.LiStaticBase:
                        SetGpr(ins.Rd, ((InstructionFlags)ins.Aux & InstructionFlags.ThreadStatic) != 0
                            ? EnsureThreadStaticStorage(TypeLayout(ins.Imm))
                            : EnsureStaticStorage(TypeLayout(ins.Imm)));
                        break;

                    case Op.I32Add: SetI32(ins.Rd, unchecked((int)GetGpr(ins.Rs1) + (int)GetGpr(ins.Rs2))); break;
                    case Op.I32Sub: SetI32(ins.Rd, unchecked((int)GetGpr(ins.Rs1) - (int)GetGpr(ins.Rs2))); break;
                    case Op.I32Mul: SetI32(ins.Rd, unchecked((int)GetGpr(ins.Rs1) * (int)GetGpr(ins.Rs2))); break;
                    case Op.I32Div: DivI32(ins.Rd, (int)GetGpr(ins.Rs1), (int)GetGpr(ins.Rs2), executingPc, (InstructionFlags)ins.Aux); break;
                    case Op.I32Rem: RemI32(ins.Rd, (int)GetGpr(ins.Rs1), (int)GetGpr(ins.Rs2), executingPc, (InstructionFlags)ins.Aux); break;
                    case Op.U32Div: DivU32(ins.Rd, (uint)GetGpr(ins.Rs1), (uint)GetGpr(ins.Rs2), executingPc, (InstructionFlags)ins.Aux); break;
                    case Op.U32Rem: RemU32(ins.Rd, (uint)GetGpr(ins.Rs1), (uint)GetGpr(ins.Rs2), executingPc, (InstructionFlags)ins.Aux); break;
                    case Op.I32Neg: SetI32(ins.Rd, unchecked(-(int)GetGpr(ins.Rs1))); break;
                    case Op.I32AddOvf: AddOvfI32(ins.Rd, (int)GetGpr(ins.Rs1), (int)GetGpr(ins.Rs2), executingPc); break;
                    case Op.I32SubOvf: SubOvfI32(ins.Rd, (int)GetGpr(ins.Rs1), (int)GetGpr(ins.Rs2), executingPc); break;
                    case Op.I32MulOvf: MulOvfI32(ins.Rd, (int)GetGpr(ins.Rs1), (int)GetGpr(ins.Rs2), executingPc); break;
                    case Op.U32AddOvf: AddOvfU32(ins.Rd, (uint)GetGpr(ins.Rs1), (uint)GetGpr(ins.Rs2), executingPc); break;
                    case Op.U32SubOvf: SubOvfU32(ins.Rd, (uint)GetGpr(ins.Rs1), (uint)GetGpr(ins.Rs2), executingPc); break;
                    case Op.U32MulOvf: MulOvfU32(ins.Rd, (uint)GetGpr(ins.Rs1), (uint)GetGpr(ins.Rs2), executingPc); break;
                    case Op.I32And: SetI32(ins.Rd, (int)GetGpr(ins.Rs1) & (int)GetGpr(ins.Rs2)); break;
                    case Op.I32Or: SetI32(ins.Rd, (int)GetGpr(ins.Rs1) | (int)GetGpr(ins.Rs2)); break;
                    case Op.I32Xor: SetI32(ins.Rd, (int)GetGpr(ins.Rs1) ^ (int)GetGpr(ins.Rs2)); break;
                    case Op.I32Not: SetI32(ins.Rd, ~(int)GetGpr(ins.Rs1)); break;
                    case Op.I32Shl: SetI32(ins.Rd, (int)GetGpr(ins.Rs1) << ((int)GetGpr(ins.Rs2) & 31)); break;
                    case Op.I32Shr: SetI32(ins.Rd, (int)GetGpr(ins.Rs1) >> ((int)GetGpr(ins.Rs2) & 31)); break;
                    case Op.U32Shr: SetI32(ins.Rd, unchecked((int)((uint)GetGpr(ins.Rs1) >> ((int)GetGpr(ins.Rs2) & 31)))); break;
                    case Op.I32Rol: SetI32(ins.Rd, BitOperationsRotateLeft((int)GetGpr(ins.Rs1), (int)GetGpr(ins.Rs2) & 31)); break;
                    case Op.I32Ror: SetI32(ins.Rd, BitOperationsRotateRight((int)GetGpr(ins.Rs1), (int)GetGpr(ins.Rs2) & 31)); break;
                    case Op.I32Eq: SetBool(ins.Rd, (int)GetGpr(ins.Rs1) == (int)GetGpr(ins.Rs2)); break;
                    case Op.I32Ne: SetBool(ins.Rd, (int)GetGpr(ins.Rs1) != (int)GetGpr(ins.Rs2)); break;
                    case Op.I32Lt: SetBool(ins.Rd, (int)GetGpr(ins.Rs1) < (int)GetGpr(ins.Rs2)); break;
                    case Op.I32Le: SetBool(ins.Rd, (int)GetGpr(ins.Rs1) <= (int)GetGpr(ins.Rs2)); break;
                    case Op.I32Gt: SetBool(ins.Rd, (int)GetGpr(ins.Rs1) > (int)GetGpr(ins.Rs2)); break;
                    case Op.I32Ge: SetBool(ins.Rd, (int)GetGpr(ins.Rs1) >= (int)GetGpr(ins.Rs2)); break;
                    case Op.U32Lt: SetBool(ins.Rd, (uint)GetGpr(ins.Rs1) < (uint)GetGpr(ins.Rs2)); break;
                    case Op.U32Le: SetBool(ins.Rd, (uint)GetGpr(ins.Rs1) <= (uint)GetGpr(ins.Rs2)); break;
                    case Op.U32Gt: SetBool(ins.Rd, (uint)GetGpr(ins.Rs1) > (uint)GetGpr(ins.Rs2)); break;
                    case Op.U32Ge: SetBool(ins.Rd, (uint)GetGpr(ins.Rs1) >= (uint)GetGpr(ins.Rs2)); break;
                    case Op.I32Min: SetI32(ins.Rd, Math.Min((int)GetGpr(ins.Rs1), (int)GetGpr(ins.Rs2))); break;
                    case Op.I32Max: SetI32(ins.Rd, Math.Max((int)GetGpr(ins.Rs1), (int)GetGpr(ins.Rs2))); break;
                    case Op.U32Min: SetI32(ins.Rd, unchecked((int)Math.Min((uint)GetGpr(ins.Rs1), (uint)GetGpr(ins.Rs2)))); break;
                    case Op.U32Max: SetI32(ins.Rd, unchecked((int)Math.Max((uint)GetGpr(ins.Rs1), (uint)GetGpr(ins.Rs2)))); break;

                    case Op.I32AddImm: SetI32(ins.Rd, unchecked((int)GetGpr(ins.Rs1) + (int)ins.Imm)); break;
                    case Op.I32SubImm: SetI32(ins.Rd, unchecked((int)GetGpr(ins.Rs1) - (int)ins.Imm)); break;
                    case Op.I32MulImm: SetI32(ins.Rd, unchecked((int)GetGpr(ins.Rs1) * (int)ins.Imm)); break;
                    case Op.I32AndImm: SetI32(ins.Rd, (int)GetGpr(ins.Rs1) & (int)ins.Imm); break;
                    case Op.I32OrImm: SetI32(ins.Rd, (int)GetGpr(ins.Rs1) | (int)ins.Imm); break;
                    case Op.I32XorImm: SetI32(ins.Rd, (int)GetGpr(ins.Rs1) ^ (int)ins.Imm); break;
                    case Op.I32ShlImm: SetI32(ins.Rd, (int)GetGpr(ins.Rs1) << ((int)ins.Imm & 31)); break;
                    case Op.I32ShrImm: SetI32(ins.Rd, (int)GetGpr(ins.Rs1) >> ((int)ins.Imm & 31)); break;
                    case Op.U32ShrImm: SetI32(ins.Rd, unchecked((int)((uint)GetGpr(ins.Rs1) >> ((int)ins.Imm & 31)))); break;
                    case Op.I32EqImm: SetBool(ins.Rd, (int)GetGpr(ins.Rs1) == (int)ins.Imm); break;
                    case Op.I32NeImm: SetBool(ins.Rd, (int)GetGpr(ins.Rs1) != (int)ins.Imm); break;
                    case Op.I32LtImm: SetBool(ins.Rd, (int)GetGpr(ins.Rs1) < (int)ins.Imm); break;
                    case Op.I32LeImm: SetBool(ins.Rd, (int)GetGpr(ins.Rs1) <= (int)ins.Imm); break;
                    case Op.I32GtImm: SetBool(ins.Rd, (int)GetGpr(ins.Rs1) > (int)ins.Imm); break;
                    case Op.I32GeImm: SetBool(ins.Rd, (int)GetGpr(ins.Rs1) >= (int)ins.Imm); break;
                    case Op.U32LtImm: SetBool(ins.Rd, (uint)GetGpr(ins.Rs1) < (uint)(int)ins.Imm); break;

                    case Op.I64Add: SetGpr(ins.Rd, unchecked(GetGpr(ins.Rs1) + GetGpr(ins.Rs2))); break;
                    case Op.I64Sub: SetGpr(ins.Rd, unchecked(GetGpr(ins.Rs1) - GetGpr(ins.Rs2))); break;
                    case Op.I64Mul: SetGpr(ins.Rd, unchecked(GetGpr(ins.Rs1) * GetGpr(ins.Rs2))); break;
                    case Op.I64Div: DivI64(ins.Rd, GetGpr(ins.Rs1), GetGpr(ins.Rs2), executingPc, (InstructionFlags)ins.Aux); break;
                    case Op.I64Rem: RemI64(ins.Rd, GetGpr(ins.Rs1), GetGpr(ins.Rs2), executingPc, (InstructionFlags)ins.Aux); break;
                    case Op.U64Div: DivU64(ins.Rd, (ulong)GetGpr(ins.Rs1), (ulong)GetGpr(ins.Rs2), executingPc, (InstructionFlags)ins.Aux); break;
                    case Op.U64Rem: RemU64(ins.Rd, (ulong)GetGpr(ins.Rs1), (ulong)GetGpr(ins.Rs2), executingPc, (InstructionFlags)ins.Aux); break;
                    case Op.I64Neg: SetGpr(ins.Rd, unchecked(-GetGpr(ins.Rs1))); break;
                    case Op.I64AddOvf: AddOvfI64(ins.Rd, GetGpr(ins.Rs1), GetGpr(ins.Rs2), executingPc); break;
                    case Op.I64SubOvf: SubOvfI64(ins.Rd, GetGpr(ins.Rs1), GetGpr(ins.Rs2), executingPc); break;
                    case Op.I64MulOvf: MulOvfI64(ins.Rd, GetGpr(ins.Rs1), GetGpr(ins.Rs2), executingPc); break;
                    case Op.U64AddOvf: AddOvfU64(ins.Rd, (ulong)GetGpr(ins.Rs1), (ulong)GetGpr(ins.Rs2), executingPc); break;
                    case Op.U64SubOvf: SubOvfU64(ins.Rd, (ulong)GetGpr(ins.Rs1), (ulong)GetGpr(ins.Rs2), executingPc); break;
                    case Op.U64MulOvf: MulOvfU64(ins.Rd, (ulong)GetGpr(ins.Rs1), (ulong)GetGpr(ins.Rs2), executingPc); break;
                    case Op.I64And: SetGpr(ins.Rd, GetGpr(ins.Rs1) & GetGpr(ins.Rs2)); break;
                    case Op.I64Or: SetGpr(ins.Rd, GetGpr(ins.Rs1) | GetGpr(ins.Rs2)); break;
                    case Op.I64Xor: SetGpr(ins.Rd, GetGpr(ins.Rs1) ^ GetGpr(ins.Rs2)); break;
                    case Op.I64Not: SetGpr(ins.Rd, ~GetGpr(ins.Rs1)); break;
                    case Op.I64Shl: SetGpr(ins.Rd, GetGpr(ins.Rs1) << ((int)GetGpr(ins.Rs2) & 63)); break;
                    case Op.I64Shr: SetGpr(ins.Rd, GetGpr(ins.Rs1) >> ((int)GetGpr(ins.Rs2) & 63)); break;
                    case Op.U64Shr: SetGpr(ins.Rd, unchecked((long)((ulong)GetGpr(ins.Rs1) >> ((int)GetGpr(ins.Rs2) & 63)))); break;
                    case Op.I64Rol: SetGpr(ins.Rd, RotateLeft(GetGpr(ins.Rs1), (int)GetGpr(ins.Rs2) & 63)); break;
                    case Op.I64Ror: SetGpr(ins.Rd, RotateRight(GetGpr(ins.Rs1), (int)GetGpr(ins.Rs2) & 63)); break;
                    case Op.I64Eq: SetBool(ins.Rd, GetGpr(ins.Rs1) == GetGpr(ins.Rs2)); break;
                    case Op.I64Ne: SetBool(ins.Rd, GetGpr(ins.Rs1) != GetGpr(ins.Rs2)); break;
                    case Op.I64Lt: SetBool(ins.Rd, GetGpr(ins.Rs1) < GetGpr(ins.Rs2)); break;
                    case Op.I64Le: SetBool(ins.Rd, GetGpr(ins.Rs1) <= GetGpr(ins.Rs2)); break;
                    case Op.I64Gt: SetBool(ins.Rd, GetGpr(ins.Rs1) > GetGpr(ins.Rs2)); break;
                    case Op.I64Ge: SetBool(ins.Rd, GetGpr(ins.Rs1) >= GetGpr(ins.Rs2)); break;
                    case Op.U64Lt: SetBool(ins.Rd, (ulong)GetGpr(ins.Rs1) < (ulong)GetGpr(ins.Rs2)); break;
                    case Op.U64Le: SetBool(ins.Rd, (ulong)GetGpr(ins.Rs1) <= (ulong)GetGpr(ins.Rs2)); break;
                    case Op.U64Gt: SetBool(ins.Rd, (ulong)GetGpr(ins.Rs1) > (ulong)GetGpr(ins.Rs2)); break;
                    case Op.U64Ge: SetBool(ins.Rd, (ulong)GetGpr(ins.Rs1) >= (ulong)GetGpr(ins.Rs2)); break;
                    case Op.I64Min: SetGpr(ins.Rd, Math.Min(GetGpr(ins.Rs1), GetGpr(ins.Rs2))); break;
                    case Op.I64Max: SetGpr(ins.Rd, Math.Max(GetGpr(ins.Rs1), GetGpr(ins.Rs2))); break;
                    case Op.U64Min: SetGpr(ins.Rd, unchecked((long)Math.Min((ulong)GetGpr(ins.Rs1), (ulong)GetGpr(ins.Rs2)))); break;
                    case Op.U64Max: SetGpr(ins.Rd, unchecked((long)Math.Max((ulong)GetGpr(ins.Rs1), (ulong)GetGpr(ins.Rs2)))); break;

                    case Op.I64AddImm: SetGpr(ins.Rd, unchecked(GetGpr(ins.Rs1) + ins.Imm)); break;
                    case Op.I64SubImm: SetGpr(ins.Rd, unchecked(GetGpr(ins.Rs1) - ins.Imm)); break;
                    case Op.I64MulImm: SetGpr(ins.Rd, unchecked(GetGpr(ins.Rs1) * ins.Imm)); break;
                    case Op.I64AndImm: SetGpr(ins.Rd, GetGpr(ins.Rs1) & ins.Imm); break;
                    case Op.I64OrImm: SetGpr(ins.Rd, GetGpr(ins.Rs1) | ins.Imm); break;
                    case Op.I64XorImm: SetGpr(ins.Rd, GetGpr(ins.Rs1) ^ ins.Imm); break;
                    case Op.I64ShlImm: SetGpr(ins.Rd, GetGpr(ins.Rs1) << ((int)ins.Imm & 63)); break;
                    case Op.I64ShrImm: SetGpr(ins.Rd, GetGpr(ins.Rs1) >> ((int)ins.Imm & 63)); break;
                    case Op.U64ShrImm: SetGpr(ins.Rd, unchecked((long)((ulong)GetGpr(ins.Rs1) >> ((int)ins.Imm & 63)))); break;
                    case Op.I64EqImm: SetBool(ins.Rd, GetGpr(ins.Rs1) == ins.Imm); break;
                    case Op.I64NeImm: SetBool(ins.Rd, GetGpr(ins.Rs1) != ins.Imm); break;
                    case Op.I64LtImm: SetBool(ins.Rd, GetGpr(ins.Rs1) < ins.Imm); break;
                    case Op.I64LeImm: SetBool(ins.Rd, GetGpr(ins.Rs1) <= ins.Imm); break;
                    case Op.I64GtImm: SetBool(ins.Rd, GetGpr(ins.Rs1) > ins.Imm); break;
                    case Op.I64GeImm: SetBool(ins.Rd, GetGpr(ins.Rs1) >= ins.Imm); break;
                    case Op.U64LtImm: SetBool(ins.Rd, (ulong)GetGpr(ins.Rs1) < (ulong)ins.Imm); break;

                    case Op.F32Add: SetF32(ins.Rd, F32(ins.Rs1) + F32(ins.Rs2)); break;
                    case Op.F32Sub: SetF32(ins.Rd, F32(ins.Rs1) - F32(ins.Rs2)); break;
                    case Op.F32Mul: SetF32(ins.Rd, F32(ins.Rs1) * F32(ins.Rs2)); break;
                    case Op.F32Div: SetF32(ins.Rd, F32(ins.Rs1) / F32(ins.Rs2)); break;
                    case Op.F32Rem: SetF32(ins.Rd, F32(ins.Rs1) % F32(ins.Rs2)); break;
                    case Op.F32Neg: SetF32(ins.Rd, -F32(ins.Rs1)); break;
                    case Op.F32Abs: SetF32(ins.Rd, MathF.Abs(F32(ins.Rs1))); break;
                    case Op.F32Eq: SetBool(ins.Rd, F32(ins.Rs1) == F32(ins.Rs2)); break;
                    case Op.F32Ne: SetBool(ins.Rd, F32(ins.Rs1) != F32(ins.Rs2)); break;
                    case Op.F32Lt: SetBool(ins.Rd, F32(ins.Rs1) < F32(ins.Rs2)); break;
                    case Op.F32Le: SetBool(ins.Rd, F32(ins.Rs1) <= F32(ins.Rs2)); break;
                    case Op.F32Gt: SetBool(ins.Rd, F32(ins.Rs1) > F32(ins.Rs2)); break;
                    case Op.F32Ge: SetBool(ins.Rd, F32(ins.Rs1) >= F32(ins.Rs2)); break;
                    case Op.F32LtUn: SetBool(ins.Rd, !(F32(ins.Rs1) >= F32(ins.Rs2))); break;
                    case Op.F32GtUn: SetBool(ins.Rd, !(F32(ins.Rs1) <= F32(ins.Rs2))); break;
                    case Op.F32Min: SetF32(ins.Rd, MathF.Min(F32(ins.Rs1), F32(ins.Rs2))); break;
                    case Op.F32Max: SetF32(ins.Rd, MathF.Max(F32(ins.Rs1), F32(ins.Rs2))); break;
                    case Op.F32IsNaN: SetBool(ins.Rd, float.IsNaN(F32(ins.Rs1))); break;
                    case Op.F32IsFinite: SetBool(ins.Rd, !float.IsNaN(F32(ins.Rs1)) && !float.IsInfinity(F32(ins.Rs1))); break;
                    case Op.F64Add: SetF64(ins.Rd, F64(ins.Rs1) + F64(ins.Rs2)); break;
                    case Op.F64Sub: SetF64(ins.Rd, F64(ins.Rs1) - F64(ins.Rs2)); break;
                    case Op.F64Mul: SetF64(ins.Rd, F64(ins.Rs1) * F64(ins.Rs2)); break;
                    case Op.F64Div: SetF64(ins.Rd, F64(ins.Rs1) / F64(ins.Rs2)); break;
                    case Op.F64Rem: SetF64(ins.Rd, F64(ins.Rs1) % F64(ins.Rs2)); break;
                    case Op.F64Neg: SetF64(ins.Rd, -F64(ins.Rs1)); break;
                    case Op.F64Abs: SetF64(ins.Rd, Math.Abs(F64(ins.Rs1))); break;
                    case Op.F64Eq: SetBool(ins.Rd, F64(ins.Rs1) == F64(ins.Rs2)); break;
                    case Op.F64Ne: SetBool(ins.Rd, F64(ins.Rs1) != F64(ins.Rs2)); break;
                    case Op.F64Lt: SetBool(ins.Rd, F64(ins.Rs1) < F64(ins.Rs2)); break;
                    case Op.F64Le: SetBool(ins.Rd, F64(ins.Rs1) <= F64(ins.Rs2)); break;
                    case Op.F64Gt: SetBool(ins.Rd, F64(ins.Rs1) > F64(ins.Rs2)); break;
                    case Op.F64Ge: SetBool(ins.Rd, F64(ins.Rs1) >= F64(ins.Rs2)); break;
                    case Op.F64LtUn: SetBool(ins.Rd, !(F64(ins.Rs1) >= F64(ins.Rs2))); break;
                    case Op.F64GtUn: SetBool(ins.Rd, !(F64(ins.Rs1) <= F64(ins.Rs2))); break;
                    case Op.F64Min: SetF64(ins.Rd, Math.Min(F64(ins.Rs1), F64(ins.Rs2))); break;
                    case Op.F64Max: SetF64(ins.Rd, Math.Max(F64(ins.Rs1), F64(ins.Rs2))); break;
                    case Op.F64IsNaN: SetBool(ins.Rd, double.IsNaN(F64(ins.Rs1))); break;
                    case Op.F64IsFinite: SetBool(ins.Rd, !double.IsNaN(F64(ins.Rs1)) && !double.IsInfinity(F64(ins.Rs1))); break;

                    case Op.I32ToI64: SetGpr(ins.Rd, (int)GetGpr(ins.Rs1)); break;
                    case Op.U32ToI64: SetGpr(ins.Rd, (uint)GetGpr(ins.Rs1)); break;
                    case Op.I64ToI32: SetI32(ins.Rd, unchecked((int)GetGpr(ins.Rs1))); break;
                    case Op.I64ToI32Ovf: ConvertI64ToI32Ovf(ins.Rd, GetGpr(ins.Rs1), executingPc); break;
                    case Op.U64ToI32Ovf: ConvertU64ToI32Ovf(ins.Rd, (ulong)GetGpr(ins.Rs1), executingPc); break;
                    case Op.I64ToU32Ovf: ConvertI64ToU32Ovf(ins.Rd, GetGpr(ins.Rs1), executingPc); break;
                    case Op.U64ToU32Ovf: ConvertU64ToU32Ovf(ins.Rd, (ulong)GetGpr(ins.Rs1), executingPc); break;
                    case Op.I32ToF32: SetF32(ins.Rd, (int)GetGpr(ins.Rs1)); break;
                    case Op.I32ToF64: SetF64(ins.Rd, (int)GetGpr(ins.Rs1)); break;
                    case Op.U32ToF32: SetF32(ins.Rd, (uint)GetGpr(ins.Rs1)); break;
                    case Op.U32ToF64: SetF64(ins.Rd, (uint)GetGpr(ins.Rs1)); break;
                    case Op.I64ToF32: SetF32(ins.Rd, GetGpr(ins.Rs1)); break;
                    case Op.I64ToF64: SetF64(ins.Rd, GetGpr(ins.Rs1)); break;
                    case Op.U64ToF32: SetF32(ins.Rd, (ulong)GetGpr(ins.Rs1)); break;
                    case Op.U64ToF64: SetF64(ins.Rd, (ulong)GetGpr(ins.Rs1)); break;
                    case Op.F32ToF64: SetF64(ins.Rd, F32(ins.Rs1)); break;
                    case Op.F64ToF32: SetF32(ins.Rd, (float)F64(ins.Rs1)); break;
                    case Op.F32ToI32: SetI32(ins.Rd, unchecked((int)F32(ins.Rs1))); break;
                    case Op.F32ToI64: SetGpr(ins.Rd, unchecked((long)F32(ins.Rs1))); break;
                    case Op.F64ToI32: SetI32(ins.Rd, unchecked((int)F64(ins.Rs1))); break;
                    case Op.F64ToI64: SetGpr(ins.Rd, unchecked((long)F64(ins.Rs1))); break;
                    case Op.F32ToI32Ovf: ConvertF32ToI32Ovf(ins.Rd, F32(ins.Rs1), executingPc); break;
                    case Op.F32ToI64Ovf: ConvertF32ToI64Ovf(ins.Rd, F32(ins.Rs1), executingPc); break;
                    case Op.F64ToI32Ovf: ConvertF64ToI32Ovf(ins.Rd, F64(ins.Rs1), executingPc); break;
                    case Op.F64ToI64Ovf: ConvertF64ToI64Ovf(ins.Rd, F64(ins.Rs1), executingPc); break;
                    case Op.F32ToU32Ovf: ConvertF64ToU32Ovf(ins.Rd, F32(ins.Rs1), executingPc); break;
                    case Op.F32ToU64Ovf: ConvertF64ToU64Ovf(ins.Rd, F32(ins.Rs1), executingPc); break;
                    case Op.F64ToU32Ovf: ConvertF64ToU32Ovf(ins.Rd, F64(ins.Rs1), executingPc); break;
                    case Op.F64ToU64Ovf: ConvertF64ToU64Ovf(ins.Rd, F64(ins.Rs1), executingPc); break;
                    case Op.F32ToU32: SetI32(ins.Rd, unchecked((int)(uint)F32(ins.Rs1))); break;
                    case Op.F32ToU64: SetGpr(ins.Rd, unchecked((long)(ulong)F32(ins.Rs1))); break;
                    case Op.F64ToU32: SetI32(ins.Rd, unchecked((int)(uint)F64(ins.Rs1))); break;
                    case Op.F64ToU64: SetGpr(ins.Rd, unchecked((long)(ulong)F64(ins.Rs1))); break;
                    case Op.BitcastI32F32: SetFpr(ins.Rd, (uint)(int)GetGpr(ins.Rs1)); break;
                    case Op.BitcastF32I32: SetI32(ins.Rd, unchecked((int)(uint)GetFpr(ins.Rs1))); break;
                    case Op.BitcastI64F64: SetFpr(ins.Rd, GetGpr(ins.Rs1)); break;
                    case Op.BitcastF64I64: SetGpr(ins.Rd, GetFpr(ins.Rs1)); break;
                    case Op.SignExtendI8ToI32: SetI32(ins.Rd, (sbyte)(int)GetGpr(ins.Rs1)); break;
                    case Op.SignExtendI16ToI32: SetI32(ins.Rd, (short)(int)GetGpr(ins.Rs1)); break;
                    case Op.ZeroExtendI8ToI32: SetI32(ins.Rd, (byte)(int)GetGpr(ins.Rs1)); break;
                    case Op.ZeroExtendI16ToI32: SetI32(ins.Rd, (ushort)(int)GetGpr(ins.Rs1)); break;
                    case Op.TruncI32ToI8: SetI32(ins.Rd, (byte)(int)GetGpr(ins.Rs1)); break;
                    case Op.TruncI32ToI16: SetI32(ins.Rd, (ushort)(int)GetGpr(ins.Rs1)); break;
                    case Op.I32ToI8Ovf: ConvertI32ToI8Ovf(ins.Rd, (int)GetGpr(ins.Rs1), executingPc); break;
                    case Op.U32ToI8Ovf: ConvertU32ToI8Ovf(ins.Rd, (uint)GetGpr(ins.Rs1), executingPc); break;
                    case Op.I32ToU8Ovf: ConvertI32ToU8Ovf(ins.Rd, (int)GetGpr(ins.Rs1), executingPc); break;
                    case Op.U32ToU8Ovf: ConvertU32ToU8Ovf(ins.Rd, (uint)GetGpr(ins.Rs1), executingPc); break;
                    case Op.I32ToI16Ovf: ConvertI32ToI16Ovf(ins.Rd, (int)GetGpr(ins.Rs1), executingPc); break;
                    case Op.U32ToI16Ovf: ConvertU32ToI16Ovf(ins.Rd, (uint)GetGpr(ins.Rs1), executingPc); break;
                    case Op.I32ToU16Ovf: ConvertI32ToU16Ovf(ins.Rd, (int)GetGpr(ins.Rs1), executingPc); break;
                    case Op.U32ToU16Ovf: ConvertU32ToU16Ovf(ins.Rd, (uint)GetGpr(ins.Rs1), executingPc); break;

                    case Op.LdI1: SetI32(ins.Rd, (sbyte)ReadU8(EA(ins))); break;
                    case Op.LdU1: SetI32(ins.Rd, ReadU8(EA(ins))); break;
                    case Op.LdI2: SetI32(ins.Rd, (short)ReadU16(EA(ins))); break;
                    case Op.LdU2: SetI32(ins.Rd, ReadU16(EA(ins))); break;
                    case Op.LdI4: SetI32(ins.Rd, ReadI32(EA(ins))); break;
                    case Op.LdU4: SetGpr(ins.Rd, (uint)ReadI32(EA(ins))); break;
                    case Op.LdI8: SetGpr(ins.Rd, ReadI64(EA(ins))); break;
                    case Op.LdN: SetGpr(ins.Rd, ReadNative(EA(ins))); break;
                    case Op.LdF32: SetFpr(ins.Rd, (uint)ReadI32(EA(ins))); break;
                    case Op.LdF64: SetFpr(ins.Rd, ReadI64(EA(ins))); break;
                    case Op.LdRef:
                    case Op.LdPtr:
                        SetGpr(ins.Rd, ReadNative(EA(ins)));
                        break;
                    case Op.LdAddr:
                        SetGpr(ins.Rd, EA(ins));
                        break;
                    case Op.LdObj:
                        throw new InvalidOperationException("LdObj requires a type/size-carrying opcode");
                    case Op.StI1: WriteU8(EA(ins), unchecked((byte)GetGpr(ins.Rd))); break;
                    case Op.StI2: WriteU16(EA(ins), unchecked((ushort)GetGpr(ins.Rd))); break;
                    case Op.StI4: WriteI32(EA(ins), (int)GetGpr(ins.Rd)); break;
                    case Op.StI8: WriteI64(EA(ins), GetGpr(ins.Rd)); break;
                    case Op.StN:
                    case Op.StRef:
                    case Op.StPtr:
                        WriteNative(EA(ins), GetGpr(ins.Rd));
                        break;
                    case Op.StF32: WriteI32(EA(ins), unchecked((int)(uint)GetFpr(ins.Rd))); break;
                    case Op.StF64: WriteI64(EA(ins), GetFpr(ins.Rd)); break;
                    case Op.StObj:
                        throw new InvalidOperationException("StObj requires a type/size-carrying opcode");
                    case Op.CpBlk:
                        {
                            if (!TryGetAddress(ins.Rd, executingPc, out int dst) || !TryGetAddress(ins.Rs1, executingPc, out int src))
                                break;
                            CopyBlock(dst, src, checked((int)ins.Imm));
                        }
                        break;
                    case Op.InitBlk:
                        {
                            if (!TryGetAddress(ins.Rd, executingPc, out int dst))
                                break;
                            int size = checked((int)ins.Imm);
                            if (size < 0) throw new ArgumentOutOfRangeException(nameof(size));
                            CheckIndirectAccess(dst, size, true);
                            _mem.AsSpan(dst, size).Fill(checked((byte)GetGpr(ins.Rs1)));
                        }
                        break;
                    case Op.CpObj:
                        {
                            if (!TryGetAddress(ins.Rd, executingPc, out int dst) || !TryGetAddress(ins.Rs1, executingPc, out int src))
                                break;
                            CopyTypedObject(dst, src, TypeLayout(ins.Imm));
                        }
                        break;
                    case Op.NullCheck:
                        {
                            long objRef = GetGpr(ins.Rs1);
                            if (objRef == 0)
                            {
                                ThrowNullReference(executingPc);
                                break;
                            }
                            SetGpr(ins.Rd, objRef);
                            break;
                        }
                    case Op.BoundsCheck:
                        if (!BoundsCheck((int)GetGpr(ins.Rs1), (int)GetGpr(ins.Rs2), executingPc))
                            break;
                        break;
                    case Op.WriteBarrier:
                        break;
                    case Op.LdFldAddr:
                        {
                            if (!TryGetInstanceFieldAddress(ins, GetGpr(ins.Rs1), writable: false, executingPc, out int abs))
                                break;
                            SetGpr(ins.Rd, abs);
                        }
                        break;
                    case Op.LdFldI1: LoadFieldInt(ins, 1, signed: true, executingPc); break;
                    case Op.LdFldU1: LoadFieldInt(ins, 1, signed: false, executingPc); break;
                    case Op.LdFldI2: LoadFieldInt(ins, 2, signed: true, executingPc); break;
                    case Op.LdFldU2: LoadFieldInt(ins, 2, signed: false, executingPc); break;
                    case Op.LdFldI4:
                        {
                            if (!TryGetInstanceFieldAddress(ins, GetGpr(ins.Rs1), false, executingPc, out int abs))
                                break;
                            SetI32(ins.Rd, ReadI32Unchecked(abs));
                        }
                        break;
                    case Op.LdFldU4:
                        {
                            if (!TryGetInstanceFieldAddress(ins, GetGpr(ins.Rs1), false, executingPc, out int abs))
                                break;
                            SetGpr(ins.Rd, (uint)ReadI32Unchecked(abs));
                        }
                        break;
                    case Op.LdFldI8:
                    case Op.LdFldN:
                    case Op.LdFldRef:
                    case Op.LdFldPtr:
                        {
                            if (!TryGetInstanceFieldAddress(ins, GetGpr(ins.Rs1), false, executingPc, out int abs))
                                break;
                            SetGpr(ins.Rd, ins.Op == Op.LdFldI8 ? ReadI64Unchecked(abs) : ReadNativeUnchecked(abs));
                        }
                        break;
                    case Op.LdFldF32:
                        {
                            if (!TryGetInstanceFieldAddress(ins, GetGpr(ins.Rs1), false, executingPc, out int abs))
                                break;
                            SetFpr(ins.Rd, (uint)ReadI32Unchecked(abs));
                        }
                        break;
                    case Op.LdFldF64:
                        {
                            if (!TryGetInstanceFieldAddress(ins, GetGpr(ins.Rs1), false, executingPc, out int abs))
                                break;
                            SetFpr(ins.Rd, ReadI64Unchecked(abs));
                        }
                        break;
                    case Op.LdFldObj:
                        {
                            if (!TryGetAddress(ins.Rd, executingPc, out int dst) ||
                                !TryGetInstanceFieldAddress(ins, GetGpr(ins.Rs1), false, executingPc, out int src))
                                break;
                            CopyBlock(dst, src, InstrDesc.FieldSize(ins.Imm));
                        }
                        break;
                    case Op.StFldI1:
                        {
                            if (!TryGetInstanceFieldAddress(ins, GetGpr(ins.Rs1), true, executingPc, out int abs))
                                break;
                            WriteU8Unchecked(abs, unchecked((byte)GetGpr(ins.Rd)));
                        }
                        break;
                    case Op.StFldI2:
                        {
                            if (!TryGetInstanceFieldAddress(ins, GetGpr(ins.Rs1), true, executingPc, out int abs))
                                break;
                            WriteU16Unchecked(abs, unchecked((ushort)GetGpr(ins.Rd)));
                        }
                        break;
                    case Op.StFldI4:
                        {
                            if (!TryGetInstanceFieldAddress(ins, GetGpr(ins.Rs1), true, executingPc, out int abs))
                                break;
                            WriteI32Unchecked(abs, unchecked((int)GetGpr(ins.Rd)));
                        }
                        break;
                    case Op.StFldI8:
                        {
                            if (!TryGetInstanceFieldAddress(ins, GetGpr(ins.Rs1), true, executingPc, out int abs))
                                break;
                            WriteI64Unchecked(abs, GetGpr(ins.Rd));
                        }
                        break;
                    case Op.StFldN:
                    case Op.StFldRef:
                    case Op.StFldPtr:
                        {
                            if (!TryGetInstanceFieldAddress(ins, GetGpr(ins.Rs1), true, executingPc, out int abs))
                                break;
                            WriteNativeUnchecked(abs, GetGpr(ins.Rd));
                        }
                        break;
                    case Op.StFldF32:
                        {
                            if (!TryGetInstanceFieldAddress(ins, GetGpr(ins.Rs1), true, executingPc, out int abs))
                                break;
                            WriteI32Unchecked(abs, unchecked((int)(uint)GetFpr(ins.Rd)));
                        }
                        break;
                    case Op.StFldF64:
                        {
                            if (!TryGetInstanceFieldAddress(ins, GetGpr(ins.Rs1), true, executingPc, out int abs))
                                break;
                            WriteI64Unchecked(abs, GetFpr(ins.Rd));
                        }
                        break;
                    case Op.StFldObj:
                        {
                            if (!TryGetInstanceFieldAddress(ins, GetGpr(ins.Rs1), true, executingPc, out int dst) ||
                                !TryGetAddress(ins.Rd, executingPc, out int src))
                                break;
                            CopyBlock(dst, src, InstrDesc.FieldSize(ins.Imm));
                        }
                        break;

                    case Op.LdLen:
                        if (!TryValidateArrayRefForExecution(GetGpr(ins.Rs1), executingPc, out int arrAbs))
                            break;
                        SetI32(ins.Rd, ReadI32Unchecked(arrAbs + ArrayLengthOffset));
                        break;
                    case Op.LdArrayDataAddr:
                        if (!TryValidateArrayRefForExecution(GetGpr(ins.Rs1), executingPc, out int dataArrAbs))
                            break;
                        SetGpr(ins.Rd, dataArrAbs + GetArrayDataOffset(dataArrAbs));
                        break;
                    case Op.LdElemAddr:
                        {
                            TypeLayoutRecord elem = TypeLayout(ins.Imm);
                            if (!TryGetArrayElementAddress(ins, elem, executingPc, out int abs))
                                break;
                            if (elem.IsReferenceType && !CheckExactArrayElementType(GetGpr(ins.Rs1), elem, executingPc))
                                break;
                            SetGpr(ins.Rd, abs);
                        }
                        break;
                    case Op.LdElemI1: LoadElemInt(ins, 1, true, executingPc); break;
                    case Op.LdElemU1: LoadElemInt(ins, 1, false, executingPc); break;
                    case Op.LdElemI2: LoadElemInt(ins, 2, true, executingPc); break;
                    case Op.LdElemU2: LoadElemInt(ins, 2, false, executingPc); break;
                    case Op.LdElemI4:
                        {
                            if (!TryArrayEA(ins, executingPc, out int abs))
                                break;
                            SetI32(ins.Rd, ReadI32Unchecked(abs));
                        }
                        break;
                    case Op.LdElemU4:
                        {
                            if (!TryArrayEA(ins, executingPc, out int abs))
                                break;
                            SetGpr(ins.Rd, (uint)ReadI32Unchecked(abs));
                        }
                        break;
                    case Op.LdElemI8:
                    case Op.LdElemN:
                    case Op.LdElemRef:
                    case Op.LdElemPtr:
                        {
                            var type = TypeLayout(ins.Imm);
                            if (!TryGetArrayElementAddress(ins, type, executingPc, out int abs))
                                break;
                            SetGpr(ins.Rd,
                                type.IsReferenceType || type.IsPointerLike || type.IsNativeInt
                                    ? ReadNativeUnchecked(abs)
                                    : ReadI64Unchecked(abs));
                        }
                        break;
                    case Op.LdElemF32:
                        {
                            if (!TryArrayEA(ins, executingPc, out int abs))
                                break;
                            SetFpr(ins.Rd, (uint)ReadI32Unchecked(abs));
                        }
                        break;
                    case Op.LdElemF64:
                        {
                            if (!TryArrayEA(ins, executingPc, out int abs))
                                break;
                            SetFpr(ins.Rd, ReadI64Unchecked(abs));
                        }
                        break;
                    case Op.LdElemObj:
                        {
                            TypeLayoutRecord elem = TypeLayout(ins.Imm);
                            if (!TryGetAddress(ins.Rd, executingPc, out int dst) || !TryGetArrayElementAddress(ins, elem, executingPc, out int src))
                                break;
                            CopyTypedObject(dst, src, elem);
                        }
                        break;
                    case Op.StElemI1:
                        {
                            TypeLayoutRecord elem = TypeLayout(ins.Imm);
                            if (!TryGetArrayElementAddress(ins, elem, executingPc, out int abs))
                                break;
                            CheckWritableRange(abs, elem.Size);
                            WriteU8Unchecked(abs, unchecked((byte)GetGpr(ins.Rd)));
                        }
                        break;
                    case Op.StElemI2:
                        {
                            TypeLayoutRecord elem = TypeLayout(ins.Imm);
                            if (!TryGetArrayElementAddress(ins, elem, executingPc, out int abs))
                                break;
                            CheckWritableRange(abs, elem.Size);
                            WriteU16Unchecked(abs, unchecked((ushort)GetGpr(ins.Rd)));
                        }
                        break;
                    case Op.StElemI4:
                        {
                            TypeLayoutRecord elem = TypeLayout(ins.Imm);
                            if (!TryGetArrayElementAddress(ins, elem, executingPc, out int abs))
                                break;
                            CheckWritableRange(abs, elem.Size);
                            WriteI32Unchecked(abs, unchecked((int)GetGpr(ins.Rd)));
                        }
                        break;
                    case Op.StElemI8:
                        {
                            TypeLayoutRecord elem = TypeLayout(ins.Imm);
                            if (!TryGetArrayElementAddress(ins, elem, executingPc, out int abs))
                                break;
                            CheckWritableRange(abs, elem.Size);
                            WriteI64Unchecked(abs, GetGpr(ins.Rd));
                        }
                        break;
                    case Op.StElemN:
                    case Op.StElemPtr:
                        {
                            TypeLayoutRecord elem = TypeLayout(ins.Imm);
                            if (!TryGetArrayElementAddress(ins, elem, executingPc, out int abs))
                                break;
                            CheckWritableRange(abs, elem.Size);
                            WriteNativeUnchecked(abs, GetGpr(ins.Rd));
                        }
                        break;
                    case Op.StElemRef:
                        {
                            TypeLayoutRecord elem = TypeLayout(ins.Imm);
                            if (!TryGetArrayElementAddress(ins, elem, executingPc, out int abs))
                                break;
                            long value = GetGpr(ins.Rd);
                            if (value != 0 && !CheckArrayStoreType(GetGpr(ins.Rs1), value, executingPc))
                                break;
                            CheckWritableRange(abs, elem.Size);
                            WriteNativeUnchecked(abs, value);
                        }
                        break;
                    case Op.StElemF32:
                        {
                            TypeLayoutRecord elem = TypeLayout(ins.Imm);
                            if (!TryGetArrayElementAddress(ins, elem, executingPc, out int abs))
                                break;
                            CheckWritableRange(abs, elem.Size);
                            WriteI32Unchecked(abs, unchecked((int)(uint)GetFpr(ins.Rd)));
                        }
                        break;
                    case Op.StElemF64:
                        {
                            TypeLayoutRecord elem = TypeLayout(ins.Imm);
                            if (!TryGetArrayElementAddress(ins, elem, executingPc, out int abs))
                                break;
                            CheckWritableRange(abs, elem.Size);
                            WriteI64Unchecked(abs, GetFpr(ins.Rd));
                        }
                        break;
                    case Op.StElemObj:
                        {
                            TypeLayoutRecord elem = TypeLayout(ins.Imm);
                            if (!TryGetArrayElementAddress(ins, elem, executingPc, out int abs))
                                break;
                            CheckWritableRange(abs, elem.Size);
                            if (!TryGetAddress(ins.Rd, executingPc, out int src))
                                break;
                            CopyBlock(abs, src, elem.Size);
                        }
                        break;

                    case Op.AllocObj:
                        SetGpr(ins.Rd, AllocObject(TypeLayout(ins.Imm)));
                        break;
                    case Op.NewDelegate:
                        SetGpr(ins.Rd, AllocDelegateFromDescriptor(ins.Imm, 0));
                        break;
                    case Op.NewDelegateClosed:
                        if (GetGpr(ins.Rs1) == 0)
                        {
                            ThrowNullReference(executingPc);
                            break;
                        }

                        SetGpr(ins.Rd, AllocDelegateFromDescriptor(ins.Imm, GetGpr(ins.Rs1)));
                        break;
                    case Op.DelegateCombine:
                        if (DelegateTypesMatch(GetGpr(ins.Rs1), GetGpr(ins.Rs2), executingPc))
                            SetGpr(ins.Rd, ExecDelegateCombine(GetGpr(ins.Rs1), GetGpr(ins.Rs2)));
                        break;
                    case Op.DelegateRemove:
                        if (DelegateTypesMatch(GetGpr(ins.Rs1), GetGpr(ins.Rs2), executingPc))
                            SetGpr(ins.Rd, ExecDelegateRemove(GetGpr(ins.Rs1), GetGpr(ins.Rs2)));
                        break;
                    case Op.NewArr:
                    case Op.NewSZArray:
                        {
                            int length = (int)GetGpr(ins.Rs1);
                            if (length < 0)
                            {
                                ThrowOverflow(executingPc);
                                break;
                            }
                            SetGpr(ins.Rd, AllocArray(TypeLayout(ins.Imm), length));
                        }
                        break;
                    case Op.FastAllocateString:
                        SetGpr(ins.Rd, AllocStringUninitialized((int)GetGpr(ins.Rs1)));
                        break;
                    case Op.Box:
                        SetGpr(ins.Rd, BoxValue(TypeLayout(ins.Imm), ins.Rs1, fromAddress: false));
                        break;
                    case Op.BoxAddr:
                        SetGpr(ins.Rd, BoxValue(TypeLayout(ins.Imm), ins.Rs1, fromAddress: true));
                        break;
                    case Op.BoxSegments:
                        SetGpr(ins.Rd, BoxSegments(TypeLayout(ins.Imm), ins.Rs1, ins.Rs2, ins.Rs3));
                        break;
                    case Op.UnboxAddr:
                        {
                            if (!TryUnboxAddress(GetGpr(ins.Rs1), TypeLayout(ins.Imm), executingPc, out int addr))
                                break;
                            SetGpr(ins.Rd, addr);
                        }
                        break;
                    case Op.UnboxAny:
                        {
                            TypeLayoutRecord type = TypeLayout(ins.Imm);
                            if (!TryUnboxAddress(GetGpr(ins.Rs1), type, executingPc, out int addr))
                                break;
                            LoadTypedAddressToRegister(ins.Rd, addr, type);
                        }
                        break;
                    case Op.CastClass:
                        CastClass(ins.Rd, GetGpr(ins.Rs1), _rts.GetTypeById(checked((int)ins.Imm)), executingPc);
                        break;
                    case Op.IsInst:
                        SetGpr(ins.Rd, IsInst(GetGpr(ins.Rs1), _rts.GetTypeById(checked((int)ins.Imm))));
                        break;
                    case Op.SizeOf:
                        SetI32(ins.Rd, TypeLayout(ins.Imm).Size);
                        break;
                    case Op.InitObj:
                        {
                            if (!TryGetAddress(ins.Rd, executingPc, out int abs))
                                break;
                            int size = TypeLayout(ins.Imm).Size;
                            CheckIndirectAccess(abs, size, true);
                            _mem.AsSpan(abs, size).Clear();
                        }
                        break;
                    case Op.DefaultValue:
                        {
                            if (MachineRegisters.GetClass((MachineRegister)ins.Rd) == RegisterClass.Float)
                            {
                                SetFpr(ins.Rd, 0);
                                break;
                            }
                            SetGpr(ins.Rd, 0);
                        }
                        break;
                    case Op.RefEq:
                        SetBool(ins.Rd, GetGpr(ins.Rs1) == GetGpr(ins.Rs2));
                        break;
                    case Op.RefNe:
                        SetBool(ins.Rd, GetGpr(ins.Rs1) != GetGpr(ins.Rs2));
                        break;
                    case Op.RuntimeTypeEquals:
                        {
                            long left = GetGpr(ins.Rs1);
                            long right = GetGpr(ins.Rs2);
                            SetBool(ins.Rd, left != 0 && right != 0 && GetObjectRuntimeTypeId(left) == GetObjectRuntimeTypeId(right));
                            break;
                        }
                    case Op.LdVTableEntry:
                        {
                            long receiver = GetGpr(ins.Rs1);
                            if (receiver == 0 && (((InstructionFlags)ins.Aux) & InstructionFlags.NoNullCheck) == 0)
                            {
                                ThrowNullReference(executingPc);
                                break;
                            }
                            SetGpr(ins.Rd, LoadVTableEntry(receiver, checked((int)ins.Imm)));
                        }
                        break;
                    case Op.Call:
                        {
                            int targetEntryPc = checked((int)ins.Imm);

                            if (!_image.MethodIndexByEntryPc.TryGetValue(targetEntryPc, out int targetMethodIndex))
                                throw new InvalidOperationException($"Invalid direct call target PC {targetEntryPc}");
                            if (TryInvokeManagedHostOverride(targetMethodIndex, (CallFlags)ins.Aux, ct))
                                break;
                            if (_frameCount >= MaxCallFramesHard)
                                throw new InvalidOperationException("Register VM call stack limit exceeded.");
                            if (_frameCount >= limits.MaxCallDepth)
                                throw new InvalidOperationException("Configured call depth limit exceeded.");

                            EnterManagedFrame(targetMethodIndex, _pc, (CallFlags)ins.Aux);
                        }
                        break;
                    case Op.CallInternal:
                        {
                            RuntimeMethod target = _rts.GetMethodById(checked((int)ins.Imm));
                            if (!target.HasInternalCall && !RuntimeIntrinsics.TryResolve(target, _rts.Target, out _))
                                throw new InvalidOperationException($"CallInternal target method M{checked((int)ins.Imm)} is not marked InternalCall.");

                            CallFlags previousActiveCallFlags = _activeCallFlags;
                            RuntimeMethod? previousActiveCallTargetMethod = _activeCallTargetMethod;
                            _activeCallFlags = (CallFlags)ins.Aux | CallFlags.InternalCall;
                            _activeCallTargetMethod = target;
                            try
                            {
                                if (!PrepareValueTypeThisForInternalCall(target, executingPc))
                                    break;

                                if (TryInvokeHostOverride(target, ct))
                                    break;
                                if (!TryInvokeIntrinsic(target, ct))
                                    throw new MissingMethodException($"InternalCall implementation is missing: {FormatMethodName(target)}");
                            }
                            finally
                            {
                                _activeCallFlags = previousActiveCallFlags;
                                _activeCallTargetMethod = previousActiveCallTargetMethod;
                            }
                        }
                        break;
                    case Op.CallIndirect:
                        {
                            int targetEntryPc = checked((int)GetGpr(ins.Rs1));

                            if (targetEntryPc == 0)
                            {
                                ThrowNullReference(executingPc);
                                break;
                            }
                            if (!_image.MethodIndexByEntryPc.TryGetValue(targetEntryPc, out int targetMethodIndex))
                                throw new MissingMethodException($"Indirect register call target PC is absent from register image: {targetEntryPc}");
                            if (TryInvokeManagedHostOverride(targetMethodIndex, (CallFlags)ins.Aux, ct))
                                break;
                            if (_frameCount >= MaxCallFramesHard)
                                throw new InvalidOperationException("Register VM call stack limit exceeded.");
                            if (_frameCount >= limits.MaxCallDepth)
                                throw new InvalidOperationException("Configured call depth limit exceeded.");

                            EnterManagedFrame(targetMethodIndex, _pc, (CallFlags)ins.Aux);
                        }
                        break;
                    case Op.GlobalData:
                        SetGpr(ins.Rd, _globalData[ins.Imm]);
                        if (ins.Rs1 != RegisterVmIsa.InvalidRegister)
                            SetI32(ins.Rs1, _initializedGlobalData.Add(ins.Imm) ? 0 : 1);
                        break;
                    case Op.StaticData:
                        SetGpr(ins.Rd, StaticData(executingPc, ins));
                        break;
                    case Op.StackAlloc:
                        if (ins.Rs1 == RegisterVmIsa.InvalidRegister)
                            SetGpr(ins.Rd, StackAllocConstant(ins.Imm));
                        else
                            SetGpr(ins.Rd, StackAlloc((int)GetGpr(ins.Rs1), checked((int)ins.Imm)));
                        break;
                    case Op.PtrAddI32:
                    case Op.ByRefAddI32:
                        PtrAddI32(ins.Rd, GetGpr(ins.Rs1), (int)GetGpr(ins.Rs2), ins.Imm, executingPc);
                        break;
                    case Op.PtrAddI64:
                    case Op.ByRefAddI64:
                        PtrAddI64(ins.Rd, GetGpr(ins.Rs1), GetGpr(ins.Rs2), ins.Imm, executingPc);
                        break;
                    case Op.PtrSub:
                        SubOvfI64(ins.Rd, GetGpr(ins.Rs1), GetGpr(ins.Rs2), executingPc);
                        break;
                    case Op.PtrDiff:
                        SetGpr(ins.Rd, (GetGpr(ins.Rs1) - GetGpr(ins.Rs2)) / Math.Max(1, ins.Imm));
                        break;
                    case Op.ByRefToPtr:
                    case Op.PtrToByRef:
                        SetGpr(ins.Rd, GetGpr(ins.Rs1));
                        break;
                    default: throw new NotSupportedException($"Unsupported register VM opcode {ins.Op} at PC {executingPc}");
                }
            }
        }



        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int TopFrameOffset()
        {
            if (_frameCount == 0) throw new InvalidOperationException("No current frame.");
            return _frameStackTop - ShadowFrameSize;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private RuntimeMethod MethodForIndex(int methodIndex)
        {
            MethodRecord method = _image.Methods[methodIndex];
            if (method.RuntimeMethodId < 0)
                throw new MissingMethodException($"Image method #{methodIndex} has no runtime method id.");
            return _rts.GetMethodById(method.RuntimeMethodId);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private RuntimeMethod CurrentFrameMethod()
            => MethodForIndex(ReadI32(TopFrameOffset() + ShadowFrameMethodIndex));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int TopReturnPc()
            => ReadI32(TopFrameOffset() + ShadowFrameReturnPc);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long TopCallerSp()
            => ReadI64(TopFrameOffset() + ShadowFrameCallerSp);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long TopCallerFp()
            => ReadI64(TopFrameOffset() + ShadowFrameCallerFp);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int TopPackedFlags()
            => ReadI32(TopFrameOffset() + ShadowFramePackedFlags);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetTopPackedFlags(int value)
            => WriteI32(TopFrameOffset() + ShadowFramePackedFlags, value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private CallFlags TopIncomingCallFlags()
            => (CallFlags)(TopPackedFlags() & ShadowFrameCallFlagsMask);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int MethodIndexForFrame(int frameOffset)
        {
            int methodIndex = ReadI32(frameOffset + ShadowFrameMethodIndex);
            if ((uint)methodIndex >= (uint)_image.Methods.Length)
                throw new InvalidOperationException($"Invalid shadow frame method index: {methodIndex}");
            return methodIndex;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long TopIncomingStackArgBase()
            => ReadI64(TopFrameOffset() + ShadowFrameIncomingStackArgBase);

        private CallFlags CurrentInvocationCallFlags()
        {
            if (_activeCallTargetMethod is not null)
                return _activeCallFlags;
            if (_frameCount == 0)
                return CallFlags.None;
            return TopIncomingCallFlags();
        }

        private bool IsReadingCurrentManagedInvocation(RuntimeMethod method)
        {
            if (_activeCallTargetMethod is not null || _frameCount == 0)
                return false;
            return CurrentFrameMethod().MethodId == method.MethodId;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long TopAllocaSp()
            => ReadI64(TopFrameOffset() + ShadowFrameAllocaSp);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetTopAllocaSp(long value)
            => WriteI64(TopFrameOffset() + ShadowFrameAllocaSp, value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long CurrentFrameStackLow()
        {
            long sp = X(MachineRegisters.StackPointer);
            if (_frameCount == 0) return sp;

            long allocaSp = TopAllocaSp();
            return allocaSp != 0 && allocaSp < sp ? allocaSp : sp;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ReturnPayloadKind ReturnPayloadFromContinuation(PendingContinuationKind kind)
            => kind switch
            {
                PendingContinuationKind.ReturnVoid => ReturnPayloadKind.None,
                PendingContinuationKind.ReturnInteger => ReturnPayloadKind.Integer,
                PendingContinuationKind.ReturnFloat => ReturnPayloadKind.Float,
                PendingContinuationKind.ReturnReference => ReturnPayloadKind.Reference,
                PendingContinuationKind.ReturnValueAddress => ReturnPayloadKind.ValueAddress,
                _ => throw new InvalidOperationException($"Continuation does not carry a return payload: {kind}"),
            };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static PendingContinuationKind ContinuationFromReturnPayload(ReturnPayloadKind payload)
            => payload switch
            {
                ReturnPayloadKind.None => PendingContinuationKind.ReturnVoid,
                ReturnPayloadKind.Integer => PendingContinuationKind.ReturnInteger,
                ReturnPayloadKind.Float => PendingContinuationKind.ReturnFloat,
                ReturnPayloadKind.Reference => PendingContinuationKind.ReturnReference,
                ReturnPayloadKind.ValueAddress => PendingContinuationKind.ReturnValueAddress,
                _ => throw new InvalidOperationException($"Invalid return payload kind: {payload}"),
            };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void PushFrame(
            int methodIndex,
            int returnPc,
            long callerSp,
            long callerFp,
            CallFlags incomingCallFlags,
            long incomingStackArgBase)
        {
            if ((uint)_frameCount >= (uint)MaxCallFramesHard)
                throw new InvalidOperationException("Register VM call stack limit exceeded.");
            if ((uint)methodIndex >= (uint)_image.Methods.Length)
                throw new InvalidOperationException($"Invalid method index for shadow frame: {methodIndex}");
            int frame = _frameStackTop;
            int newTop = checked(frame + ShadowFrameSize);
            if (newTop > (int)X(MachineRegisters.StackPointer))
                throw new StackOverflowException();

            Array.Clear(_mem, frame, ShadowFrameSize);
            WriteI32(frame + ShadowFrameMethodIndex, methodIndex);
            WriteI32(frame + ShadowFrameReturnPc, returnPc);
            WriteI64(frame + ShadowFrameCallerSp, callerSp);
            WriteI64(frame + ShadowFrameCallerFp, callerFp);
            WriteI64(frame + ShadowFrameCallerGp, X(MachineRegisters.GlobalPointer));
            WriteI32(frame + ShadowFramePackedFlags, (int)incomingCallFlags & ShadowFrameCallFlagsMask);
            WriteI64(frame + ShadowFrameIncomingStackArgBase, incomingStackArgBase);
            WriteI32(frame + ShadowFrameRegisterSnapshotIndex, -1);
            WriteI32(frame + ShadowFrameSafePointPc, -1);
            _frameStackTop = newTop;
            if (newTop > _frameStackPeakTop) _frameStackPeakTop = newTop;
            _frameCount++;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void PopFrame()
        {
            if (_frameCount == 0) throw new InvalidOperationException("No current frame.");
            _frameStackTop -= ShadowFrameSize;
            X(MachineRegisters.GlobalPointer, ReadI64(_frameStackTop + ShadowFrameCallerGp));
            Array.Clear(_mem, _frameStackTop, ShadowFrameSize);
            _frameCount--;
            if (_activeHandlers.Count != 0)
                DropHandlersOfPoppedFrames();
        }

        private void DropHandlersOfPoppedFrames()
        {
            int count = _activeHandlers.Count;
            while (count != 0 && _activeHandlers[count - 1].Frame >= _frameStackTop)
                count--;
            _activeHandlers.RemoveRange(count, _activeHandlers.Count - count);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int TopRegisterSnapshotIndex()
            => ReadI32(TopFrameOffset() + ShadowFrameRegisterSnapshotIndex);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetTopRegisterSnapshotIndex(int value)
            => WriteI32(TopFrameOffset() + ShadowFrameRegisterSnapshotIndex, value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int FrameSafePointPc(int frameOffset)
            => ReadI32(frameOffset + ShadowFrameSafePointPc);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetFrameSafePointPc(int frameOffset, int pc)
            => WriteI32(frameOffset + ShadowFrameSafePointPc, pc);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void StoreCurrentFrameSafePoint(int pc)
        {
            if (_frameCount != 0)
                SetFrameSafePointPc(TopFrameOffset(), pc);
        }

        private long FrameStackPointer(int frameOffset)
        {
            int top = TopFrameOffset();
            if (frameOffset == top)
                return X(MachineRegisters.StackPointer);

            int childFrame = checked(frameOffset + ShadowFrameSize);
            if (childFrame > top)
                throw new InvalidOperationException("Invalid shadow frame chain.");
            return ReadI64(childFrame + ShadowFrameCallerSp);
        }

        private long FramePointer(int frameOffset)
        {
            int top = TopFrameOffset();
            if (frameOffset == top)
                return X(MachineRegisters.FramePointer);

            int childFrame = checked(frameOffset + ShadowFrameSize);
            if (childFrame > top)
                throw new InvalidOperationException("Invalid shadow frame chain.");
            return ReadI64(childFrame + ShadowFrameCallerFp);
        }

        private long FrameIncomingArgumentBase(int frameOffset)
            => ReadI64(frameOffset + ShadowFrameIncomingStackArgBase);

        private RuntimeModule CurrentModule()
        {
            if (_frameCount == 0) throw new InvalidOperationException("No current frame.");
            return ModuleOf(CurrentFrameMethod());
        }

        private RuntimeModule ModuleOf(RuntimeMethod method)
        {
            if (method.BodyModule != null) return method.BodyModule;
            if (_modules.TryGetValue(method.DeclaringType.AssemblyName, out RuntimeModule? module)) return module;
            throw new InvalidOperationException($"Unable to resolve current runtime module for method M{method.MethodId}");
        }

        private void EnterManagedFrame(
            int targetMethodIndex,
            int returnPc,
            CallFlags incomingCallFlags)
        {
            long callerVisibleSp = X(MachineRegisters.StackPointer);
            long incomingStackArgBase = _currentMethodIndex >= 0 ? GetCurrentOutgoingArgumentBase() : 0;
            StoreCurrentFrameSafePoint(_currentSafePointPc);
            long callSp = CurrentFrameStackLow();
            X(MachineRegisters.StackPointer, callSp);

            PushFrame(
                targetMethodIndex,
                returnPc,
                callerVisibleSp,
                X(MachineRegisters.FramePointer),
                incomingCallFlags,
                incomingStackArgBase);

            _currentMethodIndex = targetMethodIndex;
            _pc = _image.Methods[targetMethodIndex].EntryPc;
            X(MachineRegisters.ReturnAddress, returnPc);
            X(MachineRegisters.ThreadPointer, incomingStackArgBase);
        }

        private bool PrepareValueTypeThisForInternalCall(RuntimeMethod method, int pc)
        {
            if (!method.HasThis || !method.DeclaringType.IsValueType)
                return true;

            long thisRef = ReadThisArgumentReference(method);
            if (thisRef == 0)
            {
                ThrowNullReference(pc);
                return false;
            }

            if (!TryGetObjectTypeIdFromExactRef(thisRef, out int actualTypeId))
                return true;
            if (actualTypeId != method.DeclaringType.TypeId)
                return true;

            SetThisArgumentReference(method, checked(thisRef + ObjectHeaderSize));
            return true;
        }

        private int AllocDelegateFromDescriptor(long descriptor, long targetRef)
        {
            int delegateTypeLayoutIndex = unchecked((int)((ulong)descriptor >> 32));
            int targetCodePointer = unchecked((int)(uint)descriptor);
            TypeLayoutRecord delegateLayout = TypeLayout(delegateTypeLayoutIndex);
            if (!delegateLayout.IsDelegateLike)
                throw new InvalidOperationException("NewDelegate expects a delegate layout.");

            EnsureDelegateLayout(delegateLayout);
            int obj;
            _hostRoots.Add(checked((int)targetRef));
            try
            {
                obj = AllocObject(delegateLayout);
                targetRef = _hostRoots[^1];
            }
            finally
            {
                _hostRoots.RemoveAt(_hostRoots.Count - 1);
            }
            WriteDelegateSlot(obj, delegateLayout.DelegateTargetOffset, targetRef);
            WriteDelegateSlot(obj, delegateLayout.DelegateMethodPtrOffset, targetCodePointer);
            WriteDelegateSlot(obj, delegateLayout.DelegateInvocationListOffset, 0);
            WriteDelegateSlot(obj, delegateLayout.DelegateInvocationCountOffset, 1);
            return obj;
        }

        private bool DelegateTypesMatch(long a, long b, int pc)
        {
            if (a == 0 || b == 0 || RequireDelegateLayout(a).RuntimeTypeId == RequireDelegateLayout(b).RuntimeTypeId)
                return true;

            ThrowManaged(AllocExceptionRef("System", "ArgumentException", "Delegates must be of the same type."), pc, preserveExistingThrowSite: false);
            return false;
        }

        private long ExecDelegateCombine(long a, long b)
        {
            if (a == 0)
                return b;
            if (b == 0)
                return a;

            TypeLayoutRecord aLayout = RequireDelegateLayout(a);
            int[] left = FlattenDelegate(a);
            int[] right = FlattenDelegate(b);
            int[] merged = new int[checked(left.Length + right.Length)];
            Array.Copy(left, 0, merged, 0, left.Length);
            Array.Copy(right, 0, merged, left.Length, right.Length);
            return AllocMulticastDelegate(aLayout, merged);
        }

        private long ExecDelegateRemove(long source, long value)
        {
            if (source == 0 || value == 0)
                return source;

            TypeLayoutRecord sourceLayout = RequireDelegateLayout(source);
            int[] sourceTargets = FlattenDelegate(source);
            int[] valueTargets = FlattenDelegate(value);
            if (valueTargets.Length == 0 || sourceTargets.Length < valueTargets.Length)
                return source;

            int removeAt = -1;
            for (int i = sourceTargets.Length - valueTargets.Length; i >= 0; i--)
            {
                bool match = true;
                for (int j = 0; j < valueTargets.Length; j++)
                {
                    if (!SameDelegateLeaf(sourceTargets[i + j], valueTargets[j]))
                    {
                        match = false;
                        break;
                    }
                }

                if (match)
                {
                    removeAt = i;
                    break;
                }
            }

            if (removeAt < 0)
                return source;

            int newCount = sourceTargets.Length - valueTargets.Length;
            if (newCount == 0)
                return 0;

            int[] result = new int[newCount];
            if (removeAt != 0)
                Array.Copy(sourceTargets, 0, result, 0, removeAt);

            int tailStart = removeAt + valueTargets.Length;
            int tailCount = sourceTargets.Length - tailStart;
            if (tailCount != 0)
                Array.Copy(sourceTargets, tailStart, result, removeAt, tailCount);

            return AllocMulticastDelegate(sourceLayout, result);
        }

        private int AllocMulticastDelegate(TypeLayoutRecord delegateLayout, ReadOnlySpan<int> targets)
        {
            if (targets.Length <= 0)
                throw new ArgumentOutOfRangeException(nameof(targets));
            if (targets.Length == 1)
                return targets[0];

            EnsureDelegateLayout(delegateLayout);
            if (delegateLayout.DelegateArrayTypeLayoutIndex < 0)
                throw new TypeLoadException($"Delegate layout T{delegateLayout.RuntimeTypeId} has no invocation-list array layout.");

            int rootBase = _hostRoots.Count;
            try
            {
                for (int i = 0; i < targets.Length; i++)
                    _hostRoots.Add(targets[i]);
                _hostRoots.Add(AllocArray(TypeLayout(delegateLayout.DelegateArrayTypeLayoutIndex), targets.Length));
                int obj = AllocObject(delegateLayout);
                int list = _hostRoots[rootBase + targets.Length];

                for (int i = 0; i < targets.Length; i++)
                    WriteDelegateArrayEntry(list, i, _hostRoots[rootBase + i]);

                WriteDelegateSlot(obj, delegateLayout.DelegateTargetOffset, 0);
                WriteDelegateSlot(obj, delegateLayout.DelegateMethodPtrOffset, 0);
                WriteDelegateSlot(obj, delegateLayout.DelegateInvocationListOffset, list);
                WriteDelegateSlot(obj, delegateLayout.DelegateInvocationCountOffset, targets.Length);
                return obj;
            }
            finally
            {
                _hostRoots.RemoveRange(rootBase, _hostRoots.Count - rootBase);
            }
        }

        private int[] FlattenDelegate(long delegateRef)
        {
            if (delegateRef == 0)
                return Array.Empty<int>();

            TypeLayoutRecord layout = RequireDelegateLayout(delegateRef);
            long listRef = ReadDelegateSlot(delegateRef, layout.DelegateInvocationListOffset);
            long count64 = ReadDelegateSlot(delegateRef, layout.DelegateInvocationCountOffset);
            if (listRef == 0 || count64 <= 1)
                return new[] { checked((int)delegateRef) };
            if (count64 > int.MaxValue)
                throw new InvalidOperationException("Delegate invocation count is too large.");

            int count = (int)count64;
            TypeLayoutRecord listLayout = RequireDelegateArrayLayout(listRef);
            int len = ReadI32(checked((int)listRef) + ArrayLengthOffset);
            if ((uint)count > (uint)len)
                throw new InvalidOperationException("Delegate invocation count exceeds invocation list length.");

            int[] result = new int[count];
            for (int i = 0; i < count; i++)
                result[i] = ReadDelegateArrayEntry(listRef, i);
            return result;
        }

        private int ReadDelegateArrayEntry(long arrayRef, int index)
        {
            TypeLayoutRecord arrayLayout = RequireDelegateArrayLayout(arrayRef);
            TypeLayoutRecord elemType = TypeLayout(arrayLayout.ElementTypeLayoutIndex);
            int elemAddr = GetArrayElementAddress(arrayRef, index, elemType);
            long value = ReadSizedInteger(elemAddr, elemType);
            if (value == 0)
                throw new InvalidOperationException("Delegate invocation list contains null.");
            return checked((int)value);
        }

        private void WriteDelegateArrayEntry(long arrayRef, int index, long delegateRef)
        {
            TypeLayoutRecord arrayLayout = RequireDelegateArrayLayout(arrayRef);
            TypeLayoutRecord elemType = TypeLayout(arrayLayout.ElementTypeLayoutIndex);
            int elemAddr = GetArrayElementAddress(arrayRef, index, elemType);
            WriteSizedInteger(elemAddr, elemType, delegateRef);
        }

        private bool SameDelegateLeaf(long a, long b)
        {
            if (a == b)
                return true;
            if (a == 0 || b == 0)
                return false;

            TypeLayoutRecord aLayout = RequireDelegateLayout(a);
            TypeLayoutRecord bLayout = RequireDelegateLayout(b);
            if (aLayout.RuntimeTypeId != bLayout.RuntimeTypeId)
                return false;

            return ReadDelegateSlot(a, aLayout.DelegateTargetOffset) == ReadDelegateSlot(b, bLayout.DelegateTargetOffset) &&
                   ReadDelegateSlot(a, aLayout.DelegateMethodPtrOffset) == ReadDelegateSlot(b, bLayout.DelegateMethodPtrOffset);
        }

        private int ReadDelegateTargetCodePointer(long delegateRef)
        {
            TypeLayoutRecord layout = RequireDelegateLayout(delegateRef);
            return checked((int)ReadDelegateSlot(delegateRef, layout.DelegateMethodPtrOffset));
        }

        private TypeLayoutRecord RequireDelegateLayout(long delegateRef)
        {
            TypeLayoutRecord layout = GetObjectTypeLayoutFromRef(delegateRef);
            if (!layout.IsDelegateLike)
                throw new InvalidOperationException("Expected delegate object.");
            EnsureDelegateLayout(layout);
            return layout;
        }

        private TypeLayoutRecord RequireDelegateArrayLayout(long arrayRef)
        {
            TypeLayoutRecord arrayLayout = GetObjectTypeLayoutFromRef(arrayRef);
            if (!arrayLayout.IsArray || arrayLayout.ElementTypeLayoutIndex < 0)
                throw new ArrayTypeMismatchException();

            TypeLayoutRecord elem = TypeLayout(arrayLayout.ElementTypeLayoutIndex);
            if (!elem.IsReferenceType || !elem.IsDelegateLike)
                throw new InvalidOperationException("Delegate invocation list must contain delegate references.");
            return arrayLayout;
        }

        private static void EnsureDelegateLayout(TypeLayoutRecord layout)
        {
            if (layout.DelegateTargetOffset < 0 ||
                layout.DelegateMethodPtrOffset < 0 ||
                layout.DelegateInvocationListOffset < 0 ||
                layout.DelegateInvocationCountOffset < 0)
            {
                throw new TypeLoadException($"Delegate layout T{layout.RuntimeTypeId} is missing required delegate field offsets.");
            }
        }

        private TypeLayoutRecord GetObjectTypeLayoutFromRef(long objRef)
        {
            int typeId = GetObjectRuntimeTypeId(objRef);
            if (!_image.TypeLayoutIndexByRuntimeTypeId.TryGetValue(typeId, out int layoutIndex))
                throw new TypeLoadException($"Object runtime type {typeId} has no execution layout.");
            return TypeLayout(layoutIndex);
        }

        private long ReadDelegateSlot(long delegateRef, int offset)
        {
            if (offset < 0)
                throw new ArgumentOutOfRangeException(nameof(offset));
            int obj = checked((int)delegateRef);
            return ReadNative(checked(obj + offset));
        }

        private void WriteDelegateSlot(int delegateRef, int offset, long value)
        {
            if (offset < 0)
                throw new ArgumentOutOfRangeException(nameof(offset));
            WriteNative(checked(delegateRef + offset), value);
        }

        private bool TryRunTypeInitializer(int typeLayoutIndex, int returnPc, CancellationToken ct, ExecutionLimits limits)
        {
            TypeLayoutRecord type = TypeLayout(typeLayoutIndex);
            if (_typeInitState.TryGetValue(type.RuntimeTypeId, out byte state))
            {
                if (state == 2)
                    return false;
                if (state == 1)
                {
                    if (!WaitForTypeInitializer(type.RuntimeTypeId))
                        return false;
                    _pc = returnPc;
                    return true;
                }
                TypeInitialization initialization = _typeInitializations[type.RuntimeTypeId];
                if (initialization.Failure != 0)
                {
                    ThrowManaged(_gcHandles[GcHandleIndex(initialization.Failure)].Object, returnPc, preserveExistingThrowSite: false);
                    return true;
                }
                return false;
            }

            _ = EnsureStaticStorage(type);

            int cctorMethodIndex = FindTypeInitializerMethodIndex(typeLayoutIndex);
            if (cctorMethodIndex < 0)
            {
                _typeInitState[type.RuntimeTypeId] = 2;
                return false;
            }

            MethodRecord cctorRecord = _image.Methods[cctorMethodIndex];
            if (cctorRecord.StaticConstructorTypeLayoutIndex != typeLayoutIndex)
                throw new MissingMethodException($"Type initializer marker is invalid for type layout {typeLayoutIndex}.");

            _typeInitState[type.RuntimeTypeId] = 1;
            _typeInitializations[type.RuntimeTypeId] = new TypeInitialization(_currentThread);
            int snapshotIndex = SaveRegisterSnapshot();
            EnterManagedFrame(cctorMethodIndex, returnPc, CallFlags.None);
            SetTopRegisterSnapshotIndex(snapshotIndex);
            return true;
        }

        private int FindTypeInitializerMethodIndex(int typeLayoutIndex)
        {
            for (int i = 0; i < _image.Methods.Length; i++)
            {
                if (_image.Methods[i].StaticConstructorTypeLayoutIndex == typeLayoutIndex)
                    return i;
            }

            return -1;
        }

        private bool TryDeferRequiredTypeInitializationBeforeInstruction(InstrDesc ins, int executingPc, CancellationToken ct, ExecutionLimits limits)
        {
            if (ins.Op == Op.LiStaticBase || ins.Op == Op.AllocObj)
            {
                if (TryRunTypeInitializer(checked((int)ins.Imm), executingPc, ct, limits))
                    return true;
            }

            return false;
        }

        private void ReturnFromCurrentFrame(ReturnPayloadKind payloadKind, int valueSize = 0)
        {
            int retPc = TopReturnPc();
            int returningStaticConstructorTypeLayoutIndex = _image.Methods[_currentMethodIndex].StaticConstructorTypeLayoutIndex;
            long retI0 = payloadKind == ReturnPayloadKind.Float
                ? GetFpr((byte)MachineRegisters.FloatReturnValue0)
                : X(MachineRegisters.ReturnValue0);

            if (TryBeginFinallyForReturn(_pc - 1, payloadKind, retI0))
                return;

            bool returnedFromCctor = returningStaticConstructorTypeLayoutIndex >= 0;
            int cctorTypeId = returnedFromCctor ? TypeLayout(returningStaticConstructorTypeLayoutIndex).RuntimeTypeId : -1;
            int registerSnapshotIndex = TopRegisterSnapshotIndex();
            long callerSp = TopCallerSp();
            long callerFp = TopCallerFp();
            PopFrame();
            if (_frameCount == 0 || retPc < 0)
            {
                if (returnedFromCctor)
                    CompleteTypeInitializer(cctorTypeId, 0);

                if (registerSnapshotIndex >= 0)
                    ReleaseRegisterSnapshot(registerSnapshotIndex);

                _currentMethodIndex = -1;
                _pc = -1;
                _currentSafePointPc = -1;
                X(MachineRegisters.ThreadPointer, 0);
                return;
            }

            int callerMethod = MethodIndexForFrame(TopFrameOffset());
            _currentMethodIndex = callerMethod;
            _pc = retPc;
            X(MachineRegisters.StackPointer, callerSp);
            X(MachineRegisters.FramePointer, callerFp);
            X(MachineRegisters.ThreadPointer, TopIncomingStackArgBase());
            if (registerSnapshotIndex >= 0)
            {
                if ((uint)registerSnapshotIndex >= (uint)_registerSnapshots.Count || _registerSnapshots[registerSnapshotIndex] is not RegisterSnapshot snapshot)
                    throw new InvalidOperationException("Invalid register snapshot index.");

                _x = snapshot.General;
                _f = snapshot.Float;
                _registerSnapshots[registerSnapshotIndex] = null;
                X(MachineRegisters.StackPointer, callerSp);
                X(MachineRegisters.FramePointer, callerFp);
                X(MachineRegisters.ThreadPointer, TopIncomingStackArgBase());
                // The caller of an implicit call expects every register intact
                payloadKind = ReturnPayloadKind.None;
            }

            switch (payloadKind)
            {
                case ReturnPayloadKind.None:
                    break;
                case ReturnPayloadKind.Float:
                    SetFpr(MachineRegisters.FloatReturnValue0, retI0);
                    break;
                case ReturnPayloadKind.Integer:
                case ReturnPayloadKind.Reference:
                case ReturnPayloadKind.ValueAddress:
                    SetGpr(MachineRegisters.ReturnValue0, retI0);
                    break;
                default:
                    throw new InvalidOperationException($"Invalid return payload kind: {payloadKind}");
            }

            if (returnedFromCctor) CompleteTypeInitializer(cctorTypeId, 0);
        }
        private void RestoreSavedRegistersForCurrentFrame()
        {
            if (_currentMethodIndex < 0)
                return;

            MethodRecord method = _image.Methods[_currentMethodIndex];
            if (method.UnwindCount == 0 || method.FrameSize <= 0)
                return;

            int frameBase = checked((int)X(MachineRegisters.StackPointer));
            CheckRange(frameBase, method.FrameSize);

            int start = method.UnwindStartIndex;
            int end = checked(start + method.UnwindCount);
            for (int i = start; i < end; i++)
            {
                UnwindRecord unwind = _image.Unwind[i];
                var kind = (UnwindCodeKind)unwind.Kind;
                if (kind is not (UnwindCodeKind.SaveReturnAddress or UnwindCodeKind.SaveCalleeSavedRegister))
                    continue;

                int address = checked(frameBase + unwind.StackOffset);
                CheckRange(address, Math.Max(1, unwind.Size));

                var register = (MachineRegister)unwind.Register;
                long value = unwind.Size >= 8
                    ? ReadI64Unchecked(address)
                    : ReadNativeUnchecked(address);

                if (MachineRegisters.GetClass(register) == RegisterClass.Float)
                    SetFpr(register, value);
                else
                    SetGpr(register, value);
            }
        }

        /// <summary>Finds what an unmanaged exception does at the call a frame waits for</summary>
        private bool TryGetCallSite(int frame, out UnwindRecord site)
        {
            int top = TopFrameOffset();
            if (frame < _stackBase || frame >= top || (top - frame) % ShadowFrameSize != 0)
                throw new InvalidOperationException("Invalid frame in an unmanaged stack walk.");

            int pc = ReadI32(frame + ShadowFrameSize + ShadowFrameReturnPc) - 1;
            MethodRecord method = _image.Methods[MethodIndexForFrame(frame)];
            for (int i = method.UnwindStartIndex; i < method.UnwindStartIndex + method.UnwindCount; i++)
            {
                site = _image.Unwind[i];
                if ((UnwindCodeKind)site.Kind == UnwindCodeKind.CallSite && site.Pc == pc)
                    return true;
            }

            site = default;
            return false;
        }

        // A negative index asks for the caller of a frame, where zero stands for the running one and for the end of the stack
        private long QueryCallSite(int frame, int index)
        {
            if (index < 0)
            {
                if (frame == 0)
                    frame = TopFrameOffset();
                return frame == _stackBase || ReadI32(frame + ShadowFrameReturnPc) < 0 ? 0 : frame - ShadowFrameSize;
            }

            if (!TryGetCallSite(frame, out UnwindRecord site))
                return 0;

            int word = BinaryPrimitives.ReadInt32LittleEndian(_image.Blob.AsSpan(site.StackOffset + 4 * index, 4));
            if (index % 2 == 0)
                return word;
            return word < 0 ? 0 : ReadI64(frame + ShadowFrameSize + ShadowFrameCallerGp) + word;
        }

        private void LandAtCallSite(int frame, long exception, long selector)
        {
            if (!TryGetCallSite(frame, out UnwindRecord site) || site.Size == 0)
                throw new InvalidOperationException("An unmanaged exception lands in a frame without a landing pad.");

            while (TopFrameOffset() != frame)
            {
                RestoreSavedRegistersForCurrentFrame();
                long callerSp = TopCallerSp();
                long callerFp = TopCallerFp();
                PopFrame();
                _currentMethodIndex = MethodIndexForFrame(TopFrameOffset());
                X(MachineRegisters.StackPointer, callerSp);
                X(MachineRegisters.FramePointer, callerFp);
                X(MachineRegisters.ThreadPointer, TopIncomingStackArgBase());
            }

            _pc = _image.Methods[_currentMethodIndex].EntryPc + site.Size;
            X(MachineRegisters.ReturnValue0, exception);
            X(MachineRegisters.ReturnValue1, selector);
        }

        private int SaveRegisterSnapshot()
        {
            var snapshot = new RegisterSnapshot(_x, _f);
            for (int i = 0; i < _registerSnapshots.Count; i++)
            {
                if (_registerSnapshots[i] is null)
                {
                    _registerSnapshots[i] = snapshot;
                    return i;
                }
            }

            _registerSnapshots.Add(snapshot);
            return _registerSnapshots.Count - 1;
        }

        private void ReleaseRegisterSnapshot(int index)
        {
            if ((uint)index >= (uint)_registerSnapshots.Count)
                throw new InvalidOperationException("Invalid register snapshot index.");

            _registerSnapshots[index] = null;
        }
        private bool TryBeginFinallyForReturn(int fromPc, ReturnPayloadKind payloadKind, long retI0)
        {
            if (!TryFindEnclosingFinally(fromPc, targetPc: -1, out var finallyRegion))
                return false;

            EnterHandler(finallyRegion, ContinuationFromReturnPayload(payloadKind), -1, retI0);
            return true;
        }

        private void Leave(int targetPc)
        {
            int count = _activeHandlers.Count;
            int frame = TopFrameOffset();
            while (count != 0 &&
                   _activeHandlers[count - 1].Frame == frame &&
                   (targetPc < _activeHandlers[count - 1].HandlerStartPc || targetPc >= _activeHandlers[count - 1].HandlerEndPc))
            {
                count--;
            }
            _activeHandlers.RemoveRange(count, _activeHandlers.Count - count);
            _pc = targetPc;
        }

        private void CallFinally(int handlerStartPc, int returnPc)
        {
            var method = _image.Methods[_currentMethodIndex];
            for (int i = 0; i < method.EhCount; i++)
            {
                var region = _image.EhRegions[method.EhStartIndex + i];
                if (region.HandlerStartPc == handlerStartPc && (EhRegionKind)region.Kind == EhRegionKind.Finally)
                {
                    EnterHandler(region, PendingContinuationKind.CallFinally, returnPc, 0);
                    return;
                }
            }
            throw new InvalidOperationException($"CallFinally at PC {returnPc - 1} names no finally handler.");
        }

        private void EnterHandler(EhRegionRecord region, PendingContinuationKind continuation, int targetPc, long payload, DispatchTarget dispatch = default)
        {
            _activeHandlers.Add(new ActiveHandler
            {
                Frame = TopFrameOffset(),
                HandlerStartPc = region.HandlerStartPc,
                HandlerEndPc = region.HandlerEndPc,
                Continuation = continuation,
                TargetPc = targetPc,
                Payload = payload,
                Dispatch = dispatch,
            });
            _pc = region.HandlerStartPc;
        }

        private int CaughtException()
        {
            int frame = TopFrameOffset();
            for (int i = _activeHandlers.Count - 1; i >= 0 && _activeHandlers[i].Frame == frame; i--)
            {
                if (_activeHandlers[i].Continuation is PendingContinuationKind.None or PendingContinuationKind.Filter)
                    return (int)_activeHandlers[i].Payload;
            }
            throw new InvalidOperationException("No catch handler is running in the current frame.");
        }

        private void EndFinally()
        {
            int last = _activeHandlers.Count - 1;
            if (last < 0 || _activeHandlers[last].Frame != TopFrameOffset())
                throw new InvalidOperationException("EndFinally outside a running finally handler.");
            ActiveHandler handler = _activeHandlers[last];
            _activeHandlers.RemoveAt(last);

            switch (handler.Continuation)
            {
                case PendingContinuationKind.CallFinally:
                    _pc = handler.TargetPc;
                    return;
                case PendingContinuationKind.Throw:
                    ThrowManaged(handler.Payload, _pc - 1, preserveExistingThrowSite: true, handler.Dispatch);
                    return;
                case PendingContinuationKind.ReturnVoid:
                case PendingContinuationKind.ReturnInteger:
                case PendingContinuationKind.ReturnFloat:
                case PendingContinuationKind.ReturnReference:
                case PendingContinuationKind.ReturnValueAddress:
                    {
                        ReturnPayloadKind payloadKind = ReturnPayloadFromContinuation(handler.Continuation);
                        ContinueReturnAfterFinally(_pc - 1, payloadKind, handler.Payload);
                        return;
                    }
                default:
                    throw new InvalidOperationException("EndFinally outside a running finally handler.");
            }
        }

        private void ContinueReturnAfterFinally(int fromPc, ReturnPayloadKind payloadKind, long i0)
        {
            if (TryFindEnclosingFinally(fromPc, targetPc: -1, out var nextFinally))
            {
                EnterHandler(nextFinally, ContinuationFromReturnPayload(payloadKind), -1, i0);
                return;
            }

            if (payloadKind == ReturnPayloadKind.Float)
                SetFpr(MachineRegisters.FloatReturnValue0, i0);
            else if (payloadKind != ReturnPayloadKind.None)
                SetGpr(MachineRegisters.ReturnValue0, i0);

            RestoreSavedRegistersForCurrentFrame();
            ReturnFromCurrentFrame(payloadKind);
        }

        private void ThrowManaged(long exceptionRef, int throwPc, bool preserveExistingThrowSite, DispatchTarget? target = null)
        {
            if (exceptionRef == 0)
            {
                exceptionRef = AllocExceptionRef("System", "NullReferenceException", "NullReferenceException");
                preserveExistingThrowSite = false;
            }
            if (exceptionRef < int.MinValue || exceptionRef > int.MaxValue)
                throw new AccessViolationException("Managed exception reference is outside VM address space.");

            int exceptionRef32 = (int)exceptionRef;
            if (!preserveExistingThrowSite || _currentExceptionRef != exceptionRef32 || _currentExceptionThrowMethodIndex < 0)
            {
                _currentExceptionThrowMethodIndex = _currentMethodIndex;
                _currentExceptionThrowPc = throwPc;
            }
            _currentExceptionRef = exceptionRef32;
            if (target is DispatchTarget known)
                Unwind(throwPc, known);
            else
                SearchHandler(new FilterSearch(exceptionRef32, throwPc, TopFrameOffset(), _currentExceptionThrowMethodIndex, _currentExceptionThrowPc));
        }

        private void SearchHandler(FilterSearch search)
        {
            RuntimeType? exceptionType = GetObjectTypeFromRef(search.ExceptionRef);
            while (true)
            {
                int frame = search.Frame;
                if (IsFilterFrame(frame))
                {
                    Unwind(search.ThrowPc, new DispatchTarget(frame, -1));
                    return;
                }

                int methodIndex = MethodIndexForFrame(frame);
                MethodRecord method = _image.Methods[methodIndex];
                List<int> candidates = ProtectingRegions(method, search.Pc);
                for (; search.Next < candidates.Count; search.Next++)
                {
                    int local = candidates[search.Next];
                    EhRegionRecord region = _image.EhRegions[method.EhStartIndex + local];
                    if ((EhRegionKind)region.Kind == EhRegionKind.Filter)
                    {
                        search.Region = local;
                        search.Next++;
                        RunFilter(search, methodIndex, region);
                        return;
                    }
                    if (IsMatchingCatch(region, exceptionType, methodIndex))
                    {
                        Unwind(search.ThrowPc, new DispatchTarget(frame, local));
                        return;
                    }
                }

                if (method.StaticConstructorTypeLayoutIndex >= 0)
                {
                    Unwind(search.ThrowPc, DispatchTarget.None);
                    return;
                }

                int returnPc = ReadI32(frame + ShadowFrameReturnPc);
                if (frame == _stackBase || returnPc < 0)
                {
                    Unwind(search.ThrowPc, DispatchTarget.None);
                    return;
                }
                search.Frame = frame - ShadowFrameSize;
                search.Pc = returnPc - 1;
                search.Next = 0;
            }
        }

        private bool IsFilterFrame(int frame)
            => (ReadI32(frame + ShadowFramePackedFlags) & ShadowFrameFilterFlag) != 0;

        private void RunFilter(FilterSearch search, int methodIndex, EhRegionRecord region)
        {
            int frame = search.Frame;
            long framePointer = FramePointer(frame);
            long incomingStackArgBase = FrameIncomingArgumentBase(frame);
            int flags = ReadI32(frame + ShadowFramePackedFlags) & ShadowFrameCallFlagsMask;
            long callerSp = X(MachineRegisters.StackPointer);
            long filterSp = AlignDown(checked(CurrentFrameStackLow() - _image.Methods[methodIndex].FrameSize), 16);
            if (filterSp < _frameStackTop + 2 * ShadowFrameSize)
                throw new StackOverflowException();

            SetFrameSafePointPc(TopFrameOffset(), search.ThrowPc);
            int snapshotIndex = SaveRegisterSnapshot();
            PushFrame(methodIndex, -1, callerSp, X(MachineRegisters.FramePointer), (CallFlags)flags, incomingStackArgBase);
            SetTopRegisterSnapshotIndex(snapshotIndex);
            SetTopPackedFlags(TopPackedFlags() | ShadowFrameFilterFlag);
            search.FilterFrame = TopFrameOffset();
            _filterSearches.Add(search);
            _activeHandlers.Add(new ActiveHandler
            {
                Frame = search.FilterFrame,
                HandlerStartPc = region.FilterStartPc,
                HandlerEndPc = region.HandlerStartPc,
                Continuation = PendingContinuationKind.Filter,
                TargetPc = -1,
                Payload = search.ExceptionRef,
            });

            _currentMethodIndex = methodIndex;
            _pc = region.FilterStartPc;
            X(MachineRegisters.StackPointer, filterSp);
            X(MachineRegisters.FramePointer, framePointer);
            X(MachineRegisters.ThreadPointer, incomingStackArgBase);
            TrackStackPeak(filterSp);
        }

        private void FinishFilter(bool accepted)
        {
            int frame = TopFrameOffset();
            FilterSearch search = _filterSearches.Count != 0 ? _filterSearches[^1] : throw new InvalidOperationException("EndFilter outside a running filter.");
            if (search.FilterFrame != frame)
                throw new InvalidOperationException("EndFilter outside a running filter.");
            _filterSearches.RemoveAt(_filterSearches.Count - 1);

            int snapshotIndex = TopRegisterSnapshotIndex();
            long callerSp = TopCallerSp();
            long callerFp = TopCallerFp();
            PopFrame();
            if ((uint)snapshotIndex >= (uint)_registerSnapshots.Count || _registerSnapshots[snapshotIndex] is not RegisterSnapshot snapshot)
                throw new InvalidOperationException("Invalid register snapshot index.");
            _x = snapshot.General;
            _f = snapshot.Float;
            ReleaseRegisterSnapshot(snapshotIndex);
            X(MachineRegisters.StackPointer, callerSp);
            X(MachineRegisters.FramePointer, callerFp);
            X(MachineRegisters.ThreadPointer, TopIncomingStackArgBase());

            _currentMethodIndex = MethodIndexForFrame(TopFrameOffset());
            _pc = search.ThrowPc + 1;
            _currentSafePointPc = search.ThrowPc;
            _currentExceptionRef = search.ExceptionRef;
            _currentExceptionThrowMethodIndex = search.ThrowMethodIndex;
            _currentExceptionThrowPc = search.ThrowSitePc;
            if (accepted)
                Unwind(search.ThrowPc, new DispatchTarget(search.Frame, search.Region));
            else
                SearchHandler(search);
        }

        private void Unwind(int throwPc, DispatchTarget target)
        {
            List<ManagedStackFrameInfo>? unhandledTrace = null;

            while (_frameCount != 0)
            {
                if (TopFrameOffset() == target.Frame && target.Region < 0)
                {
                    FinishFilter(accepted: false);
                    return;
                }

                unhandledTrace ??= new List<ManagedStackFrameInfo>(Math.Min(_frameCount, 64));
                unhandledTrace.Add(CaptureManagedStackFrame(throwPc));

                if (TryFindHandler(throwPc, _currentExceptionRef, target, out var h))
                {
                    LeaveHandlersEscapedBy(h);
                    bool terminal = (EhRegionKind)h.Kind == EhRegionKind.Finally || (EhRegionKind)h.Kind == EhRegionKind.Fault;
                    EnterHandler(h, terminal ? PendingContinuationKind.Throw : PendingContinuationKind.None, -1, _currentExceptionRef, target);
                    return;
                }

                _currentSafePointPc = throwPc;
                int unwindingStaticConstructorTypeLayoutIndex = _image.Methods[_currentMethodIndex].StaticConstructorTypeLayoutIndex;
                if (unwindingStaticConstructorTypeLayoutIndex >= 0)
                    FailTypeInitializer(TypeLayout(unwindingStaticConstructorTypeLayoutIndex).RuntimeTypeId);

                int registerSnapshotIndex = TopRegisterSnapshotIndex();
                int retPc = TopReturnPc();
                long callerSp = TopCallerSp();
                long callerFp = TopCallerFp();
                PopFrame();
                if (registerSnapshotIndex >= 0)
                {
                    if (_registerSnapshots[registerSnapshotIndex] is not RegisterSnapshot snapshot)
                        throw new InvalidOperationException("Invalid register snapshot index.");
                    _x = snapshot.General;
                    _f = snapshot.Float;
                    ReleaseRegisterSnapshot(registerSnapshotIndex);
                }
                if (_frameCount == 0 || retPc < 0)
                    break;
                int callerMethod = MethodIndexForFrame(TopFrameOffset());
                _currentMethodIndex = callerMethod;
                _pc = retPc;
                X(MachineRegisters.StackPointer, callerSp);
                X(MachineRegisters.FramePointer, callerFp);
                X(MachineRegisters.ThreadPointer, TopIncomingStackArgBase());
                throwPc = unwindingStaticConstructorTypeLayoutIndex >= 0 ? _pc : _pc - 1;
                if (unwindingStaticConstructorTypeLayoutIndex >= 0)
                {
                    ThrowManaged(_currentExceptionRef, throwPc, preserveExistingThrowSite: false);
                    return;
                }
            }

            string message = TryReadExceptionMessage(_currentExceptionRef);
            string exceptionType = FormatExceptionTypeName(_currentExceptionRef);
            string header = FormatUnhandledExceptionHeader(exceptionType, message);
            string managedTrace = FormatManagedStackTrace(
                _currentExceptionThrowMethodIndex, _currentExceptionThrowPc, unhandledTrace);
            _currentExceptionThrowMethodIndex = -1;
            _currentExceptionThrowPc = -1;
            throw new VmUnhandledException(header, $"<{managedTrace}>");
        }
        private readonly struct ManagedStackFrameInfo
        {
            public readonly int MethodIndex;
            public readonly int RuntimeMethodId;
            public readonly int Pc;
            public readonly string MethodName;
            public readonly string InstructionText;
            public ManagedStackFrameInfo(int methodIndex, int runtimeMethodId, int pc, string methodName, string instructionText)
            {
                MethodIndex = methodIndex;
                RuntimeMethodId = runtimeMethodId;
                Pc = pc;
                MethodName = methodName;
                InstructionText = instructionText;
            }
        }
        private void LeaveHandlersEscapedBy(EhRegionRecord handler)
        {
            int count = _activeHandlers.Count;
            int frame = TopFrameOffset();
            while (count != 0 &&
                   _activeHandlers[count - 1].Frame == frame &&
                   (handler.TryStartPc < _activeHandlers[count - 1].HandlerStartPc || handler.TryEndPc > _activeHandlers[count - 1].HandlerEndPc))
            {
                count--;
            }
            _activeHandlers.RemoveRange(count, _activeHandlers.Count - count);
        }

        private ManagedStackFrameInfo CaptureManagedStackFrame(int pc)
        {
            int methodIndex = _currentMethodIndex;
            RuntimeMethod? method = null;
            int runtimeMethodId = -1;
            try
            {
                if ((uint)methodIndex < (uint)_image.Methods.Length)
                {
                    runtimeMethodId = _image.Methods[methodIndex].RuntimeMethodId;
                    if (runtimeMethodId >= 0)
                        method = _rts.GetMethodById(runtimeMethodId);
                }
            }
            catch
            {
                method = null;
            }
            return new ManagedStackFrameInfo(
                methodIndex,
                runtimeMethodId,
                pc,
                method is null ? "<unknown>" : FormatMethodName(method),
                FormatInstructionAtPc(pc));
        }
        private string FormatUnhandledExceptionHeader(string exceptionType, string message)
        {
            if (message.Length == 0)
                return exceptionType.Length == 0 ? "Unhandled managed exception." : "Unhandled managed exception: " + exceptionType;
            if (exceptionType.Length == 0)
                return message;
            return exceptionType + ": " + message;
        }
        private string FormatExceptionTypeName(int exceptionRef)
        {
            try
            {
                if (exceptionRef == 0) return string.Empty;
                return FormatTypeName(GetObjectTypeFromRef(exceptionRef));
            }
            catch
            {
                return string.Empty;
            }
        }
        private string FormatManagedStackTrace(int originalThrowMethodIndex, int originalThrowPc, List<ManagedStackFrameInfo>? frames)
        {
            var sb = new System.Text.StringBuilder();
            if ((uint)originalThrowMethodIndex < (uint)_image.Methods.Length)
            {
                RuntimeMethod? originalMethod = null;
                try
                {
                    originalMethod = MethodForIndex(originalThrowMethodIndex);
                }
                catch
                {
                    originalMethod = null;
                }
                sb.Append("at: ");
                sb.Append(originalMethod is null ? "<unknown>" : FormatMethodName(originalMethod));
                sb.Append(" [methodIndex=");
                sb.Append(originalThrowMethodIndex);
                sb.Append(", pc=");
                sb.Append(originalThrowPc);
                sb.Append(']');
                string instruction = FormatInstructionAtPc(originalThrowPc);
                if (instruction.Length != 0)
                {
                    sb.Append(Environment.NewLine);
                    sb.Append("instr: ");
                    sb.Append(instruction);
                }
            }
            if (frames is not null && frames.Count != 0)
            {
                if (sb.Length != 0) sb.Append(Environment.NewLine);
                for (int i = 0; i < frames.Count; i++)
                {
                    ManagedStackFrameInfo f = frames[i];
                    sb.Append(Environment.NewLine);
                    sb.Append("  at ");
                    sb.Append(f.MethodName);
                    sb.Append(']');
                    if (f.InstructionText.Length != 0)
                    {
                        sb.Append(" :: ");
                        sb.Append(f.InstructionText);
                    }
                }
            }
            return sb.ToString();
        }
        private string FormatInstructionAtPc(int pc)
        {
            if ((uint)pc >= (uint)_image.Code.Length) return string.Empty;
            return _image.Code[pc].ToString();
        }
        private static string FormatMethodName(RuntimeMethod method)
            => FormatTypeName(method.DeclaringType) + "." + method.Name;
        private static string FormatTypeName(RuntimeType type)
        {
            string ns = type.Namespace;
            if (string.IsNullOrEmpty(ns))
                return type.Name;
            return ns + "." + type.Name;
        }
        private bool TryFindHandler(int pc, int exceptionRef, DispatchTarget target, out EhRegionRecord handler)
        {
            var method = _image.Methods[_currentMethodIndex];
            handler = default;
            if (method.EhCount == 0 || pc < 0)
                return false;

            RuntimeType? exceptionType = exceptionRef != 0 ? GetObjectTypeFromRef(exceptionRef) : null;
            List<int> activeRegions = ProtectingRegions(method, pc);
            int frame = TopFrameOffset();
            for (int i = 0; i < activeRegions.Count; i++)
            {
                var candidate = _image.EhRegions[method.EhStartIndex + activeRegions[i]];
                var kind = (EhRegionKind)candidate.Kind;
                bool caught = target.Frame >= 0
                    ? frame == target.Frame && activeRegions[i] == target.Region
                    : IsMatchingCatch(candidate, exceptionType, MethodIndexForFrame(frame));
                if (kind == EhRegionKind.Finally || kind == EhRegionKind.Fault || caught)
                {
                    handler = candidate;
                    return true;
                }
            }

            return false;
        }

        private List<int> ProtectingRegions(MethodRecord method, int pc)
        {
            var regions = new List<int>();
            if (pc < 0)
                return regions;
            for (int i = 0; i < method.EhCount; i++)
            {
                if (IsPcProtectedByRegion(method, pc, i))
                    regions.Add(i);
            }
            regions.Sort((left, right) => CompareEhDispatchOrder(method, left, right));
            return regions;
        }

        private int CompareEhDispatchOrder(MethodRecord method, int leftLocalIndex, int rightLocalIndex)
        {
            if (leftLocalIndex == rightLocalIndex)
                return 0;

            var left = _image.EhRegions[method.EhStartIndex + leftLocalIndex];
            var right = _image.EhRegions[method.EhStartIndex + rightLocalIndex];
            int leftSpan = SourceTrySpan(left);
            int rightSpan = SourceTrySpan(right);

            int c = leftSpan.CompareTo(rightSpan);
            if (c != 0) return c;
            c = right.SourceTryStartPc.CompareTo(left.SourceTryStartPc);
            if (c != 0) return c;
            c = left.SourceTryEndPc.CompareTo(right.SourceTryEndPc);
            if (c != 0) return c;
            c = left.SourceHandlerIndex.CompareTo(right.SourceHandlerIndex);
            if (c != 0) return c;
            c = left.SourceHandlerStartPc.CompareTo(right.SourceHandlerStartPc);
            if (c != 0) return c;
            return leftLocalIndex.CompareTo(rightLocalIndex);
        }

        private static int SourceTrySpan(EhRegionRecord region)
            => region.SourceTryEndPc - region.SourceTryStartPc;

        private bool IsMatchingCatch(EhRegionRecord region, RuntimeType? exceptionType, int methodIndex)
        {
            var kind = (EhRegionKind)region.Kind;
            if (kind == EhRegionKind.CatchAll)
                return true;

            if (kind != EhRegionKind.Catch || exceptionType is null)
                return false;

            var catchType = ResolveCatchType(region.CatchTypeId, methodIndex);
            return IsAssignableTo(exceptionType, catchType);
        }

        private RuntimeType ResolveCatchType(int catchTypeTokenOrId, int methodIndex)
        {
            int table = MetadataToken.Table(catchTypeTokenOrId);
            if (table is MetadataToken.TypeDef or MetadataToken.TypeRef or MetadataToken.TypeSpec or RuntimeTypeSystem.RuntimeTypeReferenceTable)
            {
                RuntimeMethod method = MethodForIndex(methodIndex);
                return _rts.ResolveTypeInMethodContext(ModuleOf(method), catchTypeTokenOrId, method);
            }
            return _rts.GetTypeById(catchTypeTokenOrId);
        }
        private bool TryFindEnclosingFinally(int fromPc, int targetPc, out EhRegionRecord region)
        {
            var m = _image.Methods[_currentMethodIndex];
            int bestSpan = int.MaxValue;
            region = default;
            bool found = false;
            for (int i = 0; i < m.EhCount; i++)
            {
                var h = _image.EhRegions[m.EhStartIndex + i];
                if ((EhRegionKind)h.Kind != EhRegionKind.Finally)
                    continue;
                if (!IsPcProtectedByRegion(m, fromPc, i))
                    continue;
                if (targetPc >= 0 && IsPcProtectedByRegion(m, targetPc, i))
                    continue;

                int span = SourceTrySpan(h);
                if (span < bestSpan || (span == bestSpan && h.SourceHandlerIndex < region.SourceHandlerIndex))
                {
                    bestSpan = span;
                    region = h;
                    found = true;
                }
            }
            return found;
        }

        private bool IsPcProtectedByRegion(MethodRecord method, int pc, int localRegionIndex)
        {
            if ((uint)localRegionIndex >= (uint)method.EhCount)
                return false;

            var region = _image.EhRegions[method.EhStartIndex + localRegionIndex];
            if (pc >= region.TryStartPc && pc < region.TryEndPc)
                return true;

            int owner = FindInnermostHandlerRegionIndexContainingPc(method, pc);
            if (owner < 0)
                return false;

            // A try opening the handler body shares the handler's start pc but is nested inside it
            int ownerStart = _image.EhRegions[method.EhStartIndex + owner].SourceHandlerStartPc;
            return ownerStart > region.SourceTryStartPc && ownerStart < region.SourceTryEndPc;
        }

        private int FindInnermostHandlerRegionIndexContainingPc(MethodRecord method, int pc)
        {
            int best = -1;
            int bestSpan = int.MaxValue;
            for (int i = 0; i < method.EhCount; i++)
            {
                var region = _image.EhRegions[method.EhStartIndex + i];
                if (pc < region.HandlerStartPc || pc >= region.HandlerEndPc)
                    continue;

                int span = region.HandlerEndPc - region.HandlerStartPc;
                if (span < bestSpan || (span == bestSpan && i > best))
                {
                    best = i;
                    bestSpan = span;
                }
            }
            return best;
        }

        internal string? HostReadString(VmValue v, CancellationToken ct)
        {
            if (v.Kind == VmValueKind.Null) return null;
            if (v.Kind != VmValueKind.Ref)
                throw new InvalidOperationException($"Expected string ref, got {v.Kind}.");

            RuntimeType type = ValidateStringRef(v.Payload);
            int strAbs = checked((int)v.Payload);
            int len = ReadI32(strAbs + StringLengthOffset);
            if (len < 0) throw new InvalidOperationException("Corrupted string length.");

            char[] chars = new char[len];
            int charsAbs = strAbs + StringFirstCharOffset;
            CheckIndirectAccess(charsAbs, checked(len * 2), false);
            for (int i = 0; i < len; i++)
            {
                if ((i & 0xFF) == 0) ct.ThrowIfCancellationRequested();
                chars[i] = (char)ReadU16(charsAbs + i * 2);
            }
            return new string(chars);
        }

        internal VmValue HostAllocString(string? s)
        {
            if (s is null) return VmValue.Null;
            return new VmValue(VmValueKind.Ref, AllocStringFromManaged(s));
        }

        internal VmValue HostAllocArray(RuntimeType arrayType, int length)
        {
            if (arrayType.Kind != RuntimeTypeKind.Array)
                throw new ArgumentException("Type is not an array.", nameof(arrayType));
            if (length < 0)
                throw new ArgumentOutOfRangeException(nameof(length));
            return new VmValue(VmValueKind.Ref, AllocArray(arrayType, length));
        }

        internal int HostGetArrayLength(VmValue array)
        {
            ValidateHostArrayRef(array, out int arrAbs, out _);
            return ReadI32(arrAbs + ArrayLengthOffset);
        }

        internal VmValue HostGetArrayElement(VmValue array, int index)
        {
            ValidateHostArrayRef(array, out int arrAbs, out RuntimeType arrayType);
            int length = ReadI32(arrAbs + ArrayLengthOffset);
            if ((uint)index >= (uint)length)
                throw new IndexOutOfRangeException();

            RuntimeType elemType = arrayType.ElementType
                ?? throw new InvalidOperationException("Array type has no element type.");
            int elemSize = StorageSizeOf(elemType);
            int elemAbs = checked(arrAbs + GetArrayDataOffset(arrAbs) + checked(index * elemSize));
            CheckHeapAccess(elemAbs, elemSize);
            return LoadHostValue(elemAbs, elemType);
        }

        internal void HostSetArrayElement(VmValue array, int index, VmValue value)
        {
            ValidateHostArrayRef(array, out int arrAbs, out RuntimeType arrayType);
            int length = ReadI32(arrAbs + ArrayLengthOffset);
            if ((uint)index >= (uint)length)
                throw new IndexOutOfRangeException();

            RuntimeType elemType = arrayType.ElementType
                ?? throw new InvalidOperationException("Array type has no element type.");
            int elemSize = StorageSizeOf(elemType);
            int elemAbs = checked(arrAbs + GetArrayDataOffset(arrAbs) + checked(index * elemSize));
            CheckHeapAccess(elemAbs, elemSize);
            CheckWritableRange(elemAbs, elemSize);
            StoreHostValue(elemAbs, elemType, value);
        }

        internal int HostGetAddress(VmValue v)
        {
            return v.Kind switch
            {
                VmValueKind.Ref or VmValueKind.Ptr or VmValueKind.ByRef or VmValueKind.Value => checked((int)v.Payload),
                VmValueKind.Null => 0,
                _ => throw new InvalidOperationException($"Expected address-like VM value, got {v.Kind}.")
            };
        }

        internal Span<byte> HostGetSpan(int abs, int size, bool writable)
        {
            CheckIndirectAccess(abs, size, writable);
            return _mem.AsSpan(abs, size);
        }

        internal void RegisterHostOverride(HostOverride ov)
        {
            if (ov is null) throw new ArgumentNullException(nameof(ov));
            _hostOverrides[ov.MethodId] = ov;
        }

        private void ValidateHostArrayRef(VmValue array, out int arrAbs, out RuntimeType arrayType)
        {
            if (array.Kind == VmValueKind.Null)
                throw new NullReferenceException();
            if (array.Kind != VmValueKind.Ref)
                throw new InvalidOperationException($"Expected array ref, got {array.Kind}.");

            arrayType = ValidateArrayRef(array.Payload, out arrAbs, out _);
        }

        private VmValue LoadHostValue(int abs, RuntimeType type)
        {
            if (type.IsReferenceType)
            {
                long value = ReadNative(abs);
                return value == 0 ? VmValue.Null : new VmValue(VmValueKind.Ref, value);
            }

            if (type.Kind is RuntimeTypeKind.Pointer or RuntimeTypeKind.FunctionPointer)
            {
                long value = ReadNative(abs);
                return value == 0 ? VmValue.Null : new VmValue(VmValueKind.Ptr, value);
            }

            if (type.Kind == RuntimeTypeKind.ByRef)
            {
                long value = ReadNative(abs);
                return value == 0 ? VmValue.Null : new VmValue(VmValueKind.ByRef, value);
            }

            if (type.Kind == RuntimeTypeKind.Enum && type.ElementType != null)
                return LoadHostValue(abs, type.ElementType);

            if (type.Namespace == "System")
            {
                switch (type.Name)
                {
                    case "Boolean":
                    case "Char":
                    case "SByte":
                    case "Byte":
                    case "Int16":
                    case "UInt16":
                    case "Int32":
                    case "UInt32":
                        return VmValue.FromInt32(unchecked((int)ReadSizedInteger(abs, type)));

                    case "Int64":
                    case "UInt64":
                        return VmValue.FromInt64(ReadSizedInteger(abs, type));

                    case "Single":
                        return VmValue.FromDouble(BitConverter.Int32BitsToSingle(ReadI32(abs)));

                    case "Double":
                        return VmValue.FromDouble(BitConverter.Int64BitsToDouble(ReadI64(abs)));

                    case "IntPtr":
                    case "UIntPtr":
                        return TargetArchitecture.PointerSize == 8
                            ? VmValue.FromInt64(ReadNative(abs))
                            : VmValue.FromInt32(unchecked((int)ReadNative(abs)));
                }
            }

            if (StorageSizeOf(type) <= 8 && !type.ContainsGcPointers)
                return StorageSizeOf(type) <= 4 ? VmValue.FromInt32(unchecked((int)ReadSizedInteger(abs, type))) : VmValue.FromInt64(ReadSizedInteger(abs, type));

            return new VmValue(VmValueKind.Value, abs, type.TypeId);
        }

        private void StoreHostValue(int abs, RuntimeType type, VmValue value)
        {
            if (type.IsReferenceType)
            {
                if (value.Kind is not (VmValueKind.Ref or VmValueKind.Null))
                    throw new InvalidOperationException($"Storing {value.Kind} into managed ref.");
                WriteNative(abs, value.Kind == VmValueKind.Null ? 0 : value.Payload);
                return;
            }

            if (type.Kind is RuntimeTypeKind.Pointer or RuntimeTypeKind.FunctionPointer)
            {
                if (value.Kind is not (VmValueKind.Ptr or VmValueKind.ByRef or VmValueKind.Null))
                    throw new InvalidOperationException($"Storing {value.Kind} into pointer.");
                WriteNative(abs, value.Kind == VmValueKind.Null ? 0 : value.Payload);
                return;
            }

            if (type.Kind == RuntimeTypeKind.ByRef)
            {
                if (value.Kind is not (VmValueKind.ByRef or VmValueKind.Null))
                    throw new InvalidOperationException($"Storing {value.Kind} into byref.");
                WriteNative(abs, value.Kind == VmValueKind.Null ? 0 : value.Payload);
                return;
            }

            if (type.Kind == RuntimeTypeKind.Enum)
            {
                if (type.ElementType != null)
                {
                    StoreHostValue(abs, type.ElementType, value);
                    return;
                }

                if (StorageSizeOf(type) <= 4) WriteSizedInteger(abs, type, value.AsInt32());
                else WriteSizedInteger(abs, type, value.AsInt64());
                return;
            }

            if (type.Namespace == "System" && type.Name == "Single")
            {
                WriteI32(abs, BitConverter.SingleToInt32Bits((float)value.AsDouble()));
                return;
            }

            if (type.Namespace == "System" && type.Name == "Double")
            {
                WriteI64(abs, BitConverter.DoubleToInt64Bits(value.AsDouble()));
                return;
            }

            if (type.Namespace == "System" && (type.Name == "Int64" || type.Name == "UInt64"))
            {
                WriteSizedInteger(abs, type, value.AsInt64());
                return;
            }

            if (type.Namespace == "System" && (type.Name == "IntPtr" || type.Name == "UIntPtr"))
            {
                WriteNative(abs, TargetArchitecture.PointerSize == 8 ? value.AsInt64() : value.AsInt32());
                return;
            }

            if (IsHostScalarInt32Type(type))
            {
                WriteSizedInteger(abs, type, value.AsInt32());
                return;
            }

            if (value.Kind == VmValueKind.Value)
            {
                RuntimeType valueType = _rts.GetTypeById(value.Aux);
                if (valueType.TypeId != type.TypeId)
                    throw new InvalidOperationException($"Struct type mismatch: value={valueType.Namespace}.{valueType.Name}, target={type.Namespace}.{type.Name}.");
                CopyTypedObject(abs, checked((int)value.Payload), type);
                return;
            }

            throw new NotSupportedException($"Host value marshal not supported for value type: {type.Namespace}.{type.Name}");
        }

        private static bool IsHostScalarInt32Type(RuntimeType type)
            => type.Namespace == "System" && (type.Name == "Boolean" || type.Name == "Char" || type.Name == "SByte" ||
                                              type.Name == "Byte" || type.Name == "Int16" || type.Name == "UInt16" ||
                                              type.Name == "Int32" || type.Name == "UInt32");

        private VmValue ReadHostArgument(RuntimeMethod rm, int logicalIndex)
        {
            RuntimeType type = GetLogicalArgumentType(rm, logicalIndex);

            if (type.Kind == RuntimeTypeKind.Enum && type.ElementType != null)
            {
                long rawEnum = ReadAbiScalarArgument(rm, logicalIndex);
                return StorageSizeOf(type.ElementType) <= 4 ? VmValue.FromInt32(unchecked((int)rawEnum)) : VmValue.FromInt64(rawEnum);
            }

            if (type.IsReferenceType)
            {
                long raw = ReadAbiScalarArgument(rm, logicalIndex);
                return raw == 0 ? VmValue.Null : new VmValue(VmValueKind.Ref, raw);
            }

            if (type.Kind is RuntimeTypeKind.Pointer or RuntimeTypeKind.FunctionPointer)
            {
                long raw = ReadAbiScalarArgument(rm, logicalIndex);
                return raw == 0 ? VmValue.Null : new VmValue(VmValueKind.Ptr, raw);
            }

            if (type.Kind == RuntimeTypeKind.ByRef)
            {
                long raw = ReadAbiScalarArgument(rm, logicalIndex);
                return raw == 0 ? VmValue.Null : new VmValue(VmValueKind.ByRef, raw);
            }

            if (type.Namespace == "System")
            {
                switch (type.Name)
                {
                    case "Boolean":
                    case "Char":
                    case "SByte":
                    case "Byte":
                    case "Int16":
                    case "UInt16":
                    case "Int32":
                    case "UInt32":
                        return VmValue.FromInt32(unchecked((int)ReadAbiScalarArgument(rm, logicalIndex)));

                    case "Int64":
                    case "UInt64":
                        return VmValue.FromInt64(ReadAbiScalarArgument(rm, logicalIndex));

                    case "Single":
                        return VmValue.FromDouble(BitConverter.Int32BitsToSingle(unchecked((int)ReadAbiScalarArgument(rm, logicalIndex))));

                    case "Double":
                        return VmValue.FromDouble(BitConverter.Int64BitsToDouble(ReadAbiScalarArgument(rm, logicalIndex)));

                    case "IntPtr":
                    case "UIntPtr":
                        return TargetArchitecture.PointerSize == 8
                            ? VmValue.FromInt64(ReadAbiScalarArgument(rm, logicalIndex))
                            : VmValue.FromInt32(unchecked((int)ReadAbiScalarArgument(rm, logicalIndex)));
                }
            }

            int address = checked((int)ReadAbiAggregateAddress(rm, logicalIndex));
            return new VmValue(VmValueKind.Value, address, type.TypeId);
        }

        private void SetHostReturn(RuntimeMethod rm, VmValue value)
        {
            RuntimeType type = rm.ReturnType;
            var abi = MachineAbi.ClassifyValue(type, MachineAbi.StackKindForType(type), isReturn: true);
            if (abi.PassingKind == AbiValuePassingKind.Void)
                return;

            if (type.Kind == RuntimeTypeKind.Enum)
            {
                if (type.ElementType != null && SetHostScalarReturn(type.ElementType, value))
                    return;

                if (StorageSizeOf(type) <= 4) SetReturnI4(value.AsInt32());
                else SetGpr(MachineRegisters.ReturnValue0, value.AsInt64());
                return;
            }

            if (type.IsReferenceType)
            {
                if (value.Kind is not (VmValueKind.Ref or VmValueKind.Null))
                    throw new InvalidOperationException($"Return type mismatch: expected managed ref, got {value.Kind}.");
                SetReturnRef(value.Kind == VmValueKind.Null ? 0 : value.Payload);
                return;
            }

            if (type.Kind is RuntimeTypeKind.Pointer or RuntimeTypeKind.FunctionPointer)
            {
                if (value.Kind is not (VmValueKind.Ptr or VmValueKind.ByRef or VmValueKind.Null))
                    throw new InvalidOperationException($"Return type mismatch: expected ptr, got {value.Kind}.");
                SetReturnRef(value.Kind == VmValueKind.Null ? 0 : value.Payload);
                return;
            }

            if (type.Kind == RuntimeTypeKind.ByRef)
            {
                if (value.Kind is not (VmValueKind.ByRef or VmValueKind.Null))
                    throw new InvalidOperationException($"Return type mismatch: expected byref, got {value.Kind}.");
                SetReturnRef(value.Kind == VmValueKind.Null ? 0 : value.Payload);
                return;
            }

            if (SetHostScalarReturn(type, value))
                return;

            if (value.Kind == VmValueKind.Value)
            {
                if (value.Aux != 0)
                {
                    RuntimeType valueType = _rts.GetTypeById(value.Aux);
                    if (valueType.TypeId != type.TypeId)
                        throw new InvalidOperationException($"Struct return type mismatch: value={valueType.Namespace}.{valueType.Name}, target={type.Namespace}.{type.Name}.");
                }
                LoadTypedValueToReturn(checked((int)value.Payload), type);
                return;
            }

            throw new NotSupportedException($"Host return marshal not supported for value type: {type.Namespace}.{type.Name}");
        }

        private bool SetHostScalarReturn(RuntimeType type, VmValue value)
        {
            if (type.Namespace != "System")
                return false;

            switch (type.Name)
            {
                case "Boolean":
                case "Char":
                case "SByte":
                case "Byte":
                case "Int16":
                case "UInt16":
                case "Int32":
                case "UInt32":
                    SetReturnI4(value.AsInt32());
                    return true;

                case "Int64":
                case "UInt64":
                    SetGpr(MachineRegisters.ReturnValue0, value.AsInt64());
                    return true;

                case "Single":
                    SetFpr(MachineRegisters.FloatReturnValue0, unchecked((uint)BitConverter.SingleToInt32Bits((float)value.AsDouble())));
                    return true;

                case "Double":
                    SetFpr(MachineRegisters.FloatReturnValue0, BitConverter.DoubleToInt64Bits(value.AsDouble()));
                    return true;

                case "IntPtr":
                case "UIntPtr":
                    SetGpr(MachineRegisters.ReturnValue0, TargetArchitecture.PointerSize == 8 ? value.AsInt64() : value.AsInt32());
                    return true;
            }

            return false;
        }

        /// <summary>Redirects a call to a method with a body into its host handler when one is installed</summary>
        private bool TryInvokeManagedHostOverride(int targetMethodIndex, CallFlags callFlags, CancellationToken ct)
        {
            if (_hostOverrides.Count == 0)
                return false;

            int runtimeMethodId = _image.Methods[targetMethodIndex].RuntimeMethodId;
            if (runtimeMethodId < 0 || !_hostOverrides.ContainsKey(runtimeMethodId))
                return false;

            RuntimeMethod target = _rts.GetMethodById(runtimeMethodId);
            CallFlags previousActiveCallFlags = _activeCallFlags;
            RuntimeMethod? previousActiveCallTargetMethod = _activeCallTargetMethod;
            _activeCallFlags = callFlags;
            _activeCallTargetMethod = target;
            try
            {
                return TryInvokeHostOverride(target, ct);
            }
            finally
            {
                _activeCallFlags = previousActiveCallFlags;
                _activeCallTargetMethod = previousActiveCallTargetMethod;
            }
        }

        private bool TryInvokeHostOverride(RuntimeMethod rm, CancellationToken ct)
        {
            if (!_hostOverrides.TryGetValue(rm.MethodId, out var ov))
                return false;

            if (!rm.IsStatic || rm.HasThis)
                throw new InvalidOperationException("Only static host overrides are supported by the register VM.");

            if (LogicalArgumentCount(rm) != rm.ParameterTypes.Length)
                throw new InvalidOperationException($"Host override ABI argument count mismatch for {FormatMethodName(rm)}.");

            int argCount = rm.ParameterTypes.Length;
            Span<VmValue> args = argCount <= 32 ? stackalloc VmValue[argCount] : new VmValue[argCount];
            for (int i = 0; i < argCount; i++)
                args[i] = ReadHostArgument(rm, i);

            _hostCtx.SetToken(ct);
            VmValue ret = ov.Handler(_hostCtx, args);
            SetHostReturn(rm, ret);
            return true;
        }

        private bool IntrinsicInterlockedCompareExchange(RuntimeMethod rm, InterlockedCompareExchangeIntrinsic intrinsic)
        {
            long location = ReadAbiScalarArgument(rm, 0);
            if (location == 0)
            {
                ThrowNullReference(_currentSafePointPc);
                return true;
            }

            int address = checked((int)location);
            ulong mask = intrinsic.Size switch
            {
                1 => 0xFFUL,
                2 => 0xFFFFUL,
                4 => 0xFFFFFFFFUL,
                8 => ulong.MaxValue,
                _ => throw new InvalidOperationException($"Unsupported Interlocked.CompareExchange size: {intrinsic.Size}.")
            };
            ulong value = unchecked((ulong)ReadAbiScalarArgument(rm, 1)) & mask;
            ulong comparand = unchecked((ulong)ReadAbiScalarArgument(rm, 2)) & mask;
            ulong original = intrinsic.Size switch
            {
                1 => ReadU8(address),
                2 => ReadU16(address),
                4 => unchecked((uint)ReadI32(address)),
                8 => unchecked((ulong)ReadI64(address)),
                _ => throw new InvalidOperationException()
            };

            if (original == comparand)
            {
                switch (intrinsic.Size)
                {
                    case 1:
                        WriteU8(address, unchecked((byte)value));
                        break;
                    case 2:
                        WriteU16(address, unchecked((ushort)value));
                        break;
                    case 4:
                        WriteI32(address, unchecked((int)value));
                        break;
                    case 8:
                        WriteI64(address, unchecked((long)value));
                        break;
                }
            }

            long result = intrinsic.Size switch
            {
                1 when intrinsic.IsSigned => unchecked((sbyte)original),
                2 when intrinsic.IsSigned => unchecked((short)original),
                4 when intrinsic.IsSigned => unchecked((int)original),
                1 => unchecked((byte)original),
                2 => unchecked((ushort)original),
                4 => unchecked((uint)original),
                8 => unchecked((long)original),
                _ => throw new InvalidOperationException()
            };
            SetGpr(MachineRegisters.ReturnValue0, result);
            return true;
        }

        private bool IntrinsicInterlockedExchange(RuntimeMethod rm, InterlockedExchangeIntrinsic intrinsic)
        {
            long location = ReadAbiScalarArgument(rm, 0);
            if (location == 0)
            {
                ThrowNullReference(_currentSafePointPc);
                return true;
            }

            int address = checked((int)location);
            ulong mask = intrinsic.Size switch
            {
                1 => 0xFFUL,
                2 => 0xFFFFUL,
                4 => 0xFFFFFFFFUL,
                8 => ulong.MaxValue,
                _ => throw new InvalidOperationException($"Unsupported Interlocked.Exchange size: {intrinsic.Size}.")
            };
            ulong value = unchecked((ulong)ReadAbiScalarArgument(rm, 1)) & mask;
            ulong original = intrinsic.Size switch
            {
                1 => ReadU8(address),
                2 => ReadU16(address),
                4 => unchecked((uint)ReadI32(address)),
                8 => unchecked((ulong)ReadI64(address)),
                _ => throw new InvalidOperationException()
            };

            switch (intrinsic.Size)
            {
                case 1:
                    WriteU8(address, unchecked((byte)value));
                    break;
                case 2:
                    WriteU16(address, unchecked((ushort)value));
                    break;
                case 4:
                    WriteI32(address, unchecked((int)value));
                    break;
                case 8:
                    WriteI64(address, unchecked((long)value));
                    break;
            }

            long result = intrinsic.Size switch
            {
                1 when intrinsic.IsSigned => unchecked((sbyte)original),
                2 when intrinsic.IsSigned => unchecked((short)original),
                4 when intrinsic.IsSigned => unchecked((int)original),
                1 => unchecked((byte)original),
                2 => unchecked((ushort)original),
                4 => unchecked((uint)original),
                8 => unchecked((long)original),
                _ => throw new InvalidOperationException()
            };
            SetGpr(MachineRegisters.ReturnValue0, result);
            return true;
        }

        private bool IntrinsicInterlockedExchangeAdd(RuntimeMethod rm, InterlockedExchangeAddIntrinsic intrinsic)
        {
            long location = ReadAbiScalarArgument(rm, 0);
            if (location == 0)
            {
                ThrowNullReference(_currentSafePointPc);
                return true;
            }

            int address = checked((int)location);
            long value = ReadAbiScalarArgument(rm, 1);
            long original;
            switch (intrinsic.Size)
            {
                case 4:
                    {
                        int oldValue = ReadI32(address);
                        WriteI32(address, unchecked(oldValue + (int)value));
                        original = oldValue;
                        break;
                    }
                case 8:
                    {
                        long oldValue = ReadI64(address);
                        WriteI64(address, unchecked(oldValue + value));
                        original = oldValue;
                        break;
                    }
                default:
                    throw new InvalidOperationException($"Unsupported Interlocked.ExchangeAdd size: {intrinsic.Size}.");
            }

            SetGpr(MachineRegisters.ReturnValue0, original);
            return true;
        }

        private bool IntrinsicInterlockedBitwise(RuntimeMethod rm, InterlockedBitwiseIntrinsic intrinsic, bool isAnd)
        {
            long location = ReadAbiScalarArgument(rm, 0);
            if (location == 0)
            {
                ThrowNullReference(_currentSafePointPc);
                return true;
            }

            int address = checked((int)location);
            long value = ReadAbiScalarArgument(rm, 1);
            long original;
            switch (intrinsic.Size)
            {
                case 4:
                    {
                        int oldValue = ReadI32(address);
                        WriteI32(address, isAnd ? oldValue & unchecked((int)value) : oldValue | unchecked((int)value));
                        original = intrinsic.IsSigned ? oldValue : unchecked((uint)oldValue);
                        break;
                    }
                case 8:
                    {
                        long oldValue = ReadI64(address);
                        WriteI64(address, isAnd ? oldValue & value : oldValue | value);
                        original = oldValue;
                        break;
                    }
                default:
                    throw new InvalidOperationException($"Unsupported Interlocked.Or or Interlocked.And size: {intrinsic.Size}.");
            }

            SetGpr(MachineRegisters.ReturnValue0, original);
            return true;
        }

        private bool TryInvokeIntrinsic(RuntimeMethod rm, CancellationToken ct)
        {
            if (RuntimeIntrinsics.TryResolve(rm, _rts.Target, out RuntimeIntrinsicInfo runtimeIntrinsic))
            {
                switch (runtimeIntrinsic.Id)
                {
                    case RuntimeIntrinsicId.InteropSys:
                        return IntrinsicInteropSys(rm);
                    case RuntimeIntrinsicId.InterlockedCompareExchange:
                        return IntrinsicInterlockedCompareExchange(rm, runtimeIntrinsic.CompareExchange);
                    case RuntimeIntrinsicId.InterlockedExchangeAdd:
                        return IntrinsicInterlockedExchangeAdd(rm, runtimeIntrinsic.ExchangeAdd);
                    case RuntimeIntrinsicId.InterlockedExchange:
                        return IntrinsicInterlockedExchange(rm, runtimeIntrinsic.Exchange);
                    case RuntimeIntrinsicId.InterlockedOr:
                        return IntrinsicInterlockedBitwise(rm, runtimeIntrinsic.Bitwise, isAnd: false);
                    case RuntimeIntrinsicId.InterlockedAnd:
                        return IntrinsicInterlockedBitwise(rm, runtimeIntrinsic.Bitwise, isAnd: true);
                    case RuntimeIntrinsicId.MemoryBarrier:
                        // The register VM runs one instruction at a time, so a barrier has nothing to order
                        return true;
                    default:
                        return false;
                }
            }

            if (rm.HasInternalCall && rm.DeclaringType.Namespace == "System.Runtime.InteropServices" && rm.DeclaringType.Name == "Marshal")
            {
                if (rm.Name == "AllocHGlobal")
                {
                    SetGpr(MachineRegisters.ReturnValue0, AllocateNativeMemory(checked((int)ReadAbiScalarArgument(rm, 0))));
                    return true;
                }
                if (rm.Name == "_TryAllocHGlobal")
                {
                    ulong size = (ulong)ReadAbiScalarArgument(rm, 0);
                    SetGpr(MachineRegisters.ReturnValue0, size <= int.MaxValue && TryAllocateNativeMemory((int)size, out int address) ? address : 0);
                    return true;
                }
                if (rm.Name == "_QueryCallSite")
                {
                    SetGpr(MachineRegisters.ReturnValue0, QueryCallSite((int)ReadAbiScalarArgument(rm, 0), (int)ReadAbiScalarArgument(rm, 1)));
                    return true;
                }
                if (rm.Name == "_LandAtCallSite")
                {
                    LandAtCallSite((int)ReadAbiScalarArgument(rm, 0), ReadAbiScalarArgument(rm, 1), ReadAbiScalarArgument(rm, 2));
                    return true;
                }
                if (rm.Name == "FreeHGlobal")
                {
                    int address = checked((int)ReadAbiScalarArgument(rm, 0));
                    foreach (VmThreadState thread in _threads)
                        if (address != 0 && address == thread.stackBase)
                            throw new AccessViolationException("A thread stack is not an unmanaged allocation.");
                    FreeNativeMemory(address);
                    return true;
                }
            }

            if (rm.HasInternalCall && rm.IsStatic && rm.DeclaringType.Namespace == "System.Runtime" &&
                rm.DeclaringType.Name == "InternalCalls" && rm.Name == "RhpNewFast")
            {
                SetReturnRef(AllocObject(_rts.GetTypeById(checked((int)ReadAbiScalarArgument(rm, 0)))));
                return true;
            }

            if (!rm.HasThis && rm.IsStatic && rm.HasInternalCall && rm.ParameterTypes.Length == 3 &&
                rm.ReturnType.PrimitiveKind == RuntimePrimitiveKind.Void &&
                ((rm.DeclaringType.Namespace == "System" && rm.DeclaringType.Name == "SpanHelpers" && rm.Name == "memmove") ||
                 (rm.DeclaringType.Namespace == "System.Runtime" && rm.DeclaringType.Name is "RuntimeImports" or "InternalCalls" && rm.Name == "RhBulkMoveWithWriteBarrier")))
            {
                long rawLength = ReadAbiScalarArgument(rm, 2);
                int size = checked((int)(_rts.Target.PointerSize == 8 ? unchecked((ulong)rawLength) : unchecked((uint)rawLength)));
                if (size != 0)
                {
                    int destination = checked((int)ReadAbiScalarArgument(rm, 0));
                    int source = checked((int)ReadAbiScalarArgument(rm, 1));
                    CheckIndirectAccess(destination, size, writable: true);
                    CheckIndirectAccess(source, size, writable: false);
                    _mem.AsSpan(source, size).CopyTo(_mem.AsSpan(destination, size));
                }
                return true;
            }

            if (rm.DeclaringType.Namespace == "System" &&
                rm.DeclaringType.Name == "SpanHelpers" &&
                rm.Name == "memset" &&
                !rm.HasThis &&
                rm.IsStatic &&
                rm.HasInternalCall &&
                rm.ParameterTypes.Length == 3 &&
                rm.ReturnType.PrimitiveKind == RuntimePrimitiveKind.Void)
            {
                long destination = ReadAbiScalarArgument(rm, 0);
                int value = unchecked((int)ReadAbiScalarArgument(rm, 1));
                long rawLength = ReadAbiScalarArgument(rm, 2);
                ulong length = _rts.Target.PointerSize == 8
                    ? unchecked((ulong)rawLength)
                    : unchecked((uint)rawLength);
                int size = checked((int)length);
                if (size != 0)
                {
                    int abs = checked((int)destination);
                    CheckIndirectAccess(abs, size, writable: true);
                    _mem.AsSpan(abs, size).Fill(unchecked((byte)value));
                }
                return true;
            }

            if (rm.DeclaringType.Namespace == "System.Threading" &&
                rm.DeclaringType.Name == "Thread" && rm.Name == "FastPollGC" &&
                !rm.HasThis && rm.IsStatic && rm.HasInternalCall &&
                rm.ParameterTypes.Length == 0 &&
                rm.ReturnType.PrimitiveKind == RuntimePrimitiveKind.Void)
            {
                YieldVmThread();
                MaybeCollectGarbage();
                return true;
            }

            if (rm.DeclaringType.Namespace == "System.Threading" &&
                rm.DeclaringType.Name == "Thread" &&
                rm.Name == "GetCurrentProcessorNumber" &&
                !rm.HasThis &&
                rm.IsStatic &&
                rm.HasInternalCall &&
                rm.ParameterTypes.Length == 0 &&
                rm.ReturnType.PrimitiveKind == RuntimePrimitiveKind.Int32)
            {
                //SetReturnI4(Thread.GetCurrentProcessorId());
                SetReturnI4(1);
                return true;
            }

            if (rm.DeclaringType.Namespace == "System" && rm.DeclaringType.Name == "Console" && rm.Name == "_Write")
                return IntrinsicConsoleWrite(rm, ct);

            if (IsSystemStringType(rm.DeclaringType) &&
                rm.HasInternalCall &&
                !rm.HasThis &&
                rm.Name == "FastAllocateString" &&
                rm.ParameterTypes.Length == 1)
            {
                int len = (int)ReadAbiScalarArgument(rm, 0);
                SetReturnRef(AllocStringUninitialized(len));
                return true;
            }

            if (rm.DeclaringType.Namespace == "System.Runtime" &&
                rm.DeclaringType.Name == "RuntimeImports" &&
                rm.HasInternalCall &&
                !rm.HasThis &&
                rm.IsStatic &&
                rm.Name == "RhAllocateNewArray" &&
                rm.ParameterTypes.Length == 2 &&
                rm.ReturnType.Kind == RuntimeTypeKind.Array &&
                rm.ReturnType.IsSzArray)
            {
                int length = (int)ReadAbiScalarArgument(rm, 0);
                SetReturnRef(AllocArray(rm.ReturnType, length));
                return true;
            }

            if (rm.DeclaringType.Namespace == "System" && rm.DeclaringType.Name == "Array")
            {
                if (!rm.HasThis && rm.Name == "ClearInternal" && rm.ParameterTypes.Length == 3)
                {
                    long arr = ReadAbiScalarArgument(rm, 0);
                    int index = (int)ReadAbiScalarArgument(rm, 1);
                    int len = (int)ReadAbiScalarArgument(rm, 2);
                    ClearArray(arr, index, len);
                    return true;
                }
                if (!rm.HasThis && rm.Name == "CopyInternal" && rm.ParameterTypes.Length == 5)
                {
                    bool ok = CopyArray(
                        ReadAbiScalarArgument(rm, 0),
                        (int)ReadAbiScalarArgument(rm, 1),
                        ReadAbiScalarArgument(rm, 2),
                        (int)ReadAbiScalarArgument(rm, 3),
                        (int)ReadAbiScalarArgument(rm, 4));
                    SetReturnI4(ok ? 1 : 0);
                    return true;
                }
            }

            if (rm.DeclaringType.Namespace == "System.Runtime.CompilerServices" && rm.DeclaringType.Name == "RuntimeHelpers")
            {
                if (!rm.HasThis && rm.Name == "IsReferenceOrContainsReferences" && rm.ParameterTypes.Length == 0)
                {
                    bool result = rm.MethodGenericArguments.Length == 1 && TypeIsReferenceOrContainsReferences(rm.MethodGenericArguments[0]);
                    SetReturnI4(result ? 1 : 0);
                    return true;
                }
                if (!rm.HasThis && rm.Name == "IsKnownConstant" && rm.ParameterTypes.Length == 1)
                {
                    SetReturnI4(0);
                    return true;
                }
                if (!rm.HasThis && rm.Name == "GetHashCode" && rm.ParameterTypes.Length == 1)
                {
                    long obj = ReadAbiScalarArgument(rm, 0);
                    SetReturnI4(unchecked((int)obj));
                    return true;
                }
            }

            if (rm.DeclaringType.Namespace == "System.Runtime.CompilerServices" && rm.DeclaringType.Name == "Unsafe")
                return IntrinsicUnsafe(rm);

            if (rm.DeclaringType.Namespace == "System.Runtime.InteropServices" && rm.DeclaringType.Name == "MemoryMarshal")
                return IntrinsicMemoryMarshal(rm);

            if (rm.DeclaringType.Namespace == "System.Runtime" && rm.DeclaringType.Name == "RuntimeImports" &&
                rm.Name is "RhGetArrayRank" or "RhGetArrayLength" or "RhGetArrayLowerBound")
            {
                long arrayRef = ReadAbiScalarArgument(rm, 0);
                RuntimeType arrayType = GetObjectTypeFromRef(arrayRef);
                int dimension = rm.Name == "RhGetArrayRank" ? 0 : (int)ReadAbiScalarArgument(rm, 1);
                if ((uint)dimension >= (uint)arrayType.ArrayRank)
                {
                    ThrowIndexOutOfRange(_pc - 1);
                    return true;
                }
                int result = rm.Name == "RhGetArrayRank" ? arrayType.ArrayRank : arrayType.IsSzArray
                    ? rm.Name == "RhGetArrayLength" ? ReadI32((int)arrayRef + ArrayLengthOffset) : 0
                    : ReadI32((int)arrayRef + ArrayDataOffset + (dimension + (rm.Name == "RhGetArrayLength" ? 0 : arrayType.ArrayRank)) * 4);
                SetReturnI4(result);
                return true;
            }

            if (rm.DeclaringType.Namespace == "System" && rm.DeclaringType.Name == "Object" && rm.Name == "MemberwiseClone")
            {
                int source = checked((int)ReadAbiScalarArgument(rm, 0));
                RuntimeType type = GetObjectTypeFromRef(source);
                if (!TryGetBlockFromObjectRef(source, out int block))
                    throw new AccessViolationException("Invalid object reference.");
                int size = ReadBlockSize(block) - BlockHeaderSize;
                _hostRoots.Add(source);
                try
                {
                    int clone = AllocHeapBytes(size, Math.Max(8, type.AlignOf));
                    source = _hostRoots[^1];
                    WriteI32(clone, type.TypeId);
                    WriteI32(clone + 4, GcFlagAllocated);
                    RegisterIfFinalizable(clone, type.TypeId);
                    _mem.AsSpan(source + ObjectHeaderSize, size - ObjectHeaderSize).CopyTo(_mem.AsSpan(clone + ObjectHeaderSize));
                    SetReturnRef(clone);
                }
                finally
                {
                    _hostRoots.RemoveAt(_hostRoots.Count - 1);
                }
                return true;
            }

            if (rm.DeclaringType.Namespace == "System.Runtime" && rm.DeclaringType.Name == "RuntimeImports" &&
                rm.Name is "RhGetObjectHashCode" or "RhTryGetObjectHashCode")
            {
                SetReturnI4(GetIdentityHash(checked((int)ReadAbiScalarArgument(rm, 0)), assign: rm.Name == "RhGetObjectHashCode"));
                return true;
            }

            // Type handles are type ids here; RuntimeHelpers.GetMethodTable is expanded by the importer.
            if (rm.DeclaringType.Namespace == "System.Runtime" && rm.DeclaringType.Name == "RuntimeImports" &&
                rm.Name.StartsWith("RhGetType", StringComparison.Ordinal))
            {
                RuntimeType type = _rts.GetTypeById(checked((int)ReadAbiScalarArgument(rm, 0)));
                if (rm.Name == "RhGetTypeFlags")
                {
                    SetReturnI4((int)RuntimeTypeNames.Flags(type));
                    return true;
                }
                if (rm.Name == "RhGetTypeCorElementType")
                {
                    SetReturnI4(RuntimeTypeNames.CorElementType(type));
                    return true;
                }
                switch (rm.Name)
                {
                    case "RhGetTypeEnumCount":
                        SetReturnI4(RuntimeTypeNames.EnumLiterals(type).Length);
                        return true;
                    case "RhGetTypeEnumValue":
                        SetGpr(MachineRegisters.ReturnValue0, unchecked((long)RuntimeTypeNames.EnumLiterals(type)[checked((int)ReadAbiScalarArgument(rm, 1))].Value));
                        return true;
                    case "RhGetTypeEnumName":
                        SetReturnRef(AllocStringFromManaged(RuntimeTypeNames.EnumLiterals(type)[checked((int)ReadAbiScalarArgument(rm, 1))].Name));
                        return true;
                    case "RhGetTypeElementType":
                        SetReturnI4((int)RuntimeMethodTables.ElementType(type));
                        return true;
                    case "RhGetTypeValueTypeSize":
                        SetReturnI4(type.SizeOf);
                        return true;
                    case "RhGetTypeContainsGCPointers":
                        SetReturnI4(InstanceContainsGcPointers(type) ? 1 : 0);
                        return true;
                    case "RhGetTypeIsFinalizable":
                        SetReturnI4(_rts.HasFinalizer(type) ? 1 : 0);
                        return true;
                    case "RhGetTypeHasComponentSize":
                        SetReturnI4(type.Kind == RuntimeTypeKind.Array || IsSystemStringType(type) ? 1 : 0);
                        return true;
                    case "RhGetTypeFinalizerCode":
                        {
                            RuntimeMethod finalizer = _rts.GetFinalizer(type) ?? throw new InvalidOperationException("Type has no finalizer.");
                            SetGpr(MachineRegisters.ReturnValue0, _image.GetMethod(finalizer.MethodId).EntryPc);
                            return true;
                        }
                    case "RhGetTypeNullableType":
                        SetReturnRef(type.GenericTypeArguments[0].TypeId);
                        return true;
                    case "RhGetTypeNullableValueOffset":
                        SetReturnI4(RuntimeMethodTables.NullableValueOffset(type));
                        return true;
                }
                string? text = rm.Name switch
                {
                    "RhGetTypeName" => RuntimeTypeNames.Name(type),
                    "RhGetTypeNamespace" => RuntimeTypeNames.Namespace(type),
                    "RhGetTypeFullName" => RuntimeTypeNames.FullName(type),
                    "RhGetTypeDisplayName" => RuntimeTypeNames.DisplayName(type),
                    "RhGetTypeAssemblyName" => type.AssemblyName,
                    _ => throw new NotSupportedException($"Unknown runtime type query {rm.Name}."),
                };
                SetReturnRef(text is null ? 0 : AllocStringFromManaged(text));
                return true;
            }

            if (RuntimeGcImports.Symbol(rm) is not null)
            {
                InvokeGcImport(rm);
                return true;
            }

            if (rm.HasInternalCall)
                throw new NotSupportedException($"InternalCall is not implemented: {rm.DeclaringType.Namespace}.{rm.DeclaringType.Name}.{rm.Name}");

            return false;
        }

        private bool IntrinsicInteropSys(RuntimeMethod rm)
        {
            if (TryThreadingInterop(rm))
                return true;
            switch (rm.Name)
            {
                case "GetNonCryptographicallySecureRandomBytes":
                case "GetCryptographicallySecureRandomBytes":
                    {
                        int size = checked((int)ReadAbiScalarArgument(rm, 1));
                        if (size != 0)
                        {
                            int address = checked((int)ReadAbiScalarArgument(rm, 0));
                            CheckIndirectAccess(address, size, writable: true);
                            RandomNumberGenerator.Fill(_mem.AsSpan(address, size));
                        }
                        SetZeroReturnIfNonVoid(rm);
                        return true;
                    }
                case "GetTimestamp":
                    SetGpr(MachineRegisters.ReturnValue0, (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000_000 / Stopwatch.Frequency));
                    return true;
                case "GetSystemTimeAsTicks":
                    SetGpr(MachineRegisters.ReturnValue0, DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks);
                    return true;
                case "GetLowResolutionTimestamp":
                    SetGpr(MachineRegisters.ReturnValue0, Environment.TickCount64);
                    return true;
                default:
                    throw new NotSupportedException($"Interop.Sys intrinsic is not implemented: {rm.Name}");
            }
        }

        private void SetZeroReturnIfNonVoid(RuntimeMethod rm)
        {
            if (rm.ReturnType.PrimitiveKind != RuntimePrimitiveKind.Void)
                SetReturnI4(0);
        }

        private bool IntrinsicConsoleWrite(RuntimeMethod rm, CancellationToken ct)
        {
            if (rm.HasThis || rm.ParameterTypes.Length != 1)
                throw new NotSupportedException("Console._Write intrinsic arity mismatch.");

            var p = rm.ParameterTypes[0];
            if (IsSystemStringType(p))
            {
                long s = ReadAbiScalarArgument(rm, 0);
                if (s != 0)
                {
                    RuntimeType type = ValidateStringRef(s);
                    int strAbs = checked((int)s);
                    int len = ReadI32(strAbs + StringLengthOffset);
                    int chars = strAbs + StringFirstCharOffset;
                    CheckIndirectAccess(chars, checked(len * 2), false);
                    for (int i = 0; i < len; i++)
                    {
                        if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
                        _textWriter.Write((char)ReadU16(chars + i * 2));
                    }
                }
                SetZeroReturnIfNonVoid(rm);
                return true;
            }

            if (p.Kind == RuntimeTypeKind.Pointer && p.ElementType is { Namespace: "System", Name: "Char" })
            {
                int abs = checked((int)ReadAbiScalarArgument(rm, 0));
                if (abs != 0)
                {
                    const int MaxChars = 8 * 1024;
                    for (int i = 0; i < MaxChars; i++)
                    {
                        if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
                        int pos = checked(abs + i * 2);
                        CheckIndirectAccess(pos, 2, false);
                        ushort ch = ReadU16(pos);
                        if (ch == 0) break;
                        _textWriter.Write((char)ch);
                    }
                }
                SetZeroReturnIfNonVoid(rm);
                return true;
            }

            if (p.Kind == RuntimeTypeKind.Pointer &&
                p.ElementType is not null && (p.ElementType.PrimitiveKind is RuntimePrimitiveKind.UInt8 or RuntimePrimitiveKind.Int8 ||
                (p.ElementType.Namespace == "System" && (p.ElementType.Name == "Byte" || p.ElementType.Name == "SByte"))))
            {
                int abs = checked((int)ReadAbiScalarArgument(rm, 0));
                if (abs != 0)
                {
                    const int MaxBytes = 8 * 1024;
                    int length = 0;
                    while (length < MaxBytes)
                    {
                        if ((length & 255) == 0) ct.ThrowIfCancellationRequested();
                        int pos = checked(abs + length);
                        CheckIndirectAccess(pos, 1, false);
                        if (ReadU8(pos) == 0) break;
                        ++length;
                    }
                    // The C library hands over whole UTF-8 sequences, so every string decodes on its own
                    ReadOnlySpan<byte> text = _mem.AsSpan(abs, length);
                    Span<char> characters = length <= 256 ? stackalloc char[256] : new char[length];
                    _textWriter.Write(characters[..Encoding.UTF8.GetChars(text, characters)]);
                }
                SetZeroReturnIfNonVoid(rm);
                return true;
            }

            if (p.Name.StartsWith("ReadOnlySpan`1", StringComparison.Ordinal))
            {
                long addr = ReadAbiAggregateAddress(rm, 0);
                RuntimeField? reference = null;
                RuntimeField? length = null;
                for (int i = 0; i < p.InstanceFields.Length; i++)
                {
                    if (p.InstanceFields[i].Name == "_reference") reference = p.InstanceFields[i];
                    else if (p.InstanceFields[i].Name == "_length") length = p.InstanceFields[i];
                }
                if (reference is null || length is null)
                    throw new NotSupportedException("ReadOnlySpan<char> intrinsic cannot locate fields.");

                int chars = checked((int)ReadSizedInteger(checked((int)addr + reference.Offset), reference.FieldType));
                int len = ReadI32(checked((int)addr + length.Offset));
                CheckIndirectAccess(chars, checked(len * 2), false);
                for (int i = 0; i < len; i++)
                {
                    if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
                    _textWriter.Write((char)ReadU16(chars + i * 2));
                }
                SetZeroReturnIfNonVoid(rm);
                return true;
            }

            throw new NotSupportedException("Console._Write intrinsic unsupported parameter: " + p.Namespace + "." + p.Name);
        }
        private bool IntrinsicUnsafe(RuntimeMethod rm)
        {
            string n = rm.Name;
            if (n == "SizeOf" && rm.MethodGenericArguments.Length == 1)
            {
                SetReturnI4(StorageSizeOf(rm.MethodGenericArguments[0]));
                return true;
            }
            if (n == "AreSame")
            {
                SetReturnI4(ReadAbiScalarArgument(rm, 0) == ReadAbiScalarArgument(rm, 1) ? 1 : 0);
                return true;
            }
            if (n == "ByteOffset")
            {
                SetReturnRef(checked(ReadAbiScalarArgument(rm, 1) - ReadAbiScalarArgument(rm, 0)));
                return true;
            }
            if (n == "Add" || n == "AddByteOffset")
            {
                long src = ReadAbiScalarArgument(rm, 0);
                long offs = ReadAbiScalarArgument(rm, 1);
                int elemSize = rm.MethodGenericArguments.Length >= 1 ? StorageSizeOf(rm.MethodGenericArguments[^1]) : 1;
                if (n == "Add") offs = checked(offs * elemSize);
                SetReturnRef(checked(src + offs));
                return true;
            }
            if (n == "As" || n == "AsRef")
            {
                SetReturnRef(ReadAbiScalarArgument(rm, 0));
                return true;
            }
            if (n == "ReadUnaligned")
            {
                long src = ReadAbiScalarArgument(rm, 0);
                RuntimeType t = rm.MethodGenericArguments[0];
                LoadTypedValueToReturn(checked((int)src), t);
                return true;
            }
            if (n == "WriteUnaligned")
            {
                long dst = ReadAbiScalarArgument(rm, 0);
                RuntimeType t = rm.MethodGenericArguments[0];
                StoreAbiArgumentToAddress(rm, 1, checked((int)dst), t);
                return true;
            }
            if (n == "BitCast" && rm.MethodGenericArguments.Length == 2)
            {
                RuntimeType from = rm.MethodGenericArguments[0];
                RuntimeType to = rm.MethodGenericArguments[1];
                if (StorageSizeOf(from) != StorageSizeOf(to))
                    throw new NotSupportedException("Unsafe.BitCast source and destination sizes differ.");
                LoadAbiArgumentBitsToReturn(rm, 0, from, to);
                return true;
            }
            return false;
        }

        private bool IntrinsicMemoryMarshal(RuntimeMethod rm)
        {
            if (rm.Name == "GetArrayDataReference" && rm.ParameterTypes.Length == 1)
            {
                long arr = ReadAbiScalarArgument(rm, 0);
                ValidateArrayRef(arr, out int arrAbs, out _);
                SetReturnRef(arrAbs + GetArrayDataOffset(arrAbs));
                return true;
            }
            if (rm.Name == "GetReference" && rm.ParameterTypes.Length == 1)
            {
                long spanAddr = ReadAbiAggregateAddress(rm, 0);
                RuntimeType spanType = rm.ParameterTypes[0];
                RuntimeField? refField = null;
                for (int i = 0; i < spanType.InstanceFields.Length; i++)
                    if (spanType.InstanceFields[i].Name == "_reference") refField = spanType.InstanceFields[i];
                if (refField is null) throw new NotSupportedException("Span reference field not found.");
                SetReturnRef(ReadNative(checked((int)spanAddr + refField.Offset)));
                return true;
            }
            if ((rm.Name == "Read" || rm.Name == "TryRead") && rm.ParameterTypes.Length >= 1 && rm.MethodGenericArguments.Length == 1)
            {
                RuntimeType valueType = rm.MethodGenericArguments[0];
                int spanAddr = checked((int)ReadAbiAggregateAddress(rm, 0));
                var span = ReadSpanFields(rm.ParameterTypes[0], spanAddr);
                int size = StorageSizeOf(valueType);
                if (rm.Name == "TryRead")
                {
                    if (span.Length < size)
                    {
                        int dst = checked((int)ReadAbiScalarArgument(rm, 1));
                        CheckIndirectAccess(dst, size, true);
                        _mem.AsSpan(dst, size).Clear();
                        SetReturnI4(0);
                        return true;
                    }
                    CopyTypedObject(checked((int)ReadAbiScalarArgument(rm, 1)), span.Reference, valueType);
                    SetReturnI4(1);
                    return true;
                }

                if (span.Length < size)
                    throw new ArgumentOutOfRangeException();
                LoadTypedValueToReturn(span.Reference, valueType);
                return true;
            }
            if ((rm.Name == "Write" || rm.Name == "TryWrite") && rm.ParameterTypes.Length >= 2 && rm.MethodGenericArguments.Length == 1)
            {
                RuntimeType valueType = rm.MethodGenericArguments[0];
                int spanAddr = checked((int)ReadAbiAggregateAddress(rm, 0));
                var span = ReadSpanFields(rm.ParameterTypes[0], spanAddr);
                int size = StorageSizeOf(valueType);
                if (span.Length < size)
                {
                    if (rm.Name == "TryWrite")
                    {
                        SetReturnI4(0);
                        return true;
                    }
                    throw new ArgumentOutOfRangeException();
                }

                StoreAbiArgumentToAddress(rm, 1, span.Reference, valueType);
                if (rm.Name == "TryWrite")
                    SetReturnI4(1);
                return true;
            }
            return false;
        }

        private readonly struct AbiArgumentSlice
        {
            public readonly AbiArgumentLocation Location;
            public readonly RegisterClass RegisterClass;
            public readonly int Offset;
            public readonly int Size;
            public readonly bool ContainsGcPointers;

            public AbiArgumentSlice(AbiArgumentLocation location, RegisterClass registerClass, int offset, int size, bool containsGcPointers = false)
            {
                Location = location;
                RegisterClass = registerClass;
                Offset = offset;
                Size = size;
                ContainsGcPointers = containsGcPointers;
            }
        }

        private int LogicalArgumentCount(RuntimeMethod method)
            => method.ParameterTypes.Length + (method.HasThis ? 1 : 0);

        private int HiddenReturnBufferInsertionIndex(RuntimeMethod method)
        {
            if ((CurrentInvocationCallFlags() & CallFlags.HiddenReturnBuffer) == 0)
                return -1;
            if (!MachineAbi.RequiresHiddenReturnBuffer(method))
                return -1;
            return MachineAbi.HiddenReturnBufferInsertionIndex(method, LogicalArgumentCount(method));
        }

        private long ReadHiddenReturnBufferAddress(RuntimeMethod method)
        {
            int insertion = HiddenReturnBufferInsertionIndex(method);
            if (insertion < 0)
                throw new InvalidOperationException("Current call has no hidden return buffer.");

            AbiArgumentLocation loc = GetHiddenReturnBufferLocation(method);
            return loc.IsRegister ? X(loc.Register) : ReadNative(GetAbiStackArgumentAddress(method, loc));
        }

        private AbiArgumentLocation GetHiddenReturnBufferLocation(RuntimeMethod method)
        {
            int insertionIndex = HiddenReturnBufferInsertionIndex(method);
            if (insertionIndex < 0)
                throw new InvalidOperationException("Current call has no hidden return buffer argument.");

            int general = 0;
            int floating = 0;
            int stack = 0;
            for (int i = 0; i < insertionIndex; i++)
                ConsumeAbiValue(GetLogicalArgumentType(method, i), ref general, ref floating, ref stack);

            return AssignScalarAbiLocation(RegisterClass.General, TargetArchitecture.PointerSize, ref general, ref floating, ref stack);
        }

        private ImmutableArray<AbiArgumentSlice> GetAbiArgumentSlices(RuntimeMethod method, int logicalIndex)
        {
            int argumentCount = LogicalArgumentCount(method);
            if ((uint)logicalIndex >= (uint)argumentCount)
                throw new ArgumentOutOfRangeException(nameof(logicalIndex));

            int general = 0;
            int floating = 0;
            int stack = 0;
            int hiddenInsertion = HiddenReturnBufferInsertionIndex(method);

            for (int i = 0; i < argumentCount; i++)
            {
                if (hiddenInsertion == i)
                    _ = AssignScalarAbiLocation(RegisterClass.General, TargetArchitecture.PointerSize, ref general, ref floating, ref stack);

                RuntimeType argType = GetLogicalArgumentType(method, i);
                if (i == logicalIndex)
                    return BuildAbiArgumentSlices(argType, ref general, ref floating, ref stack);

                ConsumeAbiValue(argType, ref general, ref floating, ref stack);
            }

            return ImmutableArray<AbiArgumentSlice>.Empty;
        }

        private ImmutableArray<AbiArgumentSlice> BuildAbiArgumentSlices(RuntimeType type, ref int general, ref int floating, ref int stack)
        {
            var abi = MachineAbi.ClassifyValue(type, MachineAbi.StackKindForType(type), isReturn: false);
            switch (abi.PassingKind)
            {
                case AbiValuePassingKind.Void:
                    return ImmutableArray<AbiArgumentSlice>.Empty;

                case AbiValuePassingKind.ScalarRegister:
                    {
                        RegisterClass registerClass = abi.RegisterClass == RegisterClass.Invalid ? RegisterClass.General : abi.RegisterClass;
                        int size = abi.Size <= 0 ? TargetArchitecture.PointerSize : abi.Size;
                        AbiArgumentLocation loc = AssignScalarAbiLocation(registerClass, size, ref general, ref floating, ref stack);
                        return ImmutableArray.Create(new AbiArgumentSlice(loc, registerClass, 0, size, abi.ContainsGcPointers));
                    }

                case AbiValuePassingKind.MultiRegister:
                    {
                        var segments = MachineAbi.GetRegisterSegments(abi);
                        var builder = ImmutableArray.CreateBuilder<AbiArgumentSlice>(segments.Length);
                        int aggregateStackSlot = -1;
                        int aggregateStackBaseOffset = 0;
                        for (int i = 0; i < segments.Length; i++)
                        {
                            AbiRegisterSegment segment = segments[i];
                            AbiArgumentLocation loc = AssignAggregateSegmentAbiLocation(
                                segment,
                                ref general,
                                ref floating,
                                ref stack,
                                ref aggregateStackSlot,
                                ref aggregateStackBaseOffset);
                            builder.Add(new AbiArgumentSlice(loc, segment.RegisterClass, segment.Offset, segment.Size, segment.ContainsGcPointers));
                        }
                        return builder.ToImmutable();
                    }

                case AbiValuePassingKind.Stack:
                case AbiValuePassingKind.Indirect:
                    {
                        int size = abi.Size <= 0 ? TargetArchitecture.PointerSize : abi.Size;
                        int stackSlot = stack;
                        stack = checked(stack + MachineAbi.StackSlotsForArgumentSize(size));
                        AbiArgumentLocation loc = AbiArgumentLocation.ForStack(RegisterClass.General, stackSlot, 0, size);
                        return ImmutableArray.Create(new AbiArgumentSlice(loc, RegisterClass.General, 0, size, abi.ContainsGcPointers));
                    }

                default:
                    throw new InvalidOperationException("Unsupported ABI argument passing kind: " + abi.PassingKind);
            }
        }

        private void ConsumeAbiValue(RuntimeType type, ref int general, ref int floating, ref int stack)
        {
            var abi = MachineAbi.ClassifyValue(type, MachineAbi.StackKindForType(type), isReturn: false);
            if (abi.PassingKind == AbiValuePassingKind.Void)
                return;
            if (abi.PassingKind == AbiValuePassingKind.ScalarRegister)
            {
                _ = AssignScalarAbiLocation(abi.RegisterClass, abi.Size, ref general, ref floating, ref stack);
                return;
            }
            if (abi.PassingKind == AbiValuePassingKind.MultiRegister)
            {
                int aggregateStackSlot = -1;
                int aggregateStackBaseOffset = 0;
                var segments = MachineAbi.GetRegisterSegments(abi);
                for (int i = 0; i < segments.Length; i++)
                {
                    _ = AssignAggregateSegmentAbiLocation(
                        segments[i],
                        ref general,
                        ref floating,
                        ref stack,
                        ref aggregateStackSlot,
                        ref aggregateStackBaseOffset);
                }
                return;
            }
            int stackSize = abi.Size <= 0 ? TargetArchitecture.PointerSize : abi.Size;
            stack = checked(stack + MachineAbi.StackSlotsForArgumentSize(stackSize));
        }

        private long ReadAbiValueBits(RuntimeMethod method, int logicalIndex, RuntimeType type, int size)
        {
            var slices = GetAbiArgumentSlices(method, logicalIndex);
            if (slices.Length == 1)
            {
                AbiArgumentSlice slice = slices[0];
                if (slice.Location.IsRegister)
                    return slice.RegisterClass == RegisterClass.Float ? GetFpr((byte)slice.Location.Register) : X(slice.Location.Register);

                int addr = GetAbiStackArgumentAddress(method, slice.Location);
                return ReadRawBits(addr, Math.Min(size, slice.Size));
            }

            int temp = MaterializeAbiArgumentToStack(method, logicalIndex, type);
            return ReadRawBits(temp, size);
        }

        private int MaterializeAbiArgumentToStack(RuntimeMethod method, int logicalIndex, RuntimeType type)
        {
            int size = StorageSizeOf(type);
            int align = type.IsReferenceType || type.Kind is RuntimeTypeKind.Pointer or RuntimeTypeKind.FunctionPointer or RuntimeTypeKind.ByRef or RuntimeTypeKind.TypeParam
                    ? TargetArchitecture.PointerSize
                    : Math.Max(1, type.AlignOf);
            int dst = StackAllocBytes(size, align);
            var slices = GetAbiArgumentSlices(method, logicalIndex);
            for (int i = 0; i < slices.Length; i++)
            {
                AbiArgumentSlice slice = slices[i];
                int count = Math.Min(slice.Size, size - slice.Offset);
                if (count <= 0)
                    continue;

                int target = checked(dst + slice.Offset);
                if (slice.Location.IsRegister)
                {
                    long bits = slice.RegisterClass == RegisterClass.Float
                        ? GetFpr((byte)slice.Location.Register)
                        : X(slice.Location.Register);
                    WriteRawBits(target, bits, count);
                }
                else
                {
                    int source = GetAbiStackArgumentAddress(method, slice.Location);
                    CopyBlock(target, source, count);
                }
            }
            return dst;
        }

        private long ReadRawBits(int abs, int size)
        {
            return size switch
            {
                1 => ReadU8(abs),
                2 => ReadU16(abs),
                4 => unchecked((uint)ReadI32(abs)),
                8 => ReadI64(abs),
                _ => throw new InvalidOperationException($"Unsupported ABI scalar bit size: {size}"),
            };
        }

        private void WriteRawBits(int abs, long value, int size)
        {
            switch (size)
            {
                case 1: WriteU8(abs, unchecked((byte)value)); return;
                case 2: WriteU16(abs, unchecked((ushort)value)); return;
                case 4: WriteI32(abs, unchecked((int)value)); return;
                case 8: WriteI64(abs, value); return;
                default: throw new InvalidOperationException($"Unsupported ABI scalar bit size: {size}");
            }
        }

        private static MachineRegister ReturnRegister(RegisterClass registerClass, ref int generalIndex, ref int floatIndex)
        {
            if (registerClass == RegisterClass.Float)
            {
                return floatIndex++ switch
                {
                    0 => MachineRegisters.FloatReturnValue0,
                    1 => MachineRegisters.FloatReturnValue1,
                    _ => throw new InvalidOperationException("Too many floating return registers."),
                };
            }

            if (registerClass == RegisterClass.General)
            {
                return generalIndex++ switch
                {
                    0 => MachineRegisters.ReturnValue0,
                    1 => MachineRegisters.ReturnValue1,
                    _ => throw new InvalidOperationException("Too many integer return registers."),
                };
            }

            throw new InvalidOperationException("Invalid ABI return register class.");
        }

        private (int Reference, int Length) ReadSpanFields(RuntimeType spanType, int spanAddr)
        {
            RuntimeField? refField = null;
            RuntimeField? lenField = null;
            for (int i = 0; i < spanType.InstanceFields.Length; i++)
            {
                RuntimeField f = spanType.InstanceFields[i];
                if (f.Name == "_reference") refField = f;
                else if (f.Name == "_length") lenField = f;
            }
            if (refField is null || lenField is null)
                throw new NotSupportedException("Span-like intrinsic cannot locate _reference/_length fields.");

            int reference = checked((int)ReadSizedInteger(spanAddr + refField.Offset, refField.FieldType));
            int length = ReadI32(spanAddr + lenField.Offset);
            if (length < 0)
                throw new InvalidOperationException("Corrupted span length.");
            return (reference, length);
        }

        private long ReadThisArgumentReference(RuntimeMethod method)
        {
            if (!method.HasThis)
                throw new InvalidOperationException("Method has no this argument.");
            return ReadAbiScalarArgument(method, 0);
        }

        private void SetThisArgumentReference(RuntimeMethod method, long value)
        {
            if (!method.HasThis)
                throw new InvalidOperationException("Method has no this argument.");
            WriteAbiScalarArgument(method, 0, value);
        }

        private long ReadAbiScalarArgument(RuntimeMethod method, int logicalIndex)
        {
            RuntimeType type = GetLogicalArgumentType(method, logicalIndex);
            var abi = MachineAbi.ClassifyValue(type, MachineAbi.StackKindForType(type), isReturn: false);
            var slices = GetAbiArgumentSlices(method, logicalIndex);
            if (slices.Length == 0)
                return 0;

            if (abi.PassingKind == AbiValuePassingKind.ScalarRegister)
            {
                AbiArgumentSlice slice = slices[0];
                if (slice.Location.IsRegister)
                    return slice.RegisterClass == RegisterClass.Float ? GetFpr((byte)slice.Location.Register) : X(slice.Location.Register);
                return ReadSizedInteger(GetAbiStackArgumentAddress(method, slice.Location), type);
            }

            if (abi.PassingKind == AbiValuePassingKind.MultiRegister && StorageSizeOf(type) <= 8)
            {
                int temp = MaterializeAbiArgumentToStack(method, logicalIndex, type);
                return ReadSizedInteger(temp, type);
            }

            return ReadAbiAggregateAddress(method, logicalIndex);
        }

        private void WriteAbiScalarArgument(RuntimeMethod method, int logicalIndex, long value)
        {
            RuntimeType type = GetLogicalArgumentType(method, logicalIndex);
            var slices = GetAbiArgumentSlices(method, logicalIndex);
            if (slices.Length == 0)
                return;
            if (slices.Length != 1)
                throw new InvalidOperationException("Scalar ABI write expected a single storage location.");

            AbiArgumentSlice slice = slices[0];
            if (slice.Location.IsRegister)
            {
                if (slice.RegisterClass == RegisterClass.Float)
                    SetFpr((byte)slice.Location.Register, value);
                else
                    SetGpr(slice.Location.Register, value);
                return;
            }

            int size = Math.Min(slice.Size, Math.Max(1, Math.Min(StorageSizeOf(type), TargetArchitecture.PointerSize)));
            WriteRawBits(GetAbiStackArgumentAddress(method, slice.Location), value, size);
        }

        private long ReadAbiAggregateAddress(RuntimeMethod method, int logicalIndex)
        {
            RuntimeType t = GetLogicalArgumentType(method, logicalIndex);
            var abi = MachineAbi.ClassifyValue(t, MachineAbi.StackKindForType(t), isReturn: false);
            if (abi.PassingKind == AbiValuePassingKind.ScalarRegister && (t.Kind == RuntimeTypeKind.ByRef || t.Kind == RuntimeTypeKind.Pointer || t.Kind == RuntimeTypeKind.FunctionPointer || t.IsReferenceType))
                return ReadAbiScalarArgument(method, logicalIndex);

            var slices = GetAbiArgumentSlices(method, logicalIndex);
            if (slices.Length == 1 && slices[0].Location.IsStack && abi.PassingKind != AbiValuePassingKind.MultiRegister)
                return GetAbiStackArgumentAddress(method, slices[0].Location);

            return MaterializeAbiArgumentToStack(method, logicalIndex, t);
        }

        private RuntimeType GetLogicalArgumentType(RuntimeMethod method, int logicalIndex)
        {
            if (method.HasThis)
            {
                if (logicalIndex == 0)
                    return method.DeclaringType.IsValueType ? _rts.GetByRefType(method.DeclaringType) : method.DeclaringType;
                logicalIndex--;
            }
            if ((uint)logicalIndex >= (uint)method.ParameterTypes.Length)
                throw new ArgumentOutOfRangeException(nameof(logicalIndex));
            return method.ParameterTypes[logicalIndex];
        }

        private AbiArgumentLocation AssignScalarAbiLocation(RegisterClass rc, int size, ref int general, ref int floating, ref int stack)
        {
            int actualSize = size <= 0 ? TargetArchitecture.PointerSize : size;
            if (rc == RegisterClass.Float)
            {
                var r = MachineRegisters.GetFloatArgumentRegister(floating++);
                if (r != MachineRegister.Invalid) return AbiArgumentLocation.ForRegister(RegisterClass.Float, r, actualSize);
                return AbiArgumentLocation.ForStack(RegisterClass.Float, stack++, 0, actualSize);
            }
            if (rc == RegisterClass.General || rc == RegisterClass.Invalid)
            {
                var r = MachineRegisters.GetIntegerArgumentRegister(general++);
                if (r != MachineRegister.Invalid) return AbiArgumentLocation.ForRegister(RegisterClass.General, r, actualSize);
                return AbiArgumentLocation.ForStack(RegisterClass.General, stack++, 0, actualSize);
            }
            throw new InvalidOperationException("Invalid ABI register class.");
        }

        private AbiArgumentLocation AssignAggregateSegmentAbiLocation(
            AbiRegisterSegment segment,
            ref int general,
            ref int floating,
            ref int stack,
            ref int aggregateStackSlot,
            ref int aggregateStackBaseOffset)
        {
            MachineRegister reg;
            if (segment.RegisterClass == RegisterClass.Float)
            {
                reg = MachineRegisters.GetFloatArgumentRegister(floating++);
                if (reg != MachineRegister.Invalid)
                    return AbiArgumentLocation.ForRegister(RegisterClass.Float, reg, segment.Size);
            }
            else if (segment.RegisterClass == RegisterClass.General)
            {
                reg = MachineRegisters.GetIntegerArgumentRegister(general++);
                if (reg != MachineRegister.Invalid)
                    return AbiArgumentLocation.ForRegister(RegisterClass.General, reg, segment.Size);
            }
            else
            {
                throw new InvalidOperationException("Invalid ABI aggregate segment register class.");
            }

            if (aggregateStackSlot < 0)
            {
                aggregateStackSlot = stack;
                aggregateStackBaseOffset = segment.Offset;
            }

            int stackOffset = checked(segment.Offset - aggregateStackBaseOffset);
            int requiredSlots = MachineAbi.StackSlotsForArgumentSize(checked(stackOffset + Math.Max(1, segment.Size)));
            int requiredStackIndex = checked(aggregateStackSlot + requiredSlots);
            if (stack < requiredStackIndex)
                stack = requiredStackIndex;

            return AbiArgumentLocation.ForStack(
                segment.RegisterClass,
                aggregateStackSlot,
                stackOffset,
                segment.Size);
        }

        private int GetCurrentOutgoingArgumentBase()
        {
            if (_currentMethodIndex < 0)
                throw new InvalidOperationException("No current method for outgoing argument address.");

            MethodRecord method = _image.Methods[_currentMethodIndex];
            int outgoingBaseOffset = method.OutgoingArgumentAreaOffset;
            if (outgoingBaseOffset < 0)
                throw new InvalidOperationException("Corrupted method outgoing argument area metadata.");

            long frameBase = (((MethodFlags)method.Flags & MethodFlags.UsesFramePointer) != 0)
                ? X(MachineRegisters.FramePointer)
                : X(MachineRegisters.StackPointer);

            int addr = checked((int)frameBase + outgoingBaseOffset);
            CheckStackRange(addr, 0);
            return addr;
        }

        private int GetOutgoingArgAddress(int stackIndex)
        {
            if (stackIndex < 0) throw new ArgumentOutOfRangeException(nameof(stackIndex));

            int slotSize = MachineAbi.StackArgumentSlotSize;
            int slotOffset = checked(stackIndex * slotSize);
            int addr = checked(GetCurrentOutgoingArgumentBase() + slotOffset);
            CheckStackRange(addr, slotSize);
            return addr;
        }

        private int GetIncomingArgAddress(int stackIndex)
        {
            if (stackIndex < 0) throw new ArgumentOutOfRangeException(nameof(stackIndex));
            long baseAddress = TopIncomingStackArgBase();
            if (baseAddress == 0)
                return GetOutgoingArgAddress(stackIndex);

            int slotSize = MachineAbi.StackArgumentSlotSize;
            int addr = checked((int)baseAddress + checked(stackIndex * slotSize));
            CheckStackRange(addr, slotSize);
            return addr;
        }

        private int GetAbiStackArgumentAddress(RuntimeMethod method, AbiArgumentLocation location)
        {
            int slotBase = IsReadingCurrentManagedInvocation(method)
                ? GetIncomingArgAddress(location.StackSlotIndex)
                : GetOutgoingArgAddress(location.StackSlotIndex);
            return checked(slotBase + location.StackOffset);
        }

        private void LoadAbiArgumentToReturn(RuntimeMethod rm, int logicalIndex, RuntimeType type)
            => LoadAbiArgumentBitsToReturn(rm, logicalIndex, type, type);

        private void LoadAbiArgumentBitsToReturn(RuntimeMethod rm, int logicalIndex, RuntimeType sourceType, RuntimeType returnType)
        {
            int size = StorageSizeOf(returnType);
            var returnAbi = MachineAbi.ClassifyValue(returnType, MachineAbi.StackKindForType(returnType), isReturn: true);
            if (returnAbi.PassingKind == AbiValuePassingKind.ScalarRegister)
            {
                long raw = ReadAbiValueBits(rm, logicalIndex, sourceType, size);
                if (returnAbi.RegisterClass == RegisterClass.Float)
                    SetFpr(MachineRegisters.FloatReturnValue0, raw);
                else
                    SetGpr(MachineRegisters.ReturnValue0, raw);
                return;
            }

            int source = MaterializeAbiArgumentToStack(rm, logicalIndex, sourceType);
            LoadTypedValueToReturn(source, returnType);
        }

        private void LoadTypedValueToReturn(int abs, RuntimeType type)
        {
            var abi = MachineAbi.ClassifyValue(type, MachineAbi.StackKindForType(type), isReturn: true);
            if (abi.PassingKind == AbiValuePassingKind.Void)
                return;

            if (abi.PassingKind == AbiValuePassingKind.ScalarRegister)
            {
                if (abi.RegisterClass == RegisterClass.Float)
                    SetFpr(MachineRegisters.FloatReturnValue0, StorageSizeOf(type) == 4 ? (uint)ReadI32(abs) : ReadI64(abs));
                else
                    SetGpr(MachineRegisters.ReturnValue0, ReadSizedInteger(abs, type));
                return;
            }

            if (abi.PassingKind == AbiValuePassingKind.MultiRegister)
            {
                var segments = MachineAbi.GetRegisterSegments(abi);
                int generalReturnIndex = 0;
                int floatReturnIndex = 0;
                for (int i = 0; i < segments.Length; i++)
                {
                    AbiRegisterSegment segment = segments[i];
                    long bits = ReadRawBits(abs + segment.Offset, segment.Size);
                    MachineRegister reg = ReturnRegister(segment.RegisterClass, ref generalReturnIndex, ref floatReturnIndex);
                    if (segment.RegisterClass == RegisterClass.Float)
                        SetFpr(reg, bits);
                    else
                        SetGpr(reg, bits);
                }
                return;
            }

            if (_activeCallTargetMethod is null)
                throw new InvalidOperationException("Hidden return buffer requires an active internal call target.");
            int retBuffer = checked((int)ReadHiddenReturnBufferAddress(_activeCallTargetMethod));
            CopyTypedObject(retBuffer, abs, type);
            SetReturnRef(retBuffer);
        }

        private void StoreAbiArgumentToAddress(RuntimeMethod rm, int logicalIndex, int abs, RuntimeType type)
        {
            var abi = MachineAbi.ClassifyValue(type, MachineAbi.StackKindForType(type), isReturn: false);
            if (abi.PassingKind == AbiValuePassingKind.ScalarRegister)
            {
                long raw = ReadAbiScalarArgument(rm, logicalIndex);
                if (abi.RegisterClass == RegisterClass.Float)
                {
                    if (StorageSizeOf(type) == 4) WriteI32(abs, unchecked((int)(uint)raw));
                    else WriteI64(abs, raw);
                }
                else
                {
                    WriteSizedInteger(abs, type, raw);
                }
                return;
            }

            int source = checked((int)ReadAbiAggregateAddress(rm, logicalIndex));
            CopyTypedObject(abs, source, type);
        }

        private int EA(InstrDesc ins)
        {
            long baseValue = Aux.MemoryBase(ins.Aux) switch
            {
                MemoryBase.Register => GetGpr(ins.Rs1),
                MemoryBase.StackPointer => X(MachineRegisters.StackPointer),
                MemoryBase.FramePointer => X(MachineRegisters.FramePointer),
                MemoryBase.GlobalPointer => X(MachineRegisters.GlobalPointer),
                MemoryBase.ThreadPointer => X(MachineRegisters.ThreadPointer),
                _ => throw new InvalidOperationException("Invalid memory base."),
            };
            long index = ins.Rs2 == RegisterVmIsa.InvalidRegister ? 0 : GetGpr(ins.Rs2) << Aux.MemoryScaleLog2(ins.Aux);
            long abs64 = checked(baseValue + index + ins.Imm);
            if (abs64 < int.MinValue || abs64 > int.MaxValue)
                throw new InvalidOperationException("Effective address overflow.");
            return (int)abs64;
        }

        private bool TryGetAddress(byte reg, int pc, out int abs)
        {
            long v = GetGpr(reg);
            if (v == 0)
            {
                ThrowNullReference(pc);
                abs = 0;
                return false;
            }
            if (v < int.MinValue || v > int.MaxValue) throw new InvalidOperationException("Address outside VM address space.");
            abs = (int)v;
            return true;
        }

        private int LoadVTableEntry(long receiverRef, int slot)
        {
            if (slot < 0)
                throw new MissingMethodException($"Invalid virtual dispatch slot {slot}.");

            int typeId = GetObjectRuntimeTypeId(receiverRef);
            if (!_image.TypeLayoutIndexByRuntimeTypeId.TryGetValue(typeId, out int typeLayoutIndex))
                throw new TypeLoadException($"Runtime type {typeId} has no execution layout.");

            TypeLayoutRecord layout = TypeLayout(typeLayoutIndex);
            if ((uint)slot >= (uint)layout.VTableCount || layout.VTableStartIndex < 0)
                throw new MissingMethodException($"Virtual dispatch slot {slot} is absent for runtime type {typeId}.");

            int vtableIndex = checked(layout.VTableStartIndex + slot);
            if ((uint)vtableIndex >= (uint)_image.VTables.Length)
                throw new MissingMethodException($"Virtual dispatch slot {slot} is outside the linked vtable for runtime type {typeId}.");

            int targetPc = _image.VTables[vtableIndex].TargetPc;
            if (targetPc < 0)
                throw new MissingMethodException($"Virtual dispatch slot {slot} has no linked target for runtime type {typeId}.");

            return targetPc;
        }

        private TypeLayoutRecord TypeLayout(long index)
        {
            int i = checked((int)index);
            if ((uint)i >= (uint)_image.TypeLayouts.Length)
                throw new InvalidOperationException($"Invalid type layout index: {i}");
            return _image.TypeLayouts[i];
        }

        private int TypeLayoutIndexForRuntimeType(RuntimeType type)
        {
            if (!_image.TypeLayoutIndexByRuntimeTypeId.TryGetValue(type.TypeId, out int index))
                throw new TypeLoadException($"Runtime type {type.TypeId} has no execution layout.");
            return index;
        }


        private void LoadFieldInt(InstrDesc ins, int size, bool signed, int pc)
        {
            if (!TryGetInstanceFieldAddress(ins, GetGpr(ins.Rs1), false, pc, out int abs))
                return;
            long v = size switch
            {
                1 => signed ? (sbyte)ReadU8(abs) : ReadU8(abs),
                2 => signed ? (short)ReadU16(abs) : ReadU16(abs),
                _ => throw new ArgumentOutOfRangeException(nameof(size)),
            };
            SetGpr(ins.Rd, v);
        }

        private bool TryArrayEA(InstrDesc ins, int pc, out int abs)
        {
            return TryGetArrayElementAddress(ins, TypeLayout(ins.Imm), pc, out abs);
        }

        private void LoadElemInt(InstrDesc ins, int size, bool signed, int pc)
        {
            if (!TryArrayEA(ins, pc, out int abs))
                return;
            long v = size switch
            {
                1 => signed ? (sbyte)ReadU8Unchecked(abs) : ReadU8Unchecked(abs),
                2 => signed ? (short)ReadU16Unchecked(abs) : ReadU16Unchecked(abs),
                _ => throw new ArgumentOutOfRangeException(nameof(size)),
            };
            SetGpr(ins.Rd, v);
        }
        private bool TryGetInstanceFieldAddress(InstrDesc instruction, long receiver, bool writable, int pc, out int abs)
        {
            if (receiver == 0 && (Aux.FieldInstructionFlags(instruction.Aux) & InstructionFlags.NoNullCheck) == 0)
            {
                ThrowNullReference(pc);
                abs = 0;
                return false;
            }
            int offset = InstrDesc.FieldOffset(instruction.Imm);
            int size = InstrDesc.FieldSize(instruction.Imm);
            FieldAccessFlags flags = Aux.FieldFlags(instruction.Aux);
            bool declaringTypeIsValueType = (flags & FieldAccessFlags.DeclaringTypeIsValueType) != 0;
            abs = GetInstanceFieldAddress(offset, size, declaringTypeIsValueType, receiver, writable);
            return true;
        }

        private int GetInstanceFieldAddress(int offset, int size, bool declaringTypeIsValueType, long receiver, bool writable)
        {
            if (receiver < int.MinValue || receiver > int.MaxValue)
                throw new AccessViolationException("Field receiver is outside VM address space.");

            int receiverAbs = (int)receiver;
            bool boxedValueReceiver = declaringTypeIsValueType && TryGetObjectTypeIdFromExactRef(receiverAbs, out _);
            int abs = checked(receiverAbs + (boxedValueReceiver ? ObjectHeaderSize : 0) + offset);

            if (declaringTypeIsValueType && !boxedValueReceiver)
            {
                CheckIndirectAccess(abs, size, writable);
                return abs;
            }

            if (receiverAbs < _heapBase)
                CheckStackRange(abs, size);
            else
                CheckHeapAccess(abs, size);
            if (writable) CheckWritableRange(abs, size);
            return abs;
        }


        private int EnsureStaticStorage(TypeLayoutRecord type)
        {
            if (_staticBaseByTypeId.TryGetValue(type.RuntimeTypeId, out int abs))
                return abs;

            if (type.StaticSize <= 0)
            {
                _staticBaseByTypeId[type.RuntimeTypeId] = 0;
                return 0;
            }

            abs = AllocRawHeapBytes(type.StaticSize, Math.Max(8, type.StaticAlign));
            Array.Clear(_mem, abs, type.StaticSize);
            _staticBaseByTypeId[type.RuntimeTypeId] = abs;
            if (abs + type.StaticSize > _heapFloor)
                _heapFloor = abs + type.StaticSize;
            return abs;
        }

        private int EnsureStaticStorage(RuntimeType type)
        {
            if (_staticBaseByTypeId.TryGetValue(type.TypeId, out int abs))
                return abs;
            _ = _rts.GetStorageSizeAlign(type);

            if (type.StaticSize <= 0)
            {
                if (type.StaticFields.Length != 0 && type.ThreadStaticSize <= 0)
                {
                    throw new InvalidOperationException(
                        $"Static layout was not computed for '{type.Namespace}.{type.Name}'. " +
                        $"StaticFields={type.StaticFields.Length}, StaticSize={type.StaticSize}.");
                }

                _staticBaseByTypeId[type.TypeId] = 0;
                return 0;
            }
            abs = AllocRawHeapBytes(type.StaticSize, Math.Max(8, type.StaticAlign));
            Array.Clear(_mem, abs, type.StaticSize);
            _staticBaseByTypeId[type.TypeId] = abs;
            if (abs + type.StaticSize > _heapFloor)
                _heapFloor = abs + type.StaticSize;
            return abs;
        }

        private int AllocObject(TypeLayoutRecord type)
        {
            int payloadSize = type.IsValueType ? type.Size : Math.Max(0, type.InstanceSize - ObjectHeaderSize);
            int size = checked(ObjectHeaderSize + payloadSize);
            int obj = AllocHeapBytes(Math.Max(ObjectHeaderSize, size), Math.Max(8, type.Align));
            WriteI32(obj, type.RuntimeTypeId);
            WriteI32(obj + 4, GcFlagAllocated);
            if (size > ObjectHeaderSize)
                _mem.AsSpan(obj + ObjectHeaderSize, size - ObjectHeaderSize).Clear();
            RegisterIfFinalizable(obj, type.RuntimeTypeId);
            return obj;
        }

        private int FinalizerDrainMethodIndex()
        {
            if (_finalizerDrainMethodIndex is int resolved)
                return resolved;

            int index = -1;
            for (int i = 0; i < _image.Methods.Length; i++)
            {
                int methodId = _image.Methods[i].RuntimeMethodId;
                if (methodId >= 0 && RuntimeGcImports.IsFinalizerDrain(_rts.GetMethodById(methodId)))
                {
                    index = i;
                    break;
                }
            }
            _finalizerDrainMethodIndex = index;
            return index;
        }

        // The one allocation instruction also makes the choice of a native allocator helper
        private void RegisterIfFinalizable(int obj, int typeId)
        {
            if (FinalizerDrainMethodIndex() >= 0 && _rts.HasFinalizer(_rts.GetTypeById(typeId)))
                _finalizerQueue.Add(obj);
        }

        private void EnterFinalizerDrain()
        {
            int snapshotIndex = SaveRegisterSnapshot();
            EnterManagedFrame(FinalizerDrainMethodIndex(), _pc, CallFlags.None);
            SetTopRegisterSnapshotIndex(snapshotIndex);
        }

        private void InvokeGcImport(RuntimeMethod rm)
        {
            switch (rm.Name)
            {
                case "RhpHandleAlloc":
                    SetGpr(MachineRegisters.ReturnValue0, AllocGcHandle(
                        (GcHandleKind)(int)ReadAbiScalarArgument(rm, 1), checked((int)ReadAbiScalarArgument(rm, 0)), 0));
                    return;
                case "RhpHandleAllocDependent":
                    SetGpr(MachineRegisters.ReturnValue0, AllocGcHandle(
                        GcHandleKind.Dependent, checked((int)ReadAbiScalarArgument(rm, 0)), checked((int)ReadAbiScalarArgument(rm, 1))));
                    return;
                case "RhHandleFree":
                    {
                        int index = GcHandleIndex(ReadAbiScalarArgument(rm, 0));
                        _gcHandles[index] = new GcHandleSlot { Secondary = _gcHandleFree, Kind = GcHandleKind.Free };
                        _gcHandleFree = index;
                        return;
                    }
                case "RhHandleGet":
                    SetReturnRef(_gcHandles[GcHandleIndex(ReadAbiScalarArgument(rm, 0))].Object);
                    return;
                case "RhHandleSet":
                    {
                        int index = GcHandleIndex(ReadAbiScalarArgument(rm, 0));
                        GcHandleSlot slot = _gcHandles[index];
                        slot.Object = checked((int)ReadAbiScalarArgument(rm, 1));
                        _gcHandles[index] = slot;
                        return;
                    }
                case "RhHandleGetDependent":
                    {
                        GcHandleSlot slot = _gcHandles[GcHandleIndex(ReadAbiScalarArgument(rm, 0))];
                        WriteNative(checked((int)ReadAbiScalarArgument(rm, 1)), slot.Object != 0 ? slot.Secondary : 0);
                        SetReturnRef(slot.Object);
                        return;
                    }
                case "RhHandleSetDependentSecondary":
                    {
                        int index = GcHandleIndex(ReadAbiScalarArgument(rm, 0));
                        GcHandleSlot slot = _gcHandles[index];
                        slot.Secondary = checked((int)ReadAbiScalarArgument(rm, 1));
                        _gcHandles[index] = slot;
                        return;
                    }
                case "RhSuppressFinalize":
                    {
                        int obj = checked((int)ReadAbiScalarArgument(rm, 0));
                        if (_rts.HasFinalizer(GetObjectTypeFromRef(obj)))
                            WriteI32(obj + 4, ReadI32(obj + 4) | GcFlagFinalizerRun);
                        return;
                    }
                case "RhReRegisterForFinalize":
                    {
                        int obj = checked((int)ReadAbiScalarArgument(rm, 0));
                        if (!_rts.HasFinalizer(GetObjectTypeFromRef(obj)))
                            return;
                        int flags = ReadI32(obj + 4);
                        if ((flags & GcFlagFinalizerRun) != 0)
                            WriteI32(obj + 4, flags & ~GcFlagFinalizerRun);
                        else
                            _finalizerQueue.Add(obj);
                        return;
                    }
                case "RhpGetNextFinalizableObject":
                    SetReturnRef(NextFinalizableObject());
                    return;
                case "RhCollect":
                    CollectGarbage(compact: false);
                    return;
                case "RhpFallbackFailFast":
                    throw new InvalidOperationException($"Fail fast with code {ReadAbiScalarArgument(rm, 0)}. " +
                        FormatUnhandledExceptionHeader(FormatExceptionTypeName(_currentExceptionRef), TryReadExceptionMessage(_currentExceptionRef)) +
                        Environment.NewLine + FormatManagedStackTrace(_currentExceptionThrowMethodIndex, _currentExceptionThrowPc, null));
                case "RhpMonitorEnter":
                case "RhpMonitorTryEnter":
                case "RhpMonitorExit":
                case "RhpMonitorIsEntered":
                case "RhpMonitorPulse":
                case "RhpMonitorWait":
                    InvokeMonitor(rm);
                    return;
                case "RhYield":
                    _yieldRequested = true;
                    SetReturnI4(1);
                    return;
                case "RhSpinWait":
                    int iterations = Math.Max(0, checked((int)ReadAbiScalarArgument(rm, 0)));
                    _executionCancellationToken.ThrowIfCancellationRequested();
                    if (_fuel < iterations)
                        throw new OperationCanceledException("Instruction budget exceeded.");
                    _fuel -= iterations;
                    _instructionsElapsed += iterations;
                    _yieldRequested = true;
                    return;
                default:
                    throw new NotSupportedException($"Unknown GC import {rm.Name}.");
            }
        }

        // The low bit stays free for the pinned flag GCHandle keeps there
        private long AllocGcHandle(GcHandleKind kind, int obj, int secondary)
        {
            var slot = new GcHandleSlot { Object = obj, Secondary = secondary, Kind = kind };
            int index = _gcHandleFree;
            if (index >= 0)
            {
                _gcHandleFree = _gcHandles[index].Secondary;
                _gcHandles[index] = slot;
            }
            else
            {
                index = _gcHandles.Count;
                _gcHandles.Add(slot);
            }
            return (long)(index + 1) << 1;
        }

        private static int GcHandleIndex(long handle)
            => checked((int)(handle >> 1) - 1);

        private int NextFinalizableObject()
        {
            while (_finalizerReadyHead != _finalizerReady.Count)
            {
                int obj = _finalizerReady[_finalizerReadyHead];
                _finalizerReadyHead++;
                int flags = ReadI32(obj + 4);
                if ((flags & GcFlagFinalizerRun) == 0)
                {
                    _finalizersRunning = true;
                    return obj;
                }
                WriteI32(obj + 4, flags & ~GcFlagFinalizerRun);
            }
            _finalizerReady.Clear();
            _finalizerReadyHead = 0;
            _finalizersRunning = false;
            return 0;
        }

        // An object outside the heap counts as marked
        private bool IsGcMarked(int obj)
            => !TryGetBlockFromObjectRef(obj, out _) || (ReadI32(obj + 4) & GcFlagMark) != 0;

        private void DrainGcMarkStack()
        {
            while (_gcMarkHead != 0)
            {
                int obj = PopGcMarkObject();
                RuntimeType t = _rts.GetTypeById(ReadI32(obj));
                MarkObjectReferences(obj, t);
            }
        }

        // Marking a dependent can make another handle's primary reachable
        private void ScanDependentHandles()
        {
            bool marked;
            do
            {
                marked = false;
                for (int i = 0; i < _gcHandles.Count; i++)
                {
                    GcHandleSlot slot = _gcHandles[i];
                    if (slot.Kind == GcHandleKind.Dependent && slot.Object != 0 && IsGcMarked(slot.Object) && TryMarkObject(slot.Secondary))
                        marked = true;
                }
                DrainGcMarkStack();
            }
            while (marked);
        }

        private void ClearDeadGcHandles(bool afterFinalization)
        {
            for (int i = 0; i < _gcHandles.Count; i++)
            {
                GcHandleSlot slot = _gcHandles[i];
                bool selected = afterFinalization
                    ? slot.Kind is GcHandleKind.WeakTrackResurrection or GcHandleKind.Dependent
                    : slot.Kind == GcHandleKind.Weak;
                if (selected && slot.Object != 0 && !IsGcMarked(slot.Object))
                {
                    slot.Object = 0;
                    slot.Secondary = 0;
                    _gcHandles[i] = slot;
                }
            }
        }

        // A dead object goes to the ready list and lives on with everything it reaches until its finalizer has run
        private void ScanFinalizationQueue()
        {
            int kept = 0;
            for (int i = 0; i < _finalizerQueue.Count; i++)
            {
                int obj = _finalizerQueue[i];
                if (IsGcMarked(obj))
                    _finalizerQueue[kept++] = obj;
                else if ((ReadI32(obj + 4) & GcFlagFinalizerRun) == 0)
                    _finalizerReady.Add(obj);
            }
            _finalizerQueue.RemoveRange(kept, _finalizerQueue.Count - kept);

            for (int i = _finalizerReadyHead; i < _finalizerReady.Count; i++)
                TryMarkObject(_finalizerReady[i]);
            DrainGcMarkStack();
        }

        private int AllocObject(RuntimeType type)
        {
            int size = Math.Max(ObjectHeaderSize, type.IsValueType ? ObjectHeaderSize + StorageSizeOf(type) : type.InstanceSize);
            int obj = AllocHeapBytes(size, Math.Max(8, type.AlignOf));
            WriteI32(obj, type.TypeId);
            WriteI32(obj + 4, GcFlagAllocated);
            if (size > ObjectHeaderSize)
                _mem.AsSpan(obj + ObjectHeaderSize, size - ObjectHeaderSize).Clear();
            RegisterIfFinalizable(obj, type.TypeId);
            return obj;
        }

        private int AllocBoxedValueObject(TypeLayoutRecord type)
        {
            int payload = type.Size;
            int size = checked(ObjectHeaderSize + payload);
            int obj = AllocHeapBytes(size, Math.Max(8, type.Align));
            WriteI32(obj, type.RuntimeTypeId);
            WriteI32(obj + 4, GcFlagAllocated);
            _mem.AsSpan(obj + ObjectHeaderSize, payload).Clear();
            return obj;
        }

        private int AllocBoxedValueObject(RuntimeType type)
        {
            int payload = StorageSizeOf(type);
            int size = checked(ObjectHeaderSize + payload);
            int obj = AllocHeapBytes(size, Math.Max(8, type.AlignOf));
            WriteI32(obj, type.TypeId);
            WriteI32(obj + 4, GcFlagAllocated);
            _mem.AsSpan(obj + ObjectHeaderSize, payload).Clear();
            return obj;
        }

        private int BoxValue(TypeLayoutRecord type, byte sourceReg, bool fromAddress)
        {
            if (type.IsReferenceType)
                return checked((int)GetGpr(sourceReg));
            if (TryGetNullableLayout(type.RuntimeTypeId, out var nullable))
                return BoxNullable(type, sourceReg, fromAddress, nullable);

            int obj = AllocBoxedValueObject(type);
            int payload = obj + ObjectHeaderSize;

            if (fromAddress)
                CopyTypedObject(payload, checked((int)GetGpr(sourceReg)), type);
            else if (RegisterVmIsa.IsFloatRegister(sourceReg))
            {
                if (type.Size == 4) WriteI32(payload, unchecked((int)(uint)GetFpr(sourceReg)));
                else WriteI64(payload, GetFpr(sourceReg));
            }
            else
                WriteSizedInteger(payload, type, GetGpr(sourceReg));
            return obj;
        }

        private readonly record struct NullableLayout(RuntimeType Underlying, int HasValueOffset, int ValueOffset, int ValueSize);
        private readonly Dictionary<int, NullableLayout?> _nullableLayouts = new Dictionary<int, NullableLayout?>();

        private bool TryGetNullableLayout(int runtimeTypeId, out NullableLayout layout)
        {
            if (!_nullableLayouts.TryGetValue(runtimeTypeId, out NullableLayout? cached))
            {
                RuntimeType type = _rts.GetTypeById(runtimeTypeId);
                RuntimeType? definition = type.GenericTypeDefinition;
                cached = null;
                if (type.IsValueType && type.GenericTypeArguments.Length == 1 &&
                    definition is { Namespace: "System" } && definition.Name.StartsWith("Nullable", StringComparison.Ordinal))
                {
                    int hasValueOffset = -1, valueOffset = -1;
                    foreach (RuntimeField field in type.InstanceFields)
                    {
                        if (field.Name == "hasValue") hasValueOffset = field.Offset;
                        else if (field.Name == "value") valueOffset = field.Offset;
                    }
                    RuntimeType underlying = type.GenericTypeArguments[0];
                    cached = new NullableLayout(underlying, hasValueOffset, valueOffset, StorageSizeOf(underlying));
                }
                _nullableLayouts.Add(runtimeTypeId, cached);
            }
            layout = cached.GetValueOrDefault();
            return cached is not null;
        }

        // A boxed Nullable<T> is a boxed T, or null when the nullable has no value.
        private int BoxNullable(TypeLayoutRecord type, byte sourceReg, bool fromAddress, NullableLayout nullable)
        {
            Span<byte> packed = stackalloc byte[8];
            int source = 0;
            if (fromAddress)
                source = checked((int)GetGpr(sourceReg));
            else
                BinaryPrimitives.WriteInt64LittleEndian(packed, GetGpr(sourceReg));
            bool hasValue = (fromAddress ? _mem[source + nullable.HasValueOffset] : packed[nullable.HasValueOffset]) != 0;
            if (!hasValue)
                return 0;
            int obj = AllocBoxedValueObject(nullable.Underlying);
            Span<byte> value = fromAddress
                ? _mem.AsSpan(source + nullable.ValueOffset, nullable.ValueSize)
                : packed.Slice(nullable.ValueOffset, nullable.ValueSize);
            value.CopyTo(_mem.AsSpan(obj + ObjectHeaderSize, nullable.ValueSize));
            return obj;
        }

        // A value promoted into register segments is boxed from those registers, read after allocating so a moving collection is seen.
        private int BoxSegments(TypeLayoutRecord type, byte rs1, byte rs2, byte rs3)
        {
            RuntimeType runtimeType = _rts.GetTypeById(type.RuntimeTypeId);
            var segments = MachineAbi.GetRegisterSegments(MachineAbi.ClassifyStorageValue(runtimeType, MachineAbi.StackKindForType(runtimeType)));
            Span<byte> bytes = stackalloc byte[Math.Max(type.Size, 1)];
            bool nullable = TryGetNullableLayout(type.RuntimeTypeId, out var nullableLayout);
            if (nullable)
            {
                ReadSegments(bytes, segments, rs1, rs2, rs3);
                if (bytes[nullableLayout.HasValueOffset] == 0)
                    return 0;
            }
            int obj = nullable ? AllocBoxedValueObject(nullableLayout.Underlying) : AllocBoxedValueObject(type);
            ReadSegments(bytes, segments, rs1, rs2, rs3);
            ReadOnlySpan<byte> payload = nullable ? bytes.Slice(nullableLayout.ValueOffset, nullableLayout.ValueSize) : bytes.Slice(0, type.Size);
            payload.CopyTo(_mem.AsSpan(obj + ObjectHeaderSize, payload.Length));
            return obj;
        }

        private void ReadSegments(Span<byte> bytes, ImmutableArray<AbiRegisterSegment> segments, byte rs1, byte rs2, byte rs3)
        {
            Span<byte> raw = stackalloc byte[8];
            for (int i = 0; i < segments.Length; i++)
            {
                byte reg = i switch { 0 => rs1, 1 => rs2, _ => rs3 };
                BinaryPrimitives.WriteInt64LittleEndian(raw, RegisterVmIsa.IsFloatRegister(reg) ? GetFpr(reg) : GetGpr(reg));
                raw.Slice(0, segments[i].Size).CopyTo(bytes.Slice(segments[i].Offset, segments[i].Size));
            }
        }

        // Unboxing to Nullable<T> accepts null or a boxed T and rebuilds the nullable in fresh storage.
        private bool TryUnboxNullable(long objRef, TypeLayoutRecord type, NullableLayout nullable, int pc, out int payload)
        {
            var value = new byte[nullable.ValueSize];
            if (objRef != 0)
            {
                if (GetObjectRuntimeTypeId(objRef) != nullable.Underlying.TypeId)
                {
                    ThrowInvalidCast(pc);
                    payload = 0;
                    return false;
                }
                _mem.AsSpan(checked((int)objRef + ObjectHeaderSize), nullable.ValueSize).CopyTo(value);
            }
            payload = AllocBoxedValueObject(type) + ObjectHeaderSize;
            if (objRef != 0)
            {
                _mem[payload + nullable.HasValueOffset] = 1;
                value.CopyTo(_mem.AsSpan(payload + nullable.ValueOffset, nullable.ValueSize));
            }
            return true;
        }

        private int BoxValue(RuntimeType type, byte sourceReg)
        {
            if (type.IsReferenceType)
            {
                return checked((int)GetGpr(sourceReg));
            }
            int obj = AllocBoxedValueObject(type);
            int payload = obj + ObjectHeaderSize;
            int size = StorageSizeOf(type);

            if (RegisterVmIsa.IsFloatRegister(sourceReg))
            {
                if (size == 4) WriteI32(payload, unchecked((int)(uint)GetFpr(sourceReg)));
                else WriteI64(payload, GetFpr(sourceReg));
                return obj;
            }

            long raw = GetGpr(sourceReg);
            if (size <= 8 && !type.ContainsGcPointers)
            {
                WriteSizedInteger(payload, type, raw);
            }
            else
            {
                CopyTypedObject(payload, checked((int)raw), type);
            }
            return obj;
        }

        private bool TryUnboxAddress(long objRef, TypeLayoutRecord type, int pc, out int abs)
        {
            if (TryGetNullableLayout(type.RuntimeTypeId, out var nullable))
                return TryUnboxNullable(objRef, type, nullable, pc, out abs);
            if (objRef == 0)
            {
                ThrowNullReference(pc);
                abs = 0;
                return false;
            }
            int actualTypeId = GetObjectRuntimeTypeId(objRef);
            if (actualTypeId != type.RuntimeTypeId)
            {
                ThrowInvalidCast(pc);
                abs = 0;
                return false;
            }
            abs = checked((int)objRef + ObjectHeaderSize);
            return true;
        }

        private void LoadTypedAddressToRegister(byte rd, int abs, TypeLayoutRecord type)
        {
            if (MachineRegisters.GetClass((MachineRegister)rd) == RegisterClass.Float)
            {
                SetFpr(rd, type.Size == 4 ? (uint)ReadI32(abs) : ReadI64(abs));
                return;
            }
            SetGpr(rd, ReadSizedInteger(abs, type));
        }

        private void CopyTypedObject(int dst, int src, TypeLayoutRecord type)
        {
            int size = type.Size;
            CheckIndirectAccess(src, size, false);
            CheckIndirectAccess(dst, size, true);
            _mem.AsSpan(src, size).CopyTo(_mem.AsSpan(dst, size));
        }

        private void CopyTypedObject(int dst, int src, RuntimeType type)
        {
            int size = StorageSizeOf(type);
            CheckIndirectAccess(src, size, false);
            CheckIndirectAccess(dst, size, true);
            _mem.AsSpan(src, size).CopyTo(_mem.AsSpan(dst, size));
        }

        private void CopyBlock(int dst, int src, int size)
        {
            if (size < 0) throw new ArgumentOutOfRangeException(nameof(size));
            CheckIndirectAccess(src, size, false);
            CheckIndirectAccess(dst, size, true);
            _mem.AsSpan(src, size).CopyTo(_mem.AsSpan(dst, size));
        }


        private int GetArrayDataOffset(RuntimeType type)
            => ArrayDataOffset + (type.IsSzArray ? 0 : type.ArrayRank * 8);

        private int GetArrayDataOffset(int arrayAbs) => GetArrayDataOffset(_rts.GetTypeById(ReadI32(arrayAbs)));

        private int GetArrayDataOffset(TypeLayoutRecord type) => GetArrayDataOffset(_rts.GetTypeById(type.RuntimeTypeId));

        private int AllocArray(TypeLayoutRecord arrayType, int length)
        {
            if (length < 0) throw new OverflowException();
            if (!arrayType.IsArray || arrayType.ElementTypeLayoutIndex < 0)
                throw new InvalidOperationException("NewArr requires an array type execution layout.");

            TypeLayoutRecord elemType = TypeLayout(arrayType.ElementTypeLayoutIndex);
            int elemSize = elemType.Size;
            int dataBytes = checked(length * elemSize);
            int size = AlignUp(checked(GetArrayDataOffset(arrayType) + dataBytes), 8);
            int obj = AllocHeapBytes(size, 8);
            WriteI32(obj, arrayType.RuntimeTypeId);
            WriteI32(obj + 4, GcFlagAllocated);
            WriteI32(obj + ArrayLengthOffset, length);
            WriteI32(obj + ArrayLengthOffset + 4, 0);
            _mem.AsSpan(obj + ArrayDataOffset, size - ArrayDataOffset).Clear();
            return obj;
        }

        private int AllocArray(RuntimeType typeOrElementType, int length)
        {
            if (length < 0) throw new OverflowException();
            RuntimeType arrayType = typeOrElementType.Kind == RuntimeTypeKind.Array ? typeOrElementType : _rts.GetArrayType(typeOrElementType);
            RuntimeType elemType = arrayType.ElementType ?? throw new InvalidOperationException("Array type has no element type.");
            int elemSize = StorageSizeOf(elemType);
            int dataBytes = checked(length * elemSize);
            int size = AlignUp(checked(GetArrayDataOffset(arrayType) + dataBytes), 8);
            int obj = AllocHeapBytes(size, 8);
            WriteI32(obj, arrayType.TypeId);
            WriteI32(obj + 4, GcFlagAllocated);
            WriteI32(obj + ArrayLengthOffset, length);
            WriteI32(obj + ArrayLengthOffset + 4, 0);
            _mem.AsSpan(obj + ArrayDataOffset, size - ArrayDataOffset).Clear();
            return obj;
        }

        private bool CheckArrayStoreType(long arrayRef, long valueRef, int pc)
        {
            RuntimeType elementType = GetObjectTypeFromRef(arrayRef).ElementType
                ?? throw new InvalidOperationException("Array type has no element type.");
            int valueTypeId = GetObjectRuntimeTypeId(valueRef);
            if (valueTypeId == elementType.TypeId || IsAssignableTo(_rts.GetTypeById(valueTypeId), elementType))
                return true;

            ThrowArrayTypeMismatch(pc);
            return false;
        }

        private bool CheckExactArrayElementType(long arrayRef, TypeLayoutRecord elementType, int pc)
        {
            TypeLayoutRecord arrayType = GetObjectTypeLayoutFromRef(arrayRef);
            if (TypeLayout(arrayType.ElementTypeLayoutIndex).RuntimeTypeId == elementType.RuntimeTypeId)
                return true;

            ThrowArrayTypeMismatch(pc);
            return false;
        }

        private bool TryGetArrayElementAddress(InstrDesc instruction, TypeLayoutRecord elemType, int pc, out int abs)
        {
            InstructionFlags flags = (InstructionFlags)instruction.Aux;
            long arrRef = GetGpr(instruction.Rs1);
            int index = unchecked((int)GetGpr(instruction.Rs2));
            if (!TryValidateArrayRefForExecution(arrRef, pc, out int arrAbs) ||
                ((flags & InstructionFlags.NoBoundsCheck) == 0 && !BoundsCheck(index, ReadI32(arrAbs + ArrayLengthOffset), pc)))
            {
                abs = 0;
                return false;
            }
            int elemSize = elemType.Size;
            abs = checked(arrAbs + GetArrayDataOffset(arrAbs) + checked(index * elemSize));
            return true;
        }

        private int GetArrayElementAddress(long arrRef, int index, TypeLayoutRecord elemType)
        {
            TypeLayoutRecord arrType = GetObjectTypeLayoutFromRef(arrRef);
            int arrAbs = (int)arrRef;
            if (!arrType.IsArray || arrType.ElementTypeLayoutIndex < 0)
                throw new ArrayTypeMismatchException();

            TypeLayoutRecord actualElemType = TypeLayout(arrType.ElementTypeLayoutIndex);
            if (actualElemType.RuntimeTypeId != elemType.RuntimeTypeId)
                throw new ArrayTypeMismatchException();

            int len = ReadI32(arrAbs + ArrayLengthOffset);
            if ((uint)index >= (uint)len)
                throw new IndexOutOfRangeException();

            int elemSize = elemType.Size;
            int abs = checked(arrAbs + GetArrayDataOffset(arrAbs) + checked(index * elemSize));

            CheckHeapAccess(abs, elemSize);
            CheckWritableRange(abs, elemSize);
            return abs;
        }

        private int GetArrayElementAddress(long arrRef, int index, RuntimeType elemType)
        {
            ValidateArrayRef(arrRef, out int arrAbs, out RuntimeType arrType);
            int len = ReadI32(arrAbs + ArrayLengthOffset);
            if ((uint)index >= (uint)len) throw new IndexOutOfRangeException();
            RuntimeType actualElem = arrType.ElementType ?? elemType;
            int elemSize = StorageSizeOf(actualElem);
            int abs = checked(arrAbs + GetArrayDataOffset(arrAbs) + checked(index * elemSize));
            CheckHeapAccess(abs, elemSize);
            CheckWritableRange(abs, elemSize);
            return abs;
        }

        private int AllocStringUninitialized(int length)
        {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            RuntimeType stringType = ResolveRequiredType("std", "System", "String");
            int byteLen = checked(length * 2);
            int size = AlignUp(checked(StringFirstCharOffset + byteLen + 2), 2);
            int obj = AllocHeapBytes(size, 8);
            WriteI32(obj, stringType.TypeId);
            WriteI32(obj + 4, GcFlagAllocated);
            WriteI32(obj + StringLengthOffset, length);
            _mem.AsSpan(obj + StringFirstCharOffset, byteLen + 2).Clear();
            return obj;
        }

        private int AllocStringFromManaged(string value)
        {
            int obj = AllocStringUninitialized(value.Length);
            int chars = obj + StringFirstCharOffset;
            for (int i = 0; i < value.Length; i++)
                WriteU16(chars + i * 2, value[i]);
            return obj;
        }

        private string ReadStringLiteral(int blobOffset)
        {
            if (_stringLiterals.TryGetValue(blobOffset, out string? value))
                return value;
            var blob = _image.Blob.AsSpan();
            int length = BinaryPrimitives.ReadInt32LittleEndian(blob.Slice(blobOffset));
            var chars = new char[length];
            for (int i = 0; i < length; i++)
                chars[i] = (char)BinaryPrimitives.ReadUInt16LittleEndian(blob.Slice(blobOffset + 4 + i * 2));
            value = new string(chars);
            _stringLiterals.Add(blobOffset, value);
            return value;
        }

        private int InternString(string value)
        {
            if (_internPool.TryGetValue(value, out int obj))
                return obj;
            obj = AllocStringFromManaged(value);
            _internPool[value] = obj;
            return obj;
        }

        private void CastClass(byte rd, long objRef, RuntimeType target, int pc)
        {
            if (objRef == 0)
            {
                SetGpr(rd, 0);
                return;
            }

            RuntimeType actual = GetObjectTypeFromRef(objRef);
            if (!IsAssignableTo(actual, target))
            {
                ThrowInvalidCast(pc);
                return;
            }

            SetGpr(rd, (int)objRef);
        }

        private int IsInst(long objRef, RuntimeType target)
        {
            if (objRef == 0) return 0;
            RuntimeType actual = GetObjectTypeFromRef(objRef);
            return IsAssignableTo(actual, target) ? checked((int)objRef) : 0;
        }

        private bool BoundsCheck(int index, int length, int pc)
        {
            if ((uint)index < (uint)length)
                return true;

            ThrowIndexOutOfRange(pc);
            return false;
        }
        private int InitializeGlobalData()
        {
            // Unmanaged addresses must survive calls and compacting GC, so reserve their storage below the shadow stack
            int end = _staticEnd;
            foreach (InstrDesc instruction in _image.Code)
            {
                if (instruction.Op != Op.GlobalData || _globalData.ContainsKey(instruction.Imm)) continue;
                int offset = checked((int)(instruction.Imm >> 32));
                int length = unchecked((int)(uint)instruction.Imm);
                if (offset < 0 || length <= 0 || offset > _image.Blob.Length || length > _image.Blob.Length - offset)
                    throw new InvalidOperationException("Invalid global data blob range.");
                int address = AlignUp(Math.Max(end, 16), 16);
                end = AlignUp(checked(address + length), 16);
                if (end > _stackEnd - ShadowFrameSize) throw new StackOverflowException("Unmanaged globals exceed the VM stack region.");
                _image.Blob.AsSpan(offset, length).CopyTo(_mem.AsSpan(address, length));
                _globalData.Add(instruction.Imm, address);
            }
            return end;
        }

        private int StaticData(int pc, InstrDesc instruction)
        {
            if (_staticDataByPc.TryGetValue(pc, out int existing))
            {
                if (_staticDataHeapObjectByPc.TryGetValue(pc, out int heapObject) && heapObject != 0)
                    return checked(heapObject + ArrayDataOffset);
                return existing;
            }

            int blobOffset = checked((int)(instruction.Imm >> 32));
            int byteLength = unchecked((int)(uint)instruction.Imm);
            if (blobOffset < 0 || byteLength < 0 || blobOffset > _image.Blob.Length || byteLength > _image.Blob.Length - blobOffset)
                throw new InvalidOperationException("Invalid static data blob range.");

            if (byteLength == 0)
            {
                _staticDataByPc[pc] = 0;
                return 0;
            }

            int abs;
            if (!TryAllocPersistentStaticDataBytes(byteLength, align: 8, out abs))
            {
                int heapObject = AllocStaticDataHeapArray(byteLength);
                abs = checked(heapObject + ArrayDataOffset);
                _staticDataHeapObjectByPc[pc] = heapObject;
            }
            else
            {
                _staticDataRegionBytes = checked(_staticDataRegionBytes + byteLength);
            }
            _image.Blob.AsSpan().Slice(blobOffset, byteLength).CopyTo(_mem.AsSpan(abs, byteLength));
            _staticDataByPc[pc] = abs;
            return abs;
        }
        private bool TryAllocPersistentStaticDataBytes(int byteCount, int align, out int abs)
        {
            if (byteCount < 0) throw new ArgumentOutOfRangeException(nameof(byteCount));
            if (byteCount == 0)
            {
                abs = 0;
                return true;
            }
            if (align <= 0) align = TargetArchitecture.PointerSize;

            if (_staticEnd <= TargetArchitecture.PointerSize)
            {
                abs = 0;
                return false;
            }

            abs = AlignUp(_staticAllocPtr, align);
            if (abs <= 0)
                abs = AlignUp(TargetArchitecture.PointerSize, align);
            if (abs < _staticEnd && byteCount <= _staticEnd - abs)
            {
                _staticAllocPtr = checked(abs + byteCount);
                return true;
            }

            abs = 0;
            return false;
        }
        private int AllocStaticDataHeapArray(int byteLength)
        {
            RuntimeType byteType = ResolveRequiredType("std", "System", "Byte");
            RuntimeType byteArrayType = _rts.GetArrayType(byteType);
            return AllocArray(byteArrayType, byteLength);
        }
        private int StackAlloc(int count, int elementSize)
        {
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            if (elementSize <= 0) throw new ArgumentOutOfRangeException(nameof(elementSize));

            return StackAllocBytes(checked(count * elementSize), elementSize);
        }

        private int StackAllocConstant(long packed)
        {
            int elementSize = checked((int)(packed >> 32));
            uint byteCount = unchecked((uint)packed);
            if (elementSize <= 0)
                throw new InvalidOperationException("Invalid constant stack allocation element size.");
            if (byteCount == 0 || byteCount > int.MaxValue)
                throw new StackOverflowException();

            return StackAllocBytes((int)byteCount, elementSize);
        }

        private int StackAllocBytes(int byteCount, int alignment)
        {
            if (byteCount < 0) throw new ArgumentOutOfRangeException(nameof(byteCount));
            alignment = NormalizeStackAlignment(alignment);

            long top = CurrentFrameStackLow();
            long aligned = AlignDown(checked(top - byteCount), alignment);
            if (aligned < _stackBase || aligned < _frameStackTop)
                throw new StackOverflowException();

            SetTopAllocaSp(aligned);
            TrackStackPeak(aligned);
            if (byteCount != 0)
                _mem.AsSpan(checked((int)aligned), byteCount).Clear();
            return checked((int)aligned);
        }

        private static int NormalizeStackAlignment(int alignment)
        {
            if (alignment <= 0)
                return TargetArchitecture.PointerSize;

            alignment = Math.Min(16, Math.Max(TargetArchitecture.PointerSize, alignment));
            return (alignment & (alignment - 1)) == 0 ? alignment : TargetArchitecture.PointerSize;
        }

        private int AllocHeapBytes(int size, int align)
        {
            return AllocBlock(size, align, BlockMetaObject, out int obj) + BlockHeaderSize;
        }

        private int AllocRawHeapBytes(int size, int align)
        {
            return AllocBlock(size, align, BlockMetaRaw, out int payload) + BlockHeaderSize;
        }

        private int AllocBlock(int payloadSize, int align, int meta, out int payload)
        {
            if (payloadSize < 0) throw new ArgumentOutOfRangeException(nameof(payloadSize));
            if (payloadSize == 0) payloadSize = 1;
            align = NormalizeHeapPayloadAlignment(align);

            int blockSize = AlignUp(checked(BlockHeaderSize + payloadSize), HeapBlockAlignment);
            int minTailFree = Math.Max(GcAllocationBudgetBytes, blockSize + HeapBlockAlignment);

            if (!_gcRunning && _heapPtr > _heapBase &&
                (_allocDebtBytes >= GcAllocationBudgetBytes || _heapEnd - _heapPtr < minTailFree))
            {
                CollectGarbage(compact: false);
            }

            if (TryAllocFromFreeBlock(blockSize, align, meta, out int reusedBlock, out payload))
                return reusedBlock;

            int block = AlignPayloadStart(_heapPtr, align) - BlockHeaderSize;
            if (block != _heapPtr)
                throw new InvalidOperationException("Heap block over-alignment requires padding block support.");

            int end = checked(block + blockSize);

            if (end > _heapEnd)
            {
                CollectGarbage(compact: false);
                if (TryAllocFromFreeBlock(blockSize, align, meta, out reusedBlock, out payload))
                    return reusedBlock;

                CollectGarbage(compact: true);
                if (TryAllocFromFreeBlock(blockSize, align, meta, out reusedBlock, out payload))
                    return reusedBlock;

                block = AlignPayloadStart(_heapPtr, align) - BlockHeaderSize;
                if (block != _heapPtr)
                    throw new InvalidOperationException("Heap block over-alignment requires padding block support.");

                end = checked(block + blockSize);
                if (end > _heapEnd)
                    throw new OutOfMemoryException();
            }

            WriteI32(block + BlockSizeOffset, blockSize);
            WriteI32(block + BlockMetaOffset, meta);
            payload = checked(block + BlockHeaderSize);
            _heapPtr = end;
            if (_heapPtr > _heapPeakAbs) _heapPeakAbs = _heapPtr;
            _allocDebtBytes = Math.Min(int.MaxValue - blockSize, _allocDebtBytes) + blockSize;
            return block;
        }

        private bool TryAllocFromFreeBlock(int blockSize, int align, int meta, out int block, out int payload)
        {
            block = 0;
            payload = 0;
            if (_heapPtr <= _heapBase)
                return false;

            int scan = _heapBase;
            while (scan < _heapPtr)
            {
                int size = ReadBlockSize(scan);
                if (ReadI32(scan + BlockMetaOffset) == 0 && size >= blockSize)
                {
                    int alignedPayload = AlignPayloadStart(scan, align);
                    if (alignedPayload == scan + BlockHeaderSize)
                    {
                        int remainder = size - blockSize;
                        if (remainder >= BlockHeaderSize + HeapBlockAlignment)
                        {
                            WriteI32(scan + BlockSizeOffset, blockSize);
                            WriteI32(scan + BlockMetaOffset, meta);
                            int next = checked(scan + blockSize);
                            WriteI32(next + BlockSizeOffset, remainder);
                            WriteI32(next + BlockMetaOffset, 0);
                        }
                        else
                        {
                            blockSize = size;
                            WriteI32(scan + BlockMetaOffset, meta);
                        }

                        block = scan;
                        payload = checked(scan + BlockHeaderSize);
                        _allocDebtBytes = Math.Min(int.MaxValue - blockSize, _allocDebtBytes) + blockSize;
                        return true;
                    }
                }
                scan += size;
            }
            return false;
        }
        private static int NormalizeHeapPayloadAlignment(int align)
        {
            if (align <= 1)
                return 1;
            if ((align & (align - 1)) != 0)
                throw new ArgumentException("Alignment must be power of two.", nameof(align));
            return Math.Min(align, HeapBlockAlignment);
        }
        private static int GcAllocationBudgetBytes = 256;

        private void MaybeCollectGarbage()
        {
            if (_gcRunning)
                return;

            int sinceLastCollection = _heapPtr - _heapFloor;
            int usefulThreshold = 128;
            if (_allocDebtBytes < GcAllocationBudgetBytes && sinceLastCollection < usefulThreshold && _heapEnd - _heapPtr >= usefulThreshold)
                return;

            CollectGarbage(compact: false);
        }

        private void CollectGarbage(bool compact = true)
        {
            if (_gcRunning)
                return;

            _gcRunning = true;
            try
            {
                if (_heapPtr <= _heapBase)
                {
                    _heapPtr = _heapBase;
                    _heapFloor = _heapBase;
                    _allocDebtBytes = 0;
                    return;
                }

                MarkReachableObjects();

                if (!compact)
                {
                    SweepHeapWithoutCompaction();
                    return;
                }

                int dst = _heapBase;
                int src = _heapBase;
                while (src < _heapPtr)
                {
                    int size = ReadBlockSize(src);
                    int meta = ReadI32(src + BlockMetaOffset);
                    if (meta == BlockMetaRaw)
                    {
                        int targetBlock = AlignBlockStart(dst);
                        WriteI32(src + BlockMetaOffset, -targetBlock);
                        dst = checked(targetBlock + size);
                    }
                    else if (meta == BlockMetaObject)
                    {
                        int obj = src + BlockHeaderSize;
                        int flags = ReadI32(obj + 4);
                        if ((flags & GcFlagAllocated) != 0 && (flags & GcFlagMark) != 0)
                        {
                            int targetBlock = AlignBlockStart(dst);
                            WriteI32(src + BlockMetaOffset, targetBlock + BlockHeaderSize);
                            dst = checked(targetBlock + size);
                        }
                        else
                        {
                            WriteI32(src + BlockMetaOffset, 0);
                        }
                    }
                    else
                    {
                        WriteI32(src + BlockMetaOffset, 0);
                    }
                    src += size;
                }

                UpdateRootsAfterCompaction();

                src = _heapBase;
                dst = _heapBase;
                while (src < _heapPtr)
                {
                    int size = ReadBlockSize(src);
                    int forward = ReadI32(src + BlockMetaOffset);
                    if (forward != 0)
                    {
                        bool isObject = forward > 0;
                        int targetBlock = isObject ? forward - BlockHeaderSize : -forward;
                        if (isObject)
                            UpdateObjectReferencesBeforeMove(src + BlockHeaderSize);
                        if (targetBlock != src)
                            Buffer.BlockCopy(_mem, src, _mem, targetBlock, size);
                        WriteI32(targetBlock + BlockSizeOffset, size);
                        WriteI32(targetBlock + BlockMetaOffset, isObject ? BlockMetaObject : BlockMetaRaw);
                        if (isObject)
                        {
                            int targetObj = targetBlock + BlockHeaderSize;
                            int flags = ReadI32(targetObj + 4);
                            WriteI32(targetObj + 4, flags & ~GcFlagMark);
                        }
                        dst = checked(targetBlock + size);
                    }
                    src += size;
                }

                if (dst < _heapPtr)
                    Array.Clear(_mem, dst, _heapPtr - dst);

                _heapPtr = dst;
                _heapFloor = _heapPtr;
                _allocDebtBytes = 0;
            }
            finally
            {
                _gcRunning = false;
            }
        }

        private void MarkReachableObjects()
        {
            _gcMarkHead = 0;
            MarkRoots();
            DrainGcMarkStack();
            ScanDependentHandles();
            ClearDeadGcHandles(afterFinalization: false);
            ScanFinalizationQueue();
            ScanDependentHandles();
            ClearDeadGcHandles(afterFinalization: true);
            UpdateObjectMonitors();
        }

        private void SweepHeapWithoutCompaction()
        {
            int block = _heapBase;
            while (block < _heapPtr)
            {
                int size = ReadBlockSize(block);
                int meta = ReadI32(block + BlockMetaOffset);
                if (meta == BlockMetaObject)
                {
                    int obj = block + BlockHeaderSize;
                    int flags = ReadI32(obj + 4);
                    if ((flags & GcFlagAllocated) != 0 && (flags & GcFlagMark) != 0)
                    {
                        WriteI32(obj + 4, flags & ~GcFlagMark);
                    }
                    else
                    {
                        Array.Clear(_mem, block + BlockHeaderSize, size - BlockHeaderSize);
                        WriteI32(block + BlockMetaOffset, 0);
                    }
                }
                block += size;
            }

            CoalesceFreeHeapBlocksAndTrimTail();
            _heapFloor = _heapPtr;
            _allocDebtBytes = 0;
        }

        private void CoalesceFreeHeapBlocksAndTrimTail()
        {
            int block = _heapBase;
            int lastNonFreeEnd = _heapBase;

            while (block < _heapPtr)
            {
                int size = ReadBlockSize(block);
                int meta = ReadI32(block + BlockMetaOffset);
                if (meta == 0)
                {
                    int total = size;
                    int next = checked(block + size);
                    while (next < _heapPtr && ReadI32(next + BlockMetaOffset) == 0)
                    {
                        int nextSize = ReadBlockSize(next);
                        total = checked(total + nextSize);
                        next = checked(next + nextSize);
                    }

                    if (total != size)
                    {
                        WriteI32(block + BlockSizeOffset, total);
                        WriteI32(block + BlockMetaOffset, 0);
                    }

                    block = next;
                    continue;
                }

                lastNonFreeEnd = checked(block + size);
                block = lastNonFreeEnd;
            }

            if (lastNonFreeEnd < _heapPtr)
            {
                Array.Clear(_mem, lastNonFreeEnd, _heapPtr - lastNonFreeEnd);
                _heapPtr = lastNonFreeEnd;
            }
        }


        private void MarkRoots()
        {
            VisitThreadRoots(update: false);

            foreach (var kv in _staticBaseByTypeId)
            {
                if (kv.Value == 0) continue;
                RuntimeType t = _rts.GetTypeById(kv.Key);
                for (int i = 0; i < t.StaticFields.Length; i++)
                {
                    RuntimeField f = t.StaticFields[i];
                    if (!f.IsThreadStatic)
                        MarkManagedRefCellsInTypedStorage(kv.Value + f.Offset, f.FieldType);
                }
            }

            foreach (var kv in _staticDataHeapObjectByPc)
            {
                if (kv.Value != 0)
                    TryMarkObject(kv.Value);
            }

            foreach (var kv in _internPool)
                TryMarkObject(kv.Value);

            foreach (GcHandleSlot slot in _gcHandles)
            {
                if (slot.Kind is GcHandleKind.Normal or GcHandleKind.Pinned)
                    TryMarkObject(slot.Object);
            }

            for (int i = _finalizerReadyHead; i < _finalizerReady.Count; i++)
                TryMarkObject(_finalizerReady[i]);


        }

        private void UpdateRootsAfterCompaction()
        {
            VisitThreadRoots(update: true);

            foreach (var kv in _staticBaseByTypeId)
            {
                if (kv.Value == 0) continue;
                RuntimeType t = _rts.GetTypeById(kv.Key);
                for (int i = 0; i < t.StaticFields.Length; i++)
                {
                    RuntimeField f = t.StaticFields[i];
                    if (!f.IsThreadStatic)
                        UpdateManagedRefCellsInTypedStorage(kv.Value + f.Offset, f.FieldType);
                }
            }

            if (_staticBaseByTypeId.Count != 0)
            {
                foreach (var kv in _staticBaseByTypeId)
                {
                    if (kv.Value != 0)
                        _staticBaseByTypeId[kv.Key] = TranslateRawBase(kv.Value);
                }
            }

            if (_staticDataHeapObjectByPc.Count != 0)
            {
                var keys = new List<int>(_staticDataHeapObjectByPc.Keys);
                for (int i = 0; i < keys.Count; i++)
                {
                    int key = keys[i];
                    int heapObject = _staticDataHeapObjectByPc[key];
                    if (heapObject != 0)
                    {
                        heapObject = TranslateObjectRef(heapObject);
                        _staticDataHeapObjectByPc[key] = heapObject;
                        _staticDataByPc[key] = checked(heapObject + ArrayDataOffset);
                    }
                }
            }

            if (_internPool.Count != 0)
            {
                foreach (var kv in _internPool)
                    _internPool[kv.Key] = TranslateObjectRef(kv.Value);
            }

            for (int i = 0; i < _gcHandles.Count; i++)
            {
                GcHandleSlot slot = _gcHandles[i];
                if (slot.Kind == GcHandleKind.Free)
                    continue;
                slot.Object = TranslateObjectRef(slot.Object);
                if (slot.Kind == GcHandleKind.Dependent)
                    slot.Secondary = TranslateObjectRef(slot.Secondary);
                _gcHandles[i] = slot;
            }

            UpdateObjectMonitors();

            for (int i = 0; i < _finalizerQueue.Count; i++)
                _finalizerQueue[i] = TranslateObjectRef(_finalizerQueue[i]);

            for (int i = _finalizerReadyHead; i < _finalizerReady.Count; i++)
                _finalizerReady[i] = TranslateObjectRef(_finalizerReady[i]);


        }

        private void MarkFrameRoots(bool update)
        {
            if (_frameCount == 0)
                return;

            // A filter frame reports the slots of the frame it shares a frame pointer with
            HashSet<int>? updatedCells = update && _filterSearches.Count != 0 ? new HashSet<int>() : null;
            int top = TopFrameOffset();
            for (int frame = _stackBase; frame <= top; frame += ShadowFrameSize)
            {
                int methodIndex = ReadI32(frame + ShadowFrameMethodIndex);
                int safePointPc = frame == top ? (_currentSafePointPc >= 0 ? _currentSafePointPc : _pc) : FrameSafePointPc(frame);
                if (methodIndex < 0 || safePointPc < 0)
                    continue;
                if (!TryGetSafePoint(methodIndex, safePointPc, out GcSafePointRecord sp))
                    continue;

                for (int r = 0; r < sp.RootCount; r++)
                {
                    GcRootRecord root = _image.GcRoots[sp.RootStartIndex + r];
                    if (!update)
                        MarkRoot(frame, root);
                    else if (updatedCells is null || IsRegisterRoot(root) || updatedCells.Add(FrameRootCellAddress(frame, root)))
                        UpdateRoot(frame, root);
                }
            }
        }

        private static bool IsRegisterRoot(GcRootRecord root)
            => (GcRootKind)root.Kind is GcRootKind.RegisterRef or GcRootKind.RegisterByRef or GcRootKind.InteriorRegister;

        private bool TryGetSafePoint(int methodIndex, int pc, out GcSafePointRecord safePoint)
        {
            safePoint = default;
            if ((uint)methodIndex >= (uint)_image.Methods.Length)
                return false;

            MethodRecord method = _image.Methods[methodIndex];
            int start = method.GcSafePointStartIndex;
            int end = start + method.GcSafePointCount;
            for (int i = start; i < end; i++)
            {
                GcSafePointRecord sp = _image.GcSafePoints[i];
                if (sp.Pc == pc)
                {
                    safePoint = sp;
                    return true;
                }
            }
            return false;
        }

        private void UpdateObjectReferencesBeforeMove(int obj)
        {
            RuntimeType t = _rts.GetTypeById(ReadI32(obj));
            if (t.Kind == RuntimeTypeKind.Array)
            {
                RuntimeType elem = t.ElementType ?? throw new InvalidOperationException("Array has no element type.");
                if (!TypeIsReferenceOrContainsReferences(elem)) return;
                int len = ReadI32(obj + ArrayLengthOffset);
                int elemSize = StorageSizeOf(elem);
                int baseAbs = obj + GetArrayDataOffset(t);
                for (int i = 0; i < len; i++)
                    UpdateManagedRefCellsInTypedStorage(baseAbs + i * elemSize, elem);
                return;
            }

            if (t.IsValueType)
            {
                UpdateManagedRefCellsInTypedStorage(obj + ObjectHeaderSize, t);
                return;
            }

            for (RuntimeType? cur = t; cur != null; cur = cur.BaseType)
            {
                for (int i = 0; i < cur.InstanceFields.Length; i++)
                {
                    RuntimeField f = cur.InstanceFields[i];
                    if (!f.IsStatic)
                        UpdateManagedRefCellsInTypedStorage(obj + f.Offset, f.FieldType);
                }
            }
        }

        private void MarkRoot(int frameOffset, GcRootRecord root)
        {
            GcRootKind kind = (GcRootKind)root.Kind;
            if (kind == GcRootKind.RegisterRef)
            {
                long value = ReadFrameGpr(frameOffset, root.Register);
                if (value != 0) MarkRootValue(root, value);
                return;
            }

            if (kind == GcRootKind.RegisterByRef || kind == GcRootKind.InteriorRegister)
            {
                long value = ReadFrameGpr(frameOffset, root.Register);
                if (value != 0) TryMarkObjectFromInteriorPointer(checked((int)value));
                return;
            }

            if (kind == GcRootKind.FrameRef || kind == GcRootKind.FrameByRef || kind == GcRootKind.InteriorFrame)
            {
                int cell = FrameRootCellAddress(frameOffset, root);
                long value = ReadNative(cell);
                if (value == 0)
                    return;

                if (kind == GcRootKind.FrameRef)
                    MarkRootValue(root, value);
                else
                    TryMarkObjectFromInteriorPointer(checked((int)value));
            }
        }

        private void UpdateRoot(int frameOffset, GcRootRecord root)
        {
            GcRootKind kind = (GcRootKind)root.Kind;
            if (kind == GcRootKind.RegisterRef)
            {
                long value = ReadFrameGpr(frameOffset, root.Register);
                if (value != 0) WriteFrameGpr(frameOffset, root.Register, TranslateRootValue(root, value));
                return;
            }

            if (kind == GcRootKind.RegisterByRef || kind == GcRootKind.InteriorRegister)
            {
                long value = ReadFrameGpr(frameOffset, root.Register);
                if (value != 0)
                    WriteFrameGpr(frameOffset, root.Register, TranslateInteriorPointer(checked((int)value)));
                return;
            }

            if (kind == GcRootKind.FrameRef || kind == GcRootKind.FrameByRef || kind == GcRootKind.InteriorFrame)
            {
                int cell = FrameRootCellAddress(frameOffset, root);
                long value = ReadNative(cell);
                if (value == 0)
                    return;

                long translated = kind == GcRootKind.FrameRef
                    ? TranslateRootValue(root, value)
                    : TranslateInteriorPointer(checked((int)value));
                WriteNative(cell, translated);
            }
        }

        private void MarkRootValue(GcRootRecord root, long value)
        {
            if (RootCellIsInteriorPointer(root))
                TryMarkObjectFromInteriorPointer(checked((int)value));
            else
                TryMarkObject(checked((int)value));
        }

        private long TranslateRootValue(GcRootRecord root, long value)
        {
            return RootCellIsInteriorPointer(root)
                ? TranslateInteriorPointer(checked((int)value))
                : TranslateObjectRef(checked((int)value));
        }

        private bool RootCellIsInteriorPointer(GcRootRecord root)
        {
            if (TryResolveGcCellType(root, out RuntimeType cellType))
                return cellType.Kind == RuntimeTypeKind.ByRef;
            return false;
        }

        private bool TryResolveGcCellType(GcRootRecord root, out RuntimeType cellType)
        {
            cellType = null!;
            if (root.RuntimeTypeId < 0)
                return false;

            RuntimeType type = _rts.GetTypeById(root.RuntimeTypeId);
            return TryResolveGcCellTypeAtOffset(type, root.CellOffset, out cellType, depth: 0);
        }

        private bool TryResolveGcCellTypeAtOffset(RuntimeType type, int offset, out RuntimeType cellType, int depth)
        {
            cellType = null!;
            if (depth > 64 || offset < 0)
                return false;

            if (type.IsReferenceType || type.Kind == RuntimeTypeKind.TypeParam || type.Kind == RuntimeTypeKind.ByRef)
            {
                if (offset == 0)
                {
                    cellType = type;
                    return true;
                }
                return false;
            }

            if (type.Kind == RuntimeTypeKind.Pointer || !type.ContainsGcPointers)
                return false;

            for (int i = 0; i < type.InstanceFields.Length; i++)
            {
                RuntimeField f = type.InstanceFields[i];
                if (f.IsStatic)
                    continue;

                int fieldSize = StorageSizeOf(f.FieldType);
                int rel = offset - f.Offset;
                if ((uint)rel >= (uint)(fieldSize * InlineArrayRepeat(type, f)))
                    continue;

                return TryResolveGcCellTypeAtOffset(f.FieldType, rel % fieldSize, out cellType, depth + 1);
            }

            return false;
        }
        private void MarkPendingContinuationRoots()
        {
            for (int i = 0; i < _activeHandlers.Count; i++)
            {
                ActiveHandler handler = _activeHandlers[i];
                if (handler.Payload == 0)
                    continue;

                if (handler.Continuation is PendingContinuationKind.None or PendingContinuationKind.Filter or PendingContinuationKind.Throw or PendingContinuationKind.ReturnReference)
                    TryMarkObject(checked((int)handler.Payload));
                else if (handler.Continuation == PendingContinuationKind.ReturnValueAddress)
                    TryMarkObjectFromInteriorPointer(checked((int)handler.Payload));
            }
        }

        private void UpdatePendingContinuationRootsAfterCompaction()
        {
            for (int i = 0; i < _activeHandlers.Count; i++)
            {
                ActiveHandler handler = _activeHandlers[i];
                if (handler.Payload == 0)
                    continue;

                if (handler.Continuation is PendingContinuationKind.None or PendingContinuationKind.Filter or PendingContinuationKind.Throw or PendingContinuationKind.ReturnReference)
                    handler.Payload = TranslateObjectRef(checked((int)handler.Payload));
                else if (handler.Continuation == PendingContinuationKind.ReturnValueAddress)
                    handler.Payload = TranslateInteriorPointer(checked((int)handler.Payload));
                _activeHandlers[i] = handler;
            }
        }

        private int CurrentFrameRootAddress(GcRootRecord root)
            => checked((int)CurrentFrameBase((RegisterFrameBase)root.FrameBase) + root.FrameOffset);
        private long CurrentFrameBase(RegisterFrameBase frameBase)
            => frameBase switch
            {
                RegisterFrameBase.StackPointer => X(MachineRegisters.StackPointer),
                RegisterFrameBase.FramePointer => X(MachineRegisters.FramePointer),
                RegisterFrameBase.IncomingArgumentBase => X(MachineRegisters.ThreadPointer),
                RegisterFrameBase.None => X(MachineRegisters.FramePointer),
                _ => throw new InvalidOperationException("Invalid GC root frame base."),
            };
        private int FrameRootAddress(int frameOffset, GcRootRecord root)
            => checked((int)FrameBase(frameOffset, (RegisterFrameBase)root.FrameBase) + root.FrameOffset);
        private int FrameRootCellAddress(int frameOffset, GcRootRecord root)
            => checked(FrameRootAddress(frameOffset, root) + root.CellOffset);
        private long FrameBase(int frameOffset, RegisterFrameBase frameBase)
            => frameBase switch
            {
                RegisterFrameBase.StackPointer => FrameStackPointer(frameOffset),
                RegisterFrameBase.FramePointer => FramePointer(frameOffset),
                RegisterFrameBase.IncomingArgumentBase => FrameIncomingArgumentBase(frameOffset),
                RegisterFrameBase.None => FramePointer(frameOffset),
                _ => throw new InvalidOperationException("Invalid GC root frame base."),
            };

        private long ReadFrameGpr(int frameOffset, byte encodedRegister)
        {
            if (encodedRegister == (byte)MachineRegister.X0)
                return 0;

            GprStorageLocation location = ResolveFrameGprLocation(frameOffset, encodedRegister);
            if (location.Kind == GprStorageLocation.Unavailable)
                return 0;
            if (location.Kind == GprStorageLocation.StackSlot)
                return ReadNative(location.Address);
            if (location.Kind == GprStorageLocation.Snapshot)
            {
                if ((uint)location.SnapshotIndex >= (uint)_registerSnapshots.Count ||
                    _registerSnapshots[location.SnapshotIndex] is not RegisterSnapshot snapshot)
                    throw new InvalidOperationException("Invalid register snapshot index.");
                return snapshot.General[encodedRegister];
            }
            return GetGpr(encodedRegister);
        }

        private void WriteFrameGpr(int frameOffset, byte encodedRegister, long value)
        {
            if (encodedRegister == (byte)MachineRegister.X0)
                return;

            GprStorageLocation location = ResolveFrameGprLocation(frameOffset, encodedRegister);
            if (location.Kind == GprStorageLocation.Unavailable)
                return;
            if (location.Kind == GprStorageLocation.StackSlot)
            {
                WriteNative(location.Address, value);
                return;
            }
            if (location.Kind == GprStorageLocation.Snapshot)
            {
                if ((uint)location.SnapshotIndex >= (uint)_registerSnapshots.Count ||
                    _registerSnapshots[location.SnapshotIndex] is not RegisterSnapshot snapshot)
                    throw new InvalidOperationException("Invalid register snapshot index.");
                snapshot.General[encodedRegister] = value;
                return;
            }
            SetGpr(encodedRegister, value);
        }

        private GprStorageLocation ResolveFrameGprLocation(int frameOffset, byte encodedRegister)
        {
            int top = TopFrameOffset();
            if (frameOffset == top)
                return new GprStorageLocation(GprStorageLocation.CurrentRegister);

            int directChild = checked(frameOffset + ShadowFrameSize);
            int directSnapshot = ReadI32(directChild + ShadowFrameRegisterSnapshotIndex);
            if (directSnapshot >= 0)
                return new GprStorageLocation(GprStorageLocation.Snapshot, snapshotIndex: directSnapshot);

            // A suspended frame records the program counter of the call it is inside, and that safe
            // point still lists the outgoing arguments. Those sit in caller-saved registers that the
            // callee is free to reuse, so the live register no longer holds the caller's value and
            // there is nothing to recover it from. Whatever is still needed is reported by the frame
            // that owns it now, so the root is simply not this frame's to report
            MachineRegister register = (MachineRegister)encodedRegister;
            if (!MachineRegisters.IsCalleeSaved(register))
                return new GprStorageLocation(GprStorageLocation.Unavailable);

            // The nearest frame above that saved the register holds its value, unless a frame pushed over a snapshot comes first
            for (int child = directChild; child <= top; child += ShadowFrameSize)
            {
                int snapshotIndex = ReadI32(child + ShadowFrameRegisterSnapshotIndex);
                if (child != directChild && snapshotIndex >= 0)
                    return new GprStorageLocation(GprStorageLocation.Snapshot, snapshotIndex: snapshotIndex);
                if (TryGetSavedRegisterSlot(child, register, out int slotAddress))
                    return new GprStorageLocation(GprStorageLocation.StackSlot, address: slotAddress);
            }
            return new GprStorageLocation(GprStorageLocation.CurrentRegister);
        }

        private bool TryGetSavedRegisterSlot(int frameOffset, MachineRegister register, out int slotAddress)
        {
            slotAddress = 0;
            int methodIndex = ReadI32(frameOffset + ShadowFrameMethodIndex);
            if ((uint)methodIndex >= (uint)_image.Methods.Length)
                return false;

            int safePointPc = frameOffset != TopFrameOffset()
                ? FrameSafePointPc(frameOffset)
                : _currentSafePointPc >= 0
                    ? _currentSafePointPc
                    : _pc;
            MethodRecord method = _image.Methods[methodIndex];
            int start = method.UnwindStartIndex;
            int end = start + method.UnwindCount;
            for (int i = start; i < end; i++)
            {
                UnwindRecord unwind = _image.Unwind[i];
                if ((UnwindCodeKind)unwind.Kind != UnwindCodeKind.SaveCalleeSavedRegister)
                    continue;
                if ((MachineRegister)unwind.Register != register)
                    continue;
                if (safePointPc >= 0 && unwind.Pc > safePointPc)
                    continue;
                slotAddress = checked((int)FrameStackPointer(frameOffset) + unwind.StackOffset);
                return true;
            }
            return false;
        }

        private void PushGcMarkObject(int obj)
        {
            int block = obj - BlockHeaderSize;
            WriteI32(block + BlockMetaOffset, -(_gcMarkHead + 1));
            _gcMarkHead = obj;
        }

        private int PopGcMarkObject()
        {
            int obj = _gcMarkHead;
            int block = obj - BlockHeaderSize;
            int encodedNext = ReadI32(block + BlockMetaOffset);
            _gcMarkHead = -encodedNext - 1;
            WriteI32(block + BlockMetaOffset, BlockMetaObject);
            return obj;
        }

        private void MarkObjectReferences(int obj, RuntimeType type)
        {
            if (type.Kind == RuntimeTypeKind.Array)
            {
                RuntimeType elem = type.ElementType ?? throw new InvalidOperationException("Array has no element type.");
                if (!TypeIsReferenceOrContainsReferences(elem)) return;

                int len = ReadI32(obj + ArrayLengthOffset);
                int elemSize = StorageSizeOf(elem);
                int data = obj + GetArrayDataOffset(type);
                for (int i = 0; i < len; i++)
                    MarkManagedRefCellsInTypedStorage(data + i * elemSize, elem);
                return;
            }

            if (type.IsValueType)
            {
                MarkManagedRefCellsInTypedStorage(obj + ObjectHeaderSize, type);
                return;
            }

            for (RuntimeType? cur = type; cur != null; cur = cur.BaseType)
            {
                for (int i = 0; i < cur.InstanceFields.Length; i++)
                {
                    RuntimeField f = cur.InstanceFields[i];
                    if (!f.IsStatic)
                        MarkManagedRefCellsInTypedStorage(obj + f.Offset, f.FieldType);
                }
            }
        }

        private void MarkManagedRefCellsInTypedStorage(int abs, RuntimeType type)
        {
            if (type.IsReferenceType || type.Kind == RuntimeTypeKind.TypeParam)
            {
                long v = ReadNative(abs);
                if (v != 0) TryMarkObject(checked((int)v));
                return;
            }
            if (type.Kind == RuntimeTypeKind.ByRef)
            {
                long v = ReadNative(abs);
                if (v != 0) TryMarkObjectFromInteriorPointer(checked((int)v));
                return;
            }

            if (type.Kind == RuntimeTypeKind.Pointer || !type.ContainsGcPointers)
                return;

            for (int i = 0; i < type.InstanceFields.Length; i++)
            {
                RuntimeField f = type.InstanceFields[i];
                if (f.IsStatic)
                    continue;
                int fieldSize = StorageSizeOf(f.FieldType);
                for (int e = InlineArrayRepeat(type, f) - 1; e >= 0; e--)
                    MarkManagedRefCellsInTypedStorage(abs + f.Offset + e * fieldSize, f.FieldType);
            }
        }

        private void MarkObjectFromCell(int obj) => TryMarkObject(obj);

        private void VisitObjectReferences(int obj, RuntimeType type, Action<int> visitor)
        {
            if (type.Kind == RuntimeTypeKind.Array)
            {
                RuntimeType elem = type.ElementType ?? throw new InvalidOperationException("Array has no element type.");
                if (!TypeIsReferenceOrContainsReferences(elem)) return;

                int len = ReadI32(obj + ArrayLengthOffset);
                int elemSize = StorageSizeOf(elem);
                int data = obj + GetArrayDataOffset(type);
                for (int i = 0; i < len; i++)
                    VisitManagedRefCellsInTypedStorage(data + i * elemSize, elem, visitor);
                return;
            }

            if (type.IsValueType)
            {
                VisitManagedRefCellsInTypedStorage(obj + ObjectHeaderSize, type, visitor);
                return;
            }

            for (RuntimeType? cur = type; cur != null; cur = cur.BaseType)
            {
                for (int i = 0; i < cur.InstanceFields.Length; i++)
                {
                    RuntimeField f = cur.InstanceFields[i];
                    if (!f.IsStatic)
                        VisitManagedRefCellsInTypedStorage(obj + f.Offset, f.FieldType, visitor);
                }
            }
        }

        private void VisitManagedRefCellsInTypedStorage(int abs, RuntimeType type, Action<int> visitor)
        {
            if (type.IsReferenceType || type.Kind == RuntimeTypeKind.TypeParam)
            {
                long v = ReadNative(abs);
                if (v != 0) visitor(checked((int)v));
                return;
            }
            if (type.Kind == RuntimeTypeKind.ByRef)
            {
                long v = ReadNative(abs);
                if (v != 0) TryMarkObjectFromInteriorPointer(checked((int)v));
                return;
            }

            if (type.Kind == RuntimeTypeKind.Pointer || !type.ContainsGcPointers)
                return;

            for (int i = 0; i < type.InstanceFields.Length; i++)
            {
                RuntimeField f = type.InstanceFields[i];
                if (f.IsStatic)
                    continue;
                int fieldSize = StorageSizeOf(f.FieldType);
                for (int e = InlineArrayRepeat(type, f) - 1; e >= 0; e--)
                    VisitManagedRefCellsInTypedStorage(abs + f.Offset + e * fieldSize, f.FieldType, visitor);
            }
        }

        private bool TryMarkObject(int obj)
        {
            if (obj == 0) return false;
            if (!TryGetBlockFromObjectRef(obj, out int block)) return false;
            int flags = ReadI32(obj + 4);
            if ((flags & GcFlagAllocated) == 0 || (flags & GcFlagMark) != 0) return false;
            WriteI32(obj + 4, flags | GcFlagMark);
            PushGcMarkObject(obj);
            return true;
        }

        private bool TryMarkObjectFromInteriorPointer(int targetAbs)
        {
            if (targetAbs == 0)
                return false;
            if (TryGetBlockFromObjectRef(targetAbs, out _))
                return TryMarkObject(targetAbs);
            if (!TryGetObjectBlockContaining(targetAbs, out int block))
                return false;
            return TryMarkObject(block + BlockHeaderSize);
        }

        private int TranslateObjectRef(int oldObj)
        {
            if (oldObj == 0) return 0;
            if (!TryGetBlockFromObjectRef(oldObj, out int block))
            {
                // Objects the compiler placed in a frame never move
                foreach (VmThreadState thread in _threads)
                    if (oldObj >= thread.stackBase && oldObj < thread.stackEnd)
                        return oldObj;
                throw new AccessViolationException("Dangling object reference during GC compaction.");
            }
            int target = ReadI32(block + BlockMetaOffset);
            if (target <= 0)
                throw new AccessViolationException("Unmarked object reference during GC compaction.");
            return target;
        }

        private int TranslateInteriorPointer(int oldPtr)
        {
            if (oldPtr == 0)
                return 0;

            if (TryTranslateObjectInteriorPointer(oldPtr, out int translated))
                return translated;

            if (TryTranslateRawInteriorPointer(oldPtr, out translated))
                return translated;

            if (oldPtr < _heapBase)
                return oldPtr;

            if (oldPtr < _heapEnd)
                throw new AccessViolationException("Dangling interior pointer during GC compaction.");

            return oldPtr;
        }
        private bool TryTranslateObjectInteriorPointer(int oldPtr, out int translated)
        {
            if (TryGetBlockFromObjectRef(oldPtr, out _))
            {
                translated = TranslateObjectRef(oldPtr);
                return true;
            }

            if (TryGetObjectBlockContaining(oldPtr, out int block))
            {
                int oldObj = block + BlockHeaderSize;
                int targetObj = TranslateObjectRef(oldObj);
                translated = checked(targetObj + (oldPtr - oldObj));
                return true;
            }

            translated = 0;
            return false;
        }

        private bool TryTranslateRawInteriorPointer(int oldPtr, out int translated)
        {
            if (!TryGetRawBlockContaining(oldPtr, out int block))
            {
                translated = 0;
                return false;
            }

            int meta = ReadI32(block + BlockMetaOffset);

            if (meta == BlockMetaRaw)
            {
                translated = oldPtr;
                return true;
            }

            if (meta >= 0)
                throw new AccessViolationException("Invalid raw block forwarding pointer during GC compaction.");

            int oldPayload = block + BlockHeaderSize;
            int newPayload = checked(-meta + BlockHeaderSize);
            translated = checked(newPayload + (oldPtr - oldPayload));
            return true;
        }
        private int TranslateRawBase(int oldBase)
        {
            int block = oldBase - BlockHeaderSize;
            if (!TryGetRawBlock(oldBase, out block))
                throw new AccessViolationException("Dangling static storage reference during GC compaction.");
            int target = ReadI32(block + BlockMetaOffset);
            if (target >= 0)
                throw new AccessViolationException("Invalid static storage forwarding pointer during GC compaction.");
            return checked(-target + BlockHeaderSize);
        }

        private void UpdateManagedRefCellsInTypedStorage(int abs, RuntimeType type)
        {
            if (type.IsReferenceType || type.Kind == RuntimeTypeKind.TypeParam)
            {
                long v = ReadNative(abs);
                if (v != 0) WriteNative(abs, TranslateObjectRef(checked((int)v)));
                return;
            }
            if (type.Kind == RuntimeTypeKind.ByRef)
            {
                long v = ReadNative(abs);
                if (v != 0) WriteNative(abs, TranslateInteriorPointer(checked((int)v)));
                return;
            }

            if (type.Kind == RuntimeTypeKind.Pointer || !type.ContainsGcPointers)
                return;

            for (int i = 0; i < type.InstanceFields.Length; i++)
            {
                RuntimeField f = type.InstanceFields[i];
                if (f.IsStatic)
                    continue;
                int fieldSize = StorageSizeOf(f.FieldType);
                for (int e = InlineArrayRepeat(type, f) - 1; e >= 0; e--)
                    UpdateManagedRefCellsInTypedStorage(abs + f.Offset + e * fieldSize, f.FieldType);
            }
        }

        private int ReadBlockSize(int block)
        {
            if (block < _heapBase || block + BlockHeaderSize > _heapPtr)
                throw new AccessViolationException("Bad heap block header.");
            int size = ReadI32(block + BlockSizeOffset);
            if (size < BlockHeaderSize + 8 || (size & 7) != 0 || block + size > _heapPtr)
                throw new AccessViolationException("Corrupted heap block size.");
            return size;
        }

        private bool TryGetBlockFromObjectRef(int obj, out int block)
        {
            block = obj - BlockHeaderSize;
            if (block < _heapBase || obj < _heapBase + BlockHeaderSize || obj + ObjectHeaderSize > _heapPtr)
                return false;

            try { ReadBlockSize(block); }
            catch { return false; }

            if (block + BlockHeaderSize != obj)
                return false;

            int meta = ReadI32(block + BlockMetaOffset);
            return meta == BlockMetaObject || IsGcMarkLink(meta) || IsForwardedObjectPayload(meta);
        }

        private bool TryGetObjectBlockContaining(int abs, out int block)
        {
            block = _heapBase;
            while (block < _heapPtr)
            {
                int size;
                try { size = ReadBlockSize(block); }
                catch { block = 0; return false; }
                int meta = ReadI32(block + BlockMetaOffset);
                if ((meta == BlockMetaObject || IsGcMarkLink(meta) || IsForwardedObjectPayload(meta))
                    && abs >= block + BlockHeaderSize && abs < block + size)
                    return true;
                block += size;
            }
            block = 0;
            return false;
        }

        private bool TryGetRawBlock(int payload, out int block)
        {
            block = payload - BlockHeaderSize;
            if (block < _heapBase || payload < _heapBase + BlockHeaderSize || payload > _heapPtr)
                return false;

            try { ReadBlockSize(block); }
            catch { return false; }

            if (block + BlockHeaderSize != payload)
                return false;

            int meta = ReadI32(block + BlockMetaOffset);
            return meta == BlockMetaRaw || IsForwardedRawBlock(meta);
        }
        private bool TryGetRawBlockContaining(int abs, out int block)
        {
            block = _heapBase;

            while (block < _heapPtr)
            {
                int size;
                try { size = ReadBlockSize(block); }
                catch
                {
                    block = 0;
                    return false;
                }

                int meta = ReadI32(block + BlockMetaOffset);
                if ((meta == BlockMetaRaw || IsForwardedRawBlock(meta)) && abs >= block + BlockHeaderSize && abs < block + size)
                    return true;

                block += size;
            }

            block = 0;
            return false;
        }
        private bool IsGcMarkLink(int meta)
        {
            if (!_gcRunning || meta >= 0 || meta == int.MinValue)
                return false;

            int next = -meta - 1;
            if (next == 0)
                return true;

            return next >= _heapBase + BlockHeaderSize
                && next <= _heapPtr
                && ((next - BlockHeaderSize) & (HeapBlockAlignment - 1)) == 0;
        }

        private bool IsForwardedObjectPayload(int meta)
        {
            if (meta <= 0)
                return false;

            int block = meta - BlockHeaderSize;
            return meta >= _heapBase + BlockHeaderSize
                && meta <= _heapEnd
                && block >= _heapBase
                && block <= _heapEnd
                && (block & (HeapBlockAlignment - 1)) == 0;
        }

        private bool IsForwardedRawBlock(int meta)
        {
            if (meta >= 0 || meta == int.MinValue)
                return false;

            int block = -meta;
            return block >= _heapBase
                && block <= _heapEnd
                && (block & (HeapBlockAlignment - 1)) == 0;
        }


        private int CheckedTarget(long target)
        {
            if (target < 0 || target >= _image.Code.Length)
                throw new InvalidOperationException($"Invalid branch target PC: {target}");
            return (int)target;
        }

        private void Switch(long key, InstrDesc ins)
        {
            int start = checked((int)ins.Imm);
            int count = ins.Aux;
            if ((uint)start > (uint)_image.SwitchTable.Length || start + count > _image.SwitchTable.Length)
                throw new InvalidOperationException("Invalid switch table range.");

            for (int i = 0; i < count; i++)
            {
                var e = _image.SwitchTable[start + i];
                if (e.Key == key)
                {
                    _pc = unchecked((int)e.TargetPc);
                    return;
                }
            }
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long X(MachineRegister register)
        {
            byte r = RegisterVmIsa.EncodeRegister(register);
            return GetGpr(r);
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void X(MachineRegister register, long value)
        {
            byte r = RegisterVmIsa.EncodeRegister(register);
            SetGpr(r, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long GetGpr(byte register)
            => Unsafe.Add(ref _x[0], register);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetGpr(byte register, long value)
        {
            //if (register == (byte)MachineRegister.X0) return; trust compiler to not do that
            Unsafe.Add(ref _x[0], register) = value;
            if (register == (byte)MachineRegister.X2)
                TrackStackPeak(value);
        }

        private void SetGpr(MachineRegister register, long value)
            => SetGpr(RegisterVmIsa.EncodeRegister(register), value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long GetFpr(byte register)
            => Unsafe.Add(ref _f[0], register - (byte)MachineRegister.F0);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetFpr(byte register, long bits)
            => Unsafe.Add(ref _f[0], register - (byte)MachineRegister.F0) = bits;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetFpr(MachineRegister register, long bits)
            => Unsafe.Add(ref _f[0], register - MachineRegister.F0) = bits;
        //  => SetFpr(RegisterVmIsa.EncodeRegister(register), bits); trust the compiler to avoid mistakes here
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private float F32(byte register)
            => BitConverter.Int32BitsToSingle(unchecked((int)(uint)GetFpr(register)));

        private double F64(byte register)
            => BitConverter.Int64BitsToDouble(GetFpr(register));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetF32(byte register, float value)
            => SetFpr(register, unchecked((uint)BitConverter.SingleToInt32Bits(value)));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetF64(byte register, double value)
            => SetFpr(register, BitConverter.DoubleToInt64Bits(value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetI32(byte register, int value)
            => SetGpr(register, value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetBool(byte register, bool value)
            => SetGpr(register, value ? 1 : 0);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ThrowDivideByZero(int pc)
            => ThrowManaged(AllocExceptionRef("System", "DivideByZeroException", string.Empty), pc, preserveExistingThrowSite: false);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ThrowOverflow(int pc)
            => ThrowManaged(AllocExceptionRef("System", "OverflowException", string.Empty), pc, preserveExistingThrowSite: false);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ThrowNullReference(int pc)
            => ThrowManaged(AllocExceptionRef("System", "NullReferenceException", string.Empty), pc, preserveExistingThrowSite: false);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ThrowIndexOutOfRange(int pc)
            => ThrowManaged(AllocExceptionRef("System", "IndexOutOfRangeException", string.Empty), pc, preserveExistingThrowSite: false);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ThrowInvalidCast(int pc)
            => ThrowManaged(AllocExceptionRef("System", "InvalidCastException", string.Empty), pc, preserveExistingThrowSite: false);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ThrowArrayTypeMismatch(int pc)
            => ThrowManaged(AllocExceptionRef("System", "ArrayTypeMismatchException", string.Empty), pc, preserveExistingThrowSite: false);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void DivI32(byte rd, int lhs, int rhs, int pc, InstructionFlags flags)
        {
            if ((flags & InstructionFlags.DivModNoByZero) == 0 && rhs == 0)
            {
                ThrowDivideByZero(pc);
                return;
            }

            if ((flags & InstructionFlags.DivModNoOverflow) == 0 && lhs == int.MinValue && rhs == -1)
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, lhs / rhs);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RemI32(byte rd, int lhs, int rhs, int pc, InstructionFlags flags)
        {
            if ((flags & InstructionFlags.DivModNoByZero) == 0 && rhs == 0)
            {
                ThrowDivideByZero(pc);
                return;
            }

            if ((flags & InstructionFlags.DivModNoOverflow) == 0 && lhs == int.MinValue && rhs == -1)
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, lhs % rhs);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void DivU32(byte rd, uint lhs, uint rhs, int pc, InstructionFlags flags)
        {
            if ((flags & InstructionFlags.DivModNoByZero) == 0 && rhs == 0)
            {
                ThrowDivideByZero(pc);
                return;
            }

            SetI32(rd, unchecked((int)(lhs / rhs)));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RemU32(byte rd, uint lhs, uint rhs, int pc, InstructionFlags flags)
        {
            if ((flags & InstructionFlags.DivModNoByZero) == 0 && rhs == 0)
            {
                ThrowDivideByZero(pc);
                return;
            }

            SetI32(rd, unchecked((int)(lhs % rhs)));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void DivI64(byte rd, long lhs, long rhs, int pc, InstructionFlags flags)
        {
            if ((flags & InstructionFlags.DivModNoByZero) == 0 && rhs == 0)
            {
                ThrowDivideByZero(pc);
                return;
            }

            if ((flags & InstructionFlags.DivModNoOverflow) == 0 && lhs == long.MinValue && rhs == -1)
            {
                ThrowOverflow(pc);
                return;
            }

            SetGpr(rd, lhs / rhs);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RemI64(byte rd, long lhs, long rhs, int pc, InstructionFlags flags)
        {
            if ((flags & InstructionFlags.DivModNoByZero) == 0 && rhs == 0)
            {
                ThrowDivideByZero(pc);
                return;
            }

            if ((flags & InstructionFlags.DivModNoOverflow) == 0 && lhs == long.MinValue && rhs == -1)
            {
                ThrowOverflow(pc);
                return;
            }

            SetGpr(rd, lhs % rhs);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void DivU64(byte rd, ulong lhs, ulong rhs, int pc, InstructionFlags flags)
        {
            if ((flags & InstructionFlags.DivModNoByZero) == 0 && rhs == 0)
            {
                ThrowDivideByZero(pc);
                return;
            }

            SetGpr(rd, unchecked((long)(lhs / rhs)));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RemU64(byte rd, ulong lhs, ulong rhs, int pc, InstructionFlags flags)
        {
            if ((flags & InstructionFlags.DivModNoByZero) == 0 && rhs == 0)
            {
                ThrowDivideByZero(pc);
                return;
            }

            SetGpr(rd, unchecked((long)(lhs % rhs)));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AddOvfI32(byte rd, int lhs, int rhs, int pc)
        {
            long value = (long)lhs + rhs;
            if (value < int.MinValue || value > int.MaxValue)
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, (int)value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SubOvfI32(byte rd, int lhs, int rhs, int pc)
        {
            long value = (long)lhs - rhs;
            if (value < int.MinValue || value > int.MaxValue)
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, (int)value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MulOvfI32(byte rd, int lhs, int rhs, int pc)
        {
            long value = (long)lhs * rhs;
            if (value < int.MinValue || value > int.MaxValue)
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, (int)value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AddOvfU32(byte rd, uint lhs, uint rhs, int pc)
        {
            uint value = lhs + rhs;
            if (value < lhs)
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, unchecked((int)value));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SubOvfU32(byte rd, uint lhs, uint rhs, int pc)
        {
            if (lhs < rhs)
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, unchecked((int)(lhs - rhs)));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MulOvfU32(byte rd, uint lhs, uint rhs, int pc)
        {
            ulong value = (ulong)lhs * rhs;
            if (value > uint.MaxValue)
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, unchecked((int)(uint)value));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AddOvfI64(byte rd, long lhs, long rhs, int pc)
        {
            long value = lhs + rhs;
            if (((lhs ^ value) & (rhs ^ value)) < 0)
            {
                ThrowOverflow(pc);
                return;
            }

            SetGpr(rd, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SubOvfI64(byte rd, long lhs, long rhs, int pc)
        {
            long value = lhs - rhs;
            if (((lhs ^ rhs) & (lhs ^ value)) < 0)
            {
                ThrowOverflow(pc);
                return;
            }

            SetGpr(rd, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MulOvfI64(byte rd, long lhs, long rhs, int pc)
        {
            if (MulI64Overflows(lhs, rhs))
            {
                ThrowOverflow(pc);
                return;
            }

            SetGpr(rd, lhs * rhs);
        }

        private static bool MulI64Overflows(long lhs, long rhs)
        {
            if (lhs > 0)
            {
                if (rhs > 0) return lhs > long.MaxValue / rhs;
                if (rhs < 0) return rhs < long.MinValue / lhs;
                return false;
            }

            if (lhs < 0)
            {
                if (rhs > 0) return lhs < long.MinValue / rhs;
                if (rhs < 0) return lhs < long.MaxValue / rhs;
                return false;
            }

            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AddOvfU64(byte rd, ulong lhs, ulong rhs, int pc)
        {
            ulong value = lhs + rhs;
            if (value < lhs)
            {
                ThrowOverflow(pc);
                return;
            }

            SetGpr(rd, unchecked((long)value));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SubOvfU64(byte rd, ulong lhs, ulong rhs, int pc)
        {
            if (lhs < rhs)
            {
                ThrowOverflow(pc);
                return;
            }

            SetGpr(rd, unchecked((long)(lhs - rhs)));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MulOvfU64(byte rd, ulong lhs, ulong rhs, int pc)
        {
            if (rhs != 0 && lhs > ulong.MaxValue / rhs)
            {
                ThrowOverflow(pc);
                return;
            }

            SetGpr(rd, unchecked((long)(lhs * rhs)));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void PtrAddI32(byte rd, long @base, int index, long scale, int pc)
        {
            if (MulI64Overflows(index, scale))
            {
                ThrowOverflow(pc);
                return;
            }

            AddOvfI64(rd, @base, index * scale, pc);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void PtrAddI64(byte rd, long @base, long index, long scale, int pc)
        {
            if (MulI64Overflows(index, scale))
            {
                ThrowOverflow(pc);
                return;
            }

            AddOvfI64(rd, @base, index * scale, pc);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ConvertI64ToI32Ovf(byte rd, long value, int pc)
        {
            if (value < int.MinValue || value > int.MaxValue)
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, (int)value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ConvertU64ToI32Ovf(byte rd, ulong value, int pc)
        {
            if (value > int.MaxValue)
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, (int)value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ConvertI64ToU32Ovf(byte rd, long value, int pc)
        {
            if (value < 0 || value > uint.MaxValue)
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, unchecked((int)(uint)value));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ConvertU64ToU32Ovf(byte rd, ulong value, int pc)
        {
            if (value > uint.MaxValue)
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, unchecked((int)(uint)value));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ConvertF32ToI32Ovf(byte rd, float value, int pc)
        {
            if (!(value >= int.MinValue && value < 2147483648.0f))
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, (int)value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ConvertF32ToI64Ovf(byte rd, float value, int pc)
        {
            if (!(value >= long.MinValue && value < 9223372036854775808.0f))
            {
                ThrowOverflow(pc);
                return;
            }

            SetGpr(rd, (long)value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ConvertF64ToI32Ovf(byte rd, double value, int pc)
        {
            if (!(value > -2147483649.0 && value < 2147483648.0))
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, (int)value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ConvertF64ToI64Ovf(byte rd, double value, int pc)
        {
            if (!(value >= long.MinValue && value < 9223372036854775808.0))
            {
                ThrowOverflow(pc);
                return;
            }

            SetGpr(rd, (long)value);
        }

        // A float source widens to double exactly, so the double bounds serve both
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ConvertF64ToU32Ovf(byte rd, double value, int pc)
        {
            if (!(value > -1.0 && value < 4294967296.0))
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, unchecked((int)(uint)value));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ConvertF64ToU64Ovf(byte rd, double value, int pc)
        {
            if (!(value > -1.0 && value < 18446744073709551616.0))
            {
                ThrowOverflow(pc);
                return;
            }

            SetGpr(rd, unchecked((long)(ulong)value));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ConvertI32ToI8Ovf(byte rd, int value, int pc)
        {
            if (value < sbyte.MinValue || value > sbyte.MaxValue)
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, (sbyte)value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ConvertU32ToI8Ovf(byte rd, uint value, int pc)
        {
            if (value > (uint)sbyte.MaxValue)
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, (sbyte)value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ConvertI32ToU8Ovf(byte rd, int value, int pc)
        {
            if (value < byte.MinValue || value > byte.MaxValue)
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, (byte)value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ConvertU32ToU8Ovf(byte rd, uint value, int pc)
        {
            if (value > byte.MaxValue)
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, (byte)value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ConvertI32ToI16Ovf(byte rd, int value, int pc)
        {
            if (value < short.MinValue || value > short.MaxValue)
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, (short)value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ConvertU32ToI16Ovf(byte rd, uint value, int pc)
        {
            if (value > (uint)short.MaxValue)
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, (short)value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ConvertI32ToU16Ovf(byte rd, int value, int pc)
        {
            if (value < ushort.MinValue || value > ushort.MaxValue)
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, (ushort)value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ConvertU32ToU16Ovf(byte rd, uint value, int pc)
        {
            if (value > ushort.MaxValue)
            {
                ThrowOverflow(pc);
                return;
            }

            SetI32(rd, (ushort)value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        // Identity hashes live above the two GC flag bits of the header, so they move with a compacted object
        private int GetIdentityHash(int obj, bool assign)
        {
            int flags = ReadI32(obj + 4);
            int hash = (int)((uint)flags >> IdentityHashShift);
            if (hash == 0 && assign)
            {
                do
                {
                    _identityHashState ^= _identityHashState << 13;
                    _identityHashState ^= _identityHashState >> 17;
                    _identityHashState ^= _identityHashState << 5;
                    hash = (int)(_identityHashState >> IdentityHashShift);
                }
                while (hash == 0);
                WriteI32(obj + 4, flags | (hash << IdentityHashShift));
            }
            return hash;
        }

        private void SetReturnI4(int value)
            => SetGpr(MachineRegisters.ReturnValue0, value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetReturnRef(long value)
            => SetGpr(MachineRegisters.ReturnValue0, value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private byte ReadU8Unchecked(int abs)
            => Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_mem), abs);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteU8Unchecked(int abs, byte value)
            => Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_mem), abs) = value;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ushort ReadU16Unchecked(int abs)
            => Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_mem), abs));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteU16Unchecked(int abs, ushort value)
            => Unsafe.WriteUnaligned(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_mem), abs), value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int ReadI32Unchecked(int abs)
            => Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_mem), abs));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteI32Unchecked(int abs, int value)
            => Unsafe.WriteUnaligned(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_mem), abs), value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long ReadI64Unchecked(int abs)
            => Unsafe.ReadUnaligned<long>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_mem), abs));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteI64Unchecked(int abs, long value)
            => Unsafe.WriteUnaligned(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_mem), abs), value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long ReadNativeUnchecked(int abs)
        {
#pragma warning disable CS0162
            return TargetArchitecture.PointerSize == 8 ? ReadI64Unchecked(abs) : ReadI32Unchecked(abs);
#pragma warning restore CS0162
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteNativeUnchecked(int abs, long value)
        {
#pragma warning disable CS0162
            if (TargetArchitecture.PointerSize == 8) WriteI64Unchecked(abs, value);
            else WriteI32Unchecked(abs, checked((int)value));
#pragma warning restore CS0162
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private byte ReadU8(int abs)
        {
            CheckRange(abs, 1);
            return Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_mem), abs);
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteU8(int abs, byte value)
        {
            CheckWritableRange(abs, 1);
            Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_mem), abs) = value;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ushort ReadU16(int abs)
        {
            CheckRange(abs, 2);
            return Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_mem), abs));
        }

        private void WriteU16(int abs, ushort value)
        {
            CheckWritableRange(abs, 2);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_mem), abs), value);
        }

        private int ReadI32(int abs)
        {
            CheckRange(abs, 4);
            return Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_mem), abs));
        }

        private void WriteI32(int abs, int value)
        {
            CheckWritableRange(abs, 4);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_mem), abs), value);
        }

        private long ReadI64(int abs)
        {
            CheckRange(abs, 8);
            return Unsafe.ReadUnaligned<long>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_mem), abs));
        }

        private void WriteI64(int abs, long value)
        {
            CheckWritableRange(abs, 8);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_mem), abs), value);
        }

        private long ReadNative(int abs)
        {
#pragma warning disable CS0162
            if (TargetArchitecture.PointerSize == 8) return ReadI64(abs);
            return ReadI32(abs);
#pragma warning restore CS0162
        }

        private void WriteNative(int abs, long value)
        {
#pragma warning disable CS0162
            if (TargetArchitecture.PointerSize == 8) WriteI64(abs, value);
            else WriteI32(abs, checked((int)value));
#pragma warning restore CS0162
        }
        private long ReadSizedInteger(int abs, TypeLayoutRecord type)
        {
            int size = type.Size;
            if (type.IsReferenceType || type.IsPointerLike || type.IsNativeInt)
                return ReadNative(abs);
            switch (size)
            {
                case 1: return type.IsUnsignedSmall ? ReadU8(abs) : unchecked((sbyte)ReadU8(abs));
                case 2: return type.IsUnsignedSmall || type.IsChar ? ReadU16(abs) : unchecked((short)ReadU16(abs));
                case 4: return type.IsUnsignedSmall ? unchecked((uint)ReadI32(abs)) : ReadI32(abs);
                case 8: return ReadI64(abs);
                default: throw new InvalidOperationException($"Unsupported scalar size: {size}");
            }
        }

        private void WriteSizedInteger(int abs, TypeLayoutRecord type, long value)
        {
            int size = type.Size;
            if (type.IsReferenceType || type.IsPointerLike || type.IsNativeInt)
            {
                WriteNative(abs, value);
                return;
            }
            switch (size)
            {
                case 1: WriteU8(abs, unchecked((byte)value)); return;
                case 2: WriteU16(abs, unchecked((ushort)value)); return;
                case 4: WriteI32(abs, unchecked((int)value)); return;
                case 8: WriteI64(abs, value); return;
                default: throw new InvalidOperationException($"Unsupported scalar size: {size}");
            }
        }

        private long ReadSizedInteger(int abs, RuntimeType type)
        {
            int size = StorageSizeOf(type);
            if (type.IsReferenceType || type.Kind is RuntimeTypeKind.Pointer or RuntimeTypeKind.FunctionPointer or RuntimeTypeKind.ByRef || IsNativeIntType(type))
                return ReadNative(abs);
            switch (size)
            {
                case 1: return IsUnsignedSmall(type) ? ReadU8(abs) : unchecked((sbyte)ReadU8(abs));
                case 2: return IsUnsignedSmall(type) || IsCharType(type) ? ReadU16(abs) : unchecked((short)ReadU16(abs));
                case 4: return IsUnsignedSmall(type) ? unchecked((uint)ReadI32(abs)) : ReadI32(abs);
                case 8: return ReadI64(abs);
                default: throw new InvalidOperationException($"Unsupported scalar size: {size}");
            }
        }

        private void WriteSizedInteger(int abs, RuntimeType type, long value)
        {
            int size = StorageSizeOf(type);
            if (type.IsReferenceType || type.Kind is RuntimeTypeKind.Pointer or RuntimeTypeKind.FunctionPointer or RuntimeTypeKind.ByRef || IsNativeIntType(type))
            {
                WriteNative(abs, value);
                return;
            }
            switch (size)
            {
                case 1: WriteU8(abs, unchecked((byte)value)); return;
                case 2: WriteU16(abs, unchecked((ushort)value)); return;
                case 4: WriteI32(abs, unchecked((int)value)); return;
                case 8: WriteI64(abs, value); return;
                default: throw new InvalidOperationException($"Unsupported scalar size: {size}");
            }
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CheckRange(int abs, int size)
        {
            if ((uint)abs > (uint)_mem.Length || (uint)size > (uint)(_mem.Length - abs))
                throw new AccessViolationException();
        }

        private void CheckWritableRange(int abs, int size)
        {
            CheckRange(abs, size);
            if (abs < _staticEnd)
                throw new AccessViolationException("Attempt to write read-only/static metadata memory.");
        }

        private void CheckIndirectAccess(int abs, int size, bool writable)
        {
            CheckRange(abs, size);
            if (abs < _staticEnd)
            {
                if (abs + size > _staticEnd)
                    throw new AccessViolationException("Static data access out of range.");
                if (writable) CheckWritableRange(abs, size);
                return;
            }
            if (CheckExternalMemoryAccess(abs, size))
                return;
            if (abs >= _heapBase)
            {
                CheckHeapAccess(abs, size);
                if (writable) CheckWritableRange(abs, size);
                return;
            }
            if (abs >= _stackBase && abs < _stackEnd)
            {
                CheckStackRange(abs, size);
                if (writable) CheckWritableRange(abs, size);
                return;
            }
            if (abs >= _staticEnd && abs < _heapBase)
            {
                if (writable) CheckWritableRange(abs, size);
                return;
            }

            throw new AccessViolationException();
        }

        private void CheckStackRange(int abs, int size)
        {
            CheckRange(abs, size);
            long stackLow = CurrentFrameStackLow();
            if (abs < stackLow || abs + size > _stackEnd)
                throw new AccessViolationException("Stack access out of active frame range.");
        }

        private void CheckHeapAccess(int abs, int size)
        {
            CheckRange(abs, size);
            if (abs < _heapBase || abs + size > _heapPtr)
                throw new AccessViolationException("Heap access out of range.");
        }

        private void TrackStackPeak(long stackLow)
        {
            int sp = checked((int)stackLow);
            if (sp < _frameStackTop) throw new StackOverflowException();
            if (sp > _stackEnd) throw new AccessViolationException("Stack pointer above stack end.");
            if (sp < _stackLowWatermark) _stackLowWatermark = sp;
        }

        private static int AlignPayloadStart(int blockLowerBound, int payloadAlignment)
            => AlignUp(checked(blockLowerBound + BlockHeaderSize), payloadAlignment);

        private static int AlignBlockStart(int lowerBound)
            => AlignPayloadStart(lowerBound, HeapBlockAlignment) - BlockHeaderSize;

        private static int AlignUp(int value, int alignment)
        {
            if (alignment <= 1) return value;
            int mask = alignment - 1;
            if ((alignment & mask) != 0) throw new ArgumentException("Alignment must be power of two.");
            return checked((value + mask) & ~mask);
        }

        private static long AlignDown(long value, int alignment)
        {
            if (alignment <= 1) return value;
            int mask = alignment - 1;
            if ((alignment & mask) != 0) throw new ArgumentException("Alignment must be power of two.");
            return value & ~((long)mask);
        }

        private bool TryValidateArrayRefForExecution(long objRef, int pc, out int abs)
        {
            // We can skip the null check, but we do not want to, as skipping the check is slower, then performing the check
            if (/*!skipNullCheck &&*/ objRef == 0)
            {
                ThrowNullReference(pc);
                abs = 0;
                return false;
            }
            if (objRef < int.MinValue || objRef > int.MaxValue)
                throw new AccessViolationException("Array reference is outside VM address space.");
            abs = checked((int)objRef);
            if (!TryGetBlockFromObjectRef(abs, out _))
            {
                if (!IsStackAllocatedArray(abs))
                    throw new AccessViolationException("Could not get block from object ref");
                return true;
            }
            int flags = ReadI32(abs + 4);
            if ((flags & GcFlagAllocated) == 0)
                throw new AccessViolationException("No allocation flag found");
            return true;
        }

        // An object the compiler placed in a frame has a header but no heap block
        private bool IsStackObject(int obj)
            => obj >= CurrentFrameStackLow() && obj <= _stackEnd - ObjectHeaderSize && _rts.TryGetTypeById(ReadI32(obj), out _);

        // An array the compiler placed in a frame lies wholly inside the active stack
        private bool IsStackAllocatedArray(int abs)
        {
            if (!IsStackObject(abs) || abs > _stackEnd - ArrayDataOffset ||
                !_rts.TryGetTypeById(ReadI32(abs), out RuntimeType? type) || !type.IsSzArray ||
                type.ElementType is not RuntimeType elementType)
                return false;

            long end = (long)abs + GetArrayDataOffset(type) + (long)ReadI32(abs + ArrayLengthOffset) * StorageSizeOf(elementType);
            return end <= _stackEnd;
        }

        private RuntimeType ValidateArrayRef(long objRef)
        {
            if (objRef == 0) throw new NullReferenceException();
            RuntimeType t = GetObjectTypeFromRef(objRef);
            if (t.Kind != RuntimeTypeKind.Array) throw new ArrayTypeMismatchException();
            return t;
        }


        private RuntimeType ValidateArrayRef(long objRef, out int abs, out RuntimeType type)
        {
            type = ValidateArrayRef(objRef);
            abs = checked((int)objRef);
            return type;
        }

        private RuntimeType ValidateStringRef(long objRef)
        {
            if (objRef == 0) throw new NullReferenceException();
            RuntimeType t = GetObjectTypeFromRef(objRef);
            if (!IsSystemStringType(t)) throw new InvalidCastException();
            return t;
        }

        private bool TryGetObjectTypeIdFromExactRef(long objRef, out int typeId)
        {
            typeId = 0;
            if (objRef < int.MinValue || objRef > int.MaxValue) return false;
            int obj = (int)objRef;
            if (!TryGetBlockFromObjectRef(obj, out _)) return false;
            int flags = ReadI32(obj + 4);
            if ((flags & GcFlagAllocated) == 0) return false;
            typeId = ReadI32(obj);
            return true;
        }

        private int GetObjectRuntimeTypeId(long objRef)
        {
            int obj = checked((int)objRef);
            if (!TryGetBlockFromObjectRef(obj, out _))
            {
                if (!IsStackObject(obj)) throw new AccessViolationException();
                return ReadI32(obj);
            }
            int flags = ReadI32(obj + 4);
            if ((flags & GcFlagAllocated) == 0) throw new AccessViolationException();
            return ReadI32(obj);
        }

        private bool TryGetObjectTypeFromExactRef(long objRef, out RuntimeType type)
        {
            type = null!;
            if (objRef < int.MinValue || objRef > int.MaxValue) return false;
            int obj = (int)objRef;
            if (!TryGetBlockFromObjectRef(obj, out _)) return false;
            int flags = ReadI32(obj + 4);
            if ((flags & GcFlagAllocated) == 0) return false;
            type = _rts.GetTypeById(ReadI32(obj));
            return true;
        }

        private RuntimeType GetObjectTypeFromRef(long objRef)
        {
            int obj = checked((int)objRef);
            if (!TryGetBlockFromObjectRef(obj, out _))
            {
                if (!IsStackObject(obj)) throw new AccessViolationException();
                return _rts.GetTypeById(ReadI32(obj));
            }
            int flags = ReadI32(obj + 4);
            if ((flags & GcFlagAllocated) == 0) throw new AccessViolationException();
            return _rts.GetTypeById(ReadI32(obj));
        }


        private RuntimeType ResolveRequiredType(string assemblyName, string ns, string name)
        {
            RuntimeType? fallback = null;
            foreach (RuntimeType t in EnumerateRuntimeTypes(_rts))
            {
                if (t.Namespace != ns || t.Name != name) continue;
                if (t.AssemblyName == assemblyName) return t;
                fallback ??= t;
            }
            if (fallback != null) return fallback;
            throw new TypeLoadException(ns + "." + name);
        }

        private static Dictionary<int, RuntimeField> BuildFieldIdMap(RuntimeTypeSystem rts)
        {
            var result = new Dictionary<int, RuntimeField>();
            foreach (RuntimeType t in EnumerateRuntimeTypes(rts))
            {
                for (int i = 0; i < t.InstanceFields.Length; i++)
                    result[t.InstanceFields[i].FieldId] = t.InstanceFields[i];
                for (int i = 0; i < t.StaticFields.Length; i++)
                    result[t.StaticFields[i].FieldId] = t.StaticFields[i];
            }
            return result;
        }

        private static IEnumerable<RuntimeType> EnumerateRuntimeTypes(RuntimeTypeSystem rts)
        {
            var fi = typeof(RuntimeTypeSystem).GetField("_typeById", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (fi?.GetValue(rts) is Dictionary<int, RuntimeType> byId)
            {
                foreach (var kv in byId) yield return kv.Value;
            }
        }

        private bool IsAssignableTo(RuntimeType source, RuntimeType target)
        {
            if (ReferenceEquals(source, target) || source.TypeId == target.TypeId) return true;
            if (TryGetNullableLayout(target.TypeId, out var nullable))
                return source.TypeId == nullable.Underlying.TypeId;

            if (target.Namespace == "System" && target.Name == "Object")
                return true;
            if (source.IsValueType && target.Namespace == "System" && (target.Name == "ValueType" || target.Name == "Object"))
                return true;
            if (source.Kind == RuntimeTypeKind.Enum && target.Namespace == "System" && target.Name == "Enum")
                return true;

            for (RuntimeType? cur = source.BaseType; cur != null; cur = cur.BaseType)
            {
                if (cur.TypeId == target.TypeId) return true;
            }

            return _rts.IsAssignableTo(source, target);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        // ContainsGcPointers of a reference type describes a reference to it, not an instance
        private static bool InstanceContainsGcPointers(RuntimeType type)
        {
            if (type.Kind == RuntimeTypeKind.Array)
                return TypeIsReferenceOrContainsReferences(type.ElementType ?? throw new InvalidOperationException("Array has no element type."));
            if (type.IsValueType)
                return type.ContainsGcPointers;

            for (RuntimeType? cur = type; cur is not null; cur = cur.BaseType)
            {
                foreach (RuntimeField field in cur.InstanceFields)
                {
                    if (!field.IsStatic && TypeIsReferenceOrContainsReferences(field.FieldType))
                        return true;
                }
            }
            return false;
        }

        private static bool TypeIsReferenceOrContainsReferences(RuntimeType type)
        {
            return type.IsReferenceType
                || type.Kind == RuntimeTypeKind.ByRef
                || type.Kind == RuntimeTypeKind.TypeParam
                || type.ContainsGcPointers;
        }

        private static int InlineArrayRepeat(RuntimeType type, RuntimeField field)
            => type.InlineArrayLength > 0 && ReferenceEquals(field, type.InlineArrayElementField) ? type.InlineArrayLength : 1;

        private int StorageSizeOf(RuntimeType type)
            => type.IsReferenceType || type.Kind is RuntimeTypeKind.Pointer or RuntimeTypeKind.FunctionPointer or RuntimeTypeKind.ByRef or RuntimeTypeKind.TypeParam
                    ? TargetArchitecture.PointerSize
                    : Math.Max(1, type.SizeOf);

        private bool IsNativeIntType(RuntimeType type)
            => type.Namespace == "System" && (type.Name == "IntPtr" || type.Name == "UIntPtr" || type.Name == "nint" || type.Name == "nuint");

        private bool IsCharType(RuntimeType type)
            => type.Namespace == "System" && type.Name == "Char";

        private bool IsUnsignedSmall(RuntimeType type)
            => type.Namespace == "System" && (type.Name == "Byte" || type.Name == "UInt16" || type.Name == "UInt32" || type.Name == "UInt64" || type.Name == "UIntPtr");

        private bool IsSystemStringType(RuntimeType type)
            => type.Namespace == "System" && type.Name == "String";

        private RuntimeType? FindRuntimeType(string ns, string name)
        {
            foreach (RuntimeType t in EnumerateRuntimeTypes(_rts))
            {
                if (t.Namespace == ns && t.Name == name) return t;
            }
            return null;
        }

        private string ReadManagedString(int obj)
        {
            if (obj == 0) return string.Empty;
            ValidateStringRef(obj);
            int len = ReadI32(obj + StringLengthOffset);
            if (len < 0) throw new InvalidOperationException("Corrupted string length.");
            char[] chars = new char[len];
            int p = obj + StringFirstCharOffset;
            for (int i = 0; i < len; i++)
                chars[i] = (char)ReadU16(p + i * 2);
            return new string(chars);
        }

        private int AllocExceptionRef(string ns, string name, string message)
        {
            RuntimeType? t = FindRuntimeType(ns, name) ?? FindRuntimeType("System", "Exception");
            if (t == null) return 0;
            int obj = AllocObject(t);
            RuntimeField? messageField = null;
            for (RuntimeType? cur = t; cur != null; cur = cur.BaseType)
            {
                for (int i = 0; i < cur.InstanceFields.Length; i++)
                {
                    if (cur.InstanceFields[i].Name == "_message")
                    {
                        messageField = cur.InstanceFields[i];
                        break;
                    }
                }
                if (messageField != null) break;
            }
            if (messageField != null)
            {
                int s;
                _hostRoots.Add(obj);
                try
                {
                    s = InternString(message);
                    obj = _hostRoots[^1];
                }
                finally
                {
                    _hostRoots.RemoveAt(_hostRoots.Count - 1);
                }
                WriteNative(obj + messageField.Offset, s);
            }
            return obj;
        }

        private string TryReadExceptionMessage(int exceptionRef)
        {
            try
            {
                if (exceptionRef == 0) return string.Empty;
                int obj = exceptionRef;
                RuntimeType t = GetObjectTypeFromRef(obj);
                for (RuntimeType? cur = t; cur != null; cur = cur.BaseType)
                {
                    for (int i = 0; i < cur.InstanceFields.Length; i++)
                    {
                        RuntimeField f = cur.InstanceFields[i];
                        if (f.Name == "_message")
                        {
                            int s = checked((int)ReadNative(obj + f.Offset));
                            return ReadManagedString(s);
                        }
                    }
                }
            }
            catch { }
            return string.Empty;
        }

        private void ClearArray(long arrayRef, int index, int length)
        {
            RuntimeType arrayType = ValidateArrayRef(arrayRef);
            int arr = checked((int)arrayRef);
            int len = ReadI32(arr + ArrayLengthOffset);
            if (index < 0 || length < 0 || index > len - length) throw new IndexOutOfRangeException();
            RuntimeType elem = arrayType.ElementType ?? throw new InvalidOperationException("Array has no element type.");
            int elemSize = StorageSizeOf(elem);
            int abs = arr + GetArrayDataOffset(arr) + checked(index * elemSize);
            Array.Clear(_mem, abs, checked(length * elemSize));
        }

        private bool CopyArray(long sourceRef, int sourceIndex, long destinationRef, int destinationIndex, int length)
        {
            RuntimeType srcType = ValidateArrayRef(sourceRef);
            RuntimeType dstType = ValidateArrayRef(destinationRef);
            int src = checked((int)sourceRef);
            int dst = checked((int)destinationRef);
            int srcLen = ReadI32(src + ArrayLengthOffset);
            int dstLen = ReadI32(dst + ArrayLengthOffset);
            if (sourceIndex < 0 || destinationIndex < 0 || length < 0) throw new ArgumentOutOfRangeException();
            if (sourceIndex > srcLen - length || destinationIndex > dstLen - length) throw new ArgumentException();
            RuntimeType srcElem = srcType.ElementType ?? throw new InvalidOperationException("Source array has no element type.");
            RuntimeType dstElem = dstType.ElementType ?? throw new InvalidOperationException("Destination array has no element type.");
            if (srcElem.TypeId != dstElem.TypeId)
            {
                if (!(srcElem.IsReferenceType && dstElem.IsReferenceType && IsAssignableTo(srcElem, dstElem)))
                    return false;
            }
            int srcSize = StorageSizeOf(srcElem);
            int dstSize = StorageSizeOf(dstElem);
            if (srcSize != dstSize) return false;
            int bytes = checked(length * srcSize);
            int srcAbs = src + GetArrayDataOffset(src) + checked(sourceIndex * srcSize);
            int dstAbs = dst + GetArrayDataOffset(dst) + checked(destinationIndex * dstSize);
            Buffer.BlockCopy(_mem, srcAbs, _mem, dstAbs, bytes);
            return true;
        }

        private static int BitOperationsRotateLeft(int value, int offset)
            => (int)RotateLeft((uint)value, offset);

        private static int BitOperationsRotateRight(int value, int offset)
            => (int)RotateRight((uint)value, offset);

        private static long RotateLeft(long value, int offset)
            => (long)RotateLeft((ulong)value, offset);

        private static long RotateRight(long value, int offset)
            => (long)RotateRight((ulong)value, offset);

        private static uint RotateLeft(uint value, int offset)
        {
            offset &= 31;
            return (value << offset) | (value >> ((32 - offset) & 31));
        }

        private static uint RotateRight(uint value, int offset)
        {
            offset &= 31;
            return (value >> offset) | (value << ((32 - offset) & 31));
        }

        private static ulong RotateLeft(ulong value, int offset)
        {
            offset &= 63;
            return (value << offset) | (value >> ((64 - offset) & 63));
        }

        private static ulong RotateRight(ulong value, int offset)
        {
            offset &= 63;
            return (value >> offset) | (value << ((64 - offset) & 63));
        }
        private sealed class VmThreadState
        {
            public int Id;
            public int WaitingInitializer = -1;
            public int EntryMethod = -1;
            public long Parameter;
            public VmWaitKind WaitKind;
            public long Deadline = long.MaxValue;
            public int WaitAddress;
            public VmMonitor? WaitMonitor;
            public int WaitRecursion;
            public bool WaitResult;
            public readonly Dictionary<int, int> Statics = new Dictionary<int, int>();
            public GeneralRegisters x;
            public FloatRegisters f;
            public int stackBase = 0;
            public int stackEnd = 0;
            public int frameStackTop = 0;
            public int frameStackPeakTop = 0;
            public int frameCount = 0;
            public int pc = 0;
            public int currentMethodIndex = -1;
            public int currentSafePointPc = -1;
            public int currentExceptionRef = 0;
            public int currentExceptionThrowMethodIndex = -1;
            public int currentExceptionThrowPc = -1;
            public int monitorsHeld = 0;
            public int stackLowWatermark = 0;
            public CallFlags activeCallFlags = CallFlags.None;
            public RuntimeMethod? activeCallTargetMethod = null;
            public List<RegisterSnapshot?> registerSnapshots = new List<RegisterSnapshot?>();
            public List<ActiveHandler> activeHandlers = new List<ActiveHandler>();
            public List<FilterSearch> filterSearches = new List<FilterSearch>();
            public List<int> hostRoots = new List<int>();
        }

        private readonly List<VmThreadState> _threads = new List<VmThreadState>();
        private VmThreadState _currentThread = new VmThreadState { Id = 1 };
        private bool _yieldRequested;
        private int _nextThreadId = 1;
        private long _nextThreadSwitch;
        private int _externalMemoryEnd;
        private readonly Dictionary<int, int> _nativeBlocks = new Dictionary<int, int>();
        private readonly List<(int Address, int Size)> _freeNativeBlocks = new List<(int, int)>();
        private readonly Dictionary<int, VmMonitor> _lowLevelMonitors = new Dictionary<int, VmMonitor>();
        private int _nextMonitor;

        private void SaveThread(VmThreadState thread)
        {
            thread.x = _x;
            thread.f = _f;
            thread.stackBase = _stackBase;
            thread.stackEnd = _stackEnd;
            thread.frameStackTop = _frameStackTop;
            thread.frameStackPeakTop = _frameStackPeakTop;
            thread.frameCount = _frameCount;
            thread.pc = _pc;
            thread.currentMethodIndex = _currentMethodIndex;
            thread.currentSafePointPc = _currentSafePointPc;
            thread.currentExceptionRef = _currentExceptionRef;
            thread.currentExceptionThrowMethodIndex = _currentExceptionThrowMethodIndex;
            thread.currentExceptionThrowPc = _currentExceptionThrowPc;
            thread.monitorsHeld = _monitorsHeld;
            thread.stackLowWatermark = _stackLowWatermark;
            thread.activeCallFlags = _activeCallFlags;
            thread.activeCallTargetMethod = _activeCallTargetMethod;
            thread.registerSnapshots = _registerSnapshots;
            thread.activeHandlers = _activeHandlers;
            thread.filterSearches = _filterSearches;
            thread.hostRoots = _hostRoots;
        }

        private void LoadThread(VmThreadState thread)
        {
            _currentThread = thread;
            _x = thread.x;
            _f = thread.f;
            _stackBase = thread.stackBase;
            _stackEnd = thread.stackEnd;
            _frameStackTop = thread.frameStackTop;
            _frameStackPeakTop = thread.frameStackPeakTop;
            _frameCount = thread.frameCount;
            _pc = thread.pc;
            _currentMethodIndex = thread.currentMethodIndex;
            _currentSafePointPc = thread.currentSafePointPc;
            _currentExceptionRef = thread.currentExceptionRef;
            _currentExceptionThrowMethodIndex = thread.currentExceptionThrowMethodIndex;
            _currentExceptionThrowPc = thread.currentExceptionThrowPc;
            _monitorsHeld = thread.monitorsHeld;
            _stackLowWatermark = thread.stackLowWatermark;
            _activeCallFlags = thread.activeCallFlags;
            _activeCallTargetMethod = thread.activeCallTargetMethod;
            _registerSnapshots = thread.registerSnapshots;
            _activeHandlers = thread.activeHandlers;
            _filterSearches = thread.filterSearches;
            _hostRoots = thread.hostRoots;
        }

        private void ExecuteThreads(CancellationToken ct, ExecutionLimits limits)
        {
            var main = new VmThreadState { Id = 1 };
            _threads.Clear();
            SaveThread(main);
            _threads.Add(main);
            _currentThread = main;
            _nextThreadId = 1;
            bool waitingForForeground = false;
            long result = 0;
            int next = 0;
            try
            {
                while (true)
                {
                    VmThreadState thread = SelectRunnableThread(ref next, ct);
                    LoadThread(thread);
                    if (thread.EntryMethod >= 0)
                    {
                        X(MachineRegisters.StackPointer, thread.stackEnd);
                        X(MachineRegisters.FramePointer, thread.stackEnd);
                        X(MachineRegisters.ReturnAddress, -1);
                        RuntimeMethod entry = _rts.GetMethodById(_image.Methods[thread.EntryMethod].RuntimeMethodId);
                        WriteAbiScalarArgument(entry, 0, thread.Parameter);
                        EnterManagedFrame(thread.EntryMethod, -1, CallFlags.None);
                        thread.EntryMethod = -1;
                    }
                    _yieldRequested = false;
                    _nextThreadSwitch = _instructionsElapsed + 1024;
                    Run(ct, limits);
                    SaveThread(thread);
                    if (_currentMethodIndex >= 0)
                        continue;
                    if (thread == main)
                    {
                        if (!waitingForForeground)
                        {
                            result = X(MachineRegisters.ReturnValue0);
                            waitingForForeground = true;
                            if (EnterForegroundWait())
                            {
                                SaveThread(main);
                                continue;
                            }
                        }
                        X(MachineRegisters.ReturnValue0, result);
                        SaveThread(main);
                        break;
                    }
                    ReleaseVmThread(thread);
                    _threads.Remove(thread);
                }
            }
            finally
            {
                foreach (VmThreadState thread in _threads)
                    if (thread != main)
                        ReleaseVmThread(thread);
                _threads.Clear();
                _threads.Add(main);
                LoadThread(main);
                _yieldRequested = false;
            }
        }

        private bool EnterForegroundWait()
        {
            for (int i = 0; i < _image.Methods.Length; i++)
            {
                int id = _image.Methods[i].RuntimeMethodId;
                if (id < 0)
                    continue;
                RuntimeMethod method = _rts.GetMethodById(id);
                if (method.DeclaringType.Namespace == "System.Threading" && method.DeclaringType.Name == "Thread" &&
                    method.Name == "WaitForForegroundThreads")
                {
                    EnterManagedFrame(i, -1, CallFlags.None);
                    return true;
                }
            }
            return false;
        }

        private VmThreadState SelectRunnableThread(ref int next, CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                long now = Environment.TickCount64;
                long deadline = long.MaxValue;
                foreach (VmThreadState thread in _threads)
                {
                    if (thread.WaitKind != VmWaitKind.None && thread.Deadline <= now)
                    {
                        if (thread.WaitKind == VmWaitKind.MonitorWait)
                            ResumeMonitorWait(thread, false);
                        else
                        {
                            if (thread.WaitMonitor is VmMonitor monitor)
                                monitor.Entrants.Remove(thread);
                            MakeRunnable(thread, false);
                        }
                    }
                    deadline = Math.Min(deadline, thread.Deadline);
                }
                for (int i = 0; i < _threads.Count; i++)
                {
                    int index = next % _threads.Count;
                    next = index + 1;
                    if (_threads[index].WaitKind == VmWaitKind.None)
                        return _threads[index];
                }
                ct.WaitHandle.WaitOne((int)Math.Min(50, Math.Max(1, deadline - now)));
            }
        }

        private void YieldVmThread()
        {
            if (_threads.Count > 1 && _instructionsElapsed >= _nextThreadSwitch)
                _yieldRequested = true;
        }

        private void ParkVmThread(VmWaitKind kind, int timeout)
        {
            _currentThread.WaitKind = kind;
            _currentThread.Deadline = timeout < 0 ? long.MaxValue : Environment.TickCount64 + timeout;
            _yieldRequested = true;
        }

        private void MakeRunnable(VmThreadState thread, bool result)
        {
            thread.WaitKind = VmWaitKind.None;
            thread.Deadline = long.MaxValue;
            thread.WaitMonitor = null;
            thread.WaitAddress = 0;
            thread.x[(int)MachineRegisters.ReturnValue0] = result ? 1 : 0;
        }

        private void ReleaseVmThread(VmThreadState thread)
        {
            foreach (int storage in thread.Statics.Values)
                WriteI32(storage - BlockHeaderSize + BlockMetaOffset, 0);
            thread.Statics.Clear();
            FreeNativeMemory(thread.stackBase);
        }

        private int AllocateNativeMemory(int size)
            => TryAllocateNativeMemory(size, out int address) ? address : throw new OperationCanceledException("Additional memory budget exceeded.");

        private bool TryAllocateNativeMemory(int size, out int address)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(size);
            size = Math.Max(1, size);
            for (int i = 0; i < _freeNativeBlocks.Count; i++)
            {
                (address, int available) = _freeNativeBlocks[i];
                if (available < size)
                    continue;
                _freeNativeBlocks.RemoveAt(i);
                _nativeBlocks.Add(address, available);
                return true;
            }
            ExecutionLimits limits = _executionLimits ?? throw new InvalidOperationException("The VM is not executing.");
            long start = ((long)(_externalMemoryEnd == 0 ? _heapEnd : _externalMemoryEnd) + 15) & ~15L;
            long end = start + size;
            long maximum = Math.Min(Array.MaxLength, (long)_heapEnd + limits.MaxAdditionalMemoryBytes);
            address = 0;
            if (end > maximum)
                return false;
            if (end > _mem.Length)
                Array.Resize(ref _mem, (int)Math.Min(maximum, Math.Max(end, (long)_mem.Length * 2)));
            _externalMemoryEnd = (int)end;
            address = (int)start;
            _nativeBlocks.Add(address, size);
            return true;
        }

        private void FreeNativeMemory(int address)
        {
            if (address == 0)
                return;
            if (!_nativeBlocks.Remove(address, out int size))
                throw new AccessViolationException("Invalid unmanaged allocation.");
            _freeNativeBlocks.Add((address, size));
        }

        private bool CheckExternalMemoryAccess(int address, int size)
        {
            if (address < _heapEnd)
                return false;
            foreach (VmThreadState thread in _threads)
            {
                if (address >= thread.stackBase && (long)address + size <= thread.stackEnd)
                {
                    long low = thread.x[(int)MachineRegisters.StackPointer];
                    if (thread.frameCount != 0)
                    {
                        long allocaSp = ReadI64(thread.frameStackTop - ShadowFrameSize + ShadowFrameAllocaSp);
                        if (allocaSp != 0)
                            low = Math.Min(low, allocaSp);
                    }
                    if (thread == _currentThread)
                        low = CurrentFrameStackLow();
                    if (address < low)
                        throw new AccessViolationException("Stack access out of active frame range.");
                    return true;
                }
            }
            foreach (KeyValuePair<int, int> block in _nativeBlocks)
                if (address >= block.Key && (long)address + size <= (long)block.Key + block.Value)
                    return true;
            throw new AccessViolationException("External memory access out of range.");
        }

        private void StartVmThread(int stackSize, int entryPc, long parameter)
        {
            ExecutionLimits limits = _executionLimits ?? throw new InvalidOperationException("The VM is not executing.");
            if (_threads.Count >= limits.MaxThreads)
                throw new OperationCanceledException("Thread limit exceeded.");
            if (!_image.MethodIndexByEntryPc.TryGetValue(entryPc, out int index))
                throw new MissingMethodException($"Thread entry point {entryPc} is missing.");
            int size = stackSize == 0 ? Math.Max(65536, _threads[0].stackEnd - _threads[0].stackBase) : Math.Max(65536, stackSize);
            int stack = AllocateNativeMemory(size);
            var state = new VmThreadState
            {
                Id = ++_nextThreadId,
                EntryMethod = index,
                Parameter = parameter,
                stackBase = stack,
                stackEnd = stack + size,
                frameStackTop = stack,
                frameStackPeakTop = stack,
                stackLowWatermark = stack + size
            };
            _threads.Add(state);
        }

        private int EnsureThreadStaticStorage(TypeLayoutRecord layout)
        {
            if (_currentThread.Statics.TryGetValue(layout.RuntimeTypeId, out int address))
                return address;
            RuntimeType type = _rts.GetTypeById(layout.RuntimeTypeId);
            address = AllocRawHeapBytes(type.ThreadStaticSize, Math.Max(8, type.ThreadStaticAlign));
            Array.Clear(_mem, address, type.ThreadStaticSize);
            _currentThread.Statics.Add(type.TypeId, address);
            return address;
        }

        private void VisitThreadRoots(bool update)
        {
            VmThreadState current = _currentThread;
            SaveThread(current);
            if (_threads.Count == 0)
                _threads.Add(current);
            if (!update)
                foreach (VmMonitor monitor in _objectMonitors.Values)
                    if (monitor.Owner != 0 || monitor.Entrants.Count != 0 || monitor.Waiters.Count != 0)
                        TryMarkObject(_gcHandles[GcHandleIndex(monitor.Handle)].Object);
            foreach (VmThreadState thread in _threads)
            {
                LoadThread(thread);
                MarkFrameRoots(update);
                if (thread.WaitAddress != 0)
                {
                    if (update)
                        thread.WaitAddress = TranslateInteriorPointer(thread.WaitAddress);
                    else
                        TryMarkObjectFromInteriorPointer(thread.WaitAddress);
                }
                foreach (KeyValuePair<int, int> storage in thread.Statics)
                {
                    RuntimeType type = _rts.GetTypeById(storage.Key);
                    foreach (RuntimeField field in type.StaticFields)
                    {
                        if (!field.IsThreadStatic)
                            continue;
                        if (update)
                            UpdateManagedRefCellsInTypedStorage(storage.Value + field.Offset, field.FieldType);
                        else
                            MarkManagedRefCellsInTypedStorage(storage.Value + field.Offset, field.FieldType);
                    }
                    if (update)
                        thread.Statics[storage.Key] = TranslateRawBase(storage.Value);
                }
                if (update)
                {
                    _currentExceptionRef = TranslateObjectRef(_currentExceptionRef);
                    foreach (FilterSearch search in _filterSearches)
                        search.ExceptionRef = TranslateObjectRef(search.ExceptionRef);
                    for (int i = 0; i < _hostRoots.Count; i++)
                        _hostRoots[i] = TranslateObjectRef(_hostRoots[i]);
                    UpdatePendingContinuationRootsAfterCompaction();
                }
                else
                {
                    TryMarkObject(_currentExceptionRef);
                    foreach (FilterSearch search in _filterSearches)
                        TryMarkObject(search.ExceptionRef);
                    foreach (int root in _hostRoots)
                        TryMarkObject(root);
                    MarkPendingContinuationRoots();
                }
                SaveThread(thread);
            }
            LoadThread(current);
        }

        private enum VmWaitKind
        {
            None,
            MonitorEnter,
            MonitorWait,
            Futex,
            ClassInitialization
        }

        private sealed class VmMonitor
        {
            public int Owner;
            public int Recursion;
            public long Handle;
            public readonly List<VmThreadState> Entrants = new List<VmThreadState>();
            public readonly List<VmThreadState> Waiters = new List<VmThreadState>();
        }

        private bool EnterVmMonitor(VmMonitor monitor, int timeout)
        {
            if (monitor.Owner == 0 || monitor.Owner == _currentThread.Id)
            {
                monitor.Owner = _currentThread.Id;
                monitor.Recursion++;
                if (monitor.Handle != 0)
                    _monitorsHeld++;
                return true;
            }
            if (timeout == 0)
                return false;
            _currentThread.WaitMonitor = monitor;
            _currentThread.WaitRecursion = 1;
            _currentThread.WaitResult = true;
            monitor.Entrants.Add(_currentThread);
            ParkVmThread(VmWaitKind.MonitorEnter, timeout);
            return false;
        }

        private void ReleaseVmMonitor(VmMonitor monitor)
        {
            if (monitor.Owner != _currentThread.Id)
                throw new SynchronizationLockException();
            if (monitor.Handle != 0)
                _monitorsHeld--;
            if (--monitor.Recursion != 0)
                return;
            monitor.Owner = 0;
            GrantVmMonitor(monitor);
        }

        private void GrantVmMonitor(VmMonitor monitor)
        {
            if (monitor.Owner != 0 || monitor.Entrants.Count == 0)
                return;
            VmThreadState thread = monitor.Entrants[0];
            monitor.Entrants.RemoveAt(0);
            monitor.Owner = thread.Id;
            monitor.Recursion = thread.WaitRecursion;
            if (monitor.Handle != 0)
                thread.monitorsHeld += thread.WaitRecursion;
            MakeRunnable(thread, thread.WaitResult);
        }

        private int WaitVmMonitor(VmMonitor monitor, int timeout)
        {
            if (monitor.Owner != _currentThread.Id)
                return -1;
            if (timeout == 0)
                return 0;
            _currentThread.WaitMonitor = monitor;
            _currentThread.WaitRecursion = monitor.Recursion;
            if (monitor.Handle != 0)
                _monitorsHeld -= monitor.Recursion;
            monitor.Recursion = 0;
            monitor.Owner = 0;
            monitor.Waiters.Add(_currentThread);
            ParkVmThread(VmWaitKind.MonitorWait, timeout);
            GrantVmMonitor(monitor);
            return 0;
        }

        private void ResumeMonitorWait(VmThreadState thread, bool signaled)
        {
            if (thread.WaitMonitor is not VmMonitor monitor)
                throw new InvalidOperationException("A monitor waiter has no monitor.");
            monitor.Waiters.Remove(thread);
            thread.WaitKind = VmWaitKind.MonitorEnter;
            thread.Deadline = long.MaxValue;
            thread.WaitResult = signaled;
            monitor.Entrants.Add(thread);
            GrantVmMonitor(monitor);
        }

        private void PulseVmMonitor(VmMonitor monitor, bool all)
        {
            int count = all ? monitor.Waiters.Count : Math.Min(1, monitor.Waiters.Count);
            while (count-- != 0)
                ResumeMonitorWait(monitor.Waiters[0], true);
        }

        private bool TryThreadingInterop(RuntimeMethod method)
        {
            long Arg(int index) => ReadAbiScalarArgument(method, index);
            switch (method.Name)
            {
                case "GetCurrentThreadId":
                    SetGpr(MachineRegisters.ReturnValue0, _currentThread.Id);
                    return true;
                case "GetPid":
                    SetReturnI4(Environment.ProcessId);
                    return true;
                case "GetEUid":
                    SetReturnI4(0);
                    return true;
                case "CreateThread":
                    StartVmThread(checked((int)Arg(0)), checked((int)Arg(1)), Arg(2));
                    SetReturnI4(1);
                    return true;
                case "LowLevelMonitor_Create":
                    int handle = ++_nextMonitor;
                    _lowLevelMonitors.Add(handle, new VmMonitor());
                    SetGpr(MachineRegisters.ReturnValue0, handle);
                    return true;
                case "LowLevelMonitor_Destroy":
                    _lowLevelMonitors.Remove(checked((int)Arg(0)));
                    return true;
                case "LowLevelMonitor_Acquire":
                    EnterVmMonitor(_lowLevelMonitors[checked((int)Arg(0))], -1);
                    return true;
                case "LowLevelMonitor_Release":
                    ReleaseVmMonitor(_lowLevelMonitors[checked((int)Arg(0))]);
                    return true;
                case "LowLevelMonitor_Wait":
                case "LowLevelMonitor_TimedWait":
                    SetReturnI4(WaitVmMonitor(_lowLevelMonitors[checked((int)Arg(0))], method.Name == "LowLevelMonitor_Wait" ? -1 : checked((int)Arg(1))));
                    return true;
                case "LowLevelMonitor_Signal_Release":
                    VmMonitor monitor = _lowLevelMonitors[checked((int)Arg(0))];
                    PulseVmMonitor(monitor, false);
                    ReleaseVmMonitor(monitor);
                    return true;
                case "LowLevelFutex_WakeByAddressSingle":
                    foreach (VmThreadState thread in _threads)
                        if (thread.WaitKind == VmWaitKind.Futex && thread.WaitAddress == checked((int)Arg(0)))
                        {
                            MakeRunnable(thread, true);
                            break;
                        }
                    return true;
                case "LowLevelFutex_WaitOnAddress":
                case "LowLevelFutex_WaitOnAddressTimeout":
                    int address = checked((int)Arg(0));
                    int timeout = method.Name == "LowLevelFutex_WaitOnAddress" ? -1 : checked((int)Arg(2));
                    if (ReadI32(address) == checked((int)Arg(1)) && timeout != 0)
                    {
                        _currentThread.WaitAddress = address;
                        ParkVmThread(VmWaitKind.Futex, timeout);
                    }
                    SetReturnI4(ReadI32(address) != checked((int)Arg(1)) ? 1 : 0);
                    return true;
                default:
                    return false;
            }
        }

        private sealed class TypeInitialization
        {
            public readonly VmThreadState Owner;
            public long Failure;

            public TypeInitialization(VmThreadState owner) => Owner = owner;
        }

        private readonly Dictionary<int, TypeInitialization> _typeInitializations = new Dictionary<int, TypeInitialization>();

        private bool WaitForTypeInitializer(int typeId)
        {
            VmThreadState owner = _typeInitializations[typeId].Owner;
            while (owner != _currentThread && owner.WaitingInitializer >= 0)
                owner = _typeInitializations[owner.WaitingInitializer].Owner;
            if (owner == _currentThread)
                return false;
            _currentThread.WaitingInitializer = typeId;
            ParkVmThread(VmWaitKind.ClassInitialization, -1);
            return true;
        }

        private void CompleteTypeInitializer(int typeId, long failure)
        {
            _typeInitState[typeId] = failure == 0 ? (byte)2 : (byte)3;
            _typeInitializations[typeId].Failure = failure;
            foreach (VmThreadState thread in _threads)
                if (thread.WaitingInitializer == typeId)
                {
                    thread.WaitingInitializer = -1;
                    thread.WaitKind = VmWaitKind.None;
                    thread.Deadline = long.MaxValue;
                }
        }

        private void FailTypeInitializer(int typeId)
        {
            RuntimeType type = _rts.GetTypeById(typeId);
            string name = string.IsNullOrEmpty(type.Namespace) ? type.Name : type.Namespace + "." + type.Name;
            int failure = AllocExceptionRef("System", "TypeInitializationException", "The type initializer for '" + name + "' threw an exception.");
            RuntimeType exceptionType = GetObjectTypeFromRef(failure);
            for (RuntimeType? current = exceptionType; current is not null; current = current.BaseType)
                foreach (RuntimeField field in current.InstanceFields)
                    if (field.Name == "_innerException")
                        WriteNative(failure + field.Offset, _currentExceptionRef);
            _currentExceptionRef = failure;
            foreach (RuntimeField field in exceptionType.InstanceFields)
                if (field.Name == "_typeName")
                {
                    int typeName = InternString(name);
                    WriteNative(_currentExceptionRef + field.Offset, typeName);
                }
            CompleteTypeInitializer(typeId, AllocGcHandle(GcHandleKind.Normal, _currentExceptionRef, 0));
        }

        private readonly Dictionary<int, VmMonitor> _objectMonitors = new Dictionary<int, VmMonitor>();

        private VmMonitor ObjectMonitor(int obj)
        {
            if (_objectMonitors.TryGetValue(obj, out VmMonitor? monitor))
                return monitor;
            monitor = new VmMonitor { Handle = AllocGcHandle(GcHandleKind.Weak, obj, 0) };
            _objectMonitors.Add(obj, monitor);
            return monitor;
        }

        private void UpdateObjectMonitors()
        {
            var monitors = new List<VmMonitor>(_objectMonitors.Values);
            _objectMonitors.Clear();
            foreach (VmMonitor monitor in monitors)
            {
                int index = GcHandleIndex(monitor.Handle);
                int obj = _gcHandles[index].Object;
                if (obj != 0)
                    _objectMonitors.Add(obj, monitor);
                else
                {
                    _gcHandles[index] = new GcHandleSlot { Secondary = _gcHandleFree, Kind = GcHandleKind.Free };
                    _gcHandleFree = index;
                }
            }
        }

        private void InvokeMonitor(RuntimeMethod method)
        {
            VmMonitor monitor = ObjectMonitor(checked((int)ReadAbiScalarArgument(method, 0)));
            switch (method.Name)
            {
                case "RhpMonitorEnter":
                    EnterVmMonitor(monitor, -1);
                    return;
                case "RhpMonitorTryEnter":
                    SetReturnI4(EnterVmMonitor(monitor, checked((int)ReadAbiScalarArgument(method, 1))) ? 1 : 0);
                    return;
                case "RhpMonitorIsEntered":
                    SetReturnI4(monitor.Owner == _currentThread.Id ? 1 : 0);
                    return;
                case "RhpMonitorExit":
                    if (monitor.Owner != _currentThread.Id)
                    {
                        SetReturnI4(0);
                        return;
                    }
                    ReleaseVmMonitor(monitor);
                    SetReturnI4(1);
                    return;
                case "RhpMonitorWait":
                    SetReturnI4(WaitVmMonitor(monitor, checked((int)ReadAbiScalarArgument(method, 1))));
                    return;
                case "RhpMonitorPulse":
                    if (monitor.Owner != _currentThread.Id)
                    {
                        SetReturnI4(0);
                        return;
                    }
                    PulseVmMonitor(monitor, ReadAbiScalarArgument(method, 1) != 0);
                    SetReturnI4(1);
                    return;
            }
        }
    }
}
