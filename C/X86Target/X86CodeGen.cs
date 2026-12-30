using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Cnidaria.X86;

namespace Cnidaria.C;

public sealed class X86CodeGeneratorOptions
{
    public static X86CodeGeneratorOptions Default => new X86CodeGeneratorOptions();

    public bool EmitStartup { get; set; } = true;
    internal Action<NativeUnwindInfo>? RecordUnwindInfo { get; set; }
    internal bool EmitUnwindTables { get; set; }
    public string EntryFunctionName { get; set; } = "main";

    /// <summary>Keeps an undefined symbol out of a memory operand, so a dynamic image can route it through the global offset table</summary>
    public bool IndirectExternalData { get; set; }

    /// <summary>Hands control to __libc_start_main instead of calling main and exiting through a raw system call</summary>
    public bool CLibraryStartup { get; set; }

    /// <summary>Reaches a symbol relative to the instruction pointer, which a shared object needs to load at any base</summary>
    public bool PositionIndependentCode { get; set; }
}

public sealed partial class X86CodeGenerator
{
    private const string TextSectionName = ".text";
    private const string RodataSectionName = ".rodata";
    private const string StringSectionName = ".rodata.str1.1";
    private const string DataSectionName = ".data";
    private const string BssSectionName = ".bss";

    private readonly LirModule _module;
    private readonly FileScopeLinkageMap _fileScopeLinkage;
    private readonly TargetInfo _target;
    private readonly X86Target _machineTarget;
    private readonly LSRAOptions _allocationOptions;
    private readonly X86CodeGeneratorOptions _options;
    private readonly ScratchNeeds _scratchNeeds;
    private readonly Dictionary<FunctionSymbol, string> _functionLabels = new Dictionary<FunctionSymbol, string>();
    private readonly Dictionary<string, string> _functionLabelsByName = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly Dictionary<GimpleLabel, string> _labelAddressLabels = new Dictionary<GimpleLabel, string>();
    private readonly Dictionary<LirBlock, List<string>> _labelAddressBlocks = new Dictionary<LirBlock, List<string>>();
    private readonly Dictionary<Symbol, string> _dataLabels = new Dictionary<Symbol, string>();
    private readonly Dictionary<string, string> _dataLabelsByName = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _stringLabels = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _floatingLiteralLabels = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly HashSet<string> _usedLabels = new HashSet<string>(StringComparer.Ordinal);
    private readonly HashSet<string> _externalLabels = new HashSet<string>(StringComparer.Ordinal);
    private readonly List<X86ObjectSymbol> _symbols = new List<X86ObjectSymbol>();
    private readonly DataSectionBuilder _rodata = new DataSectionBuilder(RodataSectionName, X86ObjectSectionKind.Rodata);
    // String literals live in their own section: they are interned while a global is mid-emission into .rodata
    private readonly DataSectionBuilder _strings = new DataSectionBuilder(StringSectionName, X86ObjectSectionKind.Rodata);
    private readonly DataSectionBuilder _data = new DataSectionBuilder(DataSectionName, X86ObjectSectionKind.Data);
    private readonly BssSectionBuilder _bss = new BssSectionBuilder(BssSectionName);
    private TextSectionBuilder _text = null!;
    private readonly UnwindTables? _unwindTables;
    private UnwindFunction? _unwindFunction;
    private int _nextLocalId;

    private X86CodeGenerator(LirModule module, LSRAOptions? allocationOptions, X86CodeGeneratorOptions? options)
    {
        _module = module ?? throw new ArgumentNullException(nameof(module));
        _fileScopeLinkage = FileScopeLinkageMap.Create(_module.SemanticModel);
        _target = module.SemanticModel.Compilation.Options.Target;
        if (_target.Architecture is not TargetArchitectureKind.I386 and not TargetArchitectureKind.X86_64)
            throw new NotSupportedException("x86 C backend requires X86 or X64 target.");
        _machineTarget = X86Target.FromTargetInfo(_target);
        _options = options ?? X86CodeGeneratorOptions.Default;
        _allocationOptions = ReserveCodeGenScratchRegisters(_target, allocationOptions ?? LSRAOptions.ForTarget(_target), keepFrameChain: _options.RecordUnwindInfo is not null);
        _scratchNeeds = new ScratchNeeds(_target, _options.IndirectExternalData);
        if (_options.EmitUnwindTables)
            _unwindTables = new UnwindTables(_target, CreateUnwindRegisters(), CreateLocalLabel, GetFunctionLabel, GetSymbolLabel);
    }

    // LSRA kills scratch registers where an instruction needs them; one per class stays out for spilled values
    private static LSRAOptions ReserveCodeGenScratchRegisters(TargetInfo target, LSRAOptions options, bool keepFrameChain)
    {
        var spareGeneral = SpareGeneralRegister(target);
        var spareVector = SpareVectorRegister(target);

        // First-free allocation takes the earliest register, so the emitter's ones and xmm0/xmm1 go last
        var general = options.GeneralRegisters.Where(r => r != spareGeneral).ToList();
        // The runtime's stack walk follows the frame pointers of managed frames through its own C frames
        if (keepFrameChain)
            general.Remove(TargetRegisterInfo.FrameBaseRegister(target));
        if (target.Architecture == TargetArchitectureKind.I386)
            general = general.OrderBy(r => ManagedGeneralRegisters(target).Contains(r)).ToList();
        var vector = options.VectorRegisters.Where(r => r != spareVector).ToList();
        var abiVector = new[] { MachineRegister.V0, MachineRegister.V1 };
        vector.RemoveAll(abiVector.Contains);
        var firstCalleeSaved = vector.FindIndex(r => TargetRegisterInfo.IsCalleeSaved(target, r));
        vector.InsertRange(firstCalleeSaved < 0 ? vector.Count : firstCalleeSaved, abiVector.Where(options.VectorRegisters.Contains));

        return new LSRAOptions(
            generalRegisters: general.ToImmutableArray(),
            floatingRegisters: options.FloatingRegisters,
            vectorRegisters: vector.ToImmutableArray(),
            callBoundarySplitClasses: ImmutableArray.Create(LirRegisterClass.General, LirRegisterClass.Address),
            stackAlignment: options.StackAlignment,
            spillSlotSize: options.SpillSlotSize,
            spillSlotAlignment: options.SpillSlotAlignment,
            stackArgumentSlotSize: options.StackArgumentSlotSize);
    }

    private static MachineRegister SpareGeneralRegister(TargetInfo target)
        => target.Architecture == TargetArchitectureKind.I386 ? MachineRegister.X2
            : TargetRegisterInfo.IsWindowsX64(target) ? MachineRegister.X6 : MachineRegister.X8;

    private static MachineRegister SpareVectorRegister(TargetInfo target)
        => target.Architecture == TargetArchitectureKind.I386 ? MachineRegister.V6
            : TargetRegisterInfo.IsWindowsX64(target) ? MachineRegister.V5 : MachineRegister.V14;

    private static ImmutableArray<MachineRegister> ManagedGeneralRegisters(TargetInfo target)
        => target.Architecture == TargetArchitectureKind.I386 ? ImmutableArray.Create(MachineRegister.X0, MachineRegister.X1)
            : ImmutableArray.Create(TargetRegisterInfo.IsWindowsX64(target) ? MachineRegister.X5 : MachineRegister.X7);

    private static ImmutableArray<MachineRegister> ManagedVectorRegisters(TargetInfo target)
        => ImmutableArray.Create(MachineRegister.V0, MachineRegister.V1,
            target.Architecture == TargetArchitectureKind.I386 ? MachineRegister.V7
                : TargetRegisterInfo.IsWindowsX64(target) ? MachineRegister.V4 : MachineRegister.V15);

    /// <summary>Says from its shape alone which scratch registers an instruction's code works in, following the emission routines</summary>
    internal sealed class ScratchNeeds : IScratchNeeds
    {
        // Four slots cover two general and two vector scratch registers
        public int BorrowAreaSize => 4 * _scratchSlotSize;
        private readonly int _scratchSlotSize;

        private readonly TargetInfo _target;
        private readonly bool _is64Bit;
        private readonly bool _indirectExternalData;
        private readonly ImmutableHashSet<MachineRegister> _general;
        private readonly ImmutableHashSet<MachineRegister> _vector;
        private readonly ImmutableHashSet<MachineRegister> _all;

        internal ScratchNeeds(TargetInfo target, bool indirectExternalData, int scratchSlotSize = 16)
        {
            _target = target;
            _is64Bit = target.Architecture == TargetArchitectureKind.X86_64;
            _indirectExternalData = indirectExternalData;
            _scratchSlotSize = scratchSlotSize;
            _general = ManagedGeneralRegisters(target).ToImmutableHashSet();
            _vector = ManagedVectorRegisters(target).ToImmutableHashSet();
            _all = _general.Union(_vector);
        }

        public ImmutableHashSet<MachineRegister> Registers(ScratchClass classes)
            => classes switch
            {
                ScratchClass.General => _general,
                ScratchClass.Floating => _vector,
                _ => _all,
            };

        // A superset of IsFoldableLoad, which also wants the one use and no spill
        public bool MayFoldLoad(LirInstruction? previous, LirInstruction instruction)
            => previous?.Kind == LirInstructionKind.Load && previous.Result is not null && previous.Address is not null &&
               (instruction.Kind == LirInstructionKind.MultiplyAdd && instruction.Operands.Any(operand => ReadsRegister(operand, previous.Result)) ||
                instruction.Kind is LirInstructionKind.Binary or LirInstructionKind.Branch && instruction.Operands.Length == 2 &&
                   (ReadsRegister(instruction.Operands[0], previous.Result) || ReadsRegister(instruction.Operands[1], previous.Result)) ||
                instruction.Kind == LirInstructionKind.Branch && instruction.Operands.Length == 1 && ReadsRegister(instruction.Operands[0], previous.Result));

        public static bool ReadsRegister(LirOperand operand, LirVirtualRegister register)
            => operand.Kind == LirOperandKind.Register && ReferenceEquals(operand.Register, register);

        public LirInstruction? FoldedOperandSource(ImmutableArray<LirInstruction> instructions, int index)
            => null;

        public bool ReadsRightAfterWrite(LirInstruction instruction)
        {
            var target = _target;
            if (instruction.Kind != LirInstructionKind.Binary || instruction.Result is null || instruction.Operands.Length != 2)
                return false;
            var left = instruction.Operands[0];
            var right = instruction.Operands[1];
            if (IsFloatType(instruction.Result.Type) || IsFloatType(left.Type) || IsFloatType(right.Type))
                return !IsSameValue(left, right);
            if (instruction.Operator is not ("+" or "*" or "&" or "|" or "^"))
                return instruction.Operator == "-";
            var size = RegisterWidth(target, instruction.Result.Type);
            var exact = left.Register is not null && RegisterWidth(target, left.Register.Type) == size &&
                right.Register is not null && RegisterWidth(target, right.Register.Type) == size;
            if (!exact)
                return true;
            if (instruction.Operator == "+" && size is 4 or 8)
            {
                var scale = IsPointerLike(left.Type) && IsIntegerLike(right.Type) && left.Type.Type is PointerType pointer
                    ? Math.Max(1, target.SizeOf(pointer.PointeeType))
                    : IsPointerLike(right.Type) && right.Type.Type is PointerType rightPointer ? Math.Max(1, target.SizeOf(rightPointer.PointeeType)) : 1;
                return scale is not (1 or 2 or 4 or 8);
            }
            return instruction.Operator == "*" && (IsPointerLike(left.Type) || IsPointerLike(right.Type));
        }

        public int SpareCount(ScratchClass scratchClass)
            => 1;

        public int StackAccessScratch(int spillAreaEnd, bool dynamicStack)
            => 0;

        public bool PassesBitsUnchanged(LirFunction function, LirInstruction conversion)
            => false;

        public static bool IsSameValue(LirOperand left, LirOperand right)
            => left.Kind == LirOperandKind.Register && right.Kind == LirOperandKind.Register &&
               left.Register is not null && ReferenceEquals(left.Register, right.Register);

        public ScratchClass Needs(LirInstruction instruction, LirInstruction? previous)
        {
            var needs = MayFoldLoad(previous, instruction) ? AddressNeeds(previous!.Address!) : ScratchClass.None;
            var result = instruction.Result;
            var operands = instruction.Operands;
            if (result is not null && IsUnhandled(result.Type))
                return ScratchClass.All;
            foreach (var operand in operands)
            {
                if (operand.Kind is LirOperandKind.Segments || HasValueType(operand) && IsUnhandled(operand.Type))
                    return ScratchClass.All;
            }

            switch (instruction.Kind)
            {
                case LirInstructionKind.Nop:
                case LirInstructionKind.Jump:
                case LirInstructionKind.Unreachable:
                case LirInstructionKind.LandingPad:
                case LirInstructionKind.Parameter:
                case LirInstructionKind.Zero:
                    return needs;
                case LirInstructionKind.Copy:
                case LirInstructionKind.Constant:
                    return result is null || operands.Length == 0 ? needs : needs | CopyNeeds(result, operands[0]);
                case LirInstructionKind.ParallelCopy:
                    return needs | ParallelCopyNeeds(instruction);
                case LirInstructionKind.Unary:
                    return result is null || operands.Length != 1 ? ScratchClass.All : needs | UnaryNeeds(instruction);
                case LirInstructionKind.Binary:
                    if (result is null || operands.Length != 2)
                        return ScratchClass.All;
                    return needs | (IsFloatType(result.Type) || IsFloatType(operands[0].Type) || IsFloatType(operands[1].Type)
                        ? FloatingBinaryNeeds(instruction)
                        : IntegerBinaryNeeds(instruction));
                case LirInstructionKind.MultiplyAdd:
                    return operands.All(static operand => operand.Kind == LirOperandKind.Register) ? needs : needs | ScratchClass.Floating;
                case LirInstructionKind.Convert:
                case LirInstructionKind.Cast:
                    return result is null || operands.Length == 0 ? needs : needs | ConvertNeeds(instruction);
                case LirInstructionKind.AddressOf when instruction.IsScaledSum:
                    return needs | AddressNeeds(instruction.Address!, RegisterSize(result!.Type));
                case LirInstructionKind.AddressOf:
                case LirInstructionKind.Load:
                    return instruction.Address is null ? ScratchClass.All : needs | AddressNeeds(instruction.Address);
                case LirInstructionKind.Store:
                    return instruction.Address is null || operands.Length == 0
                        ? ScratchClass.All
                        : needs | AddressNeeds(instruction.Address) | StoredValueNeeds(operands[0]);
                case LirInstructionKind.Branch:
                    return needs | BranchNeeds(instruction);
                case LirInstructionKind.Select:
                    return result is null || operands.Length != 4 ? ScratchClass.All : needs | ComparisonNeeds(operands[0], operands[1]) | ScratchClass.General;
                case LirInstructionKind.Return:
                    return needs | ReturnNeeds(instruction);
                case LirInstructionKind.Atomic:
                    return instruction.Address is null ? needs : needs | ScratchClass.General;
                case LirInstructionKind.Switch:
                case LirInstructionKind.IndirectJump:
                    return needs | ScratchClass.General;
                case LirInstructionKind.InlineAssembly when instruction.SourceStatement is GimpleAsmStatement asmStatement &&
                                                            !InlineAsmConstraints.FormatsThroughScratch(asmStatement):
                    return needs;
                default:
                    return ScratchClass.All;
            }
        }

        private static bool HasValueType(LirOperand operand)
            => operand.Kind is not (LirOperandKind.Void or LirOperandKind.None or LirOperandKind.Undefined);

        private bool IsUnhandled(QualifiedType type)
            => NeedsBlockCopy(_target, type) || IsWideInteger(_target, type);

        private int RegisterSize(QualifiedType type)
            => RegisterWidth(_target, type);

        private static bool FitsInt32(long value)
            => value is >= int.MinValue and <= int.MaxValue;

        // i386 has no rip-relative form and reaches the constant pool through Scratch1
        private ScratchClass Literal(LirOperand operand)
            => !_is64Bit && operand.Kind == LirOperandKind.Immediate && IsFloatType(operand.Type) ? ScratchClass.General : ScratchClass.None;

        private static bool InFloatingRegister(LirOperand operand, bool asDouble)
            => operand.Kind == LirOperandKind.Register && IsFloatType(operand.Type) && IsFloat64(operand.Type) == asDouble;

        private static ScratchClass IntoRegister(LirOperand operand)
            => operand.Kind == LirOperandKind.Address ? ScratchClass.General : ScratchClass.None;

        private static ScratchClass IntegerRead(LirOperand operand, int size)
            => operand.Kind switch
            {
                LirOperandKind.Immediate when operand.Immediate is string || size == 8 && !FitsInt32(ConvertIntegerConstant(operand.Immediate)) => ScratchClass.General,
                LirOperandKind.Symbol or LirOperandKind.Address => ScratchClass.General,
                _ => ScratchClass.None,
            };

        private ScratchClass CopyNeeds(LirVirtualRegister destination, LirOperand source)
        {
            if (!IsFloatType(destination.Type) && !IsFloatType(source.Type))
                return IntoRegister(source);
            if (!IsFloatType(destination.Type) || !IsFloatType(source.Type) || source.Kind == LirOperandKind.Address)
                return ScratchClass.All;
            return Literal(source);
        }

        private ScratchClass ParallelCopyNeeds(LirInstruction instruction)
        {
            var needs = ScratchClass.None;
            foreach (var copy in instruction.ParallelCopies)
            {
                var source = copy.Source;
                if (IsUnhandled(copy.Destination.Type) || HasValueType(source) && IsUnhandled(source.Type) ||
                    source.Kind is LirOperandKind.Address or LirOperandKind.Segments)
                    return ScratchClass.All;
                if (IsFloatType(copy.Destination.Type) || IsFloatType(source.Type))
                    needs |= source.Kind == LirOperandKind.Register ? ScratchClass.None : ScratchClass.Floating | Literal(source);
                else if (source.Kind is LirOperandKind.Immediate or LirOperandKind.Symbol)
                    needs |= IntegerRead(source, 8);
            }
            return needs;
        }

        private ScratchClass UnaryNeeds(LirInstruction instruction)
        {
            var operand = instruction.Operands[0];
            if (!IsFloatType(instruction.Result!.Type) && !IsFloatType(operand.Type))
                return IntoRegister(operand);
            if (!IsFloatType(instruction.Result.Type) || !IsFloatType(operand.Type))
                return ScratchClass.All;
            return instruction.Operator switch
            {
                "+" => Literal(operand),
                "-" => ScratchClass.Floating | (_is64Bit ? ScratchClass.None : ScratchClass.General),
                _ => ScratchClass.All,
            };
        }

        private ScratchClass FloatingBinaryNeeds(LirInstruction instruction)
        {
            var result = instruction.Result!;
            var left = instruction.Operands[0];
            var right = instruction.Operands[1];
            if (!IsFloatType(left.Type) || !IsFloatType(right.Type))
                return ScratchClass.All;
            var literals = Literal(left) | Literal(right);
            switch (instruction.Operator)
            {
                case "+":
                case "-":
                case "*":
                case "/":
                {
                    if (!IsFloatType(result.Type))
                        return ScratchClass.All;
                    var asDouble = IsFloat64(left.Type) || IsFloat64(right.Type) || IsFloat64(result.Type);
                    return literals | (InFloatingRegister(right, asDouble) ? ScratchClass.None : ScratchClass.Floating);
                }
                case "==":
                case "!=":
                case "<":
                case "<=":
                case ">":
                case ">=":
                {
                    var asDouble = IsFloat64(left.Type) || IsFloat64(right.Type) || IsFloat64(IsFloatType(result.Type) ? left.Type : result.Type);
                    var needs = instruction.Operator is ">" or ">=" ? ScratchClass.None : ScratchClass.General;
                    if (!InFloatingRegister(left, asDouble) || !InFloatingRegister(right, asDouble))
                        needs |= ScratchClass.Floating;
                    return needs | literals;
                }
                default:
                    return ScratchClass.All;
            }
        }

        private ScratchClass IntegerBinaryNeeds(LirInstruction instruction)
        {
            var result = instruction.Result!;
            var left = instruction.Operands[0];
            var right = instruction.Operands[1];
            var size = RegisterSize(result.Type);
            switch (instruction.Operator)
            {
                case "+":
                case "-":
                case "&":
                case "|":
                case "^":
                case "*":
                {
                    var needs = IntoRegister(left) | IntoRegister(right);
                    var scale = IsPointerLike(left.Type) && IsIntegerLike(right.Type) ? PointerScale(left.Type) : 1;
                    if (instruction.Operator is "+" or "-" && (scale != 1 || IsNarrowRegister(right, size)) && !IsLeaShape(instruction.Operator, left, right, size, scale))
                        needs |= ScratchClass.General;
                    if (instruction.Operator == "-" && IsPointerLike(left.Type) && IsPointerLike(right.Type) && !IsPowerOfTwo(PointerScale(left.Type)))
                        needs |= ScratchClass.General;
                    if (instruction.Operator == "*" && right.Kind == LirOperandKind.Immediate && right.Immediate is not string &&
                        !FitsInt32(ConvertIntegerConstant(right.Immediate)))
                        needs |= ScratchClass.General;
                    return needs | IntegerRead(right, size);
                }
                case "/":
                case "%":
                    // A divide works in eax, ecx and edx, which on x64 are not scratch registers
                    return _is64Bit ? IntoRegister(left) | IntoRegister(right) : ScratchClass.General;
                case "h*":
                    return ScratchClass.General;
                case "<<":
                case ">>":
                case "rotl":
                case "rotr":
                    return IntoRegister(left);
                case "==":
                case "!=":
                case "<":
                case "<=":
                case ">":
                case ">=":
                    return ComparisonNeeds(left, right);
                default:
                    return ScratchClass.All;
            }
        }

        private bool IsLeaShape(string op, LirOperand left, LirOperand right, int size, int scale)
        {
            if (size is not (4 or 8) || !IsExactRegister(left, size))
                return false;
            if (right.Kind == LirOperandKind.Immediate && right.Immediate is not string && !IsFloatType(right.Type))
            {
                var value = ConvertIntegerConstant(right.Immediate);
                return size == 4 || FitsInt32(value) && FitsInt32(value * (op == "-" ? -scale : scale));
            }
            return op == "+" && scale is 1 or 2 or 4 or 8 && IsExactRegister(right, size);
        }

        internal static bool IsZeroBase(LirAddress address)
            => address.BaseOperand?.Kind == LirOperandKind.Immediate && address.BaseOperand.Immediate is 0;

        private bool IsExactRegister(LirOperand operand, int size)
            => operand.Kind == LirOperandKind.Register && operand.Register is not null && RegisterSize(operand.Register.Type) == size;

        private bool IsNarrowRegister(LirOperand operand, int size)
            => operand.Kind == LirOperandKind.Register && operand.Register is not null && RegisterSize(operand.Register.Type) < size;

        private static bool IsPowerOfTwo(int value)
            => (value & (value - 1)) == 0;

        private ScratchClass ComparisonNeeds(LirOperand left, LirOperand right)
        {
            var size = Math.Max(RegisterSize(left.Type), RegisterSize(right.Type));
            var needs = left.Kind == LirOperandKind.Register && RegisterSize(left.Type) == size ? ScratchClass.None : ScratchClass.General;
            return needs | IntegerRead(right, size);
        }

        private int PointerScale(QualifiedType pointerType)
            => pointerType.Type switch
            {
                PointerType pointer => Math.Max(1, _target.SizeOf(pointer.PointeeType)),
                ArrayType array => Math.Max(1, _target.SizeOf(array.ElementType)),
                _ => 1,
            };

        private bool IsSigned(QualifiedType type)
            => GimpleTypes.IsIntegerLike(type) && GimpleTypes.IsSigned(type, _target);

        private ScratchClass ConvertNeeds(LirInstruction instruction)
        {
            var result = instruction.Result!;
            var source = instruction.Operands[0];
            var resultFloat = IsFloatType(result.Type);
            var sourceFloat = IsFloatType(source.Type);
            if (!resultFloat && !sourceFloat)
                return CopyNeeds(result, source);
            if (source.Kind == LirOperandKind.Address)
                return ScratchClass.All;

            var size = StorageSize(_target, result.Type);
            if (instruction.Kind == LirInstructionKind.Cast && resultFloat != sourceFloat && size == StorageSize(_target, source.Type) && size is 4 or 8)
            {
                if (source.Kind == LirOperandKind.Register)
                    return ScratchClass.None;
                return sourceFloat ? ScratchClass.Floating | Literal(source) : ScratchClass.General;
            }
            if (resultFloat && sourceFloat)
                return Literal(source);
            if (resultFloat)
            {
                if (!IsIntegerLike(source.Type) && !IsPointerLike(source.Type))
                    return ScratchClass.All;
                var unsigned = !IsSigned(source.Type) || IsPointerLike(source.Type);
                return unsigned && (RegisterSize(source.Type) >= 8 || !_is64Bit) ? ScratchClass.All : ScratchClass.General;
            }
            if (result.Type.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.Bool || (!IsSigned(result.Type) || IsPointerLike(result.Type)) && size >= 4)
                return ScratchClass.All;
            return source.Kind == LirOperandKind.Register ? ScratchClass.None : ScratchClass.Floating | Literal(source);
        }

        private ScratchClass AddressNeeds(LirAddress address)
            => AddressNeeds(address, _target.PointerSize);

        private ScratchClass AddressNeeds(LirAddress address, int registerSize)
        {
            long displacement = 0;
            var indexed = false;
            var root = address;
            while (root.Kind is LirAddressKind.Field or LirAddressKind.Element)
            {
                if (root.BaseAddress is null)
                    return ScratchClass.General;
                displacement += root.Displacement;
                if (root.Kind == LirAddressKind.Element && root.Index is LirOperand index)
                {
                    if (index.Kind == LirOperandKind.Immediate && index.Immediate is not string)
                    {
                        displacement += ConvertIntegerConstant(index.Immediate) * root.Scale;
                    }
                    else
                    {
                        if (indexed || root.Scale is not (1 or 2 or 4 or 8) || index.Kind != LirOperandKind.Register || index.Register is null ||
                            RegisterSize(index.Register.Type) != registerSize)
                            return ScratchClass.General;
                        indexed = true;
                    }
                }
                root = root.BaseAddress;
            }

            var formed = root.Kind switch
            {
                LirAddressKind.StackSlot => root.StackSlot is not null,
                LirAddressKind.Symbol => root.Symbol is not null && !indexed && _is64Bit && !_indirectExternalData,
                LirAddressKind.Indirect => root.BaseOperand?.Kind == LirOperandKind.Register && root.BaseOperand.Register is not null || indexed && IsZeroBase(root),
                _ => false,
            };
            return formed && FitsInt32(displacement) ? ScratchClass.None : ScratchClass.General;
        }

        private ScratchClass StoredValueNeeds(LirOperand value)
        {
            if (IsFloatType(value.Type))
            {
                return value.Kind switch
                {
                    LirOperandKind.Register => ScratchClass.None,
                    LirOperandKind.Address => ScratchClass.All,
                    _ => ScratchClass.Floating | Literal(value),
                };
            }
            return value.Kind == LirOperandKind.StackSlot ? ScratchClass.General : IntegerRead(value, RegisterSize(value.Type));
        }

        private ScratchClass BranchNeeds(LirInstruction instruction)
        {
            var operands = instruction.Operands;
            if (operands.Length == 2 && instruction.Operator is "==" or "!=" or "<" or "<=" or ">" or ">=")
            {
                var left = operands[0];
                var right = operands[1];
                if (!IsFloatType(left.Type) && !IsFloatType(right.Type))
                    return ComparisonNeeds(left, right);
                if (!IsFloatType(left.Type) || !IsFloatType(right.Type))
                    return ScratchClass.All;
                var asDouble = IsFloat64(left.Type) || IsFloat64(right.Type);
                return (InFloatingRegister(left, asDouble) && InFloatingRegister(right, asDouble) ? ScratchClass.None : ScratchClass.Floating) |
                    Literal(left) | Literal(right);
            }

            if (operands.Length != 1)
                return ScratchClass.All;
            var condition = operands[0];
            if (IsFloatType(condition.Type))
                return ScratchClass.Floating | Literal(condition);
            return condition.Kind == LirOperandKind.Register ? ScratchClass.None : ScratchClass.General;
        }

        private ScratchClass ReturnNeeds(LirInstruction instruction)
        {
            if (instruction.Operator == LirInstruction.BufferReturn || instruction.Operands.Length == 0)
                return ScratchClass.None;
            var value = instruction.Operands[0];
            var abi = CAbi.ClassifyValue(_target, value.Type, isReturn: true, isVariadicUnnamedArgument: false);
            if (abi.PassingKind == AbiPassingKind.Void)
                return ScratchClass.None;
            if (abi.PassingKind != AbiPassingKind.Scalar || GimpleTypes.IsAggregate(value.Type))
                return ScratchClass.All;
            if (IsFloatType(value.Type))
                return value.Kind == LirOperandKind.Register ? ScratchClass.None : ScratchClass.Floating | Literal(value);
            return IntoRegister(value);
        }
    }

    public static X86Program Generate(
        LirModule module,
        LSRAOptions? allocationOptions = null,
        X86CodeGeneratorOptions? options = null)
        => new X86CodeGenerator(module, allocationOptions, options).Generate();

    private X86Program Generate()
    {
        _text = new TextSectionBuilder(_machineTarget, TextSectionName);
        IndexFunctions();
        EmitGlobalStorage();
        foreach (var function in _module.Functions)
        {
            _module.SemanticModel.Compilation.Options.CancellationToken.ThrowIfCancellationRequested();
            EmitFunction(function);
        }

        var selectedEntry = _functionLabelsByName.TryGetValue(_options.EntryFunctionName, out var requestedEntry)
            ? requestedEntry
            : (_functionLabels.Values.FirstOrDefault() ?? string.Empty);
        var entry = _options.EmitStartup
            ? IsWindowsExecutableTarget
                ? EmitWindowsRuntime(selectedEntry)
                : IsLinuxExecutableTarget
                    ? EmitLinuxRuntime(selectedEntry)
                    : selectedEntry
            : selectedEntry;

        AddSectionSymbols();
        var dataSections = ImmutableArray.CreateBuilder<X86DataSection>();
        dataSections.Add(_rodata.ToSection());
        dataSections.Add(_strings.ToSection());
        dataSections.Add(_data.ToSection());
        dataSections.Add(_bss.ToSection());
        if (_unwindTables is not null)
        {
            foreach (UnwindSection section in _unwindTables.CreateSections())
                dataSections.Add(CreateUnwindSection(section));
        }

        return new X86Program(
            _machineTarget,
            _text.ToSection(),
            dataSections.ToImmutable(),
            _symbols.ToImmutableArray(),
            entry);
    }



    private bool IsWindowsExecutableTarget
        => _target.OperatingSystem == OperatingSystemKind.Windows && _target.IsX86;

    private bool IsLinuxExecutableTarget
        => _target.OperatingSystem == OperatingSystemKind.Linux && _target.IsX86;

    private string EmitWindowsRuntime(string userEntryLabel)
    {
        AddExternalSymbol("__imp_GetStdHandle", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_WriteFile", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_ExitProcess", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_GetProcessHeap", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_HeapAlloc", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_HeapReAlloc", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_HeapFree", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_VirtualAlloc", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_VirtualFree", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_CreateFileA", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_ReadFile", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_CloseHandle", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_SetFilePointerEx", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_SetEndOfFile", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_FlushFileBuffers", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_GetFileSizeEx", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_GetFileAttributesA", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_DeleteFileA", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_MoveFileExA", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_CreateDirectoryA", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_RemoveDirectoryA", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_GetFileType", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_GetCurrentDirectoryA", X86ObjectSymbolKind.Object);
        AddExternalSymbol("__imp_SetCurrentDirectoryA", X86ObjectSymbolKind.Object);

        return EmitWindowsStart(userEntryLabel);
    }
    private const string LibcStartMain = "__libc_start_main";

    private string EmitLinuxRuntime(string userEntryLabel)
    {
        if (_options.CLibraryStartup && _machineTarget.Is64Bit)
            return EmitLinuxCLibraryStart(userEntryLabel);

        var label = CreateUniqueGlobalLabel("_start");
        var startOffset = _text.ByteLength;
        DefineLabel(label);
        BeginUnwindFunction(isOutermost: true);
        if (_machineTarget.Is64Bit)
        {
            Emit(X86Instruction.Unary(X86InstrKind.Pop, Reg(X86Register.Rdi, 8)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rsi, 8), Reg(X86Register.Rsp, 8)));
            Emit(X86Instruction.Binary(X86InstrKind.And, Reg(X86Register.Rsp, 8), Imm(-16)));
            if (!string.IsNullOrEmpty(userEntryLabel))
                Emit(X86Instruction.Branch(X86InstrKind.Call, X86Operand.SymbolOperand(userEntryLabel, 4, X86ObjectRelocationKind.Relative32)));
            else
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rdi, 4), Reg(X86Register.Rax, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 4), Imm(60)));
            Emit(new X86Instruction(X86InstrKind.Syscall));
            Emit(new X86Instruction(X86InstrKind.Ud2));
        }
        else
        {
            if (!string.IsNullOrEmpty(userEntryLabel))
            {
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 4), Reg(X86Register.Rsp, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rax, 4), Imm(4)));
                Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(X86Register.Rax, 4)));
                Emit(X86Instruction.Unary(X86InstrKind.Push, Mem(X86Register.Rsp, 4, 4)));
                Emit(X86Instruction.Branch(X86InstrKind.Call, X86Operand.SymbolOperand(userEntryLabel, 4, X86ObjectRelocationKind.Relative32)));
                Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rsp, 4), Imm(8)));
            }
            else
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rbx, 4), Reg(X86Register.Rax, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 4), Imm(1)));
            Emit(X86Instruction.Raw(new byte[] { 0xcd, 0x80 }));
            Emit(new X86Instruction(X86InstrKind.Ud2));
        }
        EndUnwindFunction();
        _symbols.Add(new X86ObjectSymbol(label, TextSectionName, startOffset, _text.ByteLength - startOffset, X86ObjectSymbolBinding.Global, X86ObjectSymbolKind.Function));
        return label;
    }


    /// <summary>The System V entry sequence that crt1.o provides, so a glibc image is initialised before main runs.</summary>
    private string EmitLinuxCLibraryStart(string userEntryLabel)
    {
        if (string.IsNullOrEmpty(userEntryLabel))
            throw new InvalidOperationException("A C library entry sequence needs an entry function.");

        var label = CreateUniqueGlobalLabel("_start");
        var startOffset = _text.ByteLength;
        DefineLabel(label);
        BeginUnwindFunction(isOutermost: true);
        AddExternalSymbol(LibcStartMain, X86ObjectSymbolKind.Function);

        Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rbp, 4), Reg(X86Register.Rbp, 4)));
        Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.R9, 8), Reg(X86Register.Rdx, 8)));
        Emit(X86Instruction.Unary(X86InstrKind.Pop, Reg(X86Register.Rsi, 8)));
        Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rdx, 8), Reg(X86Register.Rsp, 8)));
        Emit(X86Instruction.Binary(X86InstrKind.And, Reg(X86Register.Rsp, 8), Imm(-16)));
        Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(X86Register.Rax, 8)));
        Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(X86Register.Rsp, 8)));
        Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.R8, 4), Reg(X86Register.R8, 4)));
        Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rcx, 4), Reg(X86Register.Rcx, 4)));
        Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(X86Register.Rdi, 8), X86Operand.RipRelative(userEntryLabel, 0, 8)));
        Emit(X86Instruction.Branch(X86InstrKind.Call, X86Operand.SymbolOperand(LibcStartMain, 4, X86ObjectRelocationKind.Relative32)));
        Emit(new X86Instruction(X86InstrKind.Ud2));

        EndUnwindFunction();
        _symbols.Add(new X86ObjectSymbol(
            label, TextSectionName, startOffset, _text.ByteLength - startOffset, X86ObjectSymbolBinding.Global, X86ObjectSymbolKind.Function));
        return label;
    }

    private string EmitWindowsStart(string userEntryLabel)
    {
        var label = CreateUniqueGlobalLabel("_start");
        var startOffset = _text.ByteLength;
        DefineLabel(label);
        BeginUnwindFunction(isOutermost: !_machineTarget.Is64Bit);
        if (_machineTarget.Is64Bit)
        {
            // The system calls this function like any other, so the return address alone keeps the stack from being aligned
            const int OutgoingArea = 40;
            Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rsp, 8), Imm(OutgoingArea)));
            _unwindFunction?.AddStep(UnwindStepKind.Allocate, _text.ByteLength, MachineRegister.Invalid, OutgoingArea);
            if (!string.IsNullOrEmpty(userEntryLabel))
            {
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rcx, 4), Reg(X86Register.Rcx, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rdx, 4), Reg(X86Register.Rdx, 4)));
                Emit(X86Instruction.Branch(X86InstrKind.Call, X86Operand.SymbolOperand(userEntryLabel, 4, X86ObjectRelocationKind.Relative32)));
            }
            else
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rcx, 4), Reg(X86Register.Rax, 4)));
            Emit(X86Instruction.Branch(X86InstrKind.Call, ImportPointerOperand("ExitProcess")));
            Emit(new X86Instruction(X86InstrKind.Ud2));
        }
        else
        {
            if (!string.IsNullOrEmpty(userEntryLabel))
            {
                Emit(X86Instruction.Unary(X86InstrKind.Push, Imm(0)));
                Emit(X86Instruction.Unary(X86InstrKind.Push, Imm(0)));
                Emit(X86Instruction.Branch(X86InstrKind.Call, X86Operand.SymbolOperand(userEntryLabel, 4, X86ObjectRelocationKind.Relative32)));
                Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rsp, 4), Imm(8)));
            }
            else
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 4)));
            Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(X86Register.Rax, 4)));
            Emit(X86Instruction.Branch(X86InstrKind.Call, ImportPointerOperand("ExitProcess")));
            Emit(new X86Instruction(X86InstrKind.Ud2));
        }
        EndUnwindFunction();
        _symbols.Add(new X86ObjectSymbol(label, TextSectionName, startOffset, _text.ByteLength - startOffset, X86ObjectSymbolBinding.Global, X86ObjectSymbolKind.Function));
        return label;
    }

    private X86Operand ImportPointerOperand(string name)
    {
        var symbol = $"__imp_{name}";
        return _machineTarget.Is64Bit
            ? X86Operand.RipRelative(symbol, 0, 8)
            : X86Operand.Memory(X86Register.Invalid, 0, 4, X86Register.Invalid, 1, symbol, X86ObjectRelocationKind.Absolute32);
    }

    private void Emit(X86Instruction instruction)
    {
        if (!_machineTarget.Is64Bit && FindUnencodableByteRegister(instruction) is var legacy && legacy != X86Register.Invalid)
        {
            EmitThroughByteRegister(instruction, legacy);
            return;
        }

        RecordExtensions(instruction);
        RecordFlags(instruction);
        _text.Emit(_options.PositionIndependentCode ? RelaxToRipRelative(instruction) : instruction);
    }

    // Without REX the byte forms of esp, ebp, esi and edi encode ah, ch, dh and bh
    private static X86Register FindUnencodableByteRegister(X86Instruction instruction)
    {
        foreach (var operand in new[] { instruction.Operand0, instruction.Operand1, instruction.Operand2 })
        {
            if (operand.Kind == X86OperandKind.Register && operand.Size == 1 &&
                X86Registers.IsGeneral(operand.Register) && X86Registers.Index(operand.Register) >= 4)
            {
                return operand.Register;
            }
        }

        return X86Register.Invalid;
    }

    private void EmitThroughByteRegister(X86Instruction instruction, X86Register legacy)
    {
        var partner = X86Register.Invalid;
        foreach (var candidate in new[] { X86Register.Rbx, X86Register.Rdx, X86Register.Rcx, X86Register.Rax })
        {
            if (!ReferencesRegister(instruction, candidate))
            {
                partner = candidate;
                break;
            }
        }

        if (partner == X86Register.Invalid)
            throw new NotSupportedException($"No byte register is free to stand in for {legacy} in {instruction.Opcode}.");

        Emit(X86Instruction.Binary(X86InstrKind.Xchg, Reg(partner, 4), Reg(legacy, 4)));
        Emit(new X86Instruction(instruction.Opcode, Rename(instruction.Operand0, legacy, partner),
            Rename(instruction.Operand1, legacy, partner), Rename(instruction.Operand2, legacy, partner),
            instruction.Condition, instruction.RawBytes));
        Emit(X86Instruction.Binary(X86InstrKind.Xchg, Reg(partner, 4), Reg(legacy, 4)));
    }

    private static bool ReferencesRegister(X86Instruction instruction, X86Register register)
    {
        foreach (var operand in new[] { instruction.Operand0, instruction.Operand1, instruction.Operand2 })
        {
            if (operand.Kind == X86OperandKind.Register && operand.Register == register)
                return true;
            if (operand.Kind == X86OperandKind.Memory && (operand.BaseRegister == register || operand.IndexRegister == register))
                return true;
        }

        return false;
    }

    private static X86Operand Rename(X86Operand operand, X86Register from, X86Register to)
    {
        if (operand.Kind == X86OperandKind.Register)
            return operand.Register == from ? X86Operand.RegisterOperand(to, operand.Size) : operand;
        if (operand.Kind != X86OperandKind.Memory || (operand.BaseRegister != from && operand.IndexRegister != from))
            return operand;

        return X86Operand.Memory(
            operand.BaseRegister == from ? to : operand.BaseRegister,
            operand.Displacement,
            operand.Size,
            operand.IndexRegister == from ? to : operand.IndexRegister,
            operand.Scale,
            operand.Symbol,
            operand.RelocationKind,
            operand.Addend,
            operand.IsRipRelative);
    }

    /// <summary>Defines a label, which is also where control may arrive holding anything at all</summary>
    internal void DefineLabel(string label)
    {
        if (_scratchBorrowed)
            throw new InvalidOperationException($"Label '{label}' is defined while a scratch register is borrowed.");
        ForgetExtensions();
        ForgetFlags();
        _text.DefineLabel(label);
    }

    private bool _scratchBorrowed;

    /// <summary>How far up a general register is known to be zero, in bits, or zero for nothing known</summary>
    private readonly int[] _zeroExtendedBits = new int[16];

    /// <summary>From which bit up the low 32 bits of a general register repeat their sign, or zero for nothing known</summary>
    private readonly int[] _signExtendedBits32 = new int[16];

    /// <summary>From which bit up all 64 bits of a general register repeat their sign, or zero for nothing known</summary>
    private readonly int[] _signExtendedBits64 = new int[16];

    private X86Register _flagsRegister = X86Register.Invalid;
    private int _flagsSize;

    // and, or and xor clear OF and CF as test does, the arithmetic ones leave only ZF to rely on
    private bool _flagsFromLogical;

    internal int FlagsWrites { get; private set; }

    internal bool FlagsReflect(X86Register register, int size, X86Condition condition)
        => _flagsRegister == register && _flagsSize == size && (_flagsFromLogical || condition is X86Condition.E or X86Condition.Ne);

    internal void ForgetFlags()
    {
        _flagsRegister = X86Register.Invalid;
        FlagsWrites++;
    }

    private void RecordFlags(X86Instruction instruction)
    {
        X86Operand destination = instruction.Operand0;
        switch (instruction.Opcode)
        {
            case X86InstrKind.Mov:
            case X86InstrKind.Movzx:
            case X86InstrKind.Movsx:
            case X86InstrKind.Movsxd:
            case X86InstrKind.Movdqu:
            case X86InstrKind.Lea:
            case X86InstrKind.Cmovcc:
            case X86InstrKind.Setcc:
                if (destination.Kind == X86OperandKind.Register && destination.Register == _flagsRegister)
                    _flagsRegister = X86Register.Invalid;
                return;

            case X86InstrKind.And:
            case X86InstrKind.Or:
            case X86InstrKind.Xor:
            case X86InstrKind.Add:
            case X86InstrKind.Sub:
            case X86InstrKind.Neg:
            case X86InstrKind.Inc:
            case X86InstrKind.Dec:
                FlagsWrites++;
                if (destination.Kind == X86OperandKind.Register && IsGeneralRegister(destination.Register))
                {
                    _flagsRegister = destination.Register;
                    _flagsSize = destination.Size;
                    _flagsFromLogical = instruction.Opcode is X86InstrKind.And or X86InstrKind.Or or X86InstrKind.Xor;
                    return;
                }
                break;

            default:
                FlagsWrites++;
                break;
        }

        _flagsRegister = X86Register.Invalid;
    }

    internal void ForgetExtensions()
    {
        Array.Clear(_zeroExtendedBits, 0, _zeroExtendedBits.Length);
        Array.Clear(_signExtendedBits32, 0, _signExtendedBits32.Length);
        Array.Clear(_signExtendedBits64, 0, _signExtendedBits64.Length);
    }

    internal int GetZeroExtendedBits(X86Register register)
    {
        var index = (int)register;
        return (uint)index < (uint)_zeroExtendedBits.Length ? _zeroExtendedBits[index] : 0;
    }

    /// <summary>Whether every bit of the low width bytes above bit fromBits - 1 equals that bit</summary>
    internal bool IsSignExtended(X86Register register, int fromBits, int width)
    {
        var index = (int)register;
        if ((uint)index >= (uint)_zeroExtendedBits.Length)
            return false;
        var sign = width == 8 ? _signExtendedBits64[index] : _signExtendedBits32[index];
        var zero = _zeroExtendedBits[index];
        return sign != 0 && sign <= fromBits || zero != 0 && zero < fromBits;
    }

    private void SetZeroExtendedBits(X86Register register, int bits)
    {
        var index = (int)register;
        if ((uint)index < (uint)_zeroExtendedBits.Length)
            _zeroExtendedBits[index] = bits;
    }

    private void SetSignExtendedBits(X86Register register, int bits32, int bits64)
    {
        var index = (int)register;
        if ((uint)index >= (uint)_signExtendedBits32.Length)
            return;
        _signExtendedBits32[index] = bits32;
        _signExtendedBits64[index] = bits64;
    }

    /// <summary>
    /// Follows what each emitted instruction leaves in the high bits of its destination. Only the opcodes
    /// listed here are understood to write one register and nothing else; anything else forgets everything,
    /// so an opcode with a hidden destination can never leave a stale fact behind.
    /// </summary>
    private void RecordExtensions(X86Instruction instruction)
    {
        switch (instruction.Opcode)
        {
            case X86InstrKind.Cmp:
            case X86InstrKind.Test:
            case X86InstrKind.Jmp:
            case X86InstrKind.Jcc:
            case X86InstrKind.Ud2:
                return;

            // These move the stack pointer without naming it, so it is the one register they unsettle
            case X86InstrKind.Push:
                SetZeroExtendedBits(X86Register.Rsp, 0);
                SetSignExtendedBits(X86Register.Rsp, 0, 0);
                return;
            case X86InstrKind.Pop:
                SetZeroExtendedBits(X86Register.Rsp, 0);
                SetSignExtendedBits(X86Register.Rsp, 0, 0);
                break;

            case X86InstrKind.Mov:
            case X86InstrKind.Movzx:
            case X86InstrKind.Movsx:
            case X86InstrKind.Movsxd:
            case X86InstrKind.Lea:
            case X86InstrKind.Add:
            case X86InstrKind.Sub:
            case X86InstrKind.And:
            case X86InstrKind.Or:
            case X86InstrKind.Xor:
            case X86InstrKind.Shl:
            case X86InstrKind.Shr:
            case X86InstrKind.Sar:
            case X86InstrKind.Rol:
            case X86InstrKind.Ror:
            case X86InstrKind.Imul:
            case X86InstrKind.Neg:
            case X86InstrKind.Not:
            case X86InstrKind.Inc:
            case X86InstrKind.Dec:
            case X86InstrKind.Setcc:
            case X86InstrKind.Cmovcc:
                break;

            default:
                ForgetExtensions();
                return;
        }

        // The one-operand multiply spreads its product over rdx:rax without naming either
        if (instruction.Opcode == X86InstrKind.Imul && instruction.Operand1.Kind == X86OperandKind.None)
        {
            ForgetExtensions();
            return;
        }

        var destination = instruction.Operand0;
        if (destination.Kind != X86OperandKind.Register)
            return;
        if (!IsGeneralRegister(destination.Register))
        {
            ForgetExtensions();
            return;
        }

        SetSignExtensionFrom(instruction, destination);
        SetZeroExtensionFrom(instruction, destination);
    }

    private void SetSignExtensionFrom(X86Instruction instruction, X86Operand destination)
    {
        var source = instruction.Operand1;
        if (instruction.Opcode == X86InstrKind.Movsx && destination.Size >= 4)
        {
            var carried = Math.Max(1, source.Size) * 8;
            SetSignExtendedBits(destination.Register, carried, destination.Size == 8 ? carried : 0);
            return;
        }
        if (instruction.Opcode == X86InstrKind.Movsxd && destination.Size == 8)
        {
            SetSignExtendedBits(destination.Register, 0, 32);
            return;
        }
        if (IsRegisterCopy(instruction, destination))
        {
            var index = (int)source.Register;
            SetSignExtendedBits(destination.Register, _signExtendedBits32[index], destination.Size == 8 ? _signExtendedBits64[index] : 0);
            return;
        }
        SetSignExtendedBits(destination.Register, 0, 0);
    }

    private static bool IsRegisterCopy(X86Instruction instruction, X86Operand destination)
        => instruction.Opcode == X86InstrKind.Mov && destination.Size >= 4 &&
           instruction.Operand1.Kind == X86OperandKind.Register && IsGeneralRegister(instruction.Operand1.Register) &&
           instruction.Operand1.Size == destination.Size;

    private void SetZeroExtensionFrom(X86Instruction instruction, X86Operand destination)
    {
        // A copy carries the facts of its source, and a 32-bit one clears the upper half besides
        if (IsRegisterCopy(instruction, destination))
        {
            var known = GetZeroExtendedBits(instruction.Operand1.Register);
            var cleared = _machineTarget.Is64Bit && destination.Size == 4 ? 32 : 0;
            SetZeroExtendedBits(destination.Register, known != 0 && (cleared == 0 || known < cleared) ? known : cleared);
            return;
        }

        // A narrower write leaves the rest of the register as it was
        if (destination.Size < 4)
        {
            SetZeroExtendedBits(destination.Register, 0);
            return;
        }

        // movzx names the width it carried over, which is narrower than the register it cleared
        if (instruction.Opcode == X86InstrKind.Movzx)
        {
            var source = instruction.Operand1;
            var carried = Math.Max(1, source.Size) * 8;
            SetZeroExtendedBits(destination.Register, carried);
            return;
        }

        // Zeroing a register by subtracting it from itself leaves nothing above the low bit
        if (instruction.Opcode == X86InstrKind.Xor &&
            instruction.Operand1.Kind == X86OperandKind.Register &&
            instruction.Operand1.Register == destination.Register)
        {
            SetZeroExtendedBits(destination.Register, 1);
            return;
        }

        if (instruction.Opcode == X86InstrKind.Mov &&
            instruction.Operand1.Kind == X86OperandKind.Immediate &&
            !instruction.Operand1.HasSymbol &&
            instruction.Operand1.Immediate >= 0)
        {
            SetZeroExtendedBits(destination.Register, SignificantBits(instruction.Operand1.Immediate));
            return;
        }

        // Writing a 32-bit register clears the half above it, which is the widest fact left to state
        SetZeroExtendedBits(destination.Register, _machineTarget.Is64Bit && destination.Size == 4 ? 32 : 0);
    }

    private static int SignificantBits(long value)
    {
        var bits = 1;
        while (bits < 64 && (value >> bits) != 0)
            bits++;
        return bits;
    }

    private static bool IsGeneralRegister(X86Register register)
        => register >= X86Register.Rax && register <= X86Register.R15;

    /// <summary>An absolute symbol immediate only reaches its target where the image is loaded at its link address.</summary>
    private X86Instruction RelaxToRipRelative(X86Instruction instruction)
    {
        if (!_machineTarget.Is64Bit ||
            instruction.Opcode != X86InstrKind.Mov ||
            instruction.Operand0.Kind != X86OperandKind.Register ||
            instruction.Operand1.Kind != X86OperandKind.Symbol ||
            instruction.Operand1.RelocationKind != X86ObjectRelocationKind.Absolute64)
        {
            return instruction;
        }

        return X86Instruction.Binary(
            X86InstrKind.Lea,
            instruction.Operand0,
            X86Operand.RipRelative(instruction.Operand1.Symbol!, instruction.Operand1.Addend, 8));
    }

    private static X86Operand Reg(X86Register register, int size)
        => X86Operand.RegisterOperand(register, Math.Max(1, size));

    private static X86Operand Mem(X86Register register, long displacement, int size)
        => X86Operand.Memory(register, displacement, Math.Max(1, size));

    private static X86Operand Imm(long value)
        => X86Operand.ImmediateOperand(value);


    private void IndexFunctions()
    {
        foreach (var function in _module.Functions)
        {
            var symbol = function.Symbol;
            if (symbol is null || _functionLabels.ContainsKey(symbol))
                continue;
            if (_functionLabelsByName.ContainsKey(symbol.Name))
                throw new InvalidOperationException($"Duplicate definition of function '{symbol.Name}'.");

            var label = CreateUniqueGlobalLabel(symbol.Name);
            _functionLabels.Add(symbol, label);
            _functionLabelsByName.Add(symbol.Name, label);
            foreach (LirLabelSymbol labelAddress in function.LabelAddresses)
                _labelAddressLabels.Add(labelAddress.Label, CreateLocalLabel($"{label}_{labelAddress.Label.Name}"));
        }
    }

    private void AddSectionSymbols()
    {
        _symbols.Add(new X86ObjectSymbol(TextSectionName, TextSectionName, 0, _text.ByteLength, X86ObjectSymbolBinding.Local, X86ObjectSymbolKind.Section));
        _symbols.Add(new X86ObjectSymbol(RodataSectionName, RodataSectionName, 0, _rodata.ByteLength, X86ObjectSymbolBinding.Local, X86ObjectSymbolKind.Section));
        _symbols.Add(new X86ObjectSymbol(StringSectionName, StringSectionName, 0, _strings.ByteLength, X86ObjectSymbolBinding.Local, X86ObjectSymbolKind.Section));
        _symbols.Add(new X86ObjectSymbol(DataSectionName, DataSectionName, 0, _data.ByteLength, X86ObjectSymbolBinding.Local, X86ObjectSymbolKind.Section));
        _symbols.Add(new X86ObjectSymbol(BssSectionName, BssSectionName, 0, _bss.ByteLength, X86ObjectSymbolBinding.Local, X86ObjectSymbolKind.Section));
    }

    private void EmitGlobalStorage()
    {
        var groups = new Dictionary<string, List<LirGlobal>>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var global in _module.Globals)
        {
            if (global.Symbol is null ||
                global.StorageClass == StorageClass.Typedef ||
                global.Symbol is TypeAliasSymbol ||
                global.Symbol is FunctionSymbol ||
                global.Type.Type is FunctionType)
            {
                continue;
            }

            if (!groups.TryGetValue(global.Symbol.Name, out var declarations))
            {
                declarations = new List<LirGlobal>();
                groups.Add(global.Symbol.Name, declarations);
                order.Add(global.Symbol.Name);
            }
            declarations.Add(global);
        }

        foreach (var name in order)
        {
            var declarations = groups[name];
            var internalLinkage = _fileScopeLinkage.IsInternal(declarations[0].Symbol!);
            LirGlobal? strongDefinition = null;
            LirGlobal? tentativeDefinition = null;
            var tentativeSize = -1;

            foreach (var declaration in declarations)
            {
                if (declaration.Initializer is not null)
                {
                    if (strongDefinition is not null)
                        throw new InvalidOperationException($"Duplicate definition of global object '{name}'.");
                    strongDefinition = declaration;
                    continue;
                }

                if (declaration.StorageClass == StorageClass.Extern)
                    continue;

                var size = GetGlobalStorageSize(declaration.Type);
                if (tentativeDefinition is null || size > tentativeSize)
                {
                    tentativeDefinition = declaration;
                    tentativeSize = size;
                }
            }

            var definition = strongDefinition ?? tentativeDefinition;
            if (definition is null)
            {
                if (internalLinkage)
                    throw new InvalidOperationException($"Undefined internal object '{name}'.");
                AddExternalObjectSymbol(declarations[0].Symbol!);
                continue;
            }

            var label = CreateUniqueGlobalLabel(name);
            _dataLabelsByName.Add(name, label);
            foreach (var declaration in declarations)
            {
                if (declaration.Symbol is not null)
                    _dataLabels[declaration.Symbol] = label;
            }

            {
                var size = GetGlobalStorageSize(definition.Type);
                var alignment = Math.Max(_target.AlignOf(definition.Type), (definition.Symbol as VariableSymbol)?.Alignment ?? 1);
                var binding = internalLinkage ? X86ObjectSymbolBinding.Local : X86ObjectSymbolBinding.Global;
                if (strongDefinition is null || strongDefinition.Initializer!.IsZero && !IsReadOnlyGlobal(definition))
                {
                    var offset = _bss.Allocate(size, alignment);
                    _bss.DefineSymbol(
                        label,
                        offset,
                        size,
                        binding,
                        _symbols,
                        isTentative: strongDefinition is null && !internalLinkage);
                    continue;
                }

                var section = IsReadOnlyGlobal(definition) ? _rodata : _data;
                var symbolOffset = section.Align(alignment);
                section.DefineSymbol(label, symbolOffset, size, binding, _symbols);
                var bytes = EmitInitializer(section, definition.Type, definition.Initializer!, size);
                if (bytes < size)
                    section.EmitZero(size - bytes);
            }
        }
    }

    private int GetGlobalStorageSize(QualifiedType type)
        => type.Type is ArrayType incompleteArray && incompleteArray.Length is null
            ? Math.Max(1, _target.SizeOf(incompleteArray.ElementType))
            : Math.Max(1, _target.SizeOf(type));

    private static bool IsReadOnlyGlobal(LirGlobal global)
        => (global.Type.Qualifiers & TypeQualifiers.Const) != 0;

    private void AddExternalObjectSymbol(Symbol symbol)
        => AddExternalSymbol(symbol.Name, X86ObjectSymbolKind.Object);

    private void AddExternalFunctionSymbol(FunctionSymbol symbol)
        => AddExternalSymbol(symbol.Name, X86ObjectSymbolKind.Function);

    private void AddExternalSymbol(string name, X86ObjectSymbolKind kind)
    {
        var label = CreateExternalLabel(name);
        if (_externalLabels.Add(label))
            _symbols.Add(new X86ObjectSymbol(label, string.Empty, 0, 0, X86ObjectSymbolBinding.External, kind));
    }

    private int EmitInitializer(DataSectionBuilder section, QualifiedType type, GimpleInitializer initializer, int availableSize)
    {
        if (initializer is GimpleExpressionInitializer expressionInitializer)
            return EmitExpressionInitializer(section, type, expressionInitializer.Expression, availableSize);

        if (initializer is GimpleInitializerList list)
            return EmitInitializerList(section, type, list, availableSize);

        section.EmitZero(availableSize);
        return availableSize;
    }

    private int EmitInitializerList(DataSectionBuilder section, QualifiedType type, GimpleInitializerList list, int availableSize)
    {
        var start = section.ByteLength;
        if (!list.IsByteImage && type.Type is ArrayType array)
        {
            var elementType = array.ElementType;
            var elementSize = Math.Max(1, _target.SizeOf(elementType));
            var nextIndex = 0L;
            foreach (var item in list.Items)
            {
                if (section.ByteLength - start >= availableSize)
                    break;
                // An element a designator skipped past stays zero
                if (item.ElementIndex > nextIndex)
                {
                    section.EmitZero((int)Math.Min((item.ElementIndex - nextIndex) * elementSize, availableSize - (section.ByteLength - start)));
                    nextIndex = item.ElementIndex;
                    if (section.ByteLength - start >= availableSize)
                        break;
                }

                var used = EmitInitializer(section, elementType, item.Initializer, Math.Min(elementSize, availableSize - (section.ByteLength - start)));
                if (used < elementSize && section.ByteLength - start < availableSize)
                    section.EmitZero(Math.Min(elementSize - used, availableSize - (section.ByteLength - start)));
                nextIndex++;
            }
        }
        else if (!list.IsByteImage && type.Type is TagType tag)
        {
            // Members are written in order, so the gaps between their offsets need zeroes
            var fields = tag.Symbol.Fields;
            var index = 0;
            foreach (var item in list.Items)
            {
                if (section.ByteLength - start >= availableSize)
                    break;
                if (tag.Symbol.TagKind == TagKind.Union && item.ElementIndex >= 0)
                    index = (int)item.ElementIndex;
                // An unnamed bit-field takes no initializer
                while (index < fields.Length && fields[index].IsBitField && fields[index].Name.Length == 0)
                    index++;
                if (index >= fields.Length)
                    break;

                var field = fields[index++];
                var fieldOffset = tag.Symbol.TagKind == TagKind.Union ? 0 : _target.GetFieldPlacement(field).ByteOffset;
                var written = section.ByteLength - start;
                if (fieldOffset > written)
                {
                    section.EmitZero(Math.Min(fieldOffset - written, availableSize - written));
                    written = section.ByteLength - start;
                }

                // Bit-fields sharing a storage unit are emitted once
                if (fieldOffset < written)
                    continue;

                var fieldSize = Math.Max(1, _target.SizeOf(field.Type));
                var used = EmitInitializer(section, field.Type, item.Initializer, Math.Min(fieldSize, availableSize - written));
                if (used < fieldSize && section.ByteLength - start < availableSize)
                    section.EmitZero(Math.Min(fieldSize - used, availableSize - (section.ByteLength - start)));

                if (tag.Symbol.TagKind == TagKind.Union)
                    break;
            }

            // Zero-fill the tail up to the object size
            if (section.ByteLength - start < availableSize)
                section.EmitZero(availableSize - (section.ByteLength - start));
        }
        else
        {
            foreach (var item in list.Items)
            {
                if (section.ByteLength - start >= availableSize)
                    break;
                var itemType = item.Initializer.TargetType;
                var itemSize = Math.Max(1, _target.SizeOf(itemType));
                EmitInitializer(section, itemType, item.Initializer, Math.Min(itemSize, availableSize - (section.ByteLength - start)));
            }
        }

        return section.ByteLength - start;
    }

    private int EmitExpressionInitializer(DataSectionBuilder section, QualifiedType type, GimpleValue expression, int availableSize)
    {
        if (expression is GimpleConstantValue constant)
            return EmitConstantInitializer(section, type, constant.Value, availableSize);

        // Array decay and element or field access all resolve to a symbol plus a constant offset
        if (GimpleStaticAddress.TryResolve(expression, _target, out var addressSymbol, out var addend))
        {
            EmitPointerRelocation(section, GetSymbolLabel(addressSymbol), addend);
            return Math.Min(availableSize, _target.PointerSize);
        }

        section.EmitZero(availableSize);
        return availableSize;
    }

    private int EmitConstantInitializer(DataSectionBuilder section, QualifiedType type, object? value, int availableSize)
    {
        if (value is GimpleLabelAddress labelAddress)
        {
            EmitPointerRelocation(section, GetLabelAddressLabel(labelAddress.Label));
            return Math.Min(availableSize, _target.PointerSize);
        }

        if (value is string text)
        {
            if (type.Type is ArrayType)
            {
                var bytes = NarrowStringEncoding.GetBytes(text);
                var count = Math.Min(availableSize, checked(bytes.Length + 1));
                for (var i = 0; i < count; i++)
                    section.EmitByte(i < bytes.Length ? bytes[i] : (byte)0);
                return count;
            }

            if (IsPointerLike(type))
            {
                EmitPointerRelocation(section, CreateStringLiteral(text));
                return Math.Min(availableSize, _target.PointerSize);
            }
        }

        if (IsFloatType(type))
        {
            if (IsFloat32(type))
            {
                var raw = BitConverter.GetBytes(Convert.ToSingle(value, CultureInfo.InvariantCulture));
                section.EmitBytes(raw, Math.Min(availableSize, 4));
                return Math.Min(availableSize, 4);
            }

            var raw64 = BitConverter.GetBytes(Convert.ToDouble(value, CultureInfo.InvariantCulture));
            section.EmitBytes(raw64, Math.Min(availableSize, 8));
            return Math.Min(availableSize, 8);
        }

        if (GimpleTypes.IsIntegerLike(type) && _target.SizeOf(type) == 16)
        {
            UInt128 bits = IntegerConstantEvaluator.Bits128(value);
            int count = Math.Min(16, availableSize);
            for (int i = 0; i < count; ++i)
                section.EmitByte((byte)(bits >> ((_target.Endianness == TargetEndianness.Big ? 15 - i : i) * 8)));
            return count;
        }

        var size = Math.Min(Math.Max(1, _target.SizeOf(type)), availableSize);
        section.EmitInteger(ConvertIntegerConstant(value), size);
        return size;
    }

    private void EmitPointerRelocation(DataSectionBuilder section, string symbol, long addend = 0)
    {
        var offset = section.ByteLength;
        section.EmitZero(_target.PointerSize);
        section.AddRelocation(offset, symbol, addend, _target.PointerSize == 8 ? X86ObjectRelocationKind.Absolute64 : X86ObjectRelocationKind.Absolute32);
        _text.Reference(symbol);
    }

    private string GetLabelAddressLabel(GimpleLabel label)
        => _labelAddressLabels.TryGetValue(label, out string? text)
            ? text
            : throw new InvalidOperationException($"The address of label '{label.Name}' names a function that was not emitted.");

    private string GetSymbolLabel(Symbol symbol)
    {
        if (symbol is LirLabelSymbol labelSymbol)
            return GetLabelAddressLabel(labelSymbol.Label);

        if (symbol is FunctionSymbol function)
        {
            if (_functionLabels.TryGetValue(function, out var functionLabel))
                return functionLabel;
            if (_functionLabelsByName.TryGetValue(function.Name, out functionLabel))
                return functionLabel;
            if (_fileScopeLinkage.IsInternal(function))
                throw new InvalidOperationException($"Undefined internal function '{function.Name}'.");
            AddExternalFunctionSymbol(function);
            return CreateExternalLabel(function.Name);
        }

        if (_dataLabels.TryGetValue(symbol, out var dataLabel))
            return dataLabel;
        if (_dataLabelsByName.TryGetValue(symbol.Name, out dataLabel))
            return dataLabel;

        AddExternalObjectSymbol(symbol);
        return CreateExternalLabel(symbol.Name);
    }

    private void EmitFunction(LirFunction function)
    {
        if (function.Symbol is null || !_functionLabels.TryGetValue(function.Symbol, out var label))
            throw new NotSupportedException("Cannot emit anonymous functions to x86 object code.");

        int vectorWidth = function.VirtualRegisters.Select(static register => register.Type.Type is VectorType vector ? vector.FixedSize : 16).DefaultIfEmpty(16).Max();
        IScratchNeeds scratchNeeds = vectorWidth > 16 ? new ScratchNeeds(_target, _options.IndirectExternalData, vectorWidth) : _scratchNeeds;
        var allocation = LinearScanRegisterAllocator.Allocate(function, _target, _allocationOptions, scratchNeeds);
        var blockLabels = new Dictionary<LirBlock, string>();
        foreach (var block in function.Blocks)
            blockLabels.Add(block, CreateLocalLabel($"{label}_{block.Name}"));
        var jumpOnlyBlocks = allocation.FindJumpOnlyBlocks();
        foreach (var pair in jumpOnlyBlocks)
            blockLabels[pair.Key] = blockLabels[pair.Value];
        _labelAddressBlocks.Clear();
        foreach (LirLabelSymbol labelSymbol in function.LabelAddresses)
        {
            LirBlock block = jumpOnlyBlocks.TryGetValue(labelSymbol.Block, out LirBlock? target) ? target : labelSymbol.Block;
            if (!_labelAddressBlocks.TryGetValue(block, out List<string>? labels))
                _labelAddressBlocks.Add(block, labels = new List<string>());
            labels.Add(_labelAddressLabels[labelSymbol.Label]);
        }

        var context = new FunctionEmissionContext(this, function, allocation, label, blockLabels, jumpOnlyBlocks);
        var startOffset = _text.ByteLength;
        DefineLabel(label);
        BeginUnwindFunction(isOutermost: false, function.Symbol.Personality);
        context.EmitPrologue();
        context.EmitBlocks();
        EndUnwindFunction();
        var size = _text.ByteLength - startOffset;
        var binding = _fileScopeLinkage.IsInternal(function.Symbol) ? X86ObjectSymbolBinding.Local : X86ObjectSymbolBinding.Global;
        _symbols.Add(new X86ObjectSymbol(label, TextSectionName, startOffset, size, binding, X86ObjectSymbolKind.Function) { IsEven = function.Symbol.Alignment > 1 });
    }

    private X86DataSection CreateUnwindSection(UnwindSection section)
    {
        var builder = new DataSectionBuilder(section.Name, X86ObjectSectionKind.Rodata);
        builder.Align(4);
        builder.EmitBytes([.. section.Bytes], section.Length);
        foreach (UnwindReference reference in section.References)
        {
            _text.Reference(reference.Label);
            switch (reference.Kind)
            {
                case UnwindReferenceKind.PcRelative:
                    builder.AddRelocation(reference.Offset, reference.Label, reference.Addend, X86ObjectRelocationKind.PcRelative32);
                    break;
                case UnwindReferenceKind.ImageRelative:
                    builder.AddRelocation(reference.Offset, reference.Label, reference.Addend, X86ObjectRelocationKind.ImageRelative32);
                    break;
                default:
                    _text.Reference(reference.Origin!);
                    builder.AddRelocation(reference.Offset, reference.Label, reference.Addend, X86ObjectRelocationKind.TextAdd32);
                    builder.AddRelocation(reference.Offset, reference.Origin!, 0, X86ObjectRelocationKind.TextSubtract32);
                    break;
            }
        }

        if (section.Label is not null)
            builder.DefineSymbol(section.Label, 0, 0, X86ObjectSymbolBinding.Local, _symbols);
        return builder.ToSection();
    }

    // The System V numbers of rax, rcx, rdx, rbx, rsp, rbp, rsi and rdi. Windows and i386 count as the instructions do
    private static ReadOnlySpan<byte> SystemVRegisterNumbers => [0, 2, 1, 3, 7, 6, 4, 5];

    private UnwindRegisters CreateUnwindRegisters()
    {
        const int FirstVector64 = 17, FirstVector32 = 21;

        if (UnwindTables.IsStructured(_target))
            return new UnwindRegisters(4, 16, -8, register => MachineNumber(register));
        return _machineTarget.Is64Bit
            ? new UnwindRegisters(7, 16, -8, register => IsGeneral(register)
                ? MachineNumber(register) is int number && number < SystemVRegisterNumbers.Length ? SystemVRegisterNumbers[number] : number
                : FirstVector64 + MachineNumber(register))
            : new UnwindRegisters(4, 8, -4, register => MachineNumber(register) + (IsGeneral(register) ? 0 : FirstVector32));

        int MachineNumber(MachineRegister register)
        {
            // The allocator does not know the frame register of i386
            if (register == MachineRegister.Invalid)
                return X86Register.Rbp - X86Register.Rax;
            return ToX86Register(register, _machineTarget) - (IsGeneral(register) ? X86Register.Rax : X86Register.Xmm0);
        }

        static bool IsGeneral(MachineRegister register) => register == MachineRegister.Invalid || MachineRegisters.GetClass(register) == RegisterClass.General;
    }

    // A library function that yields to one of the program keeps its code, so its name may lie elsewhere
    private void BeginUnwindFunction(bool isOutermost, string? personality = null)
    {
        if (_unwindTables is null)
            return;
        _unwindFunction = _unwindTables.AddFunction(_text.ByteLength, personality);
        _unwindFunction.IsOutermost = isOutermost;
        _text.DefineLabel(_unwindFunction.Label);
    }

    private void EndUnwindFunction()
    {
        if (_unwindFunction is null)
            return;

        // The system looks a return address up as it is, so it has to lie in the function
        if (UnwindTables.IsStructured(_target) && _text.EndsWithCall)
            Emit(new X86Instruction(X86InstrKind.Int3));
        _text.DefineLabel(_unwindFunction.EndLabel);
        _unwindFunction = null;
    }

    private void RecordUnwindCall(LirInstruction call, string? landingPad)
    {
        if (_unwindFunction is null)
            return;
        if (call.Target is null && !call.TerminatesUnwind)
        {
            _unwindFunction.AddPlainCall();
            return;
        }

        string label = CreateLocalLabel("unwind_return");
        _text.DefineLabel(label);
        _unwindFunction.AddSite(label, landingPad, call.Target?.Instructions[0]);
    }

    private string GetFunctionLabel(string name)
    {
        if (_functionLabelsByName.TryGetValue(name, out string? label))
            return label;
        AddExternalSymbol(name, X86ObjectSymbolKind.Function);
        return CreateExternalLabel(name);
    }

    private string CreateUniqueGlobalLabel(string name)
    {
        var baseName = SanitizeSymbolName(name);
        if (baseName.Length == 0)
            baseName = "sym";
        var candidate = baseName;
        var suffix = 0;
        while (!_usedLabels.Add(candidate))
            candidate = $"{baseName}_{(++suffix)}";
        return candidate;
    }

    private string CreateExternalLabel(string name)
    {
        var label = SanitizeSymbolName(name);
        return label.Length == 0 ? "extern" : label;
    }

    private string CreateLocalLabel(string prefix)
    {
        var baseName = ".L" + SanitizeSymbolName(prefix);
        var candidate = baseName;
        while (!_usedLabels.Add(candidate))
            candidate = $"{baseName}_{(++_nextLocalId)}";
        return candidate;
    }

    private string CreateStringLiteral(string text)
    {
        if (_stringLabels.TryGetValue(text, out var existing))
            return existing;

        var label = CreateLocalLabel("str");
        var bytes = NarrowStringEncoding.GetBytes(text);
        var offset = _strings.Align(1);
        _strings.DefineSymbol(label, offset, bytes.Length + 1, X86ObjectSymbolBinding.Local, _symbols);
        _strings.EmitBytes(bytes, bytes.Length);
        _strings.EmitByte(0);
        _stringLabels.Add(text, label);
        return label;
    }

    private string CreateFloatingLiteral(QualifiedType type, object? value)
    {
        if (IsFloat32(type))
        {
            var bytes = BitConverter.GetBytes(Convert.ToSingle(value, CultureInfo.InvariantCulture));
            var bits = BitConverter.ToUInt32(bytes, 0);
            return CreateReadOnlyBytesLiteral($"fp32:{bits:X8}", bytes, 4, "fp32");
        }

        if (IsFloat64(type))
        {
            var bytes = BitConverter.GetBytes(Convert.ToDouble(value, CultureInfo.InvariantCulture));
            var bits = BitConverter.ToUInt64(bytes, 0);
            return CreateReadOnlyBytesLiteral($"fp64:{bits:X16}", bytes, 8, "fp64");
        }

        throw new NotSupportedException("Unsupported floating-point literal type.");
    }

    private string CreateFloatingBitsLiteral(QualifiedType type, ulong bits)
    {
        if (IsFloat32(type))
        {
            var narrowed = unchecked((uint)bits);
            return CreateReadOnlyBytesLiteral($"fp32bits:{narrowed:X8}", BitConverter.GetBytes(narrowed), 4, "fp32bits");
        }

        if (IsFloat64(type))
            return CreateReadOnlyBytesLiteral($"fp64bits:{bits:X16}", BitConverter.GetBytes(bits), 8, "fp64bits");

        throw new NotSupportedException("Unsupported floating-point literal type.");
    }

    private string CreateReadOnlyBytesLiteral(string key, byte[] bytes, int alignment, string prefix)
    {
        if (_floatingLiteralLabels.TryGetValue(key, out var existing))
            return existing;

        var label = CreateLocalLabel(prefix);
        var offset = _rodata.Align(Math.Max(1, alignment));
        _rodata.DefineSymbol(label, offset, bytes.Length, X86ObjectSymbolBinding.Local, _symbols);
        _rodata.EmitBytes(bytes, bytes.Length);
        _floatingLiteralLabels.Add(key, label);
        return label;
    }

    // An image linked at a fixed base takes absolute entries, position independent code the distance from the table to each target
    private string CreateJumpTable(IReadOnlyList<string> targetLabels, bool relative)
    {
        var label = CreateLocalLabel("jump_table");
        int entrySize = relative ? 4 : _target.PointerSize;
        var offset = _rodata.Align(entrySize);
        _rodata.DefineSymbol(label, offset, targetLabels.Count * entrySize, X86ObjectSymbolBinding.Local, _symbols);
        for (int i = 0; i < targetLabels.Count; i++)
        {
            if (!relative)
            {
                EmitPointerRelocation(_rodata, targetLabels[i]);
                continue;
            }
            _rodata.AddRelocation(_rodata.ByteLength, targetLabels[i], i * 4, X86ObjectRelocationKind.PcRelative32);
            _rodata.EmitZero(4);
            _text.Reference(targetLabels[i]);
        }
        return label;
    }

    private static string SanitizeSymbolName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        var sb = new StringBuilder(name.Length);
        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            if (char.IsLetterOrDigit(ch) || ch == '_' || ch == '$' || ch == '.')
                sb.Append(ch);
            else
                sb.Append('_');
        }

        if (sb.Length != 0 && char.IsDigit(sb[0]))
            sb.Insert(0, '_');
        return sb.ToString();
    }

    private static long ConvertIntegerConstant(object? value)
    {
        return value switch
        {
            null => 0,
            bool b => b ? 1 : 0,
            byte b => b,
            sbyte s => s,
            short s => s,
            ushort u => u,
            int i => i,
            uint u => u,
            long l => l,
            ulong u when u <= long.MaxValue => (long)u,
            ulong u => unchecked((long)u),
            char c => c,
            _ => Convert.ToInt64(value, CultureInfo.InvariantCulture),
        };
    }

    private static bool IsIntegerLike(QualifiedType type)
        => (type.Type.Kind is TypeKind.Builtin or TypeKind.Enum) && !IsFloatType(type) && !IsVoid(type);

    private static bool IsVoid(QualifiedType type)
        => type.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.Void;

    private static bool IsBoolType(QualifiedType type)
        => type.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.Bool;

    private static bool IsPointerLike(QualifiedType type)
        => type.Type.Kind is TypeKind.Pointer or TypeKind.Array or TypeKind.Function;

    private static bool IsAggregateType(QualifiedType type)
        => type.Type.Kind is TypeKind.Struct or TypeKind.Union or TypeKind.Array;

    private static bool IsFloatType(QualifiedType type)
        => IsFloat32(type) || IsFloat64(type);

    private static bool IsFloat32(QualifiedType type)
        => type.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.Float;

    private static bool IsFloat64(QualifiedType type)
        => type.Type is BuiltinType builtin && builtin.BuiltinKind is BuiltinTypeKind.Double or BuiltinTypeKind.LongDouble;

    private static int StorageSize(TargetInfo target, QualifiedType type)
        => Math.Max(1, target.SizeOf(type));

    private static int RegisterWidth(TargetInfo target, QualifiedType type)
    {
        if (type.Type is VectorType vector)
            return vector.FixedSize;
        if (IsPointerLike(type))
            return target.PointerSize;
        if (IsFloatType(type))
            return StorageSize(target, type);
        return Math.Min(StorageSize(target, type), target.PointerSize);
    }

    private static bool NeedsBlockCopy(TargetInfo target, QualifiedType type)
        => IsAggregateType(type) || (type.Type is not VectorType && !IsPointerLike(type) && !IsFloatType(type) && StorageSize(target, type) > target.PointerSize);

    private static bool IsWideInteger(TargetInfo target, QualifiedType type)
        => target.Architecture == TargetArchitectureKind.I386 && IsIntegerLike(type) && StorageSize(target, type) == 8;

    private sealed partial class FunctionEmissionContext
    {
        private readonly X86CodeGenerator _owner;
        private readonly LirFunction _function;
        private readonly AllocationResult _allocation;
        private readonly string _functionLabel;
        private readonly IReadOnlyDictionary<LirBlock, string> _blockLabels;
        private readonly IReadOnlyDictionary<LirBlock, LirBlock> _jumpOnlyBlocks;
        private readonly string _epilogueLabel;
        private bool _epilogueEmitted;
        private readonly List<MachineRegister> _savedGeneralRegisters;
        private readonly List<MachineRegister> _savedVectorRegisters;
        private readonly int _wordSize;
        private readonly int _frameSize;
        private readonly int _stackArgumentSlotSize;
        private readonly int _sysVX64RegisterSaveAreaOffset;
        private readonly Dictionary<LirVirtualRegister, LirInstruction> _foldableLoads = new();
        private readonly Dictionary<LirInstruction, (LirInstruction Consumer, bool ZeroFlagOnly)> _foldableMasks = new();
        private LirInstruction? _maskConsumer;
        private int _maskFlagsWrites;
        private LirInstruction? _flagsSelect;
        private int _flagsSelectWrites;
        private X86Condition _flagsSelectCondition;
        private LirInstruction? _flagsExchange;
        private int _flagsExchangeWrites;
        private readonly Dictionary<LirInstruction, LirInstruction> _readModifyWrites = new();
        private readonly HashSet<LirInstruction> _foldedStores = new();
        private readonly Dictionary<LirInstruction, (bool Signed, int Width)> _loadExtensions = new();
        private readonly Dictionary<LirInstruction, LirInstruction> _divRemPartners = new();
        private readonly HashSet<LirInstruction> _fusedDivRem = new();
        private readonly Dictionary<LirVirtualRegister, X86Operand> _foldedAddresses = new();
        private int _currentInstructionPosition;
        private LirInstruction? _currentInstruction;
        private readonly X86Register[] _scratchRoles = new X86Register[5];
        private readonly HashSet<X86Register> _managedScratch = new();
        private readonly X86Register _spareGeneralScratch;
        private readonly X86Register _spareVectorScratch;
        private readonly int _vectorWidth;
        private readonly List<(X86Register Register, X86Operand Parking, bool Saved)> _borrowedScratch = new();
        private bool _placeholdersIssued;
        private LirBlock? _fallthroughBlock;
        private LirBlock? _currentBlock;
        private bool _useCallPreservationSources;

        public FunctionEmissionContext(
            X86CodeGenerator owner,
            LirFunction function,
            AllocationResult allocation,
            string functionLabel,
            IReadOnlyDictionary<LirBlock, string> blockLabels,
            IReadOnlyDictionary<LirBlock, LirBlock> jumpOnlyBlocks)
        {
            _owner = owner;
            _function = function;
            _allocation = allocation;
            _functionLabel = functionLabel;
            _blockLabels = blockLabels;
            _jumpOnlyBlocks = jumpOnlyBlocks;
            _epilogueLabel = owner.CreateLocalLabel(functionLabel + "_epilogue");
            var savedRegisters = allocation.Frame.SavedRegisterOffsets.Keys
                .OrderBy(r => (int)r)
                .ToList();
            _savedGeneralRegisters = savedRegisters
                .Where(r => MachineRegisters.GetClass(r) == RegisterClass.General)
                .ToList();
            _savedVectorRegisters = savedRegisters
                .Where(r => MachineRegisters.GetClass(r) == RegisterClass.Vector)
                .ToList();
            _wordSize = owner._target.PointerSize;
            _vectorWidth = function.VirtualRegisters.Select(static register => register.Type.Type is VectorType vector ? vector.FixedSize : 16).DefaultIfEmpty(16).Max();
            foreach (var register in ManagedGeneralRegisters(owner._target).AddRange(ManagedVectorRegisters(owner._target)))
                _managedScratch.Add(ToX86Register(register, owner._machineTarget));
            _spareGeneralScratch = ToX86Register(SpareGeneralRegister(owner._target), owner._machineTarget);
            _spareVectorScratch = ToX86Register(SpareVectorRegister(owner._target), owner._machineTarget);
            Array.Fill(_scratchRoles, X86Register.Invalid);
            _stackArgumentSlotSize = owner._allocationOptions.StackArgumentSlotSize;
            _sysVX64RegisterSaveAreaOffset = NeedsSysVX64RegisterSaveArea()
                ? AlignUp(allocation.Frame.FrameSize, 16)
                : -1;
            _frameSize = ComputeFrameSize();
        }

        private X86Register FrameBase => _allocation.Frame.HasDynamicStack ? X86Register.Rbp : X86Register.Rsp;

        private void RecordUnwindInfo()
        {
            if (_owner._options.RecordUnwindInfo is null)
                return;
            var saved = ImmutableArray.CreateBuilder<(MachineRegister Register, int Offset, int Size)>();
            for (int i = 0; i < _savedGeneralRegisters.Count; i++)
                saved.Add((_savedGeneralRegisters[i], _frameSize + (_savedGeneralRegisters.Count - i - 1) * _wordSize, _wordSize));
            foreach (MachineRegister register in _savedVectorRegisters)
                saved.Add((register, _allocation.Frame.SavedRegisterOffsets[register], 16));
            int returnOffset = checked(_frameSize + _savedGeneralRegisters.Count * _wordSize);
            _owner._options.RecordUnwindInfo(new NativeUnwindInfo(
                _functionLabel, returnOffset + _wordSize, returnOffset,
                _allocation.Frame.HasDynamicStack ? _allocation.Frame.FrameBaseSaveOffset : -1,
                saved.ToImmutable()));
        }

        private void RecordUnwindStep(UnwindStepKind kind, MachineRegister register, int value = 0)
            => _owner._unwindFunction?.AddStep(kind, _owner._text.ByteLength, register, value);

        public void EmitPrologue()
        {
            RecordUnwindInfo();
            foreach (var register in _savedGeneralRegisters)
            {
                Emit(X86Instruction.Unary(X86InstrKind.Push, Reg(ToX86Register(register, _owner._machineTarget), _wordSize)));
                RecordUnwindStep(UnwindStepKind.Push, register);
            }

            if (_frameSize != 0)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Sub, StackPointer(), Imm(_frameSize)));
                RecordUnwindStep(UnwindStepKind.Allocate, MachineRegister.Invalid, _frameSize);
            }

            if (_allocation.Frame.HasDynamicStack)
            {
                MachineRegister frameBase = TargetRegisterInfo.FrameBaseRegister(_owner._target);
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(X86Register.Rsp, _allocation.Frame.FrameBaseSaveOffset, _wordSize), Reg(X86Register.Rbp, _wordSize)));
                RecordUnwindStep(UnwindStepKind.Save, frameBase, _allocation.Frame.FrameBaseSaveOffset);
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rbp, _wordSize), StackPointer()));
                RecordUnwindStep(UnwindStepKind.SetFrame, frameBase);
            }

            SaveCalleeSavedVectorRegisters();
            SaveIncomingSysVX64VarArgsRegisterArea();
            HomeIncomingWindowsX64VarArgsRegisters();

            StoreIncomingVarArgsPointer();
            if (_allocation.Frame.HasHiddenReturnBuffer)
                StoreIncomingHiddenReturnBuffer();
        }

        public void EmitBlocks()
        {
            FindFoldableLoads();
            FindDivRemPairs();
            bool reachesEpilogue = ReachesEpilogue();
            _currentInstructionPosition = 0;
            for (var blockIndex = 0; blockIndex < _function.Blocks.Length; blockIndex++)
            {
                if (blockIndex == _function.ColdBlockStart && reachesEpilogue)
                    EmitEpilogue();
                var block = _function.Blocks[blockIndex];
                if (_jumpOnlyBlocks.ContainsKey(block))
                {
                    _currentInstructionPosition += block.Instructions.Length * 2;
                    continue;
                }

                _fallthroughBlock = NextEmittedBlock(blockIndex);
                _currentBlock = block;
                DefineBlockLabel(block);
                _flagsSelect = null;
                _flagsExchange = null;

                foreach (var instruction in block.Instructions)
                {
                    if (_fusedDivRem.Contains(instruction))
                    {
                        _currentInstructionPosition += 2;
                        continue;
                    }
                    if (instruction.Result is null || !_foldableLoads.ContainsKey(instruction.Result))
                    {
                        _currentInstruction = instruction;
                        EmitInstruction(instruction);
                        if (ReferenceEquals(instruction, _maskConsumer))
                            throw new InvalidOperationException("The flags of a folded and were not read by its consumer.");
                        if (_placeholdersIssued)
                        {
                            RestoreBorrowedScratch();
                            _borrowedScratch.Clear();
                            Array.Fill(_scratchRoles, X86Register.Invalid);
                            _placeholdersIssued = false;
                        }
                        _currentInstruction = null;
                    }
                    _currentInstructionPosition += 2;
                }
            }
            _fallthroughBlock = null;
            if (_function.ColdBlockStart >= _function.Blocks.Length && reachesEpilogue)
                EmitEpilogue();
        }

        private void EmitSelect(LirInstruction instruction)
        {
            LirVirtualRegister result = instruction.Result ?? throw Unsupported(instruction, "Select has no result.");
            LirOperand whenTrue = instruction.Operands[2];
            LirOperand whenFalse = instruction.Operands[3];
            int size = Math.Max(4, RegisterSize(result.Type));
            X86Register destination = GetWritableRegister(result, Scratch0);

            // The compare comes first and only mov and cmov follow it, so the flags survive to the move and to the next select of the join
            X86Condition condition;
            if (_flagsSelect is not null && _owner.FlagsWrites == _flagsSelectWrites && IsSameSelectTest(_flagsSelect, instruction))
            {
                condition = _flagsSelectCondition;
            }
            else
            {
                condition = EmitSelectCondition(instruction);
                _flagsSelect = instruction;
                _flagsSelectWrites = _owner.FlagsWrites;
                _flagsSelectCondition = condition;
            }
            if (IsTruthSelect(whenTrue, whenFalse, out bool inverted))
            {
                Emit(X86Instruction.Setcc(inverted ? InvertCondition(condition) : condition, Reg(destination, 1)));
                Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(destination, 4), Reg(destination, 1)));
            }
            else if (OccupiesRegister(whenTrue, destination))
            {
                Emit(X86Instruction.Cmovcc(InvertCondition(condition), Reg(destination, size),
                    Reg(LoadSelectValue(whenFalse, Scratch1, size, instruction), size)));
            }
            else
            {
                if (!OccupiesRegister(whenFalse, destination))
                    MoveSelectValue(destination, whenFalse, size, instruction);
                Emit(X86Instruction.Cmovcc(condition, Reg(destination, size),
                    Reg(LoadSelectValue(whenTrue, Scratch1, size, instruction), size)));
            }

            StoreWritableRegisterIfSpilled(result, destination);
        }

        private static bool IsSameSelectTest(LirInstruction first, LirInstruction second)
            => first.Operator == second.Operator && IsSameSelectOperand(first.Operands[0], second.Operands[0]) &&
               IsSameSelectOperand(first.Operands[1], second.Operands[1]);

        private static bool IsSameSelectOperand(LirOperand first, LirOperand second)
            => first.Kind == LirOperandKind.Register
                ? second.Kind == LirOperandKind.Register && ReferenceEquals(first.Register, second.Register)
                : first.Kind == LirOperandKind.Immediate && second.Kind == LirOperandKind.Immediate &&
                  first.Immediate is not (string or float or double or decimal) && second.Immediate is not (string or float or double or decimal) &&
                  ConvertIntegerConstant(first.Immediate) == ConvertIntegerConstant(second.Immediate);

        private static bool IsTruthSelect(LirOperand whenTrue, LirOperand whenFalse, out bool inverted)
        {
            inverted = IsIntegerImmediate(whenTrue, 0) && IsIntegerImmediate(whenFalse, 1);
            return inverted || IsIntegerImmediate(whenTrue, 1) && IsIntegerImmediate(whenFalse, 0);
        }

        private static bool IsIntegerImmediate(LirOperand operand, long value)
            => operand.Kind == LirOperandKind.Immediate && operand.Immediate is not (string or float or double or decimal) &&
               ConvertIntegerConstant(operand.Immediate) == value;

        // mov rather than the usual zeroing xor, which would destroy the compare's flags
        private void MoveSelectValue(X86Register destination, LirOperand operand, int size, LirInstruction instruction)
        {
            if (operand.Kind == LirOperandKind.Immediate)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(destination, size), Imm(ConvertIntegerConstant(operand.Immediate))));
                return;
            }

            MoveRegister(destination, LoadOperand(operand, destination, instruction, size), size);
        }

        private X86Register LoadSelectValue(LirOperand operand, X86Register scratch, int size, LirInstruction instruction)
        {
            if (operand.Kind == LirOperandKind.Immediate)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(scratch, size), Imm(ConvertIntegerConstant(operand.Immediate))));
                return scratch;
            }

            return LoadOperand(operand, scratch, instruction, size);
        }

        private LirBlock? NextEmittedBlock(int blockIndex)
        {
            int end = blockIndex < _function.ColdBlockStart ? _function.ColdBlockStart : _function.Blocks.Length;
            for (int index = blockIndex + 1; index < end; index++)
            {
                if (!_jumpOnlyBlocks.ContainsKey(_function.Blocks[index]))
                    return _function.Blocks[index];
            }

            return null;
        }

        private LirBlock JumpTarget(LirBlock block)
            => _jumpOnlyBlocks.TryGetValue(block, out var target) ? target : block;

        // Leaves the flags the conditional move reads and reports the condition that selects the true value
        private X86Condition EmitSelectCondition(LirInstruction select)
        {
            LirOperand left = select.Operands[0];
            LirOperand right = select.Operands[1];
            int size = Math.Max(RegisterSize(left.Type), RegisterSize(right.Type));
            X86Condition condition = SelectIntegerComparisonCondition(select.Operator, IsSignedIntegerType(left.Type) || IsSignedIntegerType(right.Type));
            EmitIntegerComparison(left, right, select, size, condition);
            return condition;
        }

        // A compare-exchange has already compared the value it found with the expected one
        private bool ReflectsExchange(LirOperand left, LirOperand right, X86Condition condition)
        {
            if (_flagsExchange is null || _owner.FlagsWrites != _flagsExchangeWrites || condition is not (X86Condition.E or X86Condition.Ne))
                return false;
            LirOperand expected = _flagsExchange.Operands[0];
            return left.Register is not null && ReferenceEquals(left.Register, _flagsExchange.Result) && IsSameSelectOperand(expected, right) ||
                right.Register is not null && ReferenceEquals(right.Register, _flagsExchange.Result) && IsSameSelectOperand(expected, left);
        }

        private void EmitIntegerComparison(LirOperand left, LirOperand right, LirInstruction instruction, int size, X86Condition condition)
        {
            if (ReflectsExchange(left, right, condition))
                return;

            if (IsIntegerImmediate(right, 0))
            {
                EmitZeroComparison(left, instruction, size, condition);
                return;
            }

            Emit(X86Instruction.Binary(X86InstrKind.Cmp,
                LoadComparisonLeft(left, right, instruction, size),
                LoadOperandForIntegerOperation(right, Scratch1, instruction, size)));
        }

        public void EmitEpilogue()
        {
            _epilogueEmitted = true;
            _owner.DefineLabel(_epilogueLabel);
            EmitFrameTeardown();
            Emit(X86Instruction.Ret());
        }

        private void EmitFrameTeardown()
        {
            // Windows takes a call that returns into an epilogue for one that has left the function, and runs no handler for it
            if (_owner._unwindFunction is not null && UnwindTables.IsStructured(_owner._target) && _owner._text.EndsWithCall)
                Emit(X86Instruction.Nop());
            if (_allocation.Frame.HasDynamicStack)
                Emit(X86Instruction.Binary(X86InstrKind.Mov, StackPointer(), Reg(X86Register.Rbp, _wordSize)));
            RestoreCalleeSavedVectorRegisters();
            if (_allocation.Frame.HasDynamicStack)
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rbp, _wordSize), Mem(X86Register.Rsp, _allocation.Frame.FrameBaseSaveOffset, _wordSize)));
            if (_frameSize != 0)
                Emit(X86Instruction.Binary(X86InstrKind.Add, StackPointer(), Imm(_frameSize)));
            for (var i = _savedGeneralRegisters.Count - 1; i >= 0; i--)
                Emit(X86Instruction.Unary(X86InstrKind.Pop, Reg(ToX86Register(_savedGeneralRegisters[i], _owner._machineTarget), _wordSize)));
        }

        // Only a return or a jump without a target leads there; tail calls leave on their own
        private bool ReachesEpilogue()
        {
            foreach (var block in _function.Blocks)
            {
                foreach (var instruction in block.Instructions)
                {
                    if (instruction.Kind == LirInstructionKind.Return ||
                        instruction.Kind == LirInstructionKind.Jump && instruction.Target is null ||
                        instruction.Kind == LirInstructionKind.Branch && (instruction.TrueTarget is null || instruction.FalseTarget is null))
                        return true;
                }
            }

            return false;
        }

        private int ComputeFrameSize()
        {
            var baseFrameSize = _allocation.Frame.FrameSize;
            if (_sysVX64RegisterSaveAreaOffset >= 0)
                baseFrameSize = checked(_sysVX64RegisterSaveAreaOffset + SysVX64RegisterSaveAreaSize);
            else if (_savedVectorRegisters.Count == 0)
            {
                // Callee-saved general registers are pushed here rather than stored into their frame
                // slots, so with no vector register to save the whole area is dead space
                baseFrameSize = Math.Min(baseFrameSize, _allocation.Frame.SavedRegisterAreaOffset);
            }

            // The 16-byte stack alignment the ABI asks for is only observable at a call, and nothing
            // else in this frame needs it, so a leaf keeps whatever it actually uses
            var alignment = IsAlignmentFreeLeaf() ? _wordSize : Math.Max(1, _owner._allocationOptions.StackAlignment);
            var frameSize = AlignUp(baseFrameSize, alignment);
            if (_owner._machineTarget.Is64Bit && alignment >= 16)
            {
                while (PositiveModulo(8 - _savedGeneralRegisters.Count * _wordSize - frameSize, 16) != 0)
                    frameSize += 8;
            }
            return frameSize;
        }

        private bool IsAlignmentFreeLeaf()
        {
            if (_allocation.Frame.HasDynamicStack ||
                _sysVX64RegisterSaveAreaOffset >= 0 ||
                _savedVectorRegisters.Count != 0 ||
                _allocation.Frame.ParallelCopyTempSize != 0 ||
                _allocation.Frame.FloatingImmediateTempSize != 0 ||
                _allocation.Frame.HasVarArgsPointer)
            {
                return false;
            }

            foreach (var slot in _function.StackSlots)
            {
                if (slot.Alignment > _wordSize)
                    return false;
            }

            foreach (var block in _function.Blocks)
            {
                foreach (var instruction in block.Instructions)
                {
                    if (instruction.Kind == LirInstructionKind.Call && !instruction.IsTailCall ||
                        instruction.Kind == LirInstructionKind.InlineAssembly &&
                        (instruction.SourceStatement is not GimpleAsmStatement asmStatement || InlineAsmConstraints.MayCall(asmStatement, _owner._target)))
                        return false;
                }
            }

            return true;
        }

        private void SaveCalleeSavedVectorRegisters()
        {
            foreach (var register in _savedVectorRegisters)
            {
                var stackSlot = SavedRegisterStackSlot(register);
                Emit(X86Instruction.Binary(VectorSaveMove(stackSlot.Displacement), stackSlot, Reg(ToX86Register(register, _owner._machineTarget), 16)));
                RecordUnwindStep(UnwindStepKind.Save, register, _allocation.Frame.SavedRegisterOffsets[register]);
            }
        }

        private void RestoreCalleeSavedVectorRegisters()
        {
            for (var i = _savedVectorRegisters.Count - 1; i >= 0; i--)
            {
                var register = _savedVectorRegisters[i];
                var stackSlot = SavedRegisterStackSlot(register);
                Emit(X86Instruction.Binary(VectorSaveMove(stackSlot.Displacement), Reg(ToX86Register(register, _owner._machineTarget), 16), stackSlot));
            }
        }

        private X86Operand SavedRegisterStackSlot(MachineRegister register)
        {
            if (!_allocation.Frame.SavedRegisterOffsets.TryGetValue(register, out var offset))
                throw new InvalidOperationException($"Missing saved-register stack slot for {register}.");

            return Mem(FrameBase, offset, 16);
        }

        private static X86InstrKind VectorSaveMove(long stackOffset)
            => PositiveModulo((int)stackOffset, 16) == 0 ? X86InstrKind.Movaps : X86InstrKind.Movups;

        private const int SysVX64RegisterSaveAreaSize = 176;
        private const int SysVX64GpSaveAreaSize = 48;
        private const int SysVX64FpSaveAreaOffset = 48;

        private bool NeedsSysVX64RegisterSaveArea()
            => _owner._machineTarget.Is64Bit && !TargetRegisterInfo.IsWindowsX64(_owner._target) && _function.Symbol?.FunctionType?.IsVariadic == true;

        private void SaveIncomingSysVX64VarArgsRegisterArea()
        {
            if (_sysVX64RegisterSaveAreaOffset < 0)
                return;

            var gpRegisters = TargetRegisterInfo.IntegerArgumentRegisters(_owner._target);
            for (var i = 0; i < gpRegisters.Length; i++)
                Emit(X86Instruction.Binary(X86InstrKind.Mov,
                    Mem(FrameBase, _sysVX64RegisterSaveAreaOffset + i * 8, 8),
                    Reg(ToX86Register(gpRegisters[i], _owner._machineTarget), 8)));

            var vectorRegisters = TargetRegisterInfo.VectorArgumentRegisters(_owner._target);
            for (var i = 0; i < vectorRegisters.Length; i++)
                Emit(X86Instruction.Binary(X86InstrKind.Movups,
                    Mem(FrameBase, _sysVX64RegisterSaveAreaOffset + SysVX64FpSaveAreaOffset + i * 16, 16),
                    Reg(ToX86Register(vectorRegisters[i], _owner._machineTarget), 16)));
        }

        private void HomeIncomingWindowsX64VarArgsRegisters()
        {
            if (!_owner._machineTarget.Is64Bit || !TargetRegisterInfo.IsWindowsX64(_owner._target) || _function.Symbol?.FunctionType?.IsVariadic != true)
                return;

            var registers = TargetRegisterInfo.IntegerArgumentRegisters(_owner._target);
            for (var i = 0; i < registers.Length; i++)
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(FrameBase, IncomingStackOffset(i * _stackArgumentSlotSize), _wordSize),
                    Reg(ToX86Register(registers[i], _owner._machineTarget), _wordSize)));
        }

        private void StoreIncomingVarArgsPointer()
        {
            if (!_allocation.Frame.HasVarArgsPointer)
                return;

            if (_owner._machineTarget.Is64Bit && !TargetRegisterInfo.IsWindowsX64(_owner._target))
                return;

            var functionType = _function.Symbol?.FunctionType;
            if (functionType is null)
                return;

            var cursor = new AbiCursor();
            if (_allocation.Frame.HasHiddenReturnBuffer)
                _ = CAbi.AssignHiddenReturnBufferLocation(_owner._target, ref cursor, _stackArgumentSlotSize);
            foreach (var parameter in functionType.Parameters)
            {
                var value = CAbi.ClassifyValue(_owner._target, parameter.Type, isReturn: false, isVariadicUnnamedArgument: false);
                _ = CAbi.AssignArgumentLocation(value, ref cursor, _stackArgumentSlotSize);
            }

            if (_owner._machineTarget.Is64Bit && TargetRegisterInfo.IsWindowsX64(_owner._target))
                Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(Scratch0, _wordSize),
                    Mem(FrameBase, IncomingStackOffset(cursor.Unified * _stackArgumentSlotSize), _wordSize)));
            else
                Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(Scratch0, _wordSize),
                    Mem(FrameBase, IncomingStackOffset(cursor.Stack * _stackArgumentSlotSize), _wordSize)));
            EmitStoreToStack(Scratch0, _allocation.Frame.VarArgsPointerOffset, _wordSize);
        }

        private void StoreIncomingHiddenReturnBuffer()
        {
            var cursor = new AbiCursor();
            var location = CAbi.AssignHiddenReturnBufferLocation(_owner._target, ref cursor, _stackArgumentSlotSize);
            if (location.Kind == AbiLocationKind.Register)
                EmitStoreToStack(ToX86Register(location.Register, _owner._machineTarget), _allocation.Frame.HiddenReturnBufferOffset, _wordSize);
            else if (location.Kind == AbiLocationKind.Stack)
                EmitMemoryCopy(Mem(FrameBase, IncomingStackOffset(location.StackByteOffset(_stackArgumentSlotSize)), _wordSize),
                    Mem(FrameBase, _allocation.Frame.HiddenReturnBufferOffset, _wordSize), _wordSize);
        }

        private void EmitInstruction(LirInstruction instruction)
        {
            switch (instruction.Kind)
            {
                case LirInstructionKind.Nop:
                    Emit(X86Instruction.Nop());
                    break;
                case LirInstructionKind.Parameter:
                    EmitParameter(instruction);
                    break;
                case LirInstructionKind.Copy:
                case LirInstructionKind.Constant:
                    EmitCopy(instruction);
                    break;
                case LirInstructionKind.ParallelCopy:
                    EmitParallelCopy(instruction);
                    break;
                case LirInstructionKind.Zero:
                    EmitZero(instruction);
                    break;
                case LirInstructionKind.Unary:
                    EmitUnary(instruction);
                    break;
                case LirInstructionKind.Binary:
                    EmitBinary(instruction);
                    break;
                case LirInstructionKind.MultiplyAdd:
                    EmitMultiplyAdd(instruction, FloatingStorageSize(instruction.Result!.Type));
                    break;
                case LirInstructionKind.Convert:
                case LirInstructionKind.Cast:
                    EmitConvert(instruction);
                    break;
                case LirInstructionKind.AddressOf:
                    EmitAddressOf(instruction);
                    break;
                case LirInstructionKind.Load:
                    EmitLoad(instruction);
                    break;
                case LirInstructionKind.Store:
                    EmitStore(instruction);
                    break;
                case LirInstructionKind.Atomic:
                    EmitAtomic(instruction);
                    break;
                case LirInstructionKind.ZeroMemory:
                    EmitZeroMemory(instruction);
                    break;
                case LirInstructionKind.Call:
                    if (!TryEmitX86Intrinsic(instruction))
                        EmitCall(instruction);
                    break;
                case LirInstructionKind.LandingPad:
                    EmitLandingPad(instruction);
                    break;
                case LirInstructionKind.StackAllocate:
                    EmitStackAllocate(instruction);
                    break;
                case LirInstructionKind.StackSave:
                    {
                        var destination = GetWritableRegister(instruction.Result!, Scratch0);
                        Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(destination, _wordSize), StackPointer()));
                        StoreWritableRegisterIfSpilled(instruction.Result!, destination);
                        break;
                    }
                case LirInstructionKind.StackRestore:
                    LoadOperandInto(instruction.Operands[0], Scratch0, instruction, _wordSize);
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, StackPointer(), Reg(Scratch0, _wordSize)));
                    break;
                case LirInstructionKind.VaStart:
                    EmitVaStart(instruction);
                    break;
                case LirInstructionKind.VaArg:
                    EmitVaArg(instruction);
                    break;
                case LirInstructionKind.InlineAssembly:
                    EmitInlineAssembly(instruction);
                    break;
                case LirInstructionKind.Jump:
                    EmitJump(instruction.Target);
                    break;
                case LirInstructionKind.Branch:
                    EmitBranch(instruction);
                    break;
                case LirInstructionKind.Select:
                    EmitSelect(instruction);
                    break;
                case LirInstructionKind.Switch:
                    EmitSwitch(instruction);
                    break;
                case LirInstructionKind.IndirectJump:
                    Emit(X86Instruction.Branch(X86InstrKind.Jmp, Reg(LoadOperand(instruction.Operands[0], Scratch0, instruction, _wordSize), _wordSize)));
                    break;
                case LirInstructionKind.Return:
                    EmitReturn(instruction);
                    break;
                case LirInstructionKind.Vector:
                    EmitVector(instruction);
                    break;
                case LirInstructionKind.ReturnBuffer:
                    EmitReturnBuffer(instruction);
                    break;
                case LirInstructionKind.Unreachable:
                    // Unwinders look a return address up one byte back, so a call that cannot return may end the function
                    break;
                default:
                    throw Unsupported(instruction, $"Unsupported LIR instruction kind for x86 codegen: {instruction.Kind}.");
            }
        }

        private void EmitInlineAssembly(LirInstruction instruction)
        {
            if (instruction.SourceStatement is not GimpleAsmStatement asmStatement)
            {
                EmitInlineAssemblyText(instruction, instruction.Operator);
                return;
            }

            var operands = new List<InlineAsmFormattedOperand>();
            var namedOperands = new Dictionary<string, int>(StringComparer.Ordinal);
            var labels = new List<string>();
            var namedLabels = new Dictionary<string, int>(StringComparer.Ordinal);
            var outputBindings = new List<X86AsmRegisterBinding>();
            var inputBindings = new List<X86AsmRegisterBinding>();
            InlineAssemblyRegisters assigned = _allocation.GetInlineAssemblyRegisters(instruction);
            var operandIndex = 0;
            var copyIndex = 0;

            for (var index = 0; index < asmStatement.Outputs.Length; index++)
            {
                GimpleAsmOperand output = asmStatement.Outputs[index];
                InlineAsmFormattedOperand formatted;
                var storage = output.Target is null
                    ? InlineAsmOperandStorage.Register
                    : InlineAsmConstraints.PreferredStorage(output.Constraint, output.Target.Type);
                if (storage == InlineAsmOperandStorage.Memory)
                {
                    if (operandIndex >= instruction.Operands.Length)
                        throw Unsupported(instruction, "Inline assembly output operand is missing from LIR.");
                    var operand = instruction.Operands[operandIndex++];
                    formatted = new InlineAsmFormattedOperand(output.Name, modifier => FormatX86AsmMemoryOperand(operand, instruction));
                }
                else
                {
                    if (copyIndex >= instruction.ParallelCopies.Length)
                        throw Unsupported(instruction, "Inline assembly output register is missing from LIR.");
                    var destination = instruction.ParallelCopies[copyIndex++].Destination;
                    var binding = new X86AsmRegisterBinding(output, destination, null, AssignedX86AsmRegister(assigned.Outputs, index));
                    outputBindings.Add(binding);
                    formatted = new InlineAsmFormattedOperand(
                        output.Name,
                        modifier => X86Registers.Format(binding.Register, X86AsmRegisterSize(modifier, RegisterSize(binding.Type))));
                }

                AddAsmOperand(operands, namedOperands, formatted);
            }

            for (var index = 0; index < asmStatement.Inputs.Length; index++)
            {
                GimpleAsmOperand input = asmStatement.Inputs[index];
                if (operandIndex >= instruction.Operands.Length)
                    throw Unsupported(instruction, "Inline assembly input operand is missing from LIR.");

                var value = instruction.Operands[operandIndex++];
                var storage = InlineAsmConstraints.PreferredStorage(input.Constraint, value.Type);
                InlineAsmFormattedOperand formatted;
                if (storage == InlineAsmOperandStorage.Memory)
                {
                    formatted = new InlineAsmFormattedOperand(input.Name, modifier => FormatX86AsmMemoryOperand(value, instruction));
                }
                else if (storage == InlineAsmOperandStorage.Immediate)
                {
                    formatted = new InlineAsmFormattedOperand(input.Name, modifier => FormatX86AsmImmediate(value, instruction));
                }
                else
                {
                    var binding = new X86AsmRegisterBinding(input, null, value, AssignedX86AsmRegister(assigned.Inputs, index));
                    inputBindings.Add(binding);
                    formatted = new InlineAsmFormattedOperand(
                        input.Name,
                        modifier => X86Registers.Format(binding.Register, X86AsmRegisterSize(modifier, RegisterSize(binding.Type))));
                }
                AddAsmOperand(operands, namedOperands, formatted);
            }

            foreach (var label in asmStatement.GotoLabels)
            {
                if (operandIndex >= instruction.Operands.Length || instruction.Operands[operandIndex].Kind != LirOperandKind.Label || instruction.Operands[operandIndex].Label is null)
                    throw Unsupported(instruction, "Inline assembly goto label is missing from LIR.");

                var text = LabelName(instruction.Operands[operandIndex++].Label!);
                if (label.Symbol is not null && !namedLabels.ContainsKey(label.Symbol.Name))
                    namedLabels.Add(label.Symbol.Name, labels.Count);
                if (!namedLabels.ContainsKey(label.Name))
                    namedLabels.Add(label.Name, labels.Count);
                labels.Add(text);
            }

            var clobbers = GetX86AsmClobbers(asmStatement, instruction);
            ResolveX86AsmMatchingOperands(outputBindings, inputBindings, instruction);
            AllocateX86AsmRegisters(outputBindings, inputBindings, clobbers, instruction);
            EmitX86AsmInputMoves(outputBindings, inputBindings, instruction);

            var expanded = InlineAsmTemplateExpander.Expand(
                asmStatement.Text,
                operands,
                namedOperands,
                labels,
                namedLabels,
                _owner.CreateLocalLabel(_functionLabel + "_asm_id"));
            EmitInlineAssemblyText(instruction, expanded);

            EmitX86AsmOutputMoves(outputBindings);

            if (asmStatement.IsGoto && instruction.Target is not null)
                EmitJump(instruction.Target);
        }

        private void AddAsmOperand(List<InlineAsmFormattedOperand> operands, Dictionary<string, int> namedOperands, InlineAsmFormattedOperand operand)
        {
            if (operand.Name is not null && !namedOperands.ContainsKey(operand.Name))
                namedOperands.Add(operand.Name, operands.Count);
            operands.Add(operand);
        }

        private void ResolveX86AsmMatchingOperands(
            IReadOnlyList<X86AsmRegisterBinding> outputs,
            IReadOnlyList<X86AsmRegisterBinding> inputs,
            LirInstruction instruction)
        {
            var namedOutputs = new Dictionary<string, X86AsmRegisterBinding>(StringComparer.Ordinal);
            foreach (var output in outputs)
            {
                if (output.Operand.Name is not null && !namedOutputs.ContainsKey(output.Operand.Name))
                    namedOutputs.Add(output.Operand.Name, output);
            }

            foreach (var input in inputs)
            {
                var matching = InlineAsmConstraints.MatchingOperand(input.Operand.Constraint);
                if (matching is null)
                    continue;

                X86AsmRegisterBinding? output = null;
                if (int.TryParse(matching, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                {
                    if ((uint)index < (uint)outputs.Count)
                        output = outputs[index];
                }
                else
                {
                    namedOutputs.TryGetValue(matching, out output);
                }

                if (output is null)
                    throw Unsupported(instruction, $"Inline assembly matching constraint '{input.Operand.Constraint}' does not name a register output.");
                if (IsFloatType(input.Type) != IsFloatType(output.Type))
                    throw Unsupported(instruction, "Inline assembly matching operands use incompatible register classes.");

                input.MatchingOutput = output;
            }
        }

        private HashSet<X86Register> GetX86AsmClobbers(GimpleAsmStatement asmStatement, LirInstruction instruction)
        {
            var result = new HashSet<X86Register>();
            foreach (var clobber in asmStatement.Clobbers)
            {
                if (clobber == "memory" ||
                    clobber == "cc" ||
                    clobber == "redzone")
                {
                    continue;
                }

                if (!TryParseX86ExplicitRegisterName(clobber, out var register) || !IsUsableX86ExplicitRegister(register))
                    throw Unsupported(instruction, $"Invalid or unsupported x86 inline assembly clobber '{clobber}'.");
                if (register is X86Register.Rsp or X86Register.Rbp or X86Register.Rip)
                    throw Unsupported(instruction, $"Inline assembly cannot clobber {clobber}.");
                result.Add(register);
            }
            return result;
        }

        private void AllocateX86AsmRegisters(
            IReadOnlyList<X86AsmRegisterBinding> outputs,
            IReadOnlyList<X86AsmRegisterBinding> inputs,
            HashSet<X86Register> clobbers,
            LirInstruction instruction)
        {
            var usedOutputs = new HashSet<X86Register>();
            foreach (var output in outputs)
            {
                var fixedRegister = TryGetX86ConstraintRegister(output.Operand.Constraint, output.Type);
                if (!fixedRegister.HasValue)
                    continue;
                AssignX86AsmOutputRegister(output, fixedRegister.Value, usedOutputs, clobbers, instruction);
            }

            foreach (var output in outputs)
            {
                if (output.Register == X86Register.Invalid)
                    AssignX86AsmOutputRegister(output, RequireAssignedX86AsmRegister(output, instruction), usedOutputs, clobbers, instruction);
            }

            var earlyClobbers = new HashSet<X86Register>();
            var usedInputs = new Dictionary<X86Register, X86AsmRegisterBinding>();
            foreach (var output in outputs)
            {
                if (InlineAsmConstraints.IsEarlyClobber(output.Operand.Constraint))
                    earlyClobbers.Add(output.Register);
                if (output.Operand.IsReadWrite)
                    usedInputs[output.Register] = output;
            }

            foreach (var input in inputs)
            {
                if (input.MatchingOutput is not null)
                {
                    input.Register = input.MatchingOutput.Register;
                    RegisterX86AsmInput(input, usedInputs, instruction, allowMatching: true);
                    continue;
                }

                var fixedRegister = TryGetX86ConstraintRegister(input.Operand.Constraint, input.Type);
                if (!fixedRegister.HasValue)
                    continue;
                AssignX86AsmInputRegister(input, fixedRegister.Value, usedInputs, earlyClobbers, instruction);
            }

            foreach (var input in inputs)
            {
                if (input.Register == X86Register.Invalid)
                    AssignX86AsmInputRegister(input, RequireAssignedX86AsmRegister(input, instruction), usedInputs, earlyClobbers, instruction);
            }
        }

        private X86Register AssignedX86AsmRegister(ImmutableArray<MachineRegister> registers, int index)
            => index < registers.Length && registers[index] != MachineRegister.Invalid
                ? ToX86Register(registers[index], _owner._machineTarget)
                : X86Register.Invalid;

        private X86Register RequireAssignedX86AsmRegister(X86AsmRegisterBinding binding, LirInstruction instruction)
        {
            if (InlineAsmConstraints.HasExplicitRegister(binding.Operand.Constraint))
                throw Unsupported(instruction, $"Invalid or unsupported x86 explicit register constraint '{binding.Operand.Constraint}'.");
            if (binding.Assigned == X86Register.Invalid)
                throw Unsupported(instruction, $"Cannot satisfy inline assembly constraint '{binding.Operand.Constraint}'.");
            return binding.Assigned;
        }

        private void AssignX86AsmOutputRegister(
            X86AsmRegisterBinding output,
            X86Register register,
            HashSet<X86Register> usedOutputs,
            HashSet<X86Register> clobbers,
            LirInstruction instruction)
        {
            if (clobbers.Contains(register))
                throw Unsupported(instruction, $"Inline assembly output register {X86Registers.Format(register, _wordSize)} is also listed as clobbered.");
            if (!usedOutputs.Add(register))
                throw Unsupported(instruction, $"Multiple inline assembly outputs require {X86Registers.Format(register, _wordSize)}.");
            output.Register = register;
        }

        private void AssignX86AsmInputRegister(
            X86AsmRegisterBinding input,
            X86Register register,
            Dictionary<X86Register, X86AsmRegisterBinding> usedInputs,
            HashSet<X86Register> earlyClobbers,
            LirInstruction instruction)
        {
            if (earlyClobbers.Contains(register))
                throw Unsupported(instruction, $"Inline assembly input overlaps early-clobber output register {X86Registers.Format(register, _wordSize)}.");
            input.Register = register;
            RegisterX86AsmInput(input, usedInputs, instruction, allowMatching: false);
        }

        private void RegisterX86AsmInput(
            X86AsmRegisterBinding input,
            Dictionary<X86Register, X86AsmRegisterBinding> usedInputs,
            LirInstruction instruction,
            bool allowMatching)
        {
            if (!usedInputs.TryGetValue(input.Register, out var existing))
            {
                usedInputs.Add(input.Register, input);
                return;
            }

            if (allowMatching && (ReferenceEquals(existing, input.MatchingOutput) || ReferenceEquals(existing.MatchingOutput, input.MatchingOutput)))
                return;
            if (SameX86AsmInputValue(existing, input))
                return;

            throw Unsupported(instruction, $"Inline assembly inputs require incompatible values in {X86Registers.Format(input.Register, _wordSize)}.");
        }

        private bool SameX86AsmInputValue(X86AsmRegisterBinding left, X86AsmRegisterBinding right)
        {
            var leftValue = left.Input ?? (left.Output is null ? null : LirOperand.ForRegister(left.Output));
            var rightValue = right.Input ?? (right.Output is null ? null : LirOperand.ForRegister(right.Output));
            if (leftValue is null || rightValue is null)
                return false;
            if (leftValue.Kind != rightValue.Kind)
                return false;
            if (leftValue.Kind == LirOperandKind.Register)
                return ReferenceEquals(leftValue.Register, rightValue.Register);
            if (leftValue.Kind == LirOperandKind.Immediate)
                return Equals(leftValue.Immediate, rightValue.Immediate) && leftValue.Type.Equals(rightValue.Type);
            return ReferenceEquals(leftValue, rightValue);
        }

        private bool TryGetAllocatedX86Register(LirVirtualRegister register, out X86Register physicalRegister)
        {
            var allocation = _allocation[register];
            if (!allocation.IsSpilled)
            {
                physicalRegister = ToX86Register(allocation.PhysicalRegister, _owner._machineTarget);
                return true;
            }
            physicalRegister = X86Register.Invalid;
            return false;
        }

        private bool TryGetAllocatedX86Register(LirOperand operand, out X86Register physicalRegister)
        {
            if (operand.Kind == LirOperandKind.Register && operand.Register is not null)
                return TryGetAllocatedX86Register(operand.Register, out physicalRegister);
            physicalRegister = X86Register.Invalid;
            return false;
        }

        private void EmitX86AsmInputMoves(
            IReadOnlyList<X86AsmRegisterBinding> outputs,
            IReadOnlyList<X86AsmRegisterBinding> inputs,
            LirInstruction instruction)
        {
            var moves = new List<X86AsmInputMove>();
            foreach (var output in outputs)
            {
                if (output.Operand.IsReadWrite && output.Output is not null)
                    AddX86AsmInputMove(moves, output.Register, LirOperand.ForRegister(output.Output), output.Type, instruction);
            }
            foreach (var input in inputs)
            {
                if (input.Input is not null)
                    AddX86AsmInputMove(moves, input.Register, input.Input, input.Type, instruction);
            }
            EmitX86AsmParallelInputMoves(moves, instruction);
        }

        private void AddX86AsmInputMove(
            List<X86AsmInputMove> moves,
            X86Register destination,
            LirOperand source,
            QualifiedType type,
            LirInstruction instruction)
        {
            foreach (var existing in moves)
            {
                if (existing.Destination != destination)
                    continue;
                if (existing.SourceOperand is not null && source.Kind == LirOperandKind.Register &&
                    existing.SourceOperand.Kind == LirOperandKind.Register &&
                    ReferenceEquals(existing.SourceOperand.Register, source.Register))
                {
                    return;
                }
                throw Unsupported(instruction, $"Inline assembly requires multiple values in {X86Registers.Format(destination, _wordSize)}.");
            }

            moves.Add(new X86AsmInputMove(destination, source, type));
        }

        private void EmitX86AsmParallelInputMoves(
            List<X86AsmInputMove> moves,
            LirInstruction instruction)
        {
            foreach (var move in moves)
            {
                if (move.SourceOperand is not null && TryGetAllocatedX86Register(move.SourceOperand, out var sourceRegister))
                {
                    move.SourceRegister = sourceRegister;
                    move.SourceOperand = null;
                }
            }

            for (var i = moves.Count - 1; i >= 0; i--)
            {
                if (moves[i].HasRegisterSource && moves[i].SourceRegister == moves[i].Destination)
                    moves.RemoveAt(i);
            }

            while (moves.Count != 0)
            {
                var emitted = false;
                for (var i = 0; i < moves.Count; i++)
                {
                    var destination = moves[i].Destination;
                    var isSource = false;
                    foreach (var other in moves)
                    {
                        if (other.HasRegisterSource && other.SourceRegister == destination)
                        {
                            isSource = true;
                            break;
                        }
                    }
                    if (isSource)
                        continue;

                    EmitX86AsmInputMove(moves[i], instruction);
                    moves.RemoveAt(i);
                    emitted = true;
                    break;
                }
                if (!emitted)
                    throw InlineAssemblyMoveCycle();
            }
        }

        // The allocator keeps a named register from every other value at the site, and a register it hands out holds nothing there
        private Exception InlineAssemblyMoveCycle()
            => new InvalidOperationException($"Inline assembly operand moves in '{_functionLabel}' form a cycle at LIR position {_currentInstructionPosition}.");

        private void EmitX86AsmInputMove(X86AsmInputMove move, LirInstruction instruction)
        {
            if (move.HasRegisterSource)
            {
                MoveX86AsmRegister(move.Destination, move.SourceRegister, move.Type);
                return;
            }
            if (move.SourceOperand is null)
                throw Unsupported(instruction, "Inline assembly input move has no source.");
            LoadX86AsmOperandInto(move.SourceOperand, move.Destination, instruction);
        }

        private void EmitX86AsmOutputMoves(IReadOnlyList<X86AsmRegisterBinding> outputs)
        {
            var moves = new List<X86AsmRegisterMove>();
            foreach (var output in outputs)
            {
                if (output.Output is null)
                    continue;
                var allocation = _allocation[output.Output];
                if (allocation.IsSpilled)
                {
                    if (IsFloatType(output.Type))
                        EmitFloatingStore(Mem(FrameBase, allocation.StackOffset, FloatingStorageSize(output.Type)), output.Register, output.Type);
                    else
                        EmitStoreToStack(output.Register, allocation.StackOffset, Math.Min(RegisterSize(output.Type), SizeOfStorage(output.Type)));
                    continue;
                }

                var destination = ToX86Register(allocation.PhysicalRegister, _owner._machineTarget);
                if (destination != output.Register)
                    moves.Add(new X86AsmRegisterMove(destination, output.Register, output.Type));
            }
            EmitX86AsmParallelRegisterMoves(moves);
        }

        private void EmitX86AsmParallelRegisterMoves(List<X86AsmRegisterMove> moves)
        {
            while (moves.Count != 0)
            {
                var emitted = false;
                for (var i = 0; i < moves.Count; i++)
                {
                    var destination = moves[i].Destination;
                    if (moves.Any(move => move.Source == destination))
                        continue;
                    MoveX86AsmRegister(destination, moves[i].Source, moves[i].Type);
                    moves.RemoveAt(i);
                    emitted = true;
                    break;
                }
                if (!emitted)
                    throw InlineAssemblyMoveCycle();
            }
        }

        private void MoveX86AsmRegister(X86Register destination, X86Register source, QualifiedType type)
        {
            if (destination == source)
                return;
            if (IsFloatType(type))
                EmitFloatingMove(destination, source, type);
            else
                MoveRegister(destination, source, RegisterSize(type));
        }

        private void LoadX86AsmOperandInto(LirOperand operand, X86Register destination, LirInstruction instruction)
        {
            if (IsFloatType(operand.Type))
            {
                var source = LoadFloatingOperand(operand, destination, instruction);
                EmitFloatingMove(destination, source, operand.Type);
                return;
            }

            LoadOperandInto(operand, destination, instruction, RegisterSize(operand.Type));
        }

        private string FormatX86AsmRegisterOperand(LirOperand operand, LirInstruction instruction, int size)
        {
            if (operand.Kind == LirOperandKind.Register && operand.Register is not null)
            {
                var allocation = _allocation[operand.Register];
                if (!allocation.IsSpilled)
                    return X86Registers.Format(ToX86Register(allocation.PhysicalRegister, _owner._machineTarget), size);
            }

            var register = LoadOperand(operand, Scratch1, instruction, size);
            return X86Registers.Format(register, size);
        }

        private string FormatX86AsmMemoryOperand(LirOperand operand, LirInstruction instruction)
        {
            if (operand.Kind == LirOperandKind.Address && operand.Address is not null)
                return FormatX86AsmAddress(operand.Address, instruction);
            if (operand.Kind == LirOperandKind.StackSlot && operand.StackSlot is not null)
                return FormatX86AsmStackMemory(_allocation.Frame.StackSlotOffsets[operand.StackSlot]);
            return "[" + FormatX86AsmRegisterOperand(operand, instruction, _wordSize) + "]";
        }

        private string FormatX86AsmAddress(LirAddress address, LirInstruction instruction)
        {
            switch (address.Kind)
            {
                case LirAddressKind.StackSlot:
                    if (address.StackSlot is null)
                        throw Unsupported(instruction, "Inline assembly stack address is missing its stack slot.");
                    return FormatX86AsmStackMemory(_allocation.Frame.StackSlotOffsets[address.StackSlot]);
                case LirAddressKind.Symbol:
                    if (address.Symbol is null)
                        throw Unsupported(instruction, "Inline assembly symbol address is missing its symbol.");
                    return "[" + _owner.GetSymbolLabel(address.Symbol) + "]";
                case LirAddressKind.Indirect:
                    if (address.BaseOperand is null)
                        throw Unsupported(instruction, "Inline assembly indirect address is missing its base.");
                    return "[" + FormatX86AsmRegisterOperand(address.BaseOperand, instruction, _wordSize) + "]";
                default:
                    var register = MaterializeAddress(address, Scratch0, instruction, Scratch1);
                    return "[" + X86Registers.Format(register, _wordSize) + "]";
            }
        }

        private string FormatX86AsmStackMemory(int offset)
        {
            var stackPointer = X86Registers.Format(FrameBase, _wordSize);
            if (offset == 0)
                return $"[{stackPointer}]";
            return offset < 0
                ? $"[{stackPointer} - {(-offset)}]"
                : $"[{stackPointer} + {offset}]";
        }

        private string FormatX86AsmImmediate(LirOperand operand, LirInstruction instruction)
        {
            switch (operand.Kind)
            {
                case LirOperandKind.Immediate:
                    return ConvertIntegerConstant(operand.Immediate).ToString(CultureInfo.InvariantCulture);
                case LirOperandKind.Symbol when operand.Symbol is not null:
                    return _owner.GetSymbolLabel(operand.Symbol);
                default:
                    return FormatX86AsmRegisterOperand(operand, instruction, RegisterSize(operand.Type));
            }
        }

        private X86Register? TryGetX86ConstraintRegister(string constraint, QualifiedType type)
        {
            var explicitRegister = InlineAsmConstraints.ExplicitRegisterName(constraint);
            if (explicitRegister is not null)
            {
                if (TryParseX86ExplicitRegisterConstraint(explicitRegister, type, out var register))
                    return register;
                return null;
            }

            if (IsFloatType(type) || InlineAsmConstraints.X86RegisterLetterName(constraint) is not string letter ||
                !TryParseX86ExplicitRegisterName(letter, out X86Register lettered))
                return null;
            return lettered;
        }

        private bool TryParseX86ExplicitRegisterConstraint(string text, QualifiedType type, out X86Register register)
        {
            register = X86Register.Invalid;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            var registerClass = CAbi.PreferredLirRegisterClass(_owner._target, type);
            if (TargetRegisterInfo.TryParseExplicitRegister(_owner._target, text, registerClass, out var machineRegister))
            {
                register = ToX86Register(machineRegister, _owner._machineTarget);
                return true;
            }

            if (!TryParseX86ExplicitRegisterName(text, out register))
                return false;

            if (_owner._machineTarget.Is32Bit)
            {
                if (!X86Registers.IsGeneral(register) && !X86Registers.IsVector(register))
                    return false;
                if (X86Registers.Index(register) >= 8)
                    return false;
            }

            if (!IsX86ExplicitRegisterAllowedForType(register, type))
                return false;

            return IsUsableX86ExplicitRegister(register);
        }

        private bool IsX86ExplicitRegisterAllowedForType(X86Register register, QualifiedType type)
        {
            if (X86Registers.IsVector(register))
                return IsFloatType(type);
            if (X86Registers.IsGeneral(register))
                return !IsFloatType(type) && !RequiresBlockCopyStorage(type);
            return false;
        }

        private bool IsUsableX86ExplicitRegister(X86Register register)
        {
            if (register is X86Register.Rsp or X86Register.Rbp or X86Register.Rip)
                return false;
            return X86Registers.IsGeneral(register) || X86Registers.IsVector(register);
        }

        private bool TryParseX86ExplicitRegisterName(string text, out X86Register register)
        {
            register = X86Register.Invalid;
            if (!X86Registers.TryParse(NormalizeX86ExplicitRegisterName(text), out var parsed, out _))
                return false;

            register = X86Registers.IsYmm(parsed)
                ? (X86Register)((int)X86Register.Xmm0 + X86Registers.Index(parsed))
                : parsed;
            return true;
        }

        private static string NormalizeX86ExplicitRegisterName(string text)
        {
            text = text.Trim();
            if (text.Length >= 2 && text[0] == '{' && text[text.Length - 1] == '}')
                text = text.Substring(1, text.Length - 2).Trim();
            while (text.StartsWith("%", StringComparison.Ordinal))
                text = text.Substring(1);
            return text.ToLowerInvariant();
        }

        private int X86AsmRegisterSize(char? modifier, int defaultSize)
        {
            return modifier switch
            {
                'b' => 1,
                'w' => 2,
                'k' => 4,
                'q' => _wordSize,
                _ => defaultSize,
            };
        }

        private string LabelName(LirBlock block)
            => _blockLabels.TryGetValue(block, out var label) ? label : _epilogueLabel;

        private void EmitInlineAssemblyText(LirInstruction instruction, string text)
        {
            try
            {
                _owner._text.EmitAssembly(text, _owner.CreateLocalLabel(_functionLabel + "_asm"));
                _owner.ForgetFlags();
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException)
            {
                throw Unsupported(instruction, $"Invalid x86 inline assembly: {ex.Message}");
            }
        }

        private void EmitParameter(LirInstruction instruction)
        {
            if (instruction.Result is null)
                return;

            var parameterIndex = FindParameterIndex(instruction.Operator);
            if (parameterIndex < 0)
                throw Unsupported(instruction, "Cannot map parameter to function signature.");

            var functionType = _function.Symbol?.FunctionType;
            if (functionType is null)
                throw Unsupported(instruction, "Parameter instruction requires function type.");

            var cursor = new AbiCursor();
            if (_allocation.Frame.HasHiddenReturnBuffer)
                _ = CAbi.AssignHiddenReturnBufferLocation(_owner._target, ref cursor, _stackArgumentSlotSize);

            for (var i = 0; i <= parameterIndex; i++)
            {
                var parameter = functionType.Parameters[i];
                var value = CAbi.ClassifyValue(_owner._target, parameter.Type, isReturn: false, isVariadicUnnamedArgument: false);
                if (i == parameterIndex)
                {
                    if (instruction.Operands.Length == 1 && instruction.Operands[0].Immediate is int segment)
                    {
                        var location = CAbi.AssignParameterSegmentLocation(value, segment, ref cursor, _stackArgumentSlotSize);
                        if (value.PassingKind == AbiPassingKind.Stack && location.Kind == AbiLocationKind.Stack && GimpleTypes.IsAggregate(parameter.Type))
                            LoadIncomingAddress(instruction.Result, location);
                        else
                            LoadParameterValue(instruction.Result, location, instruction);
                        return;
                    }

                    var placement = CAbi.PlaceArgument(value, ref cursor, _stackArgumentSlotSize);
                    if (placement.Value.PassingKind == AbiPassingKind.MultiRegister)
                        LoadParameterMultiRegisterValue(instruction.Result, placement, instruction);
                    else if (placement.Value.PassingKind == AbiPassingKind.Indirect)
                        LoadParameterIndirectValue(instruction.Result, placement.Locations[0], instruction);
                    else
                        LoadParameterValue(instruction.Result, placement.Locations[0], instruction);
                    return;
                }
                _ = CAbi.AssignArgumentLocation(value, ref cursor, _stackArgumentSlotSize);
            }
        }

        private void LoadIncomingAddress(LirVirtualRegister destination, AbiLocation location)
        {
            var writable = GetWritableRegister(destination, PreferredScratch(destination.Type));
            Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(writable, _wordSize),
                Mem(FrameBase, IncomingStackOffset(location.StackByteOffset(_stackArgumentSlotSize)), _wordSize)));
            StoreWritableRegisterIfSpilled(destination, writable);
        }

        private int FindParameterIndex(string name)
        {
            var functionType = _function.Symbol?.FunctionType;
            if (functionType is null)
                return -1;
            for (var i = 0; i < functionType.Parameters.Length; i++)
                if (functionType.Parameters[i].Name == name)
                    return i;
            return -1;
        }

        private void LoadParameterValue(LirVirtualRegister destination, AbiLocation location, LirInstruction instruction)
        {
            if (IsFloatType(destination.Type))
            {
                var writable = GetWritableRegister(destination, FpScratch0);
                if (location.Kind == AbiLocationKind.Register)
                    EmitFloatingMove(writable, ToX86Register(location.Register, _owner._machineTarget), destination.Type);
                else if (location.Kind == AbiLocationKind.Stack)
                    EmitFloatingLoad(writable, Mem(FrameBase, IncomingStackOffset(location.StackByteOffset(_stackArgumentSlotSize)),
                        FloatingStorageSize(destination.Type)), destination.Type);
                else
                    throw Unsupported(instruction, "Unsupported floating-point parameter ABI location.");
                StoreWritableRegisterIfSpilled(destination, writable);
                return;
            }
            if (destination.Type.Type is VectorType vector)
            {
                if (location.Kind == AbiLocationKind.Stack)
                {
                    EmitMemoryToDestination(Mem(FrameBase, IncomingStackOffset(location.StackByteOffset(_stackArgumentSlotSize)), vector.FixedSize), destination, vector.FixedSize);
                    return;
                }
                if (location.Kind != AbiLocationKind.Register)
                    throw Unsupported(instruction, "Unsupported vector parameter ABI location.");
                X86Register vectorWritable = GetWritableRegister(destination, FpScratch0);
                MoveVector(vectorWritable, ToX86Register(location.Register, _owner._machineTarget), vector.FixedSize);
                StoreWritableRegisterIfSpilled(destination, vectorWritable);
                return;
            }
            var size = SizeOfStorage(destination.Type);
            if (RequiresBlockCopyStorage(destination.Type))
            {
                var destinationAddress = MaterializeVirtualRegisterStorageAddress(destination, Scratch0);
                if (location.Kind == AbiLocationKind.Stack)
                {
                    EmitMemoryCopy(
                        Mem(FrameBase, IncomingStackOffset(location.StackByteOffset(_stackArgumentSlotSize)), size), RegMem(destinationAddress, size), size);
                    return;
                }
                if (location.Kind == AbiLocationKind.Register)
                {
                    EmitStoreToMemory(ToX86Register(location.Register, _owner._machineTarget), destinationAddress, 0, Math.Min(size, _wordSize));
                    return;
                }
                throw Unsupported(instruction, "Unsupported parameter location for aggregate parameter.");
            }
            {
                var allocation = _allocation[destination];
                if (location.Kind == AbiLocationKind.Register && allocation.IsSpilled)
                {
                    // The parameter already sits in a register, and its slot is where it has to end up
                    EmitStoreToStack(
                        ToX86Register(location.Register, _owner._machineTarget),
                        allocation.StackOffset,
                        Math.Min(RegisterSize(destination.Type), size));
                    return;
                }

                var writable = GetWritableRegister(destination, PreferredScratch(destination.Type));
                if (location.Kind == AbiLocationKind.Register)
                {
                    var source = ToX86Register(location.Register, _owner._machineTarget);
                    MoveRegister(writable, source, RegisterSize(destination.Type));
                }
                else if (location.Kind == AbiLocationKind.Stack)
                {
                    EmitLoadFromMemory(writable, Mem(FrameBase, IncomingStackOffset(location.StackByteOffset(_stackArgumentSlotSize)),
                        RegisterSize(destination.Type)), IsSignedIntegerType(destination.Type));
                }
                else
                {
                    throw Unsupported(instruction, "Unsupported parameter ABI location.");
                }
                StoreWritableRegisterIfSpilled(destination, writable);
            }
        }

        private void LoadParameterMultiRegisterValue(LirVirtualRegister destination, AbiPlacement placement, LirInstruction instruction)
        {
            var destinationAddress = RequiresBlockCopyStorage(destination.Type)
                ? MaterializeVirtualRegisterStorageAddress(destination, Scratch0)
                : X86Register.Invalid;

            for (var i = 0; i < placement.Locations.Length; i++)
            {
                var segment = placement.Value.Segments[i];
                var location = placement.Locations[i];
                if (RequiresBlockCopyStorage(destination.Type))
                {
                    if (location.Kind == AbiLocationKind.Register)
                        EmitSegmentStore(segment.RegisterClass, ToX86Register(location.Register, _owner._machineTarget),
                            Mem(destinationAddress, segment.Offset, Math.Min(segment.Size, _wordSize)));
                    else if (location.Kind == AbiLocationKind.Stack)
                        EmitMemoryCopy(Mem(FrameBase, IncomingStackOffset(location.StackByteOffset(_stackArgumentSlotSize)), segment.Size),
                            Mem(destinationAddress, segment.Offset, segment.Size), segment.Size);
                    else
                        throw Unsupported(instruction, "Unsupported multi-register parameter segment location.");
                }
                else
                {
                    if (segment.Offset != 0)
                        throw Unsupported(instruction, "Scalar parameter cannot receive multiple ABI segments.");
                    var scalarLocation = location;
                    LoadParameterValue(destination, scalarLocation, instruction);
                }
            }
        }

        private void LoadParameterIndirectValue(LirVirtualRegister destination, AbiLocation location, LirInstruction instruction)
        {
            if (destination.Type.Type is VectorType vector)
            {
                X86Register pointer;
                if (location.Kind == AbiLocationKind.Register)
                    pointer = ToX86Register(location.Register, _owner._machineTarget);
                else if (location.Kind == AbiLocationKind.Stack)
                {
                    pointer = Scratch1;
                    EmitLoadFromMemory(pointer, Mem(FrameBase, IncomingStackOffset(location.StackByteOffset(_stackArgumentSlotSize)), _wordSize), false);
                }
                else
                    throw Unsupported(instruction, "Unsupported indirect parameter location.");
                EmitMemoryToDestination(RegMem(pointer, vector.FixedSize), destination, vector.FixedSize);
                return;
            }
            if (!RequiresBlockCopyStorage(destination.Type))
            {
                LoadParameterValue(destination, location, instruction);
                return;
            }

            var destinationAddress = MaterializeVirtualRegisterStorageAddress(destination, Scratch0);
            if (location.Kind == AbiLocationKind.Register)
            {
                var pointer = ToX86Register(location.Register, _owner._machineTarget);
                EmitMemoryCopy(RegMem(pointer, 1), RegMem(destinationAddress, 1), SizeOfStorage(destination.Type));
                return;
            }
            if (location.Kind == AbiLocationKind.Stack)
            {
                EmitLoadFromMemory(Scratch1, Mem(FrameBase, IncomingStackOffset(location.StackByteOffset(_stackArgumentSlotSize)), _wordSize), false);
                EmitMemoryCopy(RegMem(Scratch1, 1), RegMem(destinationAddress, 1), SizeOfStorage(destination.Type));
                return;
            }
            throw Unsupported(instruction, "Unsupported indirect parameter location.");
        }

        private X86Register LoadVector(LirOperand operand, X86Register scratch)
        {
            int width = ((VectorType)operand.Type.Type).FixedSize;
            var source = GetRegisterReadOperand(operand.Register ?? throw new InvalidOperationException("Vector operand requires a register"), scratch, width);
            if (source.Kind == X86OperandKind.Register)
                return (X86Register)((int)X86Register.Xmm0 + X86Registers.Index(source.Register));
            Emit(X86Instruction.Binary(width == 64 ? X86InstrKind.Movups : X86InstrKind.Movdqu, Reg(scratch, width), source));

            return scratch;
        }

        private void MoveVector(X86Register destination, X86Register source, int width = 16)
        {
            if (destination != source)
                Emit(X86Instruction.Binary(width == 64 ? X86InstrKind.Movaps : X86InstrKind.Movdqa, Reg(destination, width), Reg(source, width)));
        }

        private static X86InstrKind VectorOpcode(GimpleTreeCode code, VectorType type)
        {
            if (code is GimpleTreeCode.BitAndExpr or GimpleTreeCode.BitIorExpr or GimpleTreeCode.BitXorExpr)
                return code switch { GimpleTreeCode.BitAndExpr => X86InstrKind.Andps, GimpleTreeCode.BitIorExpr => X86InstrKind.Orps, _ => X86InstrKind.Xorps };
            if (GimpleTypes.IsFloating(type.ElementType))
                return (code, type.ElementSize) switch
                {
                    (GimpleTreeCode.PlusExpr, 4) => X86InstrKind.Addps,
                    (GimpleTreeCode.PlusExpr, 8) => X86InstrKind.Addpd,
                    (GimpleTreeCode.MinusExpr, 4) => X86InstrKind.Subps,
                    (GimpleTreeCode.MinusExpr, 8) => X86InstrKind.Subpd,
                    (GimpleTreeCode.MultExpr, 4) => X86InstrKind.Mulps,
                    (GimpleTreeCode.MultExpr, 8) => X86InstrKind.Mulpd,
                    _ => throw new InvalidOperationException("Unsupported vector operation"),
                };

            return (code, type.ElementSize) switch
            {
                (GimpleTreeCode.PlusExpr, 1) => X86InstrKind.Paddb,
                (GimpleTreeCode.PlusExpr, 2) => X86InstrKind.Paddw,
                (GimpleTreeCode.PlusExpr, 4) => X86InstrKind.Paddd,
                (GimpleTreeCode.PlusExpr, 8) => X86InstrKind.Paddq,
                (GimpleTreeCode.MinusExpr, 1) => X86InstrKind.Psubb,
                (GimpleTreeCode.MinusExpr, 2) => X86InstrKind.Psubw,
                (GimpleTreeCode.MinusExpr, 4) => X86InstrKind.Psubd,
                (GimpleTreeCode.MinusExpr, 8) => X86InstrKind.Psubq,
                (GimpleTreeCode.MultExpr, 2) => X86InstrKind.Pmullw,
                (GimpleTreeCode.MultExpr, 4) => X86InstrKind.Pmulld,
                (GimpleTreeCode.MultExpr, 8) => X86InstrKind.Vpmullq,
                (GimpleTreeCode.BitAndExpr, _) => X86InstrKind.Pand,
                (GimpleTreeCode.BitIorExpr, _) => X86InstrKind.Por,
                (GimpleTreeCode.BitXorExpr, _) => X86InstrKind.Pxor,
                _ => throw new InvalidOperationException("Unsupported vector operation"),
            };
        }

        private void EmitVector(LirInstruction instruction)
        {
            VectorType type = instruction.VectorType ?? throw Unsupported(instruction, "Vector operation requires a shape");
            int size = type.ElementSize;
            int width = type.FixedSize;
            if (instruction.VectorOperation == VectorOperation.Store)
            {
                var address = LoadOperand(instruction.Operands[0], Scratch0, instruction, _wordSize);
                var source = LoadVector(instruction.Operands[1], FpScratch0);
                if (type.PayloadSize >= 4)
                    Emit(X86Instruction.Binary(type.PayloadSize == 64 ? X86InstrKind.Movups : type.PayloadSize >= 16 ? X86InstrKind.Movdqu : type.PayloadSize == 8 ? X86InstrKind.Movq : X86InstrKind.Movd,
                        RegMem(address, type.PayloadSize), Reg(source, Math.Max(16, type.PayloadSize))));
                else
                {
                    Emit(X86Instruction.Binary(X86InstrKind.Movd, Reg(Scratch1, 4), Reg(source, 16)));
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, RegMem(address, type.PayloadSize), Reg(Scratch1, type.PayloadSize)));
                }
                return;
            }
            LirVirtualRegister result = instruction.Result ?? throw Unsupported(instruction, "Vector operation requires a result");
            if (instruction.VectorOperation == VectorOperation.Reduce)
            {
                MoveVector(FpScratch0, LoadVector(instruction.Operands[0], FpScratch0), width);
                if (type.PayloadSize == 64)
                {
                    Emit(X86Instruction.Ternary(X86InstrKind.Vextractf64x4, Reg(FpScratch1, 32), Reg(FpScratch0, 64), Imm(1)));
                    Emit(X86Instruction.Binary(VectorOpcode(instruction.TreeCode, type), Reg(FpScratch0, 32), Reg(FpScratch1, 32)));
                }
                if (type.PayloadSize >= 32)
                {
                    Emit(X86Instruction.Ternary(X86InstrKind.Vextractf128, Reg(FpScratch1, 16), Reg(FpScratch0, 32), Imm(1)));
                    Emit(X86Instruction.Binary(VectorOpcode(instruction.TreeCode, type), Reg(FpScratch0, 16), Reg(FpScratch1, 16)));
                }
                for (int shift = Math.Min(16, type.PayloadSize) / 2; shift >= size; shift /= 2)
                {
                    MoveVector(FpScratch1, FpScratch0);
                    Emit(X86Instruction.Binary(X86InstrKind.Psrldq, Reg(FpScratch1, 16), Imm(shift)));
                    Emit(X86Instruction.Binary(VectorOpcode(instruction.TreeCode, type), Reg(FpScratch0, 16), Reg(FpScratch1, 16)));
                }
                var seed = LoadOperand(instruction.Operands[1], Scratch1, instruction, RegisterSize(result.Type));
                var destination = GetWritableRegister(result, Scratch0);
                // The seed may share the result register, keep it until after extraction
                MoveRegister(Scratch1, seed, RegisterSize(result.Type));
                Emit(X86Instruction.Binary(size == 8 ? X86InstrKind.Movq : X86InstrKind.Movd,
                    Reg(destination, size == 8 ? 8 : 4), Reg(FpScratch0, 16)));
                X86InstrKind opcode = instruction.TreeCode switch
                {
                    GimpleTreeCode.PlusExpr => X86InstrKind.Add,
                    GimpleTreeCode.BitAndExpr => X86InstrKind.And,
                    GimpleTreeCode.BitIorExpr => X86InstrKind.Or,
                    GimpleTreeCode.BitXorExpr => X86InstrKind.Xor,
                    _ => throw Unsupported(instruction, "Unsupported vector reduction"),
                };
                Emit(X86Instruction.Binary(opcode, Reg(destination, RegisterSize(result.Type)), Reg(Scratch1, RegisterSize(result.Type))));
                StoreWritableRegisterIfSpilled(result, destination);
                return;
            }
            var dst = GetWritableRegister(result, BlockCopyScratch);
            switch (instruction.VectorOperation)
            {
                case VectorOperation.Load:
                    var address = LoadOperand(instruction.Operands[0], Scratch0, instruction, _wordSize);
                    LoadVectorPayload(dst, address, type.PayloadSize);
                    break;
                case VectorOperation.Convert:
                    EmitVectorConvert(instruction, dst, type);
                    break;
                case VectorOperation.MaskedLoad:
                    EmitMaskedVectorLoad(instruction, dst, type);
                    break;
                case VectorOperation.Compare:
                    EmitVectorCompare(instruction, dst, type);
                    break;
                case VectorOperation.Select:
                    if (width == 64)
                    {
                        LoadVectorMask(LoadVector(instruction.Operands[0], BlockCopyScratch), type);
                        MoveVector(FpScratch0, LoadVector(instruction.Operands[1], FpScratch0), width);
                        MoveVector(dst, LoadVector(instruction.Operands[2], FpScratch1), width);
                        Emit(X86Instruction.Binary(MaskedMoveOpcode(size), Reg(dst, width), Reg(FpScratch0, width)).WithMask(1, false));
                        break;
                    }
                    MoveVector(FpScratch0, LoadVector(instruction.Operands[1], FpScratch0), width);
                    MoveVector(FpScratch1, LoadVector(instruction.Operands[2], FpScratch1), width);
                    MoveVector(dst, LoadVector(instruction.Operands[0], BlockCopyScratch), width);
                    Emit(X86Instruction.Binary(X86InstrKind.Andps, Reg(FpScratch0, width), Reg(dst, width)));
                    Emit(X86Instruction.Binary(X86InstrKind.Andnps, Reg(dst, width), Reg(FpScratch1, width)));
                    Emit(X86Instruction.Binary(X86InstrKind.Orps, Reg(dst, width), Reg(FpScratch0, width)));
                    break;
                case VectorOperation.Broadcast:
                    if (GimpleTypes.IsFloating(type.ElementType))
                        MoveVector(dst, LoadFloatingOperand(instruction.Operands[0], FpScratch0, instruction));
                    else
                    {
                        var scalar = LoadOperand(instruction.Operands[0], Scratch0, instruction, size == 8 ? 8 : 4);
                        Emit(X86Instruction.Binary(size == 8 ? X86InstrKind.Movq : X86InstrKind.Movd, Reg(dst, 16), Reg(scalar, size == 8 ? 8 : 4)));
                    }
                    if (width >= 32 && _owner._machineTarget.HasAvx2)
                    {
                        X86InstrKind splat = size switch { 1 => X86InstrKind.Vpbroadcastb, 2 => X86InstrKind.Vpbroadcastw, 4 => X86InstrKind.Vpbroadcastd, _ => X86InstrKind.Vpbroadcastq };
                        Emit(X86Instruction.Binary(splat, Reg(dst, width), Reg(dst, 16)));
                    }
                    else
                    {
                        if (size == 1)
                            Emit(X86Instruction.Binary(X86InstrKind.Punpcklbw, Reg(dst, 16), Reg(dst, 16)));
                        if (size <= 2)
                            Emit(X86Instruction.Binary(X86InstrKind.Punpcklwd, Reg(dst, 16), Reg(dst, 16)));
                        if (size <= 4)
                            Emit(X86Instruction.Ternary(X86InstrKind.Pshufd, Reg(dst, 16), Reg(dst, 16), Imm(0)));
                        else
                            Emit(X86Instruction.Binary(X86InstrKind.Punpcklqdq, Reg(dst, 16), Reg(dst, 16)));
                        if (width == 32)
                            Emit(X86Instruction.Quaternary(X86InstrKind.Vinsertf128, Reg(dst, 32), Reg(dst, 32), Reg(dst, 16), Imm(1)));
                    }
                    break;
                case VectorOperation.Binary:
                    var left = LoadVector(instruction.Operands[0], FpScratch0);
                    var right = LoadVector(instruction.Operands[1], FpScratch1);
                    if (_owner._machineTarget.HasAvx)
                    {
                        Emit(X86Instruction.Ternary(VectorOpcode(instruction.TreeCode, type), Reg(dst, width), Reg(left, width), Reg(right, width)));
                        break;
                    }
                    if (right == dst && left != dst)
                    {
                        MoveVector(FpScratch1, right, width);
                        right = FpScratch1;
                    }
                    MoveVector(dst, left, width);
                    Emit(X86Instruction.Binary(VectorOpcode(instruction.TreeCode, type), Reg(dst, width), Reg(right, width)));
                    break;
                case VectorOperation.MultiplyAdd:
                    EmitMultiplyAdd(instruction, width);
                    return;
                case VectorOperation.Unary:
                    var source = LoadVector(instruction.Operands[0], FpScratch0);
                    MoveVector(FpScratch0, source, width);
                    if (instruction.TreeCode == GimpleTreeCode.BitNotExpr)
                    {
                        Emit(X86Instruction.Binary(X86InstrKind.Pcmpeqd, Reg(dst, 16), Reg(dst, 16)));
                        if (width == 64)
                            Emit(X86Instruction.Binary(X86InstrKind.Vpbroadcastd, Reg(dst, width), Reg(dst, 16)));
                        else if (width == 32)
                            Emit(X86Instruction.Quaternary(X86InstrKind.Vinsertf128, Reg(dst, 32), Reg(dst, 32), Reg(dst, 16), Imm(1)));
                    }
                    else
                        Emit(X86Instruction.Binary(X86InstrKind.Xorps, Reg(dst, width), Reg(dst, width)));
                    Emit(X86Instruction.Binary(instruction.TreeCode == GimpleTreeCode.BitNotExpr ? X86InstrKind.Xorps : VectorOpcode(GimpleTreeCode.MinusExpr, type),
                        Reg(dst, width), Reg(FpScratch0, width)));
                    break;
                default:
                    throw Unsupported(instruction, "Unsupported fixed-width vector operation");
            }
            StoreWritableRegisterIfSpilled(result, dst);
        }

        private void EmitVectorCompare(LirInstruction instruction, X86Register destination, VectorType type)
        {
            int width = type.FixedSize;
            MoveVector(FpScratch0, LoadVector(instruction.Operands[0], FpScratch0), width);
            MoveVector(FpScratch1, LoadVector(instruction.Operands[1], FpScratch1), width);
            GimpleTreeCode code = instruction.TreeCode;
            int size = type.ElementSize;
            X86Register left = FpScratch0;
            X86Register right = FpScratch1;
            if (width == 64)
            {
                bool floating = GimpleTypes.IsFloating(type.ElementType);
                bool signed = GimpleTypes.IsSigned(type.ElementType, _owner._target);
                X86InstrKind compare = floating ? (size == 8 ? X86InstrKind.Cmppd : X86InstrKind.Cmpps) : (size, signed) switch
                {
                    (1, true) => X86InstrKind.Vpcmpb, (1, false) => X86InstrKind.Vpcmpub,
                    (2, true) => X86InstrKind.Vpcmpw, (2, false) => X86InstrKind.Vpcmpuw,
                    (4, true) => X86InstrKind.Vpcmpd, (4, false) => X86InstrKind.Vpcmpud,
                    (8, true) => X86InstrKind.Vpcmpq, _ => X86InstrKind.Vpcmpuq,
                };
                if (floating && code is GimpleTreeCode.GtExpr or GimpleTreeCode.GeExpr)
                    (left, right) = (right, left);
                int predicate = code switch
                {
                    GimpleTreeCode.EqExpr => 0, GimpleTreeCode.NeExpr => 4,
                    GimpleTreeCode.LtExpr => 1, GimpleTreeCode.LeExpr => 2,
                    GimpleTreeCode.GtExpr => floating ? 1 : 6, GimpleTreeCode.GeExpr => floating ? 2 : 5,
                    _ => throw Unsupported(instruction, "Unsupported vector comparison"),
                };
                Emit(X86Instruction.Quaternary(compare, Reg(X86Register.K1, 8), Reg(left, width), Reg(right, width), Imm(predicate)));
                X86InstrKind expand = size switch { 1 => X86InstrKind.Vpmovm2b, 2 => X86InstrKind.Vpmovm2w, 4 => X86InstrKind.Vpmovm2d, _ => X86InstrKind.Vpmovm2q };
                Emit(X86Instruction.Binary(expand, Reg(destination, width), Reg(X86Register.K1, 8)));
                return;
            }
            if (GimpleTypes.IsFloating(type.ElementType))
            {
                if (code is GimpleTreeCode.GtExpr or GimpleTreeCode.GeExpr)
                    (left, right) = (right, left);
                int predicate = code switch
                {
                    GimpleTreeCode.EqExpr => 0,
                    GimpleTreeCode.NeExpr => 4,
                    GimpleTreeCode.LtExpr or GimpleTreeCode.GtExpr => 1,
                    GimpleTreeCode.LeExpr or GimpleTreeCode.GeExpr => 2,
                    _ => throw Unsupported(instruction, "Unsupported vector comparison"),
                };
                Emit(X86Instruction.Ternary(size == 8 ? X86InstrKind.Cmppd : X86InstrKind.Cmpps, Reg(left, width), Reg(right, width), Imm(predicate)));
                MoveVector(destination, left, width);
                return;
            }
            bool equality = code is GimpleTreeCode.EqExpr or GimpleTreeCode.NeExpr;
            if (!equality && !GimpleTypes.IsSigned(type.ElementType, _owner._target))
            {
                // Flipping each sign bit maps unsigned order onto the packed signed comparison
                long sign = size switch { 1 => unchecked((int)0x80808080), 2 => unchecked((int)0x80008000), 4 => int.MinValue, _ => long.MinValue };
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(Scratch0, size == 8 ? 8 : 4), Imm(sign)));
                Emit(X86Instruction.Binary(size == 8 ? X86InstrKind.Movq : X86InstrKind.Movd, Reg(destination, 16), Reg(Scratch0, size == 8 ? 8 : 4)));
                if (size == 8)
                    Emit(X86Instruction.Binary(X86InstrKind.Punpcklqdq, Reg(destination, 16), Reg(destination, 16)));
                else
                    Emit(X86Instruction.Ternary(X86InstrKind.Pshufd, Reg(destination, 16), Reg(destination, 16), Imm(0)));
                if (width == 32)
                    Emit(X86Instruction.Quaternary(X86InstrKind.Vinsertf128, Reg(destination, 32), Reg(destination, 32), Reg(destination, 16), Imm(1)));
                Emit(X86Instruction.Binary(X86InstrKind.Pxor, Reg(left, width), Reg(destination, width)));
                Emit(X86Instruction.Binary(X86InstrKind.Pxor, Reg(right, width), Reg(destination, width)));
            }
            if (code is GimpleTreeCode.LtExpr or GimpleTreeCode.GeExpr)
                (left, right) = (right, left);
            X86InstrKind opcode = (equality, size) switch
            {
                (true, 1) => X86InstrKind.Pcmpeqb, (true, 2) => X86InstrKind.Pcmpeqw,
                (true, 4) => X86InstrKind.Pcmpeqd, (true, 8) => X86InstrKind.Pcmpeqq,
                (false, 1) => X86InstrKind.Pcmpgtb, (false, 2) => X86InstrKind.Pcmpgtw,
                (false, 4) => X86InstrKind.Pcmpgtd, (false, 8) => X86InstrKind.Pcmpgtq,
                _ => throw Unsupported(instruction, "Unsupported vector comparison width"),
            };
            Emit(X86Instruction.Binary(opcode, Reg(left, width), Reg(right, width)));
            if (code is GimpleTreeCode.NeExpr or GimpleTreeCode.LeExpr or GimpleTreeCode.GeExpr)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Pcmpeqd, Reg(right, width), Reg(right, width)));
                Emit(X86Instruction.Binary(X86InstrKind.Pxor, Reg(left, width), Reg(right, width)));
            }
            MoveVector(destination, left, width);
        }

        private void EmitMaskedVectorLoad(LirInstruction instruction, X86Register destination, VectorType type)
        {
            int size = type.ElementSize;
            int width = type.FixedSize;
            X86Register address = LoadOperand(instruction.Operands[0], Scratch0, instruction, _wordSize);
            X86Register mask = LoadVector(instruction.Operands[1], FpScratch0);
            if (width == 64)
            {
                LoadVectorMask(mask, type);
                int lanes = type.PayloadSize / size;
                if (type.PayloadSize < width)
                {
                    // Clear unused lanes before a masked access to a partial register payload
                    Emit(X86Instruction.Binary(X86InstrKind.Kmovd, Reg(Scratch1, 4), Reg(X86Register.K1, 8)));
                    Emit(X86Instruction.Binary(lanes <= 8 ? X86InstrKind.Kmovb : lanes <= 16 ? X86InstrKind.Kmovw : X86InstrKind.Kmovd,
                        Reg(X86Register.K1, 8), Reg(Scratch1, 4)));
                }
                Emit(X86Instruction.Binary(MaskedMoveOpcode(size), Reg(destination, width), RegMem(address, width)).WithMask(1, true));
                return;
            }
            if (_owner._machineTarget.HasAvx && size >= 4 && type.PayloadSize >= 16)
            {
                Emit(X86Instruction.Ternary(size == 8 ? X86InstrKind.Vmaskmovpd : X86InstrKind.Vmaskmovps,
                    Reg(destination, type.PayloadSize), Reg(mask, type.PayloadSize), RegMem(address, type.PayloadSize)));
                return;
            }
            Emit(X86Instruction.Binary(X86InstrKind.Pmovmskb, Reg(Scratch1, 4), Reg(mask, width)));
            string mixed = _owner.CreateLocalLabel(_functionLabel + "_masked_load");
            string done = _owner.CreateLocalLabel(_functionLabel + "_masked_done");
            int active = type.PayloadSize == 32 ? -1 : (1 << type.PayloadSize) - 1;
            if (type.PayloadSize != width)
                Emit(X86Instruction.Binary(X86InstrKind.And, Reg(Scratch1, 4), Imm(active)));
            Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(Scratch1, 4), Imm(active)));
            Emit(X86Instruction.ConditionalBranch(X86Condition.Ne, X86Operand.SymbolOperand(mixed, 4, X86ObjectRelocationKind.Relative32)));
            LoadVectorPayload(destination, address, type.PayloadSize);
            Emit(X86Instruction.Unary(X86InstrKind.Jmp, X86Operand.SymbolOperand(done, 4, X86ObjectRelocationKind.Relative32)));
            _owner.DefineLabel(mixed);
            Emit(X86Instruction.Binary(X86InstrKind.Xorps, Reg(destination, width), Reg(destination, width)));
            Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(Scratch1, 4), Reg(Scratch1, 4)));
            Emit(X86Instruction.ConditionalBranch(X86Condition.E, X86Operand.SymbolOperand(done, 4, X86ObjectRelocationKind.Relative32)));
            if (type.PayloadSize == 32)
                Emit(X86Instruction.Binary(X86InstrKind.Pxor, Reg(FpScratch1, 16), Reg(FpScratch1, 16)));
            X86InstrKind insert = size switch { 1 => X86InstrKind.Pinsrb, 2 => X86InstrKind.Pinsrw, 4 => X86InstrKind.Pinsrd, _ => X86InstrKind.Pinsrq };
            // Byte and word loads retain lane guards even with AVX2, which only masks dword and qword loads
            for (int lane = 0; lane < type.PayloadSize / size; lane++)
            {
                string skip = _owner.CreateLocalLabel(_functionLabel + "_masked_skip");
                Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(Scratch1, 4), Imm(1 << (lane * size))));
                Emit(X86Instruction.ConditionalBranch(X86Condition.E, X86Operand.SymbolOperand(skip, 4, X86ObjectRelocationKind.Relative32)));
                if (size == 8 && _wordSize == 4)
                    Emit(X86Instruction.Binary(lane % 2 == 0 ? X86InstrKind.Movlpd : X86InstrKind.Movhpd,
                        Reg(destination, 16), Mem(address, lane * size, size)));
                else
                    Emit(X86Instruction.Ternary(insert, Reg(lane * size < 16 ? destination : FpScratch1, 16), Mem(address, lane * size, size), Imm(lane % (16 / size))));
                _owner.DefineLabel(skip);
            }
            if (type.PayloadSize == 32)
                Emit(X86Instruction.Quaternary(X86InstrKind.Vinsertf128, Reg(destination, 32), Reg(destination, 32), Reg(FpScratch1, 16), Imm(1)));
            _owner.DefineLabel(done);
        }

        private static X86InstrKind MaskedMoveOpcode(int size)
            => size switch { 1 => X86InstrKind.Vmovdqu8, 2 => X86InstrKind.Vmovdqu16, 4 => X86InstrKind.Vmovdqu32, _ => X86InstrKind.Vmovdqu64 };

        private void LoadVectorMask(X86Register source, VectorType type)
        {
            X86InstrKind opcode = type.ElementSize switch { 1 => X86InstrKind.Vpmovb2m, 2 => X86InstrKind.Vpmovw2m, 4 => X86InstrKind.Vpmovd2m, _ => X86InstrKind.Vpmovq2m };
            Emit(X86Instruction.Binary(opcode, Reg(X86Register.K1, 8), Reg(source, type.FixedSize)));
        }

        private void LoadVectorPayload(X86Register destination, X86Register address, int size)
        {
            if (size >= 4)
                Emit(X86Instruction.Binary(size == 64 ? X86InstrKind.Movups : size >= 16 ? X86InstrKind.Movdqu : size == 8 ? X86InstrKind.Movq : X86InstrKind.Movd,
                    Reg(destination, Math.Max(16, size)), RegMem(address, size)));
            else
            {
                Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(Scratch1, 4), RegMem(address, size)));
                Emit(X86Instruction.Binary(X86InstrKind.Movd, Reg(destination, 16), Reg(Scratch1, 4)));
            }
        }

        private void EmitVectorConvert(LirInstruction instruction, X86Register destination, VectorType type)
        {
            var inputType = (VectorType)instruction.Operands[0].Type.Type;
            var source = LoadVector(instruction.Operands[0], FpScratch0);
            if (inputType.ElementSize == type.ElementSize)
            {
                MoveVector(destination, source, type.FixedSize);
                return;
            }
            if (inputType.ElementSize < type.ElementSize)
            {
                bool signed = inputType.IsMask || GimpleTypes.IsSigned(inputType.ElementType, _owner._target);
                X86InstrKind opcode = (inputType.ElementSize, type.ElementSize, signed) switch
                {
                    (1, 2, true) => X86InstrKind.Pmovsxbw, (1, 2, false) => X86InstrKind.Pmovzxbw,
                    (1, 4, true) => X86InstrKind.Pmovsxbd, (1, 4, false) => X86InstrKind.Pmovzxbd,
                    (1, 8, true) => X86InstrKind.Pmovsxbq, (1, 8, false) => X86InstrKind.Pmovzxbq,
                    (2, 4, true) => X86InstrKind.Pmovsxwd, (2, 4, false) => X86InstrKind.Pmovzxwd,
                    (2, 8, true) => X86InstrKind.Pmovsxwq, (2, 8, false) => X86InstrKind.Pmovzxwq,
                    (4, 8, true) => X86InstrKind.Pmovsxdq, (4, 8, false) => X86InstrKind.Pmovzxdq,
                    _ => throw Unsupported(instruction, "Unsupported vector extension"),
                };
                Emit(X86Instruction.Binary(opcode, Reg(destination, type.FixedSize), Reg(source, Math.Max(16, type.FixedSize * inputType.ElementSize / type.ElementSize))));
                return;
            }
            if (inputType.FixedSize == 64)
            {
                X86InstrKind opcode = (inputType.ElementSize, type.ElementSize) switch
                {
                    (2, 1) => X86InstrKind.Vpmovwb, (4, 1) => X86InstrKind.Vpmovdb, (8, 1) => X86InstrKind.Vpmovqb,
                    (4, 2) => X86InstrKind.Vpmovdw, (8, 2) => X86InstrKind.Vpmovqw, (8, 4) => X86InstrKind.Vpmovqd,
                    _ => throw Unsupported(instruction, "Unsupported vector truncation"),
                };
                Emit(X86Instruction.Binary(opcode, Reg(destination, Math.Max(16, 64 * type.ElementSize / inputType.ElementSize)), Reg(source, 64)));
                return;
            }
            if (inputType.FixedSize == 16 && inputType.ElementSize == 8 && type.ElementSize == 4)
            {
                Emit(X86Instruction.Ternary(X86InstrKind.Pshufd, Reg(destination, 16), Reg(source, 16), Imm(0x88)));
                return;
            }
            if (!_owner._machineTarget.Has(X86IsaFlags.Ssse3) && !_owner._machineTarget.HasAvx)
            {
                MoveVector(destination, source);
                for (int width = inputType.ElementSize; width > type.ElementSize; width /= 2)
                {
                    if (width == 8)
                        Emit(X86Instruction.Ternary(X86InstrKind.Pshufd, Reg(destination, 16), Reg(destination, 16), Imm(0x88)));
                    else
                    {
                        int shift = width * 4;
                        Emit(X86Instruction.Binary(width == 4 ? X86InstrKind.Pslld : X86InstrKind.Psllw, Reg(destination, 16), Imm(shift)));
                        Emit(X86Instruction.Binary(width == 4 ? X86InstrKind.Psrad : X86InstrKind.Psraw, Reg(destination, 16), Imm(shift)));
                        Emit(X86Instruction.Binary(width == 4 ? X86InstrKind.Packssdw : X86InstrKind.Packsswb, Reg(destination, 16), Reg(destination, 16)));
                    }
                }
                return;
            }
            // Byte selection truncates each lane without the saturation of packed narrowing instructions
            var bytes = new byte[16];
            Array.Fill(bytes, (byte)0x80);
            int halfPayload = Math.Min(type.PayloadSize, 16 * type.ElementSize / inputType.ElementSize);
            for (int i = 0; i < halfPayload; i++)
                bytes[i] = (byte)(i / type.ElementSize * inputType.ElementSize + i % type.ElementSize);
            string label = _owner.CreateReadOnlyBytesLiteral("narrow:" + Convert.ToHexString(bytes), bytes, 16, "vector_narrow");
            X86Operand mask;
            if (_owner._machineTarget.Is64Bit)
                mask = X86Operand.RipRelative(label, 0, 16);
            else
            {
                EmitSymbolAddress(Scratch1, label);
                mask = RegMem(Scratch1, 16);
            }
            MoveVector(FpScratch0, source, inputType.FixedSize);
            if (inputType.PayloadSize == 32)
                Emit(X86Instruction.Ternary(X86InstrKind.Vextractf128, Reg(FpScratch1, 16), Reg(FpScratch0, 32), Imm(1)));
            Emit(X86Instruction.Binary(X86InstrKind.Pshufb, Reg(FpScratch0, 16), mask));
            if (inputType.PayloadSize == 32)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Pshufb, Reg(FpScratch1, 16), mask));
                Emit(X86Instruction.Binary(X86InstrKind.Pslldq, Reg(FpScratch1, 16), Imm(halfPayload)));
                Emit(X86Instruction.Binary(X86InstrKind.Por, Reg(FpScratch0, 16), Reg(FpScratch1, 16)));
            }
            MoveVector(destination, FpScratch0);
        }

        private void EmitCopy(LirInstruction instruction)
        {
            if (instruction.Result is null || instruction.Operands.Length == 0)
                return;
            EmitValueCopy(instruction.Result, instruction.Operands[0], instruction);
        }

        private void EmitParallelCopy(LirInstruction instruction)
        {
            if (instruction.ParallelCopies.Length == 0)
                return;

            var copies = new List<LirParallelCopy>(instruction.ParallelCopies.Length);
            foreach (var candidate in instruction.ParallelCopies)
            {
                if (_allocation.RequiresPhysicalParallelCopy(candidate))
                    copies.Add(candidate);
            }

            if (copies.Count == 0)
                return;

            if (copies.Count == 1)
            {
                EmitValueCopy(copies[0].Destination, copies[0].Source, instruction);
                return;
            }

            if (CanEmitDirectParallelCopies(copies) &&
                _allocation.TryOrderParallelCopies(copies, out var ordered))
            {
                foreach (var copy in ordered)
                    EmitValueCopy(copy.Destination, copy.Source, instruction);
                return;
            }

            if (_allocation.TrySequenceCyclicParallelCopy(instruction, copies, out ImmutableArray<(int Copy, MachineRegister From, MachineRegister To)> steps))
            {
                foreach ((int copy, MachineRegister from, MachineRegister to) in steps)
                {
                    X86Register destination = ToX86Register(to, _owner._machineTarget);
                    QualifiedType type = copies[copy].Destination.Type;
                    if (from == MachineRegister.Invalid)
                        LoadOperandInto(copies[copy].Source, destination, instruction, RegisterSize(type));
                    else if (IsXmmRegister(destination))
                        EmitFloatingMove(destination, ToX86Register(from, _owner._machineTarget), type);
                    else
                        MoveRegister(destination, ToX86Register(from, _owner._machineTarget), RegisterSize(type));
                }
                return;
            }

            if (_allocation.Frame.ParallelCopyTempSize == 0)
                throw Unsupported(instruction, "Parallel copy requires a temporary frame area.");

            var tempOffset = _allocation.Frame.ParallelCopyTempOffset;
            var cursor = 0;
            foreach (var copy in copies)
            {
                var size = Math.Max(SizeOfStorage(copy.Destination.Type), SizeOfStorage(copy.Source.Type));
                var temp = Mem(FrameBase, tempOffset + cursor, size);
                EmitOperandToMemory(copy.Source, temp, size, instruction);
                cursor += AlignUp(Math.Max(size, _owner._allocationOptions.SpillSlotSize), _owner._allocationOptions.SpillSlotAlignment);
            }

            cursor = 0;
            foreach (var copy in copies)
            {
                var size = Math.Max(SizeOfStorage(copy.Destination.Type), SizeOfStorage(copy.Source.Type));
                EmitMemoryToDestination(Mem(FrameBase, tempOffset + cursor, size), copy.Destination, size);
                cursor += AlignUp(Math.Max(size, _owner._allocationOptions.SpillSlotSize), _owner._allocationOptions.SpillSlotAlignment);
            }
        }

        private bool CanEmitDirectParallelCopies(IReadOnlyList<LirParallelCopy> copies)
        {
            foreach (var copy in copies)
            {
                if (RequiresBlockCopyStorage(copy.Destination.Type) ||
                    IsX86WideInteger(copy.Destination.Type) ||
                    IsX86WideInteger(copy.Source.Type))
                {
                    return false;
                }
            }

            return true;
        }

        private void EmitZero(LirInstruction instruction)
        {
            if (instruction.Result is null)
                return;
            if (IsFloatType(instruction.Result.Type))
            {
                var writable = GetWritableRegister(instruction.Result, FpScratch0);
                EmitFloatingZero(writable, instruction.Result.Type);
                StoreWritableRegisterIfSpilled(instruction.Result, writable);
                return;
            }

            if (RequiresBlockCopyStorage(instruction.Result.Type))
            {
                var destination = MaterializeVirtualRegisterStorageAddress(instruction.Result, Scratch0);
                ZeroMemory(RegMem(destination, 1), SizeOfStorage(instruction.Result.Type));
                return;
            }

            {
                var writable = GetWritableRegister(instruction.Result, PreferredScratch(instruction.Result.Type));
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(writable, RegisterSize(instruction.Result.Type)), Reg(writable, RegisterSize(instruction.Result.Type))));
                StoreWritableRegisterIfSpilled(instruction.Result, writable);
            }
        }

        private void EmitUnary(LirInstruction instruction)
        {
            if (instruction.Result is null || instruction.Operands.Length != 1)
                throw Unsupported(instruction, "Unary instruction expects one operand and result.");
            if (IsFloatType(instruction.Result.Type) || IsFloatType(instruction.Operands[0].Type))
            {
                EmitFloatingUnary(instruction);
                return;
            }

            if (TryEmitSoftwareIntegerUnary(instruction))
                return;

            var size = RegisterSize(instruction.Result.Type);
            var dst = GetWritableRegister(instruction.Result, Scratch0);
            LoadOperandInto(instruction.Operands[0], dst, instruction, size);
            switch (instruction.Operator)
            {
                case "+":
                    break;
                case "-":
                    Emit(X86Instruction.Unary(X86InstrKind.Neg, Reg(dst, size)));
                    break;
                case "~":
                    Emit(X86Instruction.Unary(X86InstrKind.Not, Reg(dst, size)));
                    break;
                case "!":
                    Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(dst, size), Reg(dst, size)));
                    Emit(X86Instruction.Setcc(X86Condition.E, Reg(dst, 1)));
                    Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(dst, 4), Reg(dst, 1)));
                    break;
                default:
                    throw Unsupported(instruction, $"Unsupported unary operator '{instruction.Operator}'.");
            }
            StoreWritableRegisterIfSpilled(instruction.Result, dst);
        }

        private bool TryEmitSoftwareIntegerUnary(LirInstruction instruction)
        {
            if (instruction.Result is null || instruction.Operands.Length != 1)
                return false;

            var sourceWide = IsX86WideInteger(instruction.Operands[0].Type);
            var resultWide = IsX86WideInteger(instruction.Result.Type);
            if (!sourceWide && !resultWide)
                return false;

            LoadWideIntegerOperand(instruction.Operands[0], X86Register.Rax, X86Register.Rdx, instruction);
            if (instruction.Operator == "!")
            {
                Emit(X86Instruction.Binary(X86InstrKind.Or, Reg(X86Register.Rax, 4), Reg(X86Register.Rdx, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 4)));
                Emit(X86Instruction.Setcc(X86Condition.E, Reg(X86Register.Rax, 1)));
                Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 1)));
                var destination = GetWritableRegister(instruction.Result, X86Register.Rax);
                MoveRegister(destination, X86Register.Rax, 4);
                StoreWritableRegisterIfSpilled(instruction.Result, destination);
                return true;
            }

            if (!resultWide)
                return false;

            switch (instruction.Operator)
            {
                case "+":
                    break;
                case "-":
                    Emit(X86Instruction.Unary(X86InstrKind.Not, Reg(X86Register.Rax, 4)));
                    Emit(X86Instruction.Unary(X86InstrKind.Not, Reg(X86Register.Rdx, 4)));
                    Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rax, 4), Imm(1)));
                    Emit(X86Instruction.Binary(X86InstrKind.Adc, Reg(X86Register.Rdx, 4), Imm(0)));
                    break;
                case "~":
                    Emit(X86Instruction.Unary(X86InstrKind.Not, Reg(X86Register.Rax, 4)));
                    Emit(X86Instruction.Unary(X86InstrKind.Not, Reg(X86Register.Rdx, 4)));
                    break;
                default:
                    return false;
            }

            StoreWideIntegerResult(instruction.Result, X86Register.Rax, X86Register.Rdx);
            return true;
        }

        private bool TryEmitSoftwareIntegerBinary(LirInstruction instruction)
        {
            if (instruction.Result is null || instruction.Operands.Length != 2)
                return false;
            if (!IsX86WideInteger(instruction.Result.Type) &&
                !IsX86WideInteger(instruction.Operands[0].Type) &&
                !IsX86WideInteger(instruction.Operands[1].Type))
            {
                return false;
            }

            if (instruction.Operator is "==" or "!=" or "<" or "<=" or ">" or ">=")
            {
                EmitWideIntegerComparison(instruction);
                return true;
            }

            if (!IsX86WideInteger(instruction.Result.Type))
                throw Unsupported(instruction, "Wide integer binary operation requires a wide integer result.");

            switch (instruction.Operator)
            {
                case "+":
                    StoreWideIntegerOperandToTemp(instruction.Operands[0], 0, instruction);
                    LoadWideIntegerOperand(instruction.Operands[1], X86Register.Rax, X86Register.Rdx, instruction);
                    Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rax, 4), WideTempMemory(0, 0)));
                    Emit(X86Instruction.Binary(X86InstrKind.Adc, Reg(X86Register.Rdx, 4), WideTempMemory(0, 4)));
                    StoreWideIntegerResult(instruction.Result, X86Register.Rax, X86Register.Rdx);
                    return true;
                case "-":
                    StoreWideIntegerOperandToTemp(instruction.Operands[1], 0, instruction);
                    LoadWideIntegerOperand(instruction.Operands[0], X86Register.Rax, X86Register.Rdx, instruction);
                    Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rax, 4), WideTempMemory(0, 0)));
                    Emit(X86Instruction.Binary(X86InstrKind.Sbb, Reg(X86Register.Rdx, 4), WideTempMemory(0, 4)));
                    StoreWideIntegerResult(instruction.Result, X86Register.Rax, X86Register.Rdx);
                    return true;
                case "&":
                case "|":
                case "^":
                    StoreWideIntegerOperandToTemp(instruction.Operands[0], 0, instruction);
                    LoadWideIntegerOperand(instruction.Operands[1], X86Register.Rax, X86Register.Rdx, instruction);
                    var opcode = instruction.Operator == "&" ? X86InstrKind.And : instruction.Operator == "|" ? X86InstrKind.Or : X86InstrKind.Xor;
                    Emit(X86Instruction.Binary(opcode, Reg(X86Register.Rax, 4), WideTempMemory(0, 0)));
                    Emit(X86Instruction.Binary(opcode, Reg(X86Register.Rdx, 4), WideTempMemory(0, 4)));
                    StoreWideIntegerResult(instruction.Result, X86Register.Rax, X86Register.Rdx);
                    return true;
                case "<<":
                case ">>":
                    EmitWideIntegerShift(instruction);
                    return true;
                case "*":
                    EmitWideIntegerMultiply(instruction);
                    return true;
                case "/":
                case "%":
                    EmitWideIntegerDivide(instruction, instruction.Operator == "%");
                    return true;
                default:
                    return false;
            }
        }

        private bool TryEmitSoftwareIntegerConvert(LirInstruction instruction)
        {
            if (instruction.Result is null || instruction.Operands.Length == 0)
                return false;

            var source = instruction.Operands[0];
            var sourceWide = IsX86WideInteger(source.Type);
            var destinationWide = IsX86WideInteger(instruction.Result.Type);
            if (!sourceWide && !destinationWide)
                return false;
            if ((!IsIntegerLike(source.Type) && !IsPointerLike(source.Type)) ||
                (!IsIntegerLike(instruction.Result.Type) && !IsPointerLike(instruction.Result.Type)))
            {
                return false;
            }

            if (destinationWide)
            {
                LoadWideIntegerOperand(source, X86Register.Rax, X86Register.Rdx, instruction);
                StoreWideIntegerResult(instruction.Result, X86Register.Rax, X86Register.Rdx);
                return true;
            }

            LoadWideIntegerOperand(source, X86Register.Rax, X86Register.Rdx, instruction);
            if (instruction.Result.Type.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.Bool)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Or, Reg(X86Register.Rax, 4), Reg(X86Register.Rdx, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 4)));
                Emit(X86Instruction.Setcc(X86Condition.Ne, Reg(X86Register.Rax, 1)));
                Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 1)));
            }

            var destination = GetWritableRegister(instruction.Result, X86Register.Rax);
            MoveRegister(destination, X86Register.Rax, RegisterSize(instruction.Result.Type));
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
            return true;
        }

        private void EmitWideIntegerShift(LirInstruction instruction)
        {
            if (instruction.Operands[1].Kind == LirOperandKind.Immediate && instruction.Operands[1].Immediate is not string)
            {
                LoadWideIntegerOperand(instruction.Operands[0], X86Register.Rax, X86Register.Rdx, instruction);
                EmitWideIntegerShiftByConstant(instruction, (int)(ConvertIntegerConstant(instruction.Operands[1].Immediate) & 63));
                StoreWideIntegerResult(instruction.Result!, X86Register.Rax, X86Register.Rdx);
                return;
            }

            StoreWideIntegerOperandToTemp(instruction.Operands[0], 0, instruction);
            LoadWideIntegerLowWord(instruction.Operands[1], X86Register.Rcx, instruction);
            Emit(X86Instruction.Binary(X86InstrKind.And, Reg(X86Register.Rcx, 4), Imm(63)));

            var large = _owner.CreateLocalLabel(_functionLabel + "_i64_shift_large");
            var zero = _owner.CreateLocalLabel(_functionLabel + "_i64_shift_zero");
            var done = _owner.CreateLocalLabel(_functionLabel + "_i64_shift_done");
            Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(X86Register.Rcx, 4), Reg(X86Register.Rcx, 4)));
            Emit(X86Instruction.ConditionalBranch(X86Condition.E, X86Operand.SymbolOperand(zero, 4, X86ObjectRelocationKind.Relative32)));
            Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(X86Register.Rcx, 4), Imm(32)));
            Emit(X86Instruction.ConditionalBranch(X86Condition.Ne, X86Operand.SymbolOperand(large, 4, X86ObjectRelocationKind.Relative32)));

            if (instruction.Operator == "<<")
            {
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 4), WideTempMemory(0, 0)));
                MoveRegister(X86Register.Rdx, X86Register.Rax, 4);
                Emit(X86Instruction.Binary(X86InstrKind.Shl, Reg(X86Register.Rax, 4), Reg(X86Register.Rcx, 1)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, WideTempMemory(1, 0), Reg(X86Register.Rax, 4)));
                Emit(X86Instruction.Unary(X86InstrKind.Neg, Reg(X86Register.Rcx, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rcx, 4), Imm(32)));
                Emit(X86Instruction.Binary(X86InstrKind.Shr, Reg(X86Register.Rdx, 4), Reg(X86Register.Rcx, 1)));
                Emit(X86Instruction.Unary(X86InstrKind.Neg, Reg(X86Register.Rcx, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rcx, 4), Imm(32)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 4), WideTempMemory(0, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Shl, Reg(X86Register.Rax, 4), Reg(X86Register.Rcx, 1)));
                Emit(X86Instruction.Binary(X86InstrKind.Or, Reg(X86Register.Rax, 4), Reg(X86Register.Rdx, 4)));
                MoveRegister(X86Register.Rdx, X86Register.Rax, 4);
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 4), WideTempMemory(1, 0)));
            }
            else
            {
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 4), WideTempMemory(0, 4)));
                MoveRegister(X86Register.Rdx, X86Register.Rax, 4);
                Emit(X86Instruction.Binary(IsSignedIntegerType(instruction.Operands[0].Type) ? X86InstrKind.Sar : X86InstrKind.Shr,
                    Reg(X86Register.Rax, 4), Reg(X86Register.Rcx, 1)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, WideTempMemory(1, 4), Reg(X86Register.Rax, 4)));
                Emit(X86Instruction.Unary(X86InstrKind.Neg, Reg(X86Register.Rcx, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rcx, 4), Imm(32)));
                Emit(X86Instruction.Binary(X86InstrKind.Shl, Reg(X86Register.Rdx, 4), Reg(X86Register.Rcx, 1)));
                Emit(X86Instruction.Unary(X86InstrKind.Neg, Reg(X86Register.Rcx, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rcx, 4), Imm(32)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 4), WideTempMemory(0, 0)));
                Emit(X86Instruction.Binary(X86InstrKind.Shr, Reg(X86Register.Rax, 4), Reg(X86Register.Rcx, 1)));
                Emit(X86Instruction.Binary(X86InstrKind.Or, Reg(X86Register.Rax, 4), Reg(X86Register.Rdx, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rdx, 4), WideTempMemory(1, 4)));
            }

            StoreWideIntegerResult(instruction.Result!, X86Register.Rax, X86Register.Rdx);
            Emit(X86Instruction.Branch(X86InstrKind.Jmp, X86Operand.SymbolOperand(done, 4, X86ObjectRelocationKind.Relative32)));

            _owner.DefineLabel(large);
            Emit(X86Instruction.Binary(X86InstrKind.And, Reg(X86Register.Rcx, 4), Imm(31)));
            if (instruction.Operator == "<<")
            {
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rdx, 4), WideTempMemory(0, 0)));
                Emit(X86Instruction.Binary(X86InstrKind.Shl, Reg(X86Register.Rdx, 4), Reg(X86Register.Rcx, 1)));
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 4)));
            }
            else
            {
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 4), WideTempMemory(0, 4)));
                Emit(X86Instruction.Binary(IsSignedIntegerType(instruction.Operands[0].Type) ? X86InstrKind.Sar : X86InstrKind.Shr,
                    Reg(X86Register.Rax, 4), Reg(X86Register.Rcx, 1)));
                if (IsSignedIntegerType(instruction.Operands[0].Type))
                {
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rdx, 4), WideTempMemory(0, 4)));
                    Emit(X86Instruction.Binary(X86InstrKind.Sar, Reg(X86Register.Rdx, 4), Imm(31)));
                }
                else
                {
                    Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rdx, 4), Reg(X86Register.Rdx, 4)));
                }
            }
            StoreWideIntegerResult(instruction.Result!, X86Register.Rax, X86Register.Rdx);
            Emit(X86Instruction.Branch(X86InstrKind.Jmp, X86Operand.SymbolOperand(done, 4, X86ObjectRelocationKind.Relative32)));

            _owner.DefineLabel(zero);
            LoadWideIntegerTemp(0, X86Register.Rax, X86Register.Rdx);
            StoreWideIntegerResult(instruction.Result!, X86Register.Rax, X86Register.Rdx);
            _owner.DefineLabel(done);
        }

        private void EmitWideIntegerShiftByConstant(LirInstruction instruction, int count)
        {
            var arithmetic = instruction.Operator != "<<" && IsSignedIntegerType(instruction.Operands[0].Type);
            if (count == 0)
                return;
            if (instruction.Operator == "<<")
            {
                if (count >= 32)
                {
                    MoveRegister(X86Register.Rdx, X86Register.Rax, 4);
                    if (count > 32)
                        Emit(X86Instruction.Binary(X86InstrKind.Shl, Reg(X86Register.Rdx, 4), Imm(count - 32)));
                    Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 4)));
                    return;
                }

                MoveRegister(X86Register.Rcx, X86Register.Rax, 4);
                Emit(X86Instruction.Binary(X86InstrKind.Shr, Reg(X86Register.Rcx, 4), Imm(32 - count)));
                Emit(X86Instruction.Binary(X86InstrKind.Shl, Reg(X86Register.Rdx, 4), Imm(count)));
                Emit(X86Instruction.Binary(X86InstrKind.Or, Reg(X86Register.Rdx, 4), Reg(X86Register.Rcx, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Shl, Reg(X86Register.Rax, 4), Imm(count)));
                return;
            }

            var highShift = arithmetic ? X86InstrKind.Sar : X86InstrKind.Shr;
            if (count >= 32)
            {
                MoveRegister(X86Register.Rax, X86Register.Rdx, 4);
                if (count > 32)
                    Emit(X86Instruction.Binary(highShift, Reg(X86Register.Rax, 4), Imm(count - 32)));
                if (arithmetic)
                    Emit(X86Instruction.Binary(X86InstrKind.Sar, Reg(X86Register.Rdx, 4), Imm(31)));
                else
                    Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rdx, 4), Reg(X86Register.Rdx, 4)));
                return;
            }

            MoveRegister(X86Register.Rcx, X86Register.Rdx, 4);
            Emit(X86Instruction.Binary(X86InstrKind.Shl, Reg(X86Register.Rcx, 4), Imm(32 - count)));
            Emit(X86Instruction.Binary(X86InstrKind.Shr, Reg(X86Register.Rax, 4), Imm(count)));
            Emit(X86Instruction.Binary(X86InstrKind.Or, Reg(X86Register.Rax, 4), Reg(X86Register.Rcx, 4)));
            Emit(X86Instruction.Binary(highShift, Reg(X86Register.Rdx, 4), Imm(count)));
        }

        private void EmitWideIntegerMultiply(LirInstruction instruction)
        {
            StoreWideIntegerOperandToTemp(instruction.Operands[0], 0, instruction);
            StoreWideIntegerOperandToTemp(instruction.Operands[1], 1, instruction);
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 4), WideTempMemory(0, 0)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rcx, 4), WideTempMemory(1, 0)));
            Emit(X86Instruction.Unary(X86InstrKind.Mul, Reg(X86Register.Rcx, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rcx, 4), WideTempMemory(0, 0)));
            Emit(X86Instruction.Binary(X86InstrKind.Imul, Reg(X86Register.Rcx, 4), WideTempMemory(1, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rdx, 4), Reg(X86Register.Rcx, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rcx, 4), WideTempMemory(0, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Imul, Reg(X86Register.Rcx, 4), WideTempMemory(1, 0)));
            Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rdx, 4), Reg(X86Register.Rcx, 4)));
            StoreWideIntegerResult(instruction.Result!, X86Register.Rax, X86Register.Rdx);
        }

        private void EmitWideIntegerDivide(LirInstruction instruction, bool wantRemainder)
        {
            StoreWideIntegerOperandToTemp(instruction.Operands[0], 0, instruction);
            StoreWideIntegerOperandToTemp(instruction.Operands[1], 1, instruction);
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 4), WideTempMemory(1, 0)));
            Emit(X86Instruction.Binary(X86InstrKind.Or, Reg(X86Register.Rax, 4), WideTempMemory(1, 4)));
            var divisorReady = _owner.CreateLocalLabel(_functionLabel + "_i64_div_ready");
            var loop = _owner.CreateLocalLabel(_functionLabel + "_i64_div_loop");
            var subtract = _owner.CreateLocalLabel(_functionLabel + "_i64_div_subtract");
            var skipSubtract = _owner.CreateLocalLabel(_functionLabel + "_i64_div_skip");
            var done = _owner.CreateLocalLabel(_functionLabel + "_i64_div_done");
            Emit(X86Instruction.ConditionalBranch(X86Condition.Ne, X86Operand.SymbolOperand(divisorReady, 4, X86ObjectRelocationKind.Relative32)));
            Emit(new X86Instruction(X86InstrKind.Ud2));
            ZeroWideIntegerResult(instruction.Result!);
            Emit(X86Instruction.Branch(X86InstrKind.Jmp, X86Operand.SymbolOperand(done, 4, X86ObjectRelocationKind.Relative32)));
            _owner.DefineLabel(divisorReady);

            ZeroWideIntegerTemp(2);
            ZeroWideIntegerTemp(3);
            if (IsSignedIntegerType(instruction.Operands[0].Type))
            {
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 4), WideTempMemory(0, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Sar, Reg(X86Register.Rax, 4), Imm(31)));
                Emit(X86Instruction.Binary(X86InstrKind.And, Reg(X86Register.Rax, 4), Imm(1)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, WideTempMemory(3, 0), Reg(X86Register.Rax, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rdx, 4), WideTempMemory(1, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Sar, Reg(X86Register.Rdx, 4), Imm(31)));
                Emit(X86Instruction.Binary(X86InstrKind.And, Reg(X86Register.Rdx, 4), Imm(1)));
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rdx, 4), Reg(X86Register.Rax, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, WideTempMemory(3, 4), Reg(X86Register.Rdx, 4)));
                EmitAbsoluteWideIntegerTemp(0);
                EmitAbsoluteWideIntegerTemp(1);
            }

            // A divisor that fits a word takes two divs of edx:eax, the high quotient word first
            var wideDivisor = _owner.CreateLocalLabel(_functionLabel + "_i64_div_wide");
            var divided = _owner.CreateLocalLabel(_functionLabel + "_i64_div_divided");
            Emit(X86Instruction.Binary(X86InstrKind.Cmp, WideTempMemory(1, 4), Imm(0)));
            Emit(X86Instruction.ConditionalBranch(X86Condition.Ne, X86Operand.SymbolOperand(wideDivisor, 4, X86ObjectRelocationKind.Relative32)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rcx, 4), WideTempMemory(1, 0)));
            Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rdx, 4), Reg(X86Register.Rdx, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 4), WideTempMemory(0, 4)));
            Emit(X86Instruction.Unary(X86InstrKind.Div, Reg(X86Register.Rcx, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, WideTempMemory(0, 4), Reg(X86Register.Rax, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 4), WideTempMemory(0, 0)));
            Emit(X86Instruction.Unary(X86InstrKind.Div, Reg(X86Register.Rcx, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, WideTempMemory(0, 0), Reg(X86Register.Rax, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, WideTempMemory(2, 0), Reg(X86Register.Rdx, 4)));
            Emit(X86Instruction.Branch(X86InstrKind.Jmp, X86Operand.SymbolOperand(divided, 4, X86ObjectRelocationKind.Relative32)));

            _owner.DefineLabel(wideDivisor);
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rcx, 4), Imm(64)));
            _owner.DefineLabel(loop);
            LoadWideIntegerTemp(0, X86Register.Rax, X86Register.Rdx);
            Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Adc, Reg(X86Register.Rdx, 4), Reg(X86Register.Rdx, 4)));
            StoreWideIntegerTemp(0, X86Register.Rax, X86Register.Rdx);
            LoadWideIntegerTemp(2, X86Register.Rax, X86Register.Rdx);
            Emit(X86Instruction.Binary(X86InstrKind.Adc, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Adc, Reg(X86Register.Rdx, 4), Reg(X86Register.Rdx, 4)));
            StoreWideIntegerTemp(2, X86Register.Rax, X86Register.Rdx);

            Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.Rdx, 4), WideTempMemory(1, 4)));
            Emit(X86Instruction.ConditionalBranch(X86Condition.A, X86Operand.SymbolOperand(subtract, 4, X86ObjectRelocationKind.Relative32)));
            Emit(X86Instruction.ConditionalBranch(X86Condition.B, X86Operand.SymbolOperand(skipSubtract, 4, X86ObjectRelocationKind.Relative32)));
            Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.Rax, 4), WideTempMemory(1, 0)));
            Emit(X86Instruction.ConditionalBranch(X86Condition.B, X86Operand.SymbolOperand(skipSubtract, 4, X86ObjectRelocationKind.Relative32)));

            _owner.DefineLabel(subtract);
            Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(X86Register.Rax, 4), WideTempMemory(1, 0)));
            Emit(X86Instruction.Binary(X86InstrKind.Sbb, Reg(X86Register.Rdx, 4), WideTempMemory(1, 4)));
            StoreWideIntegerTemp(2, X86Register.Rax, X86Register.Rdx);
            Emit(X86Instruction.Binary(X86InstrKind.Or, WideTempMemory(0, 0), Imm(1)));

            _owner.DefineLabel(skipSubtract);
            Emit(X86Instruction.Unary(X86InstrKind.Dec, Reg(X86Register.Rcx, 4)));
            Emit(X86Instruction.ConditionalBranch(X86Condition.Ne, X86Operand.SymbolOperand(loop, 4, X86ObjectRelocationKind.Relative32)));

            _owner.DefineLabel(divided);
            if (wantRemainder)
            {
                LoadWideIntegerTemp(2, X86Register.Rax, X86Register.Rdx);
                StoreWideIntegerResult(instruction.Result!, X86Register.Rax, X86Register.Rdx);
                if (IsSignedIntegerType(instruction.Operands[0].Type))
                    EmitConditionalNegateWideResult(instruction.Result!, WideTempMemory(3, 0));
            }
            else
            {
                LoadWideIntegerTemp(0, X86Register.Rax, X86Register.Rdx);
                StoreWideIntegerResult(instruction.Result!, X86Register.Rax, X86Register.Rdx);
                if (IsSignedIntegerType(instruction.Operands[0].Type))
                    EmitConditionalNegateWideResult(instruction.Result!, WideTempMemory(3, 4));
            }

            _owner.DefineLabel(done);
        }

        private void EmitWideIntegerComparison(LirInstruction instruction)
        {
            StoreWideIntegerOperandToTemp(instruction.Operands[1], 0, instruction);
            LoadWideIntegerOperand(instruction.Operands[0], X86Register.Rax, X86Register.Rdx, instruction);

            if (instruction.Operator is "==" or "!=")
            {
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rax, 4), WideTempMemory(0, 0)));
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rdx, 4), WideTempMemory(0, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Or, Reg(X86Register.Rax, 4), Reg(X86Register.Rdx, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 4)));
                Emit(X86Instruction.Setcc(instruction.Operator == "==" ? X86Condition.E : X86Condition.Ne, Reg(X86Register.Rax, 1)));
                Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 1)));
                StoreWideComparisonResult(instruction.Result!, X86Register.Rax);
                return;
            }

            var trueLabel = _owner.CreateLocalLabel(_functionLabel + "_i64_cmp_true");
            var falseLabel = _owner.CreateLocalLabel(_functionLabel + "_i64_cmp_false");
            var doneLabel = _owner.CreateLocalLabel(_functionLabel + "_i64_cmp_done");
            var signed = IsSignedIntegerType(instruction.Operands[0].Type);
            Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.Rdx, 4), WideTempMemory(0, 4)));

            var highTrue = instruction.Operator switch
            {
                "<" or "<=" => signed ? X86Condition.L : X86Condition.B,
                ">" or ">=" => signed ? X86Condition.G : X86Condition.A,
                _ => X86Condition.E,
            };
            var highFalse = instruction.Operator switch
            {
                "<" or "<=" => signed ? X86Condition.G : X86Condition.A,
                ">" or ">=" => signed ? X86Condition.L : X86Condition.B,
                _ => X86Condition.E,
            };
            Emit(X86Instruction.ConditionalBranch(highTrue, X86Operand.SymbolOperand(trueLabel, 4, X86ObjectRelocationKind.Relative32)));
            Emit(X86Instruction.ConditionalBranch(highFalse, X86Operand.SymbolOperand(falseLabel, 4, X86ObjectRelocationKind.Relative32)));
            Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.Rax, 4), WideTempMemory(0, 0)));
            var lowCondition = instruction.Operator switch
            {
                "<" => X86Condition.B,
                "<=" => X86Condition.Be,
                ">" => X86Condition.A,
                ">=" => X86Condition.Ae,
                _ => X86Condition.E,
            };
            Emit(X86Instruction.ConditionalBranch(lowCondition, X86Operand.SymbolOperand(trueLabel, 4, X86ObjectRelocationKind.Relative32)));
            Emit(X86Instruction.Branch(X86InstrKind.Jmp, X86Operand.SymbolOperand(falseLabel, 4, X86ObjectRelocationKind.Relative32)));

            _owner.DefineLabel(trueLabel);
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 4), Imm(1)));
            Emit(X86Instruction.Branch(X86InstrKind.Jmp, X86Operand.SymbolOperand(doneLabel, 4, X86ObjectRelocationKind.Relative32)));
            _owner.DefineLabel(falseLabel);
            Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 4)));
            _owner.DefineLabel(doneLabel);
            StoreWideComparisonResult(instruction.Result!, X86Register.Rax);
        }

        private void LoadWideIntegerOperand(LirOperand operand, X86Register low, X86Register high, LirInstruction instruction)
        {
            if (!IsX86WideInteger(operand.Type))
            {
                LoadOperandInto(operand, low, instruction, 4);
                if (IsSignedIntegerType(operand.Type))
                {
                    MoveRegister(high, low, 4);
                    Emit(X86Instruction.Binary(X86InstrKind.Sar, Reg(high, 4), Imm(31)));
                }
                else
                {
                    Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(high, 4), Reg(high, 4)));
                }
                return;
            }

            if (operand.Kind == LirOperandKind.Immediate)
            {
                var value = unchecked((ulong)ConvertIntegerConstant(operand.Immediate));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(low, 4), Imm(unchecked((int)value))));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(high, 4), Imm(unchecked((int)(value >> 32)))));
                return;
            }

            if (operand.Kind is LirOperandKind.Undefined or LirOperandKind.Void or LirOperandKind.None)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(low, 4), Reg(low, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(high, 4), Reg(high, 4)));
                return;
            }

            if (operand.Kind == LirOperandKind.Register && operand.Register is not null)
            {
                var allocation = _allocation[operand.Register];
                if (!allocation.IsSpilled)
                    throw Unsupported(instruction, "64-bit integer virtual register must be stack-backed on x86.");
                EmitLoadFromStack(low, allocation.StackOffset, 4, false);
                EmitLoadFromStack(high, allocation.StackOffset + 4, 4, false);
                return;
            }

            if (operand.Kind == LirOperandKind.StackSlot && operand.StackSlot is not null)
            {
                var offset = _allocation.Frame.StackSlotOffsets[operand.StackSlot];
                EmitLoadFromStack(low, offset, 4, false);
                EmitLoadFromStack(high, offset + 4, 4, false);
                return;
            }

            var address = MaterializeScalarStorageAddress(operand, X86Register.Rcx, instruction);
            EmitLoadFromMemory(low, Mem(address, 0, 4), false);
            EmitLoadFromMemory(high, Mem(address, 4, 4), false);
        }

        private void LoadWideIntegerLowWord(LirOperand operand, X86Register destination, LirInstruction instruction)
        {
            if (!IsX86WideInteger(operand.Type))
            {
                LoadOperandInto(operand, destination, instruction, 4);
                return;
            }

            if (operand.Kind == LirOperandKind.Immediate)
            {
                var value = unchecked((ulong)ConvertIntegerConstant(operand.Immediate));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(destination, 4), Imm(unchecked((int)value))));
                return;
            }

            if (operand.Kind is LirOperandKind.Undefined or LirOperandKind.Void or LirOperandKind.None)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(destination, 4), Reg(destination, 4)));
                return;
            }

            if (operand.Kind == LirOperandKind.Register && operand.Register is not null)
            {
                var allocation = _allocation[operand.Register];
                if (!allocation.IsSpilled)
                    throw Unsupported(instruction, "64-bit integer virtual register must be stack-backed on x86.");
                EmitLoadFromStack(destination, allocation.StackOffset, 4, false);
                return;
            }

            if (operand.Kind == LirOperandKind.StackSlot && operand.StackSlot is not null)
            {
                EmitLoadFromStack(destination, _allocation.Frame.StackSlotOffsets[operand.StackSlot], 4, false);
                return;
            }

            var addressScratch = destination == X86Register.Rax ? X86Register.Rdx : X86Register.Rax;
            var address = MaterializeScalarStorageAddress(operand, addressScratch, instruction);
            EmitLoadFromMemory(destination, Mem(address, 0, 4), false);
        }

        private void StoreWideIntegerOperandToTemp(LirOperand operand, int index, LirInstruction instruction)
        {
            LoadWideIntegerOperand(operand, X86Register.Rax, X86Register.Rdx, instruction);
            StoreWideIntegerTemp(index, X86Register.Rax, X86Register.Rdx);
        }

        private void LoadWideIntegerTemp(int index, X86Register low, X86Register high)
        {
            EmitLoadFromMemory(low, WideTempMemory(index, 0), false);
            EmitLoadFromMemory(high, WideTempMemory(index, 4), false);
        }

        private void StoreWideIntegerTemp(int index, X86Register low, X86Register high)
        {
            Emit(X86Instruction.Binary(X86InstrKind.Mov, WideTempMemory(index, 0), Reg(low, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, WideTempMemory(index, 4), Reg(high, 4)));
        }

        private void ZeroWideIntegerTemp(int index)
        {
            Emit(X86Instruction.Binary(X86InstrKind.Mov, WideTempMemory(index, 0), Imm(0)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, WideTempMemory(index, 4), Imm(0)));
        }

        private X86Operand WideTempMemory(int index, int offset)
            => Mem(FrameBase, checked(_allocation.Frame.FloatingImmediateTempOffset + index * 8 + offset), 4);

        private X86Operand WideResultMemory(LirVirtualRegister result, int offset)
        {
            var allocation = _allocation[result];
            if (!allocation.IsSpilled)
                throw new NotSupportedException("64-bit integer result must be stack-backed on x86.");
            return Mem(FrameBase, checked(allocation.StackOffset + offset), 4);
        }

        private void LoadWideIntegerResult(LirVirtualRegister result, X86Register low, X86Register high)
        {
            EmitLoadFromMemory(low, WideResultMemory(result, 0), false);
            EmitLoadFromMemory(high, WideResultMemory(result, 4), false);
        }

        private void StoreWideIntegerResult(LirVirtualRegister result, X86Register low, X86Register high)
        {
            Emit(X86Instruction.Binary(X86InstrKind.Mov, WideResultMemory(result, 0), Reg(low, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, WideResultMemory(result, 4), Reg(high, 4)));
        }

        private void ZeroWideIntegerResult(LirVirtualRegister result)
        {
            Emit(X86Instruction.Binary(X86InstrKind.Mov, WideResultMemory(result, 0), Imm(0)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, WideResultMemory(result, 4), Imm(0)));
        }

        private void EmitAbsoluteWideIntegerTemp(int index)
        {
            var done = _owner.CreateLocalLabel(_functionLabel + "_i64_abs_done");
            LoadWideIntegerTemp(index, X86Register.Rax, X86Register.Rdx);
            Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(X86Register.Rdx, 4), Reg(X86Register.Rdx, 4)));
            Emit(X86Instruction.ConditionalBranch(X86Condition.Ns, X86Operand.SymbolOperand(done, 4, X86ObjectRelocationKind.Relative32)));
            Emit(X86Instruction.Unary(X86InstrKind.Not, Reg(X86Register.Rax, 4)));
            Emit(X86Instruction.Unary(X86InstrKind.Not, Reg(X86Register.Rdx, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rax, 4), Imm(1)));
            Emit(X86Instruction.Binary(X86InstrKind.Adc, Reg(X86Register.Rdx, 4), Imm(0)));
            StoreWideIntegerTemp(index, X86Register.Rax, X86Register.Rdx);
            _owner.DefineLabel(done);
        }

        private void EmitConditionalNegateWideResult(LirVirtualRegister result, X86Operand condition)
        {
            var done = _owner.CreateLocalLabel(_functionLabel + "_i64_neg_done");
            Emit(X86Instruction.Binary(X86InstrKind.Cmp, condition, Imm(0)));
            Emit(X86Instruction.ConditionalBranch(X86Condition.E, X86Operand.SymbolOperand(done, 4, X86ObjectRelocationKind.Relative32)));
            LoadWideIntegerResult(result, X86Register.Rax, X86Register.Rdx);
            Emit(X86Instruction.Unary(X86InstrKind.Not, Reg(X86Register.Rax, 4)));
            Emit(X86Instruction.Unary(X86InstrKind.Not, Reg(X86Register.Rdx, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(X86Register.Rax, 4), Imm(1)));
            Emit(X86Instruction.Binary(X86InstrKind.Adc, Reg(X86Register.Rdx, 4), Imm(0)));
            StoreWideIntegerResult(result, X86Register.Rax, X86Register.Rdx);
            _owner.DefineLabel(done);
        }

        private void StoreWideComparisonResult(LirVirtualRegister result, X86Register source)
        {
            var destination = GetWritableRegister(result, source);
            MoveRegister(destination, source, RegisterSize(result.Type));
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private bool IsX86WideInteger(QualifiedType type)
            => IsWideInteger(_owner._target, type);

        private void EmitBinary(LirInstruction instruction)
        {
            if (instruction.Result is null || instruction.Operands.Length != 2)
                throw Unsupported(instruction, "Binary instruction expects two operands and result.");
            if (IsFloatType(instruction.Result.Type) || IsFloatType(instruction.Operands[0].Type) || IsFloatType(instruction.Operands[1].Type))
            {
                EmitFloatingBinary(instruction);
                return;
            }
            if (TryEmitSoftwareIntegerBinary(instruction))
                return;
            if (RequiresBlockCopyStorage(instruction.Result.Type))
                throw Unsupported(instruction, "Wide scalar or aggregate binary emission is not supported by X86CodeGenerator.");
            if (_foldableMasks.Remove(instruction, out (LirInstruction Consumer, bool ZeroFlagOnly) fold))
            {
                EmitMaskTest(instruction, fold.Consumer, fold.ZeroFlagOnly);
                return;
            }

            var left = instruction.Operands[0];
            var right = instruction.Operands[1];
            var size = RegisterSize(instruction.Result.Type);
            if (_readModifyWrites.TryGetValue(instruction, out var store) && TryEmitReadModifyWrite(instruction, store, size))
                return;
            if (IsPendingFoldedLoad(left) && !IsPendingFoldedLoad(right) && IsCommutativeInteger(instruction, left, right, size))
                (left, right) = (right, left);
            var destination = GetWritableRegister(instruction.Result, Scratch0);

            // Every sequence below writes the destination from the left operand before reading the
            // right one, and the result may have been given the register the right operand lives in
            var rightIsFoldedLoad = TryReadFoldedLoad(right, size, out var rightMemory);
            var conflicts = rightIsFoldedLoad
                ? OperandUsesRegister(rightMemory, destination)
                : OccupiesRegister(right, destination);

            if (!rightIsFoldedLoad && TryEmitLeaBinary(instruction, left, right, destination, size))
            {
                StoreWritableRegisterIfSpilled(instruction.Result, destination);
                return;
            }

            // A commutative operator can read the destination's occupant as its second source
            if (conflicts && !rightIsFoldedLoad && IsCommutativeInteger(instruction, left, right, size))
            {
                (left, right) = (right, left);
                conflicts = false;
            }

            var dst = conflicts ? Scratch0 : destination;

            switch (instruction.Operator)
            {
                case "+":
                    LoadOperandInto(left, dst, instruction, size);
                    if (IsPointerLike(left.Type) && IsIntegerLike(right.Type))
                        EmitScaledAdd(dst, right, PointerScale(left.Type), instruction, size);
                    else if (IsIntegerLike(left.Type) && IsPointerLike(right.Type))
                    {
                        EmitScaledAdd(dst, right, 1, instruction, size);
                        if (PointerScale(right.Type) != 1)
                            throw Unsupported(instruction, "Integer plus pointer with scaled integer lhs is not represented by this LIR shape.");
                    }
                    else
                        Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(dst, size), LoadOperandForIntegerOperation(right, Scratch1, instruction, size)));
                    break;
                case "-":
                    LoadOperandInto(left, dst, instruction, size);
                    EmitScaledSub(dst, right, IsPointerLike(left.Type) && IsIntegerLike(right.Type) ? PointerScale(left.Type) : 1, instruction, size);
                    // Subtracting two pointers leaves a byte count that still has to become an element count
                    if (IsPointerLike(left.Type) && IsPointerLike(right.Type))
                        EmitExactDivide(dst, PointerScale(left.Type), size);
                    break;
                case "&":
                    if (!TryEmitWideBitMask(left, right, dst, instruction, size))
                        EmitCommutativeBinary(X86InstrKind.And, left, right, dst, instruction, size);
                    break;
                case "|":
                    EmitCommutativeBinary(X86InstrKind.Or, left, right, dst, instruction, size);
                    break;
                case "^":
                    EmitCommutativeBinary(X86InstrKind.Xor, left, right, dst, instruction, size);
                    break;
                case "*":
                    if (size == 1)
                    {
                        // x86 has no 8-bit two-operand imul; a 32-bit product has the same low byte
                        LoadOperandInto(left, dst, instruction, size);
                        X86Operand narrow = LoadOperandForRead(right, Scratch1, instruction, size);
                        if (narrow.Kind != X86OperandKind.Register) { MoveIntoRegister(Scratch1, narrow, size); narrow = Reg(Scratch1, size); }
                        Emit(X86Instruction.Binary(X86InstrKind.Imul, Reg(dst, 4), Reg(narrow.Register, 4)));
                        break;
                    }
                    if (left.Kind != LirOperandKind.Immediate && right.Kind == LirOperandKind.Immediate && right.Immediate is not string &&
                        FitsSignedInt32(ConvertIntegerConstant(right.Immediate)))
                    {
                        Emit(X86Instruction.Ternary(X86InstrKind.Imul, Reg(dst, size), LoadOperandForIntegerOperation(left, dst, instruction, size),
                            Imm(ConvertIntegerConstant(right.Immediate))));
                        break;
                    }
                    LoadOperandInto(left, dst, instruction, size);
                    var multiplier = LoadOperandForRead(right, Scratch1, instruction, size);
                    if (multiplier.Kind == X86OperandKind.Immediate && FitsSignedInt32(multiplier.Immediate))
                        Emit(X86Instruction.Ternary(X86InstrKind.Imul, Reg(dst, size), Reg(dst, size), multiplier));
                    else
                    {
                        if (multiplier.Kind == X86OperandKind.Immediate || multiplier.Kind == X86OperandKind.Symbol)
                        {
                            MoveIntoRegister(Scratch1, multiplier, size);
                            multiplier = Reg(Scratch1, size);
                        }
                        Emit(X86Instruction.Binary(X86InstrKind.Imul, Reg(dst, size), multiplier));
                    }
                    break;
                case "/":
                case "%":
                    EmitDivide(instruction, signed: IsSignedIntegerType(left.Type), wantRemainder: instruction.Operator == "%");
                    return;
                case "h*":
                    EmitWideningMultiply(instruction, signed: IsSignedIntegerType(left.Type), size);
                    return;
                case "<<":
                    EmitShift(instruction, X86InstrKind.Shl);
                    return;
                case ">>":
                    EmitShift(instruction, IsSignedIntegerType(left.Type) ? X86InstrKind.Sar : X86InstrKind.Shr);
                    return;
                case "rotl":
                    EmitShift(instruction, X86InstrKind.Rol);
                    return;
                case "rotr":
                    EmitShift(instruction, X86InstrKind.Ror);
                    return;
                case "==":
                case "!=":
                case "<":
                case "<=":
                case ">":
                case ">=":
                    EmitComparison(instruction);
                    return;
                default:
                    throw Unsupported(instruction, $"Unsupported binary operator '{instruction.Operator}'.");
            }

            MoveRegister(destination, dst, size);
            StoreWritableRegisterIfSpilled(instruction.Result, destination);
        }

        private bool TryEmitReadModifyWrite(LirInstruction binary, LirInstruction store, int size)
        {
            var loadIsLeft = IsPendingFoldedLoad(binary.Operands[0]);
            if (!TryReadFoldedLoad(binary.Operands[loadIsLeft ? 0 : 1], size, out var memory))
                return false;

            var source = LoadOperandForRead(binary.Operands[loadIsLeft ? 1 : 0], Scratch0, binary, size);
            if (source.Kind == X86OperandKind.Memory)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(Scratch0, size), source));
                source = Reg(Scratch0, size);
            }
            var opcode = binary.Operator switch
            {
                "+" => X86InstrKind.Add,
                "-" => X86InstrKind.Sub,
                "&" => X86InstrKind.And,
                "|" => X86InstrKind.Or,
                _ => X86InstrKind.Xor,
            };
            Emit(X86Instruction.Binary(opcode, memory, source));
            _foldedStores.Add(store);
            return true;
        }

        private bool IsPendingFoldedLoad(LirOperand operand)
            => operand.Kind == LirOperandKind.Register && operand.Register is not null &&
               (_foldableLoads.ContainsKey(operand.Register) || _foldedAddresses.ContainsKey(operand.Register));

        private bool OccupiesRegister(LirOperand operand, X86Register register)
        {
            if (operand.Kind != LirOperandKind.Register || operand.Register is null)
                return false;

            var allocation = _allocation[operand.Register];
            return !allocation.IsSpilled &&
                ToX86Register(allocation.PhysicalRegister, _owner._machineTarget) == register;
        }

        private void EmitCommutativeBinary(X86InstrKind opcode, LirOperand left, LirOperand right, X86Register dst, LirInstruction instruction, int size)
        {
            LoadOperandInto(left, dst, instruction, size);
            Emit(X86Instruction.Binary(opcode, Reg(dst, size), LoadOperandForIntegerOperation(right, Scratch1, instruction, size)));
        }

        // The second operand is read at the operation's width, so neither side may need widening
        private bool IsCommutativeInteger(LirInstruction instruction, LirOperand left, LirOperand right, int size)
        {
            if (instruction.Operator is not ("+" or "*" or "&" or "|" or "^"))
                return false;
            if (instruction.Operator is "+" or "*" && (IsPointerLike(left.Type) || IsPointerLike(right.Type)))
                return false;
            return HasExactRegisterWidth(left, size) && HasExactRegisterWidth(right, size);
        }

        private bool HasExactRegisterWidth(LirOperand operand, int size)
            => operand.Kind == LirOperandKind.Register &&
                operand.Register is not null &&
                RegisterSize(operand.Register.Type) == size;

        /// <summary>Emits the operation as an address computation, which needs no move ahead of it</summary>
        private bool TryEmitLeaBinary(LirInstruction instruction, LirOperand left, LirOperand right, X86Register destination, int size)
        {
            if (size is not (4 or 8) || instruction.Operator is not ("+" or "-" or "*" or "<<"))
                return false;
            if (!TryGetLeaRegister(left, size, out var baseRegister) || baseRegister == destination && instruction.Operator != "*")
                return false;

            if (instruction.Operator == "<<")
            {
                if (right.Kind != LirOperandKind.Immediate || right.Immediate is string)
                    return false;
                return ConvertIntegerConstant(right.Immediate) switch
                {
                    1 => EmitLea(destination, baseRegister, baseRegister, 1, 0, size),
                    2 => EmitLea(destination, X86Register.Invalid, baseRegister, 4, 0, size),
                    3 => EmitLea(destination, X86Register.Invalid, baseRegister, 8, 0, size),
                    _ => false,
                };
            }

            if (instruction.Operator == "*")
            {
                if (!LirStrengthReduction.TryGetConstantFactor(instruction, _owner._target, out var factor))
                    return false;
                return factor switch
                {
                    3 => EmitLea(destination, baseRegister, baseRegister, 2, 0, size),
                    5 => EmitLea(destination, baseRegister, baseRegister, 4, 0, size),
                    9 => EmitLea(destination, baseRegister, baseRegister, 8, 0, size),
                    _ => false,
                };
            }

            var scale = IsPointerLike(left.Type) && IsIntegerLike(right.Type) ? PointerScale(left.Type) : 1;
            if (instruction.Operator == "-")
            {
                return TryGetLeaDisplacement(right, size, -scale, out var subtracted) &&
                    EmitLea(destination, baseRegister, X86Register.Invalid, 1, subtracted, size);
            }

            // Integer plus pointer keeps the pointer unscaled, which the lowering below relies on
            if (IsIntegerLike(left.Type) && IsPointerLike(right.Type) && PointerScale(right.Type) != 1)
                return false;
            if (TryGetLeaDisplacement(right, size, scale, out var displacement))
                return EmitLea(destination, baseRegister, X86Register.Invalid, 1, displacement, size);
            return scale is 1 or 2 or 4 or 8 &&
                TryGetLeaRegister(right, size, out var indexRegister) &&
                EmitLea(destination, baseRegister, indexRegister, scale, 0, size);
        }

        private bool EmitLea(X86Register destination, X86Register baseRegister, X86Register indexRegister, int scale, long displacement, int size)
        {
            if (indexRegister == X86Register.Rsp)
                return false;
            Emit(X86Instruction.Binary(
                X86InstrKind.Lea,
                Reg(destination, size),
                X86Operand.Memory(baseRegister, displacement, size, indexRegister, scale)));
            return true;
        }

        // An address form has nowhere to widen or narrow a source it is handed
        private bool TryGetLeaRegister(LirOperand operand, int size, out X86Register register)
        {
            register = X86Register.Invalid;
            if (!HasExactRegisterWidth(operand, size))
                return false;
            if (_foldableLoads.ContainsKey(operand.Register!) || _foldedAddresses.ContainsKey(operand.Register!))
                return false;
            X86Operand allocated = GetRegisterReadOperand(operand.Register!, X86Register.Invalid, size);
            if (allocated.Kind != X86OperandKind.Register)
                return false;

            register = allocated.Register;
            return register != X86Register.Rsp && register != X86Register.Rip;
        }

        private bool TryGetLeaDisplacement(LirOperand operand, int size, int scale, out long displacement)
        {
            displacement = 0;
            if (operand.Kind != LirOperandKind.Immediate || operand.Immediate is string || IsFloatType(operand.Type))
                return false;

            var value = ConvertIntegerConstant(operand.Immediate);
            // The displacement carries the same 32 bits the immediate form of the operation would
            if (size == 4)
            {
                displacement = unchecked((int)value * scale);
                return true;
            }

            if (!FitsSignedInt32(value))
                return false;
            displacement = value * scale;
            return FitsSignedInt32(displacement);
        }

        // idiv needs the accumulator and the counter, which a subtract never reserved
        private void EmitExactDivide(X86Register dst, int divisor, int size)
        {
            if (divisor <= 1)
                return;

            LirStrengthReduction.GetExactDivisorFactors(divisor, size * 8, out var shift, out var inverse);
            if (shift != 0)
                Emit(X86Instruction.Binary(X86InstrKind.Sar, Reg(dst, size), Imm(shift)));
            if (inverse == 1)
                return;

            if (FitsSignedInt32(inverse))
            {
                Emit(X86Instruction.Ternary(X86InstrKind.Imul, Reg(dst, size), Reg(dst, size), Imm(inverse)));
                return;
            }

            MoveIntoRegister(Scratch1, Imm(inverse), size);
            Emit(X86Instruction.Binary(X86InstrKind.Imul, Reg(dst, size), Reg(Scratch1, size)));
        }

        private void EmitScaledAdd(X86Register dst, LirOperand right, int scale, LirInstruction instruction, int size)
        {
            if (scale == 1)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(dst, size), LoadUnscaledIndex(right, instruction, size)));
                return;
            }

            if (TryGetLeaDisplacement(right, size, scale, out var displacement))
            {
                Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(dst, size), Imm(displacement)));
                return;
            }

            LoadScaledIndex(right, scale, instruction, size);
            Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(dst, size), Reg(Scratch1, size)));
        }

        private void EmitScaledSub(X86Register dst, LirOperand right, int scale, LirInstruction instruction, int size)
        {
            if (scale == 1)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(dst, size), LoadUnscaledIndex(right, instruction, size)));
                return;
            }

            if (TryGetLeaDisplacement(right, size, scale, out var displacement))
            {
                Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(dst, size), Imm(displacement)));
                return;
            }

            LoadScaledIndex(right, scale, instruction, size);
            Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(dst, size), Reg(Scratch1, size)));
        }

        private X86Operand LoadUnscaledIndex(LirOperand index, LirInstruction instruction, int size)
        {
            if (index.Kind != LirOperandKind.Register || index.Register is null || RegisterSize(index.Register.Type) >= size)
                return LoadOperandForIntegerOperation(index, Scratch1, instruction, size);
            X86Operand narrow = GetRegisterReadOperand(index.Register, X86Register.Invalid, RegisterSize(index.Register.Type));
            if (IsAlreadyWidened(narrow, index.Type, size))
                return Reg(narrow.Register, size);
            LoadOperandInto(index, Scratch1, instruction, size);
            return Reg(Scratch1, size);
        }

        private void LoadScaledIndex(LirOperand index, int scale, LirInstruction instruction, int size)
        {
            X86Operand source;
            if (HasExactRegisterWidth(index, size))
                source = LoadOperandForRead(index, Scratch1, instruction, size);
            else
            {
                LoadOperandInto(index, Scratch1, instruction, size);
                source = Reg(Scratch1, size);
            }
            Emit(X86Instruction.Ternary(X86InstrKind.Imul, Reg(Scratch1, size), source, Imm(scale)));
        }

        // A quotient and a remainder, or both halves of a product, over the same operands are one instruction
        private void FindDivRemPairs()
        {
            _divRemPartners.Clear();
            _fusedDivRem.Clear();
            foreach (var block in _function.Blocks)
            {
                var instructions = block.Instructions;
                for (var i = 0; i + 1 < instructions.Length; i++)
                {
                    var first = instructions[i];
                    var second = instructions[i + 1];
                    if (!LirStrengthReduction.IsDivideRemainderPair(first, second) && !LirStrengthReduction.IsWideningMultiplyPair(first, second))
                        continue;
                    if (IsX86WideInteger(first.Result!.Type) || IsX86WideInteger(second.Result!.Type))
                        continue;
                    _divRemPartners.Add(first, second);
                    _fusedDivRem.Add(second);
                    i++;
                }
            }
        }

        private void EmitDivide(LirInstruction instruction, bool signed, bool wantRemainder)
        {
            _divRemPartners.TryGetValue(instruction, out var partner);
            if (TryEmitDivideByMagic(instruction, signed, wantRemainder, partner))
                return;

            var size = RegisterSize(instruction.Operands[0].Type);
            LoadOperandInto(instruction.Operands[0], X86Register.Rax, instruction, size);
            var divisor = LoadOperandForRead(instruction.Operands[1], X86Register.Rcx, instruction, size);
            if (divisor.Kind == X86OperandKind.Immediate || divisor.Kind == X86OperandKind.Symbol)
            {
                MoveIntoRegister(X86Register.Rcx, divisor, size);
                divisor = Reg(X86Register.Rcx, size);
            }

            if (signed)
            {
                if (size == 8)
                    Emit(new X86Instruction(X86InstrKind.Cqo));
                else
                    Emit(new X86Instruction(X86InstrKind.Cdq));
                Emit(X86Instruction.Unary(X86InstrKind.Idiv, divisor));
            }
            else
            {
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rdx, size), Reg(X86Register.Rdx, size)));
                Emit(X86Instruction.Unary(X86InstrKind.Div, divisor));
            }

            // idiv names the quotient and the remainder at once, so a paired neighbour is already answered
            StoreDivideResults(
                instruction,
                wantRemainder ? X86Register.Rdx : X86Register.Rax,
                partner,
                wantRemainder ? X86Register.Rax : X86Register.Rdx,
                X86Register.Rcx,
                size);
        }

        private void EmitWideningMultiply(LirInstruction instruction, bool signed, int size)
        {
            _divRemPartners.TryGetValue(instruction, out LirInstruction? partner);
            LoadOperandInto(instruction.Operands[0], X86Register.Rax, instruction, size);
            X86Operand multiplier = LoadOperandForRead(instruction.Operands[1], Scratch1, instruction, size);
            Emit(X86Instruction.Unary(signed ? X86InstrKind.Imul : X86InstrKind.Mul, multiplier));
            StoreDivideResults(instruction, X86Register.Rdx, partner, X86Register.Rax, Scratch1, size);
        }

        // Either destination may be the register the other value sits in, so a spilled value is stored before the next move
        private void StoreDivideResults(
            LirInstruction first,
            X86Register firstSource,
            LirInstruction? second,
            X86Register secondSource,
            X86Register spare,
            int size)
        {
            var firstDestination = GetWritableRegister(first.Result!, firstSource);
            if (second is null)
            {
                MoveRegister(firstDestination, firstSource, size);
                StoreWritableRegisterIfSpilled(first.Result!, firstDestination);
                return;
            }

            var secondDestination = GetWritableRegister(second.Result!, secondSource);
            // The allocator gives both results one register only when the first is unused
            if (firstDestination == secondDestination && !_allocation[first.Result!].IsSpilled && !_allocation[second.Result!].IsSpilled)
            {
                MoveRegister(secondDestination, secondSource, size);
                return;
            }
            if (firstDestination == secondSource && secondDestination == firstSource)
            {
                MoveRegister(spare, firstSource, size);
                MoveRegister(secondDestination, secondSource, size);
                MoveRegister(firstDestination, spare, size);
            }
            else if (firstDestination == secondSource)
            {
                MoveRegister(secondDestination, secondSource, size);
                StoreWritableRegisterIfSpilled(second.Result!, secondDestination);
                MoveRegister(firstDestination, firstSource, size);
            }
            else
            {
                MoveRegister(firstDestination, firstSource, size);
                StoreWritableRegisterIfSpilled(first.Result!, firstDestination);
                MoveRegister(secondDestination, secondSource, size);
                StoreWritableRegisterIfSpilled(second.Result!, secondDestination);
            }
        }

        // rax, rcx and rdx are reserved for every divide that is not a shift, so the sequence works in them
        private bool TryEmitDivideByMagic(LirInstruction instruction, bool signed, bool wantRemainder, LirInstruction? partner)
        {
            var size = RegisterSize(instruction.Operands[0].Type);
            if (size != _wordSize && size * 2 > _wordSize && size != 4)
                return false;
            if (!LirStrengthReduction.TryGetMagicDivisor(instruction, _owner._target, out var magic))
                return false;

            var bits = size * 8;
            var dividend = X86Register.Rcx;
            var quotient = X86Register.Rax;
            var helper = X86Register.Rdx;

            LoadOperandInto(instruction.Operands[0], dividend, instruction, size);
            EmitHighMultiply(quotient, dividend, magic.Multiplier, signed, size);

            if (signed)
            {
                // A reciprocal too wide for the signed width is off by exactly one dividend
                if (magic.AddDividend)
                    Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(quotient, size), Reg(dividend, size)));
                else if (magic.SubtractDividend)
                    Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(quotient, size), Reg(dividend, size)));
                if (magic.Shift != 0)
                    Emit(X86Instruction.Binary(X86InstrKind.Sar, Reg(quotient, size), Imm(magic.Shift)));
                // Truncation rounds toward zero, which for a negative quotient is one above the shift
                MoveRegister(helper, quotient, size);
                Emit(X86Instruction.Binary(X86InstrKind.Shr, Reg(helper, size), Imm(bits - 1)));
                Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(quotient, size), Reg(helper, size)));
            }
            else if (magic.AddDividend)
            {
                // Averaging the dividend back in recovers the bit the reciprocal could not hold
                MoveRegister(helper, dividend, size);
                Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(helper, size), Reg(quotient, size)));
                Emit(X86Instruction.Binary(X86InstrKind.Shr, Reg(helper, size), Imm(1)));
                Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(quotient, size), Reg(helper, size)));
                Emit(X86Instruction.Binary(X86InstrKind.Shr, Reg(quotient, size), Imm(magic.Shift - 1)));
            }
            else if (magic.Shift != 0)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Shr, Reg(quotient, size), Imm(magic.Shift)));
            }

            // The remainder is what the quotient leaves behind, so one chain answers a paired neighbour too
            var needsRemainder = wantRemainder || partner is not null;
            if (needsRemainder)
            {
                EmitMultiplyIntoRegister(helper, quotient, ConvertIntegerConstant(instruction.Operands[1].Immediate), size);
                Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(dividend, size), Reg(helper, size)));
            }

            StoreDivideResults(
                instruction,
                wantRemainder ? dividend : quotient,
                partner,
                wantRemainder ? quotient : dividend,
                helper,
                size);
            return true;
        }

        // The product goes somewhere of its own so that the quotient it came from survives it
        private void EmitMultiplyIntoRegister(X86Register destination, X86Register source, long value, int size)
        {
            if (size < 8 || (value >= int.MinValue && value <= int.MaxValue))
            {
                Emit(X86Instruction.Ternary(X86InstrKind.Imul, Reg(destination, size), Reg(source, size), Imm(value)));
                return;
            }

            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(destination, size), Imm(value)));
            Emit(X86Instruction.Binary(X86InstrKind.Imul, Reg(destination, size), Reg(source, size)));
        }

        private void EmitHighMultiply(X86Register destination, X86Register source, long multiplier, bool signed, int size)
        {
            if (size * 2 <= _wordSize)
            {
                var wide = size * 2;
                if (signed)
                {
                    Emit(X86Instruction.Binary(X86InstrKind.Movsxd, Reg(destination, wide), Reg(source, size)));
                    Emit(X86Instruction.Ternary(X86InstrKind.Imul, Reg(destination, wide), Reg(destination, wide), Imm(multiplier)));
                    Emit(X86Instruction.Binary(X86InstrKind.Sar, Reg(destination, wide), Imm(size * 8)));
                }
                else
                {
                    // Both halves are known non-negative at the wider width, so one signed multiply serves
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(destination, size), Imm(multiplier)));
                    Emit(X86Instruction.Binary(X86InstrKind.Imul, Reg(destination, wide), Reg(source, wide)));
                    Emit(X86Instruction.Binary(X86InstrKind.Shr, Reg(destination, wide), Imm(size * 8)));
                }
                return;
            }

            // No wider register to hold the product, so the one-operand form spreads it over rdx:rax
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, size), Imm(multiplier)));
            Emit(X86Instruction.Unary(signed ? X86InstrKind.Imul : X86InstrKind.Mul, Reg(source, size)));
            MoveRegister(destination, X86Register.Rdx, size);
        }

        private bool TryEmitWideBitMask(LirOperand left, LirOperand right, X86Register dst, LirInstruction instruction, int size)
        {
            if (size != 8 || left.Kind == LirOperandKind.Immediate || right.Kind != LirOperandKind.Immediate || right.Immediate is string)
                return false;

            ulong mask = unchecked((ulong)ConvertIntegerConstant(right.Immediate));
            ulong negated = 0UL - mask;
            if (FitsSignedInt32(unchecked((long)mask)) || (mask & (mask + 1)) != 0 && (negated & (negated - 1)) != 0)
                return false;

            LoadOperandInto(left, dst, instruction, size);
            if ((mask & (mask + 1)) == 0)
                EmitKeepLowBits(dst, System.Numerics.BitOperations.TrailingZeroCount(~mask), size);
            else
                EmitClearLowBits(dst, System.Numerics.BitOperations.TrailingZeroCount(mask), size);
            return true;
        }

        private void EmitKeepLowBits(X86Register register, int shift, int size)
        {
            var mask = (1L << shift) - 1;
            if (FitsSignedInt32(mask))
            {
                Emit(X86Instruction.Binary(X86InstrKind.And, Reg(register, size), Imm(mask)));
                return;
            }
            Emit(X86Instruction.Binary(X86InstrKind.Shl, Reg(register, size), Imm(size * 8 - shift)));
            Emit(X86Instruction.Binary(X86InstrKind.Shr, Reg(register, size), Imm(size * 8 - shift)));
        }

        private void EmitClearLowBits(X86Register register, int shift, int size)
        {
            var mask = -(1L << shift);
            if (FitsSignedInt32(mask))
            {
                Emit(X86Instruction.Binary(X86InstrKind.And, Reg(register, size), Imm(mask)));
                return;
            }
            Emit(X86Instruction.Binary(X86InstrKind.Shr, Reg(register, size), Imm(shift)));
            Emit(X86Instruction.Binary(X86InstrKind.Shl, Reg(register, size), Imm(shift)));
        }

        private void EmitShift(LirInstruction instruction, X86InstrKind opcode)
        {
            var size = RegisterSize(instruction.Operands[0].Type);
            var dst = GetWritableRegister(instruction.Result!, Scratch0);
            if (instruction.Operands[1].Kind == LirOperandKind.Immediate)
            {
                LoadOperandInto(instruction.Operands[0], dst, instruction, size);
                Emit(X86Instruction.Binary(opcode, Reg(dst, size), Imm(ConvertIntegerConstant(instruction.Operands[1].Immediate) & 0x3f)));
            }
            else
            {
                // The count goes to cl first; a destination in rcx would lose it, so the shift then runs in a scratch register
                var work = dst == X86Register.Rcx ? Scratch0 : dst;
                LoadOperandInto(instruction.Operands[1], X86Register.Rcx, instruction, 1);
                LoadOperandInto(instruction.Operands[0], work, instruction, size);
                Emit(X86Instruction.Binary(opcode, Reg(work, size), Reg(X86Register.Rcx, 1)));
                if (work != dst)
                    MoveIntoRegister(dst, Reg(work, size), size);
            }
            StoreWritableRegisterIfSpilled(instruction.Result!, dst);
        }

        private void EmitComparison(LirInstruction instruction)
        {
            var left = instruction.Operands[0];
            var right = instruction.Operands[1];
            var size = Math.Max(RegisterSize(left.Type), RegisterSize(right.Type));
            var condition = instruction.Operator switch
            {
                "==" => X86Condition.E,
                "!=" => X86Condition.Ne,
                "<" => IsSignedIntegerType(left.Type) ? X86Condition.L : X86Condition.B,
                "<=" => IsSignedIntegerType(left.Type) ? X86Condition.Le : X86Condition.Be,
                ">" => IsSignedIntegerType(left.Type) ? X86Condition.G : X86Condition.A,
                ">=" => IsSignedIntegerType(left.Type) ? X86Condition.Ge : X86Condition.Ae,
                _ => X86Condition.E,
            };
            EmitIntegerComparison(left, right, instruction, size, condition);
            var dst = GetWritableRegister(instruction.Result!, Scratch0);
            Emit(X86Instruction.Setcc(condition, Reg(dst, 1)));
            Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(dst, 4), Reg(dst, 1)));
            StoreWritableRegisterIfSpilled(instruction.Result!, dst);
        }

        private void EmitFloatingUnary(LirInstruction instruction)
        {
            var operand = instruction.Operands[0];
            var result = instruction.Result!;
            if (instruction.Operator == "!")
            {
                var dst = GetWritableRegister(result, Scratch0);
                var source = LoadFloatingOperand(operand, FpScratch0, instruction);
                EmitFloatingRelation("==", operand.Type, source, Reg(LoadFloatingZero(FpScratch1, operand.Type), FloatingStorageSize(operand.Type)), dst);
                StoreWritableRegisterIfSpilled(result, dst);
                return;
            }

            if (!IsFloatType(result.Type) || !IsFloatType(operand.Type))
                throw Unsupported(instruction, "Unsupported mixed floating-point unary operator.");

            var writable = GetWritableRegister(result, FpScratch0);
            var sourceReg = LoadFloatingOperand(operand, writable, instruction);
            if (instruction.Operator == "+")
            {
                EmitFloatingPrecisionMove(writable, sourceReg, operand.Type, result.Type);
                StoreWritableRegisterIfSpilled(result, writable);
                return;
            }

            if (instruction.Operator == "-")
            {
                EmitFloatingPrecisionMove(writable, sourceReg, operand.Type, result.Type);
                EmitFloatingNegate(writable, result.Type);
                StoreWritableRegisterIfSpilled(result, writable);
                return;
            }

            throw Unsupported(instruction, $"Unsupported unary operator '{instruction.Operator}'.");
        }

        private void EmitFloatingBinary(LirInstruction instruction)
        {
            var left = instruction.Operands[0];
            var right = instruction.Operands[1];
            var result = instruction.Result!;
            switch (instruction.Operator)
            {
                case "+":
                case "-":
                case "*":
                case "/":
                    if (!IsFloatType(result.Type))
                        throw Unsupported(instruction, "Floating-point arithmetic result must have a floating-point type.");
                    var operationType = SelectFloatingOperationType(left.Type, right.Type, result.Type);
                    var writable = GetWritableRegister(result, FpScratch0);
                    var operationSize = FloatingStorageSize(operationType);
                    if (instruction.Operator is "+" or "*" && IsPendingFoldedLoad(left) && !IsPendingFoldedLoad(right))
                        (left, right) = (right, left);

                    // Same collision as the integer path: resolve the right operand before the left
                    // one overwrites the register it lives in, unless both are one value
                    var sameValue = ScratchNeeds.IsSameValue(left, right);
                    var rightMemory = default(X86Operand);
                    var rightInMemory = !sameValue && TryReadFloatingMemory(right, operationType, instruction, out rightMemory);
                    var stagedRight = !sameValue && !rightInMemory && OccupiesRegister(right, writable)
                        ? LoadOperandAsFloating(right, operationType, FpScratch1, instruction)
                        : X86Register.Invalid;

                    var leftReg = LoadOperandAsFloating(left, operationType, writable, instruction);
                    if (writable != leftReg)
                        EmitFloatingMove(writable, leftReg, operationType);
                    var rightOperand = sameValue ? Reg(writable, operationSize)
                        : rightInMemory ? rightMemory
                        : Reg(stagedRight != X86Register.Invalid ? stagedRight : LoadOperandAsFloatingForRead(right, operationType, FpScratch1, instruction), operationSize);
                    Emit(X86Instruction.Binary(FloatingArithmeticOpcode(instruction.Operator, operationType),
                        Reg(writable, operationSize), rightOperand.WithSize(operationSize)));
                    if (!SameFloatingType(operationType, result.Type))
                        EmitFloatingPrecisionConversion(writable, writable, operationType, result.Type);
                    StoreWritableRegisterIfSpilled(result, writable);
                    return;
                case "==":
                case "!=":
                case "<":
                case "<=":
                case ">":
                case ">=":
                    var comparisonType = SelectFloatingOperationType(left.Type, right.Type, IsFloatType(result.Type) ? left.Type : result.Type);
                    var (compared, against, relation) = OrientFloatingComparison(left, right, instruction.Operator);
                    var (leftCmp, rightCmp) = LoadFloatingComparison(compared, against, comparisonType, instruction);
                    var dst = GetWritableRegister(result, Scratch0);
                    EmitFloatingRelation(relation, comparisonType, leftCmp, rightCmp, dst);
                    StoreWritableRegisterIfSpilled(result, dst);
                    return;
                default:
                    throw Unsupported(instruction, $"Unsupported binary operator '{instruction.Operator}'.");
            }
        }

        // The digits of each form name the operands multiplied and then the one added, and operand 1 is overwritten
        private void EmitMultiplyAdd(LirInstruction instruction, int size)
        {
            LirVirtualRegister result = instruction.Result!;
            X86Register destination = GetWritableRegister(result, FpScratch0);
            X86Operand left = MultiplyAddOperand(instruction.Operands[0], size);
            X86Operand right = MultiplyAddOperand(instruction.Operands[1], size);
            X86Operand addend = MultiplyAddOperand(instruction.Operands[2], size);
            if (left.Kind == X86OperandKind.Memory || IsDestination(right))
                (left, right) = (right, left);
            if (left.Kind == X86OperandKind.Memory)
                left = InRegister(left, FpScratch1);

            if (IsDestination(left) && !IsDestination(addend))
            {
                if (right.Kind == X86OperandKind.Register)
                    EmitForm(213, right, addend);
                else
                    EmitForm(132, addend.Kind == X86OperandKind.Memory ? InRegister(addend, FpScratch1) : addend, right);
            }
            else
            {
                if (!IsDestination(addend))
                    InRegister(addend, destination);
                EmitForm(231, left, right);
            }
            StoreWritableRegisterIfSpilled(result, destination);

            bool IsDestination(X86Operand operand)
                => operand.Kind == X86OperandKind.Register && operand.Register == Reg(destination, size).Register;

            X86Operand InRegister(X86Operand operand, X86Register register)
            {
                bool isPacked = result.Type.Type is VectorType;
                if (operand.Kind == X86OperandKind.Register && isPacked)
                    MoveVector(register, operand.Register, size);
                else if (operand.Kind == X86OperandKind.Register)
                    EmitFloatingMove(register, operand.Register, result.Type);
                else
                    Emit(X86Instruction.Binary(isPacked ? size == 64 ? X86InstrKind.Movups : X86InstrKind.Movdqu : size == 4 ? X86InstrKind.Movss : X86InstrKind.Movsd,
                        Reg(register, size), operand));
                return Reg(register, size);
            }

            void EmitForm(int form, X86Operand second, X86Operand third)
                => Emit(X86Instruction.Ternary(MultiplyAddOpcode(instruction.TreeCode, form, result.Type), Reg(destination, size), second, third));
        }

        private X86Operand MultiplyAddOperand(LirOperand operand, int size)
        {
            if (operand.Kind == LirOperandKind.Immediate)
                return LiteralOperand(_owner.CreateFloatingLiteral(operand.Type, operand.Immediate), operand.Type);
            if (TryReadFoldedLoad(operand, size, out X86Operand memory))
                return memory;

            return GetRegisterReadOperand(operand.Register ?? throw new InvalidOperationException("A multiply-add reads registers and constants"),
                X86Register.Invalid, size);
        }

        private X86InstrKind MultiplyAddOpcode(GimpleTreeCode code, int form, QualifiedType type)
        {
            (X86InstrKind Ss, X86InstrKind Sd, X86InstrKind Ps, X86InstrKind Pd) kinds = (code, form) switch
            {
                (GimpleTreeCode.FmaExpr, 132) => (X86InstrKind.Vfmadd132ss, X86InstrKind.Vfmadd132sd, X86InstrKind.Vfmadd132ps, X86InstrKind.Vfmadd132pd),
                (GimpleTreeCode.FmaExpr, 213) => (X86InstrKind.Vfmadd213ss, X86InstrKind.Vfmadd213sd, X86InstrKind.Vfmadd213ps, X86InstrKind.Vfmadd213pd),
                (GimpleTreeCode.FmaExpr, 231) => (X86InstrKind.Vfmadd231ss, X86InstrKind.Vfmadd231sd, X86InstrKind.Vfmadd231ps, X86InstrKind.Vfmadd231pd),
                (GimpleTreeCode.FmsExpr, 132) => (X86InstrKind.Vfmsub132ss, X86InstrKind.Vfmsub132sd, X86InstrKind.Vfmsub132ps, X86InstrKind.Vfmsub132pd),
                (GimpleTreeCode.FmsExpr, 213) => (X86InstrKind.Vfmsub213ss, X86InstrKind.Vfmsub213sd, X86InstrKind.Vfmsub213ps, X86InstrKind.Vfmsub213pd),
                (GimpleTreeCode.FmsExpr, 231) => (X86InstrKind.Vfmsub231ss, X86InstrKind.Vfmsub231sd, X86InstrKind.Vfmsub231ps, X86InstrKind.Vfmsub231pd),
                (GimpleTreeCode.FnmaExpr, 132) => (X86InstrKind.Vfnmadd132ss, X86InstrKind.Vfnmadd132sd, X86InstrKind.Vfnmadd132ps, X86InstrKind.Vfnmadd132pd),
                (GimpleTreeCode.FnmaExpr, 213) => (X86InstrKind.Vfnmadd213ss, X86InstrKind.Vfnmadd213sd, X86InstrKind.Vfnmadd213ps, X86InstrKind.Vfnmadd213pd),
                (GimpleTreeCode.FnmaExpr, 231) => (X86InstrKind.Vfnmadd231ss, X86InstrKind.Vfnmadd231sd, X86InstrKind.Vfnmadd231ps, X86InstrKind.Vfnmadd231pd),
                (GimpleTreeCode.FnmsExpr, 132) => (X86InstrKind.Vfnmsub132ss, X86InstrKind.Vfnmsub132sd, X86InstrKind.Vfnmsub132ps, X86InstrKind.Vfnmsub132pd),
                (GimpleTreeCode.FnmsExpr, 213) => (X86InstrKind.Vfnmsub213ss, X86InstrKind.Vfnmsub213sd, X86InstrKind.Vfnmsub213ps, X86InstrKind.Vfnmsub213pd),
                (GimpleTreeCode.FnmsExpr, 231) => (X86InstrKind.Vfnmsub231ss, X86InstrKind.Vfnmsub231sd, X86InstrKind.Vfnmsub231ps, X86InstrKind.Vfnmsub231pd),
                _ => throw new ArgumentOutOfRangeException(nameof(code)),
            };
            if (type.Type is VectorType vector)
                return vector.ElementSize == 4 ? kinds.Ps : kinds.Pd;
            return FloatingStorageSize(type) == 4 ? kinds.Ss : kinds.Sd;
        }

        private void EmitFloatingOrMixedConvert(LirInstruction instruction)
        {
            var result = instruction.Result!;
            var source = instruction.Operands[0];
            if (IsFloatType(result.Type) && IsX86WideInteger(source.Type))
            {
                var wideDestination = GetWritableRegister(result, FpScratch0);
                EmitWideIntegerToFloating(source, wideDestination, result.Type, instruction);
                StoreWritableRegisterIfSpilled(result, wideDestination);
                return;
            }

            if (IsFloatType(source.Type) && IsX86WideInteger(result.Type))
            {
                EmitFloatingToWideInteger(LoadFloatingOperand(source, FpScratch0, instruction), source.Type, result, instruction);
                return;
            }

            if (IsFloatType(result.Type))
            {
                var writable = GetWritableRegister(result, FpScratch0);
                if (IsFloatType(source.Type))
                {
                    var sourceReg = LoadFloatingOperand(source, writable, instruction);
                    EmitFloatingPrecisionMove(writable, sourceReg, source.Type, result.Type);
                }
                else if (IsIntegerLike(source.Type) || IsPointerLike(source.Type))
                {
                    EmitIntegerToFloating(source, writable, result.Type, instruction);
                }
                else
                {
                    throw Unsupported(instruction, "Unsupported conversion to floating-point type.");
                }
                StoreWritableRegisterIfSpilled(result, writable);
                return;
            }

            if (IsFloatType(source.Type))
            {
                var sourceReg = LoadFloatingOperand(source, FpScratch0, instruction);
                var dst = GetWritableRegister(result, Scratch0);
                if (IsIntegerLike(result.Type) || IsPointerLike(result.Type))
                    EmitFloatingToInteger(sourceReg, source.Type, dst, result.Type, instruction);
                else
                    throw Unsupported(instruction, "Unsupported conversion from floating-point type.");
                StoreWritableRegisterIfSpilled(result, dst);
                return;
            }

            EmitValueCopy(result, source, instruction);
        }

        private void EmitWideIntegerToFloating(LirOperand operand, X86Register destination, QualifiedType destinationType, LirInstruction instruction)
        {
            var doubleType = TypeCatalog.Instance.Builtin(BuiltinTypeKind.Double);
            LoadWideIntegerOperand(operand, X86Register.Rax, X86Register.Rdx, instruction);
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rcx, 4), Reg(X86Register.Rax, 4)));
            if (IsUnsignedIntegerType(operand.Type))
                EmitUnsignedWordToDouble(X86Register.Rdx, destination);
            else
                Emit(X86Instruction.Binary(X86InstrKind.Cvtsi2sd, Reg(destination, 8), Reg(X86Register.Rdx, 4)));
            LoadFloatingImmediate(FpScratch1, 4294967296.0, doubleType);
            Emit(X86Instruction.Binary(X86InstrKind.Mulsd, Reg(destination, 8), Reg(FpScratch1, 8)));
            EmitUnsignedWordToDouble(X86Register.Rcx, FpScratch1);
            Emit(X86Instruction.Binary(X86InstrKind.Addsd, Reg(destination, 8), Reg(FpScratch1, 8)));
            if (IsFloat32(destinationType))
                Emit(X86Instruction.Binary(X86InstrKind.Cvtsd2ss, Reg(destination, 4), Reg(destination, 8)));
        }

        private void EmitUnsignedWordToDouble(X86Register word, X86Register destination)
        {
            Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(word, 4), Imm(unchecked((int)0x80000000))));
            Emit(X86Instruction.Binary(X86InstrKind.Cvtsi2sd, Reg(destination, 8), Reg(word, 4)));
            LoadFloatingImmediate(BlockCopyScratch, 2147483648.0, TypeCatalog.Instance.Builtin(BuiltinTypeKind.Double));
            Emit(X86Instruction.Binary(X86InstrKind.Addsd, Reg(destination, 8), Reg(BlockCopyScratch, 8)));
        }

        private void EmitFloatingToWideInteger(X86Register source, QualifiedType sourceType, LirVirtualRegister result, LirInstruction instruction)
        {
            var doubleType = TypeCatalog.Instance.Builtin(BuiltinTypeKind.Double);
            EmitFloatingPrecisionMove(FpScratch0, source, sourceType, doubleType);
            Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rcx, 4), Reg(X86Register.Rcx, 4)));
            if (!IsUnsignedIntegerType(result.Type))
            {
                var positive = _owner.CreateLocalLabel(_functionLabel + "_f2i64_positive");
                EmitFloatingZero(FpScratch1, doubleType);
                Emit(X86Instruction.Binary(X86InstrKind.Ucomisd, Reg(FpScratch0, 8), Reg(FpScratch1, 8)));
                Emit(X86Instruction.ConditionalBranch(X86Condition.Ae, X86Operand.SymbolOperand(positive, 4, X86ObjectRelocationKind.Relative32)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rcx, 4), Imm(1)));
                Emit(X86Instruction.Binary(X86InstrKind.Subsd, Reg(FpScratch1, 8), Reg(FpScratch0, 8)));
                EmitFloatingMove(FpScratch0, FpScratch1, doubleType);
                _owner.DefineLabel(positive);
            }

            LoadFloatingImmediate(FpScratch1, 1.0 / 4294967296.0, doubleType);
            Emit(X86Instruction.Binary(X86InstrKind.Mulsd, Reg(FpScratch1, 8), Reg(FpScratch0, 8)));
            EmitTruncateToUnsignedWord(FpScratch1, X86Register.Rax);
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rdx, 4), Reg(X86Register.Rax, 4)));
            EmitUnsignedWordToDouble(X86Register.Rdx, FpScratch1);
            LoadFloatingImmediate(BlockCopyScratch, 4294967296.0, doubleType);
            Emit(X86Instruction.Binary(X86InstrKind.Mulsd, Reg(FpScratch1, 8), Reg(BlockCopyScratch, 8)));
            Emit(X86Instruction.Binary(X86InstrKind.Subsd, Reg(FpScratch0, 8), Reg(FpScratch1, 8)));
            EmitTruncateToUnsignedWord(FpScratch0, X86Register.Rdx);
            Emit(X86Instruction.Binary(X86InstrKind.Xchg, Reg(X86Register.Rax, 4), Reg(X86Register.Rdx, 4)));

            var done = _owner.CreateLocalLabel(_functionLabel + "_f2i64_done");
            Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(X86Register.Rcx, 4), Reg(X86Register.Rcx, 4)));
            Emit(X86Instruction.ConditionalBranch(X86Condition.E, X86Operand.SymbolOperand(done, 4, X86ObjectRelocationKind.Relative32)));
            Emit(X86Instruction.Unary(X86InstrKind.Neg, Reg(X86Register.Rax, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Adc, Reg(X86Register.Rdx, 4), Imm(0)));
            Emit(X86Instruction.Unary(X86InstrKind.Neg, Reg(X86Register.Rdx, 4)));
            _owner.DefineLabel(done);
            StoreWideIntegerResult(result, X86Register.Rax, X86Register.Rdx);
        }

        private void EmitTruncateToUnsigned64(X86Register destination)
        {
            var doubleType = TypeCatalog.Instance.Builtin(BuiltinTypeKind.Double);
            var large = _owner.CreateLocalLabel(_functionLabel + "_f2u64_large");
            var done = _owner.CreateLocalLabel(_functionLabel + "_f2u64_done");
            LoadFloatingImmediate(FpScratch1, 9223372036854775808.0, doubleType);
            Emit(X86Instruction.Binary(X86InstrKind.Ucomisd, Reg(BlockCopyScratch, 8), Reg(FpScratch1, 8)));
            Emit(X86Instruction.ConditionalBranch(X86Condition.Ae, X86Operand.SymbolOperand(large, 4, X86ObjectRelocationKind.Relative32)));
            Emit(X86Instruction.Binary(X86InstrKind.Cvttsd2si, Reg(destination, 8), Reg(BlockCopyScratch, 8)));
            Emit(X86Instruction.Branch(X86InstrKind.Jmp, X86Operand.SymbolOperand(done, 4, X86ObjectRelocationKind.Relative32)));
            _owner.DefineLabel(large);
            Emit(X86Instruction.Binary(X86InstrKind.Subsd, Reg(BlockCopyScratch, 8), Reg(FpScratch1, 8)));
            Emit(X86Instruction.Binary(X86InstrKind.Cvttsd2si, Reg(destination, 8), Reg(BlockCopyScratch, 8)));
            var bit = destination == Scratch1 ? Scratch0 : Scratch1;
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(bit, 8), Imm(long.MinValue)));
            Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(destination, 8), Reg(bit, 8)));
            _owner.DefineLabel(done);
        }

        // Halving keeps the low bit so the single rounding in cvtsi2sd still lands where the full value would
        private void EmitUnsigned64ToFloating(LirOperand operand, X86Register destination, QualifiedType destinationType, LirInstruction instruction)
        {
            if (!_owner._machineTarget.Is64Bit)
            {
                EmitWideIntegerToFloating(operand, destination, destinationType, instruction);
                return;
            }

            var convert = IsFloat32(destinationType) ? X86InstrKind.Cvtsi2ss : X86InstrKind.Cvtsi2sd;
            var add = IsFloat32(destinationType) ? X86InstrKind.Addss : X86InstrKind.Addsd;
            var size = FloatingStorageSize(destinationType);
            var large = _owner.CreateLocalLabel(_functionLabel + "_u64f_large");
            var done = _owner.CreateLocalLabel(_functionLabel + "_u64f_done");
            LoadOperandInto(operand, Scratch0, instruction, 8);
            Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(Scratch0, 8), Reg(Scratch0, 8)));
            Emit(X86Instruction.ConditionalBranch(X86Condition.S, X86Operand.SymbolOperand(large, 4, X86ObjectRelocationKind.Relative32)));
            Emit(X86Instruction.Binary(convert, Reg(destination, size), Reg(Scratch0, 8)));
            Emit(X86Instruction.Branch(X86InstrKind.Jmp, X86Operand.SymbolOperand(done, 4, X86ObjectRelocationKind.Relative32)));
            _owner.DefineLabel(large);
            MoveRegister(Scratch1, Scratch0, 8);
            Emit(X86Instruction.Binary(X86InstrKind.Shr, Reg(Scratch1, 8), Imm(1)));
            Emit(X86Instruction.Binary(X86InstrKind.And, Reg(Scratch0, 8), Imm(1)));
            Emit(X86Instruction.Binary(X86InstrKind.Or, Reg(Scratch1, 8), Reg(Scratch0, 8)));
            Emit(X86Instruction.Binary(convert, Reg(destination, size), Reg(Scratch1, 8)));
            Emit(X86Instruction.Binary(add, Reg(destination, size), Reg(destination, size)));
            _owner.DefineLabel(done);
        }

        // cvttsd2si rounds toward zero, which is floor only while the value is not negative
        private void EmitTruncateToUnsignedWord(X86Register value, X86Register destination)
        {
            var doubleType = TypeCatalog.Instance.Builtin(BuiltinTypeKind.Double);
            var large = _owner.CreateLocalLabel(_functionLabel + "_f2u32_large");
            var done = _owner.CreateLocalLabel(_functionLabel + "_f2u32_done");
            LoadFloatingImmediate(BlockCopyScratch, 2147483648.0, doubleType);
            Emit(X86Instruction.Binary(X86InstrKind.Ucomisd, Reg(value, 8), Reg(BlockCopyScratch, 8)));
            Emit(X86Instruction.ConditionalBranch(X86Condition.Ae, X86Operand.SymbolOperand(large, 4, X86ObjectRelocationKind.Relative32)));
            Emit(X86Instruction.Binary(X86InstrKind.Cvttsd2si, Reg(destination, 4), Reg(value, 8)));
            Emit(X86Instruction.Branch(X86InstrKind.Jmp, X86Operand.SymbolOperand(done, 4, X86ObjectRelocationKind.Relative32)));
            _owner.DefineLabel(large);
            Emit(X86Instruction.Binary(X86InstrKind.Subsd, Reg(value, 8), Reg(BlockCopyScratch, 8)));
            Emit(X86Instruction.Binary(X86InstrKind.Cvttsd2si, Reg(destination, 4), Reg(value, 8)));
            Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(destination, 4), Imm(unchecked((int)0x80000000))));
            _owner.DefineLabel(done);
        }

        private X86Register LoadFloatingOperand(LirOperand operand, X86Register scratch, LirInstruction instruction)
        {
            var type = operand.Type;
            if (operand.Kind is LirOperandKind.Undefined or LirOperandKind.Void or LirOperandKind.None)
                return LoadFloatingZero(scratch, type);
            if (operand.Kind == LirOperandKind.Immediate)
            {
                LoadFloatingImmediate(scratch, operand.Immediate, type);
                return scratch;
            }

            var size = FloatingStorageSize(type);
            var source = LoadOperandForRead(operand, scratch, instruction, size);
            if (source.Kind == X86OperandKind.Register)
                return source.Register;
            if (source.Kind == X86OperandKind.Memory)
            {
                EmitFloatingLoad(scratch, source, type);
                return scratch;
            }
            throw Unsupported(instruction, $"Unsupported floating-point operand kind: {operand.Kind}.");
        }

        // An operand the instruction only reads stays where the allocator put it, saving a move
        private X86Register LoadOperandAsFloatingForRead(LirOperand operand, QualifiedType destinationType, X86Register scratch, LirInstruction instruction)
        {
            if (IsFloatType(operand.Type) && SameFloatingType(operand.Type, destinationType))
                return LoadFloatingOperand(operand, scratch, instruction);
            return LoadOperandAsFloating(operand, destinationType, scratch, instruction);
        }

        private X86Register LoadOperandAsFloating(LirOperand operand, QualifiedType destinationType, X86Register destination, LirInstruction instruction)
        {
            if (IsFloatType(operand.Type))
            {
                var source = LoadFloatingOperand(operand, destination, instruction);
                EmitFloatingPrecisionMove(destination, source, operand.Type, destinationType);
                return destination;
            }

            if (IsIntegerLike(operand.Type) || IsPointerLike(operand.Type))
            {
                EmitIntegerToFloating(operand, destination, destinationType, instruction);
                return destination;
            }

            throw Unsupported(instruction, "Operand cannot be converted to floating-point.");
        }

        private void EmitIntegerToFloating(LirOperand operand, X86Register destination, QualifiedType destinationType, LirInstruction instruction)
        {
            var sourceSize = RegisterSize(operand.Type);
            var convertSize = sourceSize < 4 ? 4 : sourceSize;
            var isUnsigned = IsUnsignedIntegerType(operand.Type) || IsPointerLike(operand.Type);
            if (isUnsigned && sourceSize == 4)
            {
                if (_wordSize < 8)
                {
                    LoadOperandInto(operand, Scratch0, instruction, 4);
                    EmitUnsignedWordToDouble(Scratch0, destination);
                    if (IsFloat32(destinationType))
                        Emit(X86Instruction.Binary(X86InstrKind.Cvtsd2ss, Reg(destination, 4), Reg(destination, 8)));
                    return;
                }
                convertSize = 8;
            }
            else if (isUnsigned && sourceSize >= 8)
            {
                EmitUnsigned64ToFloating(operand, destination, destinationType, instruction);
                return;
            }

            LoadOperandInto(operand, Scratch0, instruction, convertSize);
            Emit(X86Instruction.Binary(IsFloat32(destinationType)
                ? X86InstrKind.Cvtsi2ss
                : X86InstrKind.Cvtsi2sd, Reg(destination, FloatingStorageSize(destinationType)), Reg(Scratch0, convertSize)));
        }

        private void EmitFloatingToInteger(X86Register source, QualifiedType sourceType, X86Register destination, QualifiedType destinationType, LirInstruction instruction)
        {
            if (destinationType.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.Bool)
            {
                EmitFloatingTruthValue(source, sourceType, destination);
                return;
            }

            var destinationSize = RegisterSize(destinationType);
            var convertSize = destinationSize < 4 ? 4 : destinationSize;
            if (convertSize > _wordSize)
                throw Unsupported(instruction, "Floating-point conversion target does not fit a native integer register.");
            if ((IsUnsignedIntegerType(destinationType) || IsPointerLike(destinationType)) && SizeOfStorage(destinationType) >= 4)
            {
                var doubleType = TypeCatalog.Instance.Builtin(BuiltinTypeKind.Double);
                if (!_owner._machineTarget.Is64Bit)
                {
                    EmitFloatingPrecisionMove(FpScratch1, source, sourceType, doubleType);
                    EmitTruncateToUnsignedWord(FpScratch1, destination);
                    return;
                }
                EmitFloatingPrecisionMove(BlockCopyScratch, source, sourceType, doubleType);
                if (SizeOfStorage(destinationType) == 4)
                {
                    Emit(X86Instruction.Binary(X86InstrKind.Cvttsd2si, Reg(destination, 8), Reg(BlockCopyScratch, 8)));
                    return;
                }
                EmitTruncateToUnsigned64(destination);
                return;
            }

            Emit(X86Instruction.Binary(IsFloat32(sourceType)
                ? X86InstrKind.Cvttss2si
                : X86InstrKind.Cvttsd2si, Reg(destination, convertSize), Reg(source, FloatingStorageSize(sourceType))));
        }

        private void EmitFloatingTruthValue(X86Register source, QualifiedType sourceType, X86Register destination)
        {
            Emit(X86Instruction.Binary(FloatingCompareOpcode(sourceType), Reg(source, FloatingStorageSize(sourceType)),
                Reg(LoadFloatingZero(OtherFloatingScratch(source), sourceType), FloatingStorageSize(sourceType))));
            Emit(X86Instruction.Setcc(X86Condition.Ne, Reg(destination, 1)));
            Emit(X86Instruction.Setcc(X86Condition.P, Reg(Scratch1, 1)));
            Emit(X86Instruction.Binary(X86InstrKind.Or, Reg(destination, 1), Reg(Scratch1, 1)));
            Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(destination, 4), Reg(destination, 1)));
        }

        // b > a reads the flags of an unordered compare as false where a < b would need a parity check, and memory is only on the right
        private (LirOperand Left, LirOperand Right, string Operator) OrientFloatingComparison(LirOperand left, LirOperand right, string op)
            => op switch
            {
                "<" => (right, left, ">"),
                "<=" => (right, left, ">="),
                "==" or "!=" when IsPendingFoldedLoad(left) && !IsPendingFoldedLoad(right) => (right, left, op),
                _ => (left, right, op),
            };

        private (X86Register Left, X86Operand Right) LoadFloatingComparison(LirOperand left, LirOperand right, QualifiedType type, LirInstruction instruction)
        {
            var size = FloatingStorageSize(type);
            var rightInMemory = TryReadFloatingMemory(right, type, instruction, out var rightMemory);
            var leftRegister = LoadOperandAsFloatingForRead(left, type, FpScratch0, instruction);
            return (leftRegister, rightInMemory
                ? rightMemory.WithSize(size)
                : Reg(LoadOperandAsFloatingForRead(right, type, FpScratch1, instruction), size));
        }

        private void EmitFloatingRelation(string op, QualifiedType type, X86Register left, X86Operand right, X86Register destination)
        {
            Emit(X86Instruction.Binary(FloatingCompareOpcode(type), Reg(left, FloatingStorageSize(type)), right));
            switch (op)
            {
                case "==":
                    EmitOrderedSet(X86Condition.E, destination, requireOrdered: true);
                    return;
                case "!=":
                    Emit(X86Instruction.Setcc(X86Condition.Ne, Reg(destination, 1)));
                    Emit(X86Instruction.Setcc(X86Condition.P, Reg(Scratch1, 1)));
                    Emit(X86Instruction.Binary(X86InstrKind.Or, Reg(destination, 1), Reg(Scratch1, 1)));
                    Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(destination, 4), Reg(destination, 1)));
                    return;
                case ">":
                    EmitOrderedSet(X86Condition.A, destination, requireOrdered: false);
                    return;
                case ">=":
                    EmitOrderedSet(X86Condition.Ae, destination, requireOrdered: false);
                    return;
                default:
                    throw new NotSupportedException($"Unsupported floating-point comparison operator: {op}.");
            }
        }

        private void EmitOrderedSet(X86Condition condition, X86Register destination, bool requireOrdered)
        {
            Emit(X86Instruction.Setcc(condition, Reg(destination, 1)));
            if (requireOrdered)
            {
                Emit(X86Instruction.Setcc(X86Condition.Np, Reg(Scratch1, 1)));
                Emit(X86Instruction.Binary(X86InstrKind.And, Reg(destination, 1), Reg(Scratch1, 1)));
            }
            Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(destination, 4), Reg(destination, 1)));
        }

        private void EmitFloatingPrecisionMove(X86Register destination, X86Register source, QualifiedType sourceType, QualifiedType destinationType)
        {
            if (SameFloatingType(sourceType, destinationType))
                EmitFloatingMove(destination, source, destinationType);
            else
                EmitFloatingPrecisionConversion(destination, source, sourceType, destinationType);
        }

        private void EmitFloatingPrecisionConversion(X86Register destination, X86Register source, QualifiedType sourceType, QualifiedType destinationType)
        {
            if (SameFloatingType(sourceType, destinationType))
            {
                EmitFloatingMove(destination, source, destinationType);
                return;
            }
            if (IsFloat32(sourceType) && IsFloat64(destinationType))
            {
                Emit(X86Instruction.Binary(X86InstrKind.Cvtss2sd, Reg(destination, 8), Reg(source, 4)));
                return;
            }
            if (IsFloat64(sourceType) && IsFloat32(destinationType))
            {
                Emit(X86Instruction.Binary(X86InstrKind.Cvtsd2ss, Reg(destination, 4), Reg(source, 8)));
                return;
            }
            throw new NotSupportedException("Unsupported floating-point precision conversion.");
        }

        private X86Register LoadFloatingZero(X86Register destination, QualifiedType type)
        {
            EmitFloatingZero(destination, type);
            return destination;
        }

        private void EmitFloatingZero(X86Register destination, QualifiedType type)
            => Emit(X86Instruction.Binary(FloatingXorOpcode(type), Reg(destination, 16), Reg(destination, 16)));

        private void LoadFloatingImmediate(X86Register destination, object? value, QualifiedType type)
        {
            if (IsPositiveFloatingZero(value, type))
                EmitFloatingZero(destination, type);
            else
                EmitFloatingLoad(destination, LiteralOperand(_owner.CreateFloatingLiteral(type, value), type), type);
        }

        private static bool IsPositiveFloatingZero(object? value, QualifiedType type)
            => IsFloat32(type)
                ? BitConverter.SingleToInt32Bits(Convert.ToSingle(value, CultureInfo.InvariantCulture)) == 0
                : BitConverter.DoubleToInt64Bits(Convert.ToDouble(value, CultureInfo.InvariantCulture)) == 0;

        private void EmitFloatingNegate(X86Register destination, QualifiedType type)
        {
            var bits = IsFloat32(type) ? 0x80000000UL : 0x8000000000000000UL;
            var label = _owner.CreateFloatingBitsLiteral(type, bits);
            var mask = OtherFloatingScratch(destination);
            EmitFloatingLoad(mask, LiteralOperand(label, type), type);
            Emit(X86Instruction.Binary(FloatingXorOpcode(type), Reg(destination, 16), Reg(mask, 16)));
        }

        /// <summary>Reads a constant pool entry in place, which rip-relative addressing does without a scratch register</summary>
        private X86Operand LiteralOperand(string label, QualifiedType type)
        {
            var size = FloatingStorageSize(type);
            if (_owner._machineTarget.Is64Bit)
                return X86Operand.RipRelative(label, 0, size);

            EmitSymbolAddress(Scratch1, label);
            return Mem(Scratch1, 0, size);
        }

        private void EmitFloatingMove(X86Register destination, X86Register source, QualifiedType type)
        {
            if (destination == source)
                return;
            // movss/movsd between registers merge into the old destination, a false dependency that chains loop iterations
            Emit(X86Instruction.Binary(X86InstrKind.Movaps, Reg(destination, 16), Reg(source, 16)));
        }

        private void EmitFloatingLoad(X86Register destination, X86Operand source, QualifiedType type)
            => Emit(X86Instruction.Binary(FloatingMoveOpcode(type), Reg(destination, FloatingStorageSize(type)), source.WithSize(FloatingStorageSize(type))));

        private void EmitFloatingStore(X86Operand destination, X86Register source, QualifiedType type)
            => Emit(X86Instruction.Binary(FloatingMoveOpcode(type), destination.WithSize(FloatingStorageSize(type)), Reg(source, FloatingStorageSize(type))));

        private QualifiedType SelectFloatingOperationType(QualifiedType left, QualifiedType right, QualifiedType fallback)
        {
            if (IsFloat64(left) || IsFloat64(right) || IsFloat64(fallback))
                return IsFloat64(left) ? left : IsFloat64(right) ? right : fallback;
            if (IsFloat32(left))
                return left;
            if (IsFloat32(right))
                return right;
            if (IsFloat32(fallback) || IsFloat64(fallback))
                return fallback;
            throw new NotSupportedException("Floating-point operation has no floating-point operand.");
        }

        private static bool SameFloatingType(QualifiedType left, QualifiedType right)
            => (IsFloat32(left) && IsFloat32(right)) || (IsFloat64(left) && IsFloat64(right));

        private int FloatingStorageSize(QualifiedType type)
        {
            if (IsFloat32(type))
                return 4;
            if (IsFloat64(type))
                return 8;
            throw new NotSupportedException("Unsupported floating-point type.");
        }

        private static X86InstrKind FloatingMoveOpcode(QualifiedType type)
            => IsFloat32(type) ? X86InstrKind.Movss : X86InstrKind.Movsd;

        private static X86InstrKind FloatingCompareOpcode(QualifiedType type)
            => IsFloat32(type) ? X86InstrKind.Ucomiss : X86InstrKind.Ucomisd;

        private static X86InstrKind FloatingXorOpcode(QualifiedType type)
            => IsFloat32(type) ? X86InstrKind.Xorps : X86InstrKind.Xorpd;

        private static X86InstrKind FloatingArithmeticOpcode(string op, QualifiedType type)
        {
            var isFloat32 = IsFloat32(type);
            return op switch
            {
                "+" => isFloat32 ? X86InstrKind.Addss : X86InstrKind.Addsd,
                "-" => isFloat32 ? X86InstrKind.Subss : X86InstrKind.Subsd,
                "*" => isFloat32 ? X86InstrKind.Mulss : X86InstrKind.Mulsd,
                "/" => isFloat32 ? X86InstrKind.Divss : X86InstrKind.Divsd,
                _ => throw new ArgumentOutOfRangeException(nameof(op)),
            };
        }

        private void EmitConvert(LirInstruction instruction)
        {
            if (instruction.Result is null || instruction.Operands.Length == 0)
                return;
            if (TryEmitBitcast(instruction))
                return;
            if (IsFloatType(instruction.Result.Type) || IsFloatType(instruction.Operands[0].Type))
            {
                EmitFloatingOrMixedConvert(instruction);
                return;
            }
            if (TryEmitSoftwareIntegerConvert(instruction))
                return;
            EmitValueCopy(instruction.Result, instruction.Operands[0], instruction);
        }

        // A view conversion between a floating and an integer type of one size keeps the bits
        private bool TryEmitBitcast(LirInstruction instruction)
        {
            var result = instruction.Result!;
            var operand = instruction.Operands[0];
            if (instruction.Kind != LirInstructionKind.Cast || IsFloatType(result.Type) == IsFloatType(operand.Type) ||
                SizeOfStorage(result.Type) != SizeOfStorage(operand.Type) || SizeOfStorage(result.Type) is not (4 or 8) ||
                SizeOfStorage(result.Type) == 8 && !_owner._machineTarget.Is64Bit)
            {
                return false;
            }

            var size = SizeOfStorage(result.Type);
            var opcode = size == 8 ? X86InstrKind.Movq : X86InstrKind.Movd;
            if (IsFloatType(operand.Type))
            {
                var source = LoadFloatingOperand(operand, FpScratch0, instruction);
                var destination = GetWritableRegister(result, Scratch0);
                Emit(X86Instruction.Binary(opcode, Reg(destination, size), Reg(source, size)));
                StoreWritableRegisterIfSpilled(result, destination);
            }
            else
            {
                var source = LoadOperand(operand, Scratch0, instruction, size);
                var destination = GetWritableRegister(result, FpScratch0);
                Emit(X86Instruction.Binary(opcode, Reg(destination, size), Reg(source, size)));
                StoreWritableRegisterIfSpilled(result, destination);
            }
            return true;
        }

        private void EmitAddressOf(LirInstruction instruction)
        {
            if (instruction.Result is null || instruction.Address is null)
                throw Unsupported(instruction, "AddressOf instruction expects result and address.");
            var dst = GetWritableRegister(instruction.Result, Scratch0);
            if (instruction.IsScaledSum)
            {
                int size = RegisterSize(instruction.Result.Type);
                if (!TryBuildAddressOperand(instruction.Address, size, Scratch1, Scratch0, instruction, out X86Operand sum, registerSize: size))
                    throw Unsupported(instruction, "A scaled sum does not fit an address.");
                Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(dst, size), sum));
            }
            else if (TryBuildAddressOperand(instruction.Address, _wordSize, Scratch1, Scratch0, instruction, out var folded))
                Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(dst, _wordSize), folded));
            else
                MaterializeAddress(instruction.Address, dst, instruction);
            StoreWritableRegisterIfSpilled(instruction.Result, dst);
        }

        private void EmitLoad(LirInstruction instruction)
        {
            if (instruction.Result is null || instruction.Address is null)
                throw Unsupported(instruction, "Load instruction expects result and address.");
            if (IsFloatType(instruction.Result.Type))
            {
                var fpDst = GetWritableRegister(instruction.Result, FpScratch0);
                var fpSize = FloatingStorageSize(instruction.Result.Type);
                if (!TryBuildAddressOperand(instruction.Address, fpSize, Scratch1, Scratch0, instruction, out var fpSource))
                    fpSource = RegMem(MaterializeAddress(instruction.Address, Scratch1, instruction), fpSize);
                EmitFloatingLoad(fpDst, fpSource, instruction.Result.Type);
                StoreWritableRegisterIfSpilled(instruction.Result, fpDst);
                return;
            }

            if (instruction.Result.Type.Type is VectorType vector)
            {
                if (!TryBuildAddressOperand(instruction.Address, vector.FixedSize, Scratch1, Scratch0, instruction, out X86Operand vectorSource))
                    vectorSource = RegMem(MaterializeAddress(instruction.Address, Scratch1, instruction), vector.FixedSize);
                EmitMemoryToDestination(vectorSource, instruction.Result, vector.FixedSize);
                return;
            }

            var size = SizeOfStorage(instruction.Result.Type);
            if (IsX86WideInteger(instruction.Result.Type))
            {
                var source = MaterializeAddress(instruction.Address, X86Register.Rcx, instruction);
                EmitLoadFromMemory(X86Register.Rax, Mem(source, 0, 4), false);
                EmitLoadFromMemory(X86Register.Rdx, Mem(source, 4, 4), false);
                StoreWideIntegerResult(instruction.Result, X86Register.Rax, X86Register.Rdx);
                return;
            }

            if (RequiresBlockCopyStorage(instruction.Result.Type))
            {
                var destination = FrameStorage(instruction.Result);
                var source = AggregateStorage(LirOperand.ForObjectAt(instruction.Address), Scratch1, instruction, Scratch0);
                EmitMemoryCopy(source, destination, size);
                return;
            }

            var dst = GetWritableRegister(instruction.Result, PreferredScratch(instruction.Result.Type));
            var scalarSize = RegisterSize(instruction.Result.Type);
            if (!TryBuildAddressOperand(instruction.Address, scalarSize, Scratch1, Scratch0, instruction, out var scalarSource))
                scalarSource = RegMem(MaterializeAddress(instruction.Address, Scratch1, instruction), scalarSize);
            if (_loadExtensions.TryGetValue(instruction, out var extension))
                EmitLoadFromMemory(dst, scalarSource, extension.Signed, extension.Width);
            else
                EmitLoadFromMemory(dst, scalarSource, IsSignedIntegerType(instruction.Result.Type));
            StoreWritableRegisterIfSpilled(instruction.Result, dst);
        }

        private void EmitAtomic(LirInstruction instruction)
        {
            LirAtomic atomic = instruction.Atomic;
            bool isSequential = atomic.Order == MemoryOrder.SequentiallyConsistent;
            // Only a load can overtake an earlier store, which leaves the other orders to the compiler
            switch (atomic.Operation)
            {
                case AtomicOperation.ThreadFence:
                    if (isSequential)
                        EmitLocked(X86Instruction.Binary(X86InstrKind.Or, Mem(X86Register.Rsp, 0, 4), Imm(0)));
                    return;
                case AtomicOperation.Load:
                    EmitLoad(instruction);
                    return;
                case AtomicOperation.Store when !isSequential:
                    EmitStore(instruction);
                    return;
            }

            LirAddress address = instruction.Address ?? throw Unsupported(instruction, "Atomic instruction expects an address.");
            LirOperand value = instruction.Operands[^1];
            int size = RegisterSize(address.ElementType);
            bool usesAccumulator = LinearScanRegisterAllocator.UsesX86CompareExchange(instruction);
            X86Register addressScratch = usesAccumulator && !_owner._machineTarget.Is64Bit ? X86Register.Rcx : Scratch0;
            if (!TryBuildAddressOperand(address, size, addressScratch, X86Register.Invalid, instruction, out X86Operand memory))
                memory = RegMem(MaterializeAddress(address, addressScratch, instruction), size);

            X86InstrKind opcode = atomic.Operation switch
            {
                AtomicOperation.And => X86InstrKind.And,
                AtomicOperation.Or => X86InstrKind.Or,
                AtomicOperation.Xor => X86InstrKind.Xor,
                _ => X86InstrKind.Add,
            };
            if (atomic.Operation == AtomicOperation.CompareExchange)
            {
                X86Register desired = LoadAtomicOperand(value, instruction, size);
                LoadOperandInto(instruction.Operands[0], X86Register.Rax, instruction, size);
                EmitLocked(X86Instruction.Binary(X86InstrKind.Cmpxchg, memory, Reg(desired, size)));
                int writes = _owner.FlagsWrites;
                StoreAtomicResult(instruction.Result, X86Register.Rax, size);
                if (instruction.Result is not null && _owner.FlagsWrites == writes)
                {
                    _flagsExchange = instruction;
                    _flagsExchangeWrites = writes;
                }
            }
            else if (usesAccumulator)
            {
                string retry = _owner.CreateLocalLabel(_functionLabel + "_atomic");
                EmitLoadFromMemory(X86Register.Rax, memory, signed: false);
                _owner.DefineLabel(retry);
                LoadOperandInto(value, Scratch1, instruction, size);
                Emit(X86Instruction.Binary(opcode, Reg(Scratch1, Math.Max(size, 4)), Reg(X86Register.Rax, Math.Max(size, 4))));
                EmitLocked(X86Instruction.Binary(X86InstrKind.Cmpxchg, memory, Reg(Scratch1, size)));
                Emit(X86Instruction.ConditionalBranch(X86Condition.Ne, X86Operand.SymbolOperand(retry, 4, X86ObjectRelocationKind.Relative32)));
                StoreAtomicResult(instruction.Result, X86Register.Rax, size);
            }
            else if (instruction.Result is null && atomic.Operation is not (AtomicOperation.Store or AtomicOperation.Exchange))
            {
                X86Operand source = value.Kind == LirOperandKind.Immediate ? LoadOperandForIntegerOperation(value, Scratch1, instruction, size) : Reg(LoadAtomicOperand(value, instruction, size), size);
                EmitLocked(X86Instruction.Binary(opcode, memory, source));
            }
            else
            {
                X86Register exchanged = instruction.Result is null || size == 1 ? Scratch1 : GetWritableRegister(instruction.Result, Scratch1);
                LoadOperandInto(value, exchanged, instruction, size);
                if (atomic.Operation == AtomicOperation.Add)
                    EmitLocked(X86Instruction.Binary(X86InstrKind.Xadd, memory, Reg(exchanged, size)));
                else
                    Emit(X86Instruction.Binary(X86InstrKind.Xchg, memory, Reg(exchanged, size)));
                StoreAtomicResult(instruction.Result, exchanged, size);
            }
        }

        // Nothing may come between the prefix and its instruction, so a byte that i386 cannot name in its register moves first
        private X86Register LoadAtomicOperand(LirOperand operand, LirInstruction instruction, int size)
        {
            X86Register register = LoadOperand(operand, Scratch1, instruction, size);
            if (size > 1 || _owner._machineTarget.Is64Bit)
                return register;
            MoveRegister(Scratch1, register, 4);
            return Scratch1;
        }

        private void StoreAtomicResult(LirVirtualRegister? result, X86Register value, int size)
        {
            if (result is null)
                return;
            X86Register destination = GetWritableRegister(result, value);
            if (size < 4)
                Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(destination, 4), Reg(value, size)));
            else
                MoveRegister(destination, value, size);
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private void EmitLocked(X86Instruction instruction)
        {
            Emit(X86Instruction.Raw([0xF0]));
            Emit(instruction);
        }

        private void EmitStore(LirInstruction instruction)
        {
            if (instruction.Address is null || instruction.Operands.Length == 0)
                throw Unsupported(instruction, "Store instruction expects address and value operand.");
            if (_foldedStores.Remove(instruction))
                return;

            var value = instruction.Operands[0];
            if (IsFloatType(value.Type))
            {
                var fpSize = FloatingStorageSize(value.Type);
                var fpSource = LoadFloatingOperand(value, FpScratch0, instruction);
                if (!TryBuildAddressOperand(instruction.Address, fpSize, Scratch0, Scratch1, instruction, out var fpDestination))
                    fpDestination = RegMem(MaterializeAddress(instruction.Address, Scratch0, instruction), fpSize);
                EmitFloatingStore(fpDestination, fpSource, value.Type);
                return;
            }
            if (value.Type.Type is VectorType vector)
            {
                if (!TryBuildAddressOperand(instruction.Address, vector.FixedSize, Scratch0, Scratch1, instruction, out X86Operand vectorDestination))
                    vectorDestination = RegMem(MaterializeAddress(instruction.Address, Scratch0, instruction), vector.FixedSize);
                EmitOperandToMemory(value, vectorDestination, vector.FixedSize, instruction);
                return;
            }
            var size = SizeOfStorage(value.Type);
            if (IsX86WideInteger(value.Type))
            {
                var destination = MaterializeAddress(instruction.Address, X86Register.Rcx, instruction);
                Emit(X86Instruction.Binary(X86InstrKind.Mov, WideTempMemory(3, 0), Reg(destination, 4)));
                LoadWideIntegerOperand(value, X86Register.Rax, X86Register.Rdx, instruction);
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rcx, 4), WideTempMemory(3, 0)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(X86Register.Rcx, 0, 4), Reg(X86Register.Rax, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(X86Register.Rcx, 4, 4), Reg(X86Register.Rdx, 4)));
                return;
            }
            {
                if (RequiresBlockCopyStorage(value.Type))
                {
                    EmitOperandToMemory(value, AggregateStorage(LirOperand.ForObjectAt(instruction.Address), Scratch0, instruction).WithSize(size), size, instruction);
                    return;
                }

                var scalarSize = RegisterSize(value.Type);
                if (!TryBuildAddressOperand(instruction.Address, scalarSize, Scratch0, X86Register.Invalid, instruction, out var destination))
                    destination = RegMem(MaterializeAddress(instruction.Address, Scratch0, instruction), scalarSize);

                var source = LoadOperandForRead(value, Scratch1, instruction, scalarSize);
                if (source.Kind == X86OperandKind.Memory || scalarSize == 8 && !CanStoreQwordDirectly(source))
                {
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(Scratch1, scalarSize), source));
                    source = Reg(Scratch1, scalarSize);
                }
                Emit(X86Instruction.Binary(X86InstrKind.Mov, destination, source));
            }
        }

        private void EmitZeroMemory(LirInstruction instruction)
        {
            if (instruction.Address is null)
                throw Unsupported(instruction, "ZeroMemory instruction expects address.");
            var size = instruction.Operands.Length == 0 ? SizeOfStorage(instruction.Address.ElementType) : ImmediateToInt32(instruction.Operands[0]);
            var address = MaterializeAddress(instruction.Address, Scratch0, instruction);
            ZeroMemory(RegMem(address, 1), size);
        }

        private void EmitCall(LirInstruction instruction)
        {
            if (instruction.Operands.Length == 0)
                throw Unsupported(instruction, "Call instruction expects callee operand.");

            var preservations = _allocation.GetCallPreservations(_currentInstructionPosition);
            SaveCallPreservations(preservations);
            _useCallPreservationSources = preservations.Length != 0;
            try
            {
                StoreVariadicHomeArea(instruction);

                var copies = new Dictionary<int, int>();
                foreach ((int index, int offset, int size) in CAbi.IndirectVectorCopies(instruction, 1, _owner._target, _stackArgumentSlotSize))
                {
                    if (index != 0)
                        EmitOperandToMemory(instruction.Operands[index], Mem(X86Register.Rsp, offset, size), size, instruction);
                    copies.Add(index, offset);
                }

                var cursor = new AbiCursor();
                AbiLocation hiddenReturnBufferRegister = AbiLocation.None;
                int returnCopy = copies.GetValueOrDefault(0, -1);
                if (instruction.Result is not null && CAbi.RequiresHiddenReturnBuffer(_owner._target, instruction.Result.Type))
                {
                    var loc = CAbi.AssignHiddenReturnBufferLocation(_owner._target, ref cursor, _stackArgumentSlotSize);
                    if (loc.Kind == AbiLocationKind.Stack)
                        StoreHiddenReturnBufferArgument(loc, instruction.Result, returnCopy, instruction);
                    else
                        hiddenReturnBufferRegister = loc;
                }

                var stackArguments = new List<PendingCallArgumentSegment>();
                var registerArguments = new List<PendingCallArgumentSegment>();
                var signature = instruction.CallSignature;
                for (var i = 1; i < instruction.Operands.Length; i++)
                {
                    var operand = instruction.Operands[i];
                    var isVariadicUnnamed = signature is not null && signature.IsVariadic && i - 1 >= signature.Parameters.Length;
                    var value = CAbi.ClassifyValue(_owner._target, operand.Type, isReturn: false, isVariadicUnnamed);
                    CollectArgumentSegments(stackArguments, registerArguments, operand, value, ref cursor, instruction, isVariadicUnnamed, copies.GetValueOrDefault(i, -1));
                }

                EmitPendingCallArgumentSegments(stackArguments, instruction);
                if (instruction.Result is not null && hiddenReturnBufferRegister.Kind != AbiLocationKind.None)
                    StoreHiddenReturnBufferArgument(hiddenReturnBufferRegister, instruction.Result, returnCopy, instruction);
                EmitPendingCallArgumentSegments(registerArguments, instruction);

                EmitSysVX64VariadicVectorRegisterCount(instruction);
                LoadVariadicHomePointer(instruction);

                var callee = instruction.Operands[0];
                if (instruction.IsTailCall)
                {
                    EmitTailJump(callee, instruction);
                }
                else if (callee.Kind == LirOperandKind.Symbol && callee.Symbol is not null)
                {
                    Emit(X86Instruction.Branch(X86InstrKind.Call, X86Operand.SymbolOperand(_owner.GetSymbolLabel(callee.Symbol), 4, X86ObjectRelocationKind.Relative32)));
                }
                else
                {
                    var target = LoadOperandForRead(callee, Scratch0, instruction, _wordSize);
                    if (target.Kind == X86OperandKind.Memory)
                    {
                        Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(Scratch0, _wordSize), target));
                        target = Reg(Scratch0, _wordSize);
                    }
                    Emit(X86Instruction.Branch(X86InstrKind.Call, target));
                }
                _owner.RecordUnwindCall(instruction, instruction.Target is null ? null : _blockLabels[instruction.Target]);
            }
            finally
            {
                _useCallPreservationSources = false;
            }

            if (instruction.Result is not null)
                LoadReturnValue(instruction.Result, instruction);
            RestoreCallPreservations(preservations);
        }

        // The target has to outlive the teardown, which frees the frame and reloads the callee-saved registers
        private void EmitTailJump(LirOperand callee, LirInstruction instruction)
        {
            X86Operand target = callee.Kind == LirOperandKind.Symbol && callee.Symbol is not null
                ? X86Operand.SymbolOperand(_owner.GetSymbolLabel(callee.Symbol), 4, X86ObjectRelocationKind.Relative32)
                : LoadOperandForRead(callee, Scratch0, instruction, _wordSize);
            if (target.Kind == X86OperandKind.Memory || target.Kind == X86OperandKind.Register && IsRestoredByTeardown(target.Register))
            {
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(Scratch0, _wordSize), target));
                target = Reg(Scratch0, _wordSize);
            }

            EmitVzeroupperBefore(X86InstrKind.Call);
            EmitFrameTeardown();
            Emit(X86Instruction.Branch(X86InstrKind.Jmp, target));
        }

        private bool IsRestoredByTeardown(X86Register register)
        {
            if (register == X86Register.Rbp && _allocation.Frame.HasDynamicStack)
                return true;
            foreach (var saved in _savedGeneralRegisters)
            {
                if (ToX86Register(saved, _owner._machineTarget) == register)
                    return true;
            }

            return false;
        }

        // A tail call hands its stack arguments over in the area this function's own arguments came in
        private X86Operand OutgoingArgument(LirInstruction instruction, AbiLocation location, int size)
        {
            int offset = location.StackByteOffset(_stackArgumentSlotSize);
            return instruction.IsTailCall ? Mem(FrameBase, IncomingStackOffset(offset), size) : Mem(X86Register.Rsp, offset, size);
        }

        private void SaveCallPreservations(ImmutableArray<CallPreservation> preservations)
        {
            foreach (var preservation in preservations)
            {
                if (!preservation.NeedsSave)
                    continue;
                var source = ToX86Register(preservation.PhysicalRegister, _owner._machineTarget);
                var size = _wordSize;
                if (preservation.UsesRegister)
                {
                    MoveRegister(ToX86Register(preservation.PreservationRegister, _owner._machineTarget), source, size);
                    continue;
                }
                EmitStoreToStack(source, preservation.StackOffset, size);
            }
        }

        private void RestoreCallPreservations(ImmutableArray<CallPreservation> preservations)
        {
            foreach (var preservation in preservations)
            {
                if (!preservation.NeedsRestore)
                    continue;
                var destination = ToX86Register(preservation.PhysicalRegister, _owner._machineTarget);
                var size = _wordSize;
                if (preservation.UsesRegister)
                {
                    MoveRegister(destination, ToX86Register(preservation.PreservationRegister, _owner._machineTarget), size);
                    continue;
                }
                EmitLoadFromStack(destination, preservation.StackOffset, size, IsSignedIntegerType(preservation.Register.Type));
            }
        }

        private void StoreVariadicHomeArea(LirInstruction instruction)
        {
            if (!TryGetVariadicHome(instruction, out var firstVariadicOperand, out var variadicCount, out var baseOffset, out var homeSlotSize))
                return;

            for (var i = 0; i < variadicCount; i++)
                StoreVariadicHomeValue(instruction, instruction.Operands[firstVariadicOperand + i], checked(baseOffset + i * homeSlotSize), homeSlotSize);
        }

        private void LoadVariadicHomePointer(LirInstruction instruction)
        {
            if (!TryGetVariadicHome(instruction, out _, out var variadicCount, out var baseOffset, out _))
                return;

            if (variadicCount <= 0)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(VarArgsRegister, _wordSize), Reg(VarArgsRegister, _wordSize)));
                return;
            }

            Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(VarArgsRegister, _wordSize), Mem(X86Register.Rsp, baseOffset, _wordSize)));
        }
        private void EmitSysVX64VariadicVectorRegisterCount(LirInstruction instruction)
        {
            var signature = instruction.CallSignature;
            if (!_owner._machineTarget.Is64Bit || TargetRegisterInfo.IsWindowsX64(_owner._target) || signature is null || !signature.IsVariadic)
                return;

            var cursor = new AbiCursor();
            if (instruction.Result is not null && CAbi.RequiresHiddenReturnBuffer(_owner._target, instruction.Result.Type))
                _ = CAbi.AssignHiddenReturnBufferLocation(_owner._target, ref cursor, _stackArgumentSlotSize);

            for (var i = 1; i < instruction.Operands.Length; i++)
            {
                var isVariadicUnnamed = signature.IsVariadic && i - 1 >= signature.Parameters.Length;
                var value = CAbi.ClassifyValue(_owner._target, instruction.Operands[i].Type, isReturn: false, isVariadicUnnamed);
                _ = CAbi.PlaceArgument(value, ref cursor, _stackArgumentSlotSize);
            }

            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(X86Register.Rax, 1), Imm(Math.Min(8, cursor.Vector))));
        }


        private bool TryGetVariadicHome(LirInstruction instruction, out int firstVariadicOperand, out int variadicCount, out int baseOffset, out int homeSlotSize)
        {
            firstVariadicOperand = 0;
            variadicCount = 0;
            baseOffset = 0;
            homeSlotSize = 0;

            var signature = instruction.CallSignature;
            if (signature is null || !signature.IsVariadic || !_owner._machineTarget.Is64Bit || !_owner._target.IsRegisterBytecode)
                return false;

            var fixedCount = signature.Parameters.Length;
            firstVariadicOperand = 1 + fixedCount;
            variadicCount = instruction.Operands.Length - firstVariadicOperand;
            if (variadicCount < 0)
                variadicCount = 0;

            var normalArgumentBytes = CAbi.ComputeOutgoingArgumentAreaSize(
                instruction,
                startOperand: 1,
                _owner._target,
                _stackArgumentSlotSize,
                includeVariadicHomeArea: false);
            homeSlotSize = CAbi.VariadicHomeSlotSize(_owner._target, _stackArgumentSlotSize);
            baseOffset = checked(_allocation.Frame.OutgoingArgumentAreaOffset + AlignUp(normalArgumentBytes, homeSlotSize));
            return true;
        }

        private void StoreVariadicHomeValue(LirInstruction instruction, LirOperand operand, int offset, int homeSlotSize)
        {
            var size = SizeOfStorage(operand.Type);
            if (size > homeSlotSize)
                throw Unsupported(instruction, "Variadic argument does not fit the configured va_list home slot.");

            var destination = Mem(X86Register.Rsp, offset, homeSlotSize);
            ZeroMemory(destination, homeSlotSize);

            if (RequiresBlockCopyStorage(operand.Type))
            {
                var source = MaterializeScalarStorageAddress(operand, Scratch0, instruction);
                EmitMemoryCopy(RegMem(source, 1), destination.WithSize(size), size);
                return;
            }

            if (IsFloatType(operand.Type))
            {
                var fpSource = LoadFloatingOperand(operand, FpScratch0, instruction);
                EmitFloatingStore(destination.WithSize(FloatingStorageSize(operand.Type)), fpSource, operand.Type);
                return;
            }

            var storeSize = Math.Min(RegisterSize(operand.Type), size);
            var sourceOperand = LoadOperandForRead(operand, Scratch0, instruction, storeSize);
            if (sourceOperand.Kind == X86OperandKind.Memory || (storeSize == 8 && (sourceOperand.Kind == X86OperandKind.Immediate || sourceOperand.Kind == X86OperandKind.Symbol)))
            {
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(Scratch0, storeSize), sourceOperand));
                sourceOperand = Reg(Scratch0, storeSize);
            }
            Emit(X86Instruction.Binary(X86InstrKind.Mov, destination.WithSize(storeSize), sourceOperand));
        }

        private void StoreHiddenReturnBufferArgument(AbiLocation loc, LirVirtualRegister result, int copyOffset, LirInstruction instruction)
        {
            X86Register address;
            if (copyOffset >= 0)
            {
                address = loc.Kind == AbiLocationKind.Register ? ToX86Register(loc.Register, _owner._machineTarget) : Scratch0;
                Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(address, _wordSize), Mem(X86Register.Rsp, copyOffset, _wordSize)));
            }
            else
                address = MaterializeVirtualRegisterStorageAddress(result, Scratch0);
            if (loc.Kind == AbiLocationKind.Register)
            {
                MoveRegister(ToX86Register(loc.Register, _owner._machineTarget), address, _wordSize);
                return;
            }
            if (loc.Kind == AbiLocationKind.Stack)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Mov, OutgoingArgument(instruction, loc, _wordSize), Reg(address, _wordSize)));
                return;
            }
            throw Unsupported(instruction, "Unsupported hidden return buffer ABI location.");
        }

        private sealed class X86AsmRegisterBinding
        {
            public GimpleAsmOperand Operand { get; }
            public LirVirtualRegister? Output { get; }
            public LirOperand? Input { get; }
            public QualifiedType Type => Output?.Type ?? Input!.Type;
            public X86AsmRegisterBinding? MatchingOutput { get; set; }
            public X86Register Register { get; set; }
            public X86Register Assigned { get; }

            public X86AsmRegisterBinding(GimpleAsmOperand operand, LirVirtualRegister? output, LirOperand? input, X86Register assigned)
            {
                Operand = operand ?? throw new ArgumentNullException(nameof(operand));
                Output = output;
                Input = input;
                Register = X86Register.Invalid;
                Assigned = assigned;
            }
        }

        private sealed class X86AsmInputMove
        {
            public X86Register Destination { get; }
            public LirOperand? SourceOperand { get; set; }
            public X86Register SourceRegister { get; set; }
            public QualifiedType Type { get; }
            public bool HasRegisterSource => SourceRegister != X86Register.Invalid;

            public X86AsmInputMove(X86Register destination, LirOperand sourceOperand, QualifiedType type)
            {
                Destination = destination;
                SourceOperand = sourceOperand ?? throw new ArgumentNullException(nameof(sourceOperand));
                SourceRegister = X86Register.Invalid;
                Type = type;
            }
        }

        private readonly struct X86AsmRegisterMove
        {
            public X86Register Destination { get; }
            public X86Register Source { get; }
            public QualifiedType Type { get; }

            public X86AsmRegisterMove(X86Register destination, X86Register source, QualifiedType type)
            {
                Destination = destination;
                Source = source;
                Type = type;
            }
        }

        private readonly struct PendingCallArgumentSegment
        {
            public LirOperand Operand { get; }
            public AbiLocation Location { get; }
            public int SourceOffset { get; }
            public int Size { get; }
            public bool IsVariadicUnnamed { get; }
            public AbiRegisterClass RegisterClass { get; }
            public bool PassesAddress { get; }
            public int CopyOffset { get; }

            public PendingCallArgumentSegment(LirOperand operand, AbiLocation location, int sourceOffset, int size, bool isVariadicUnnamed, AbiRegisterClass registerClass, bool passesAddress = false, int copyOffset = -1)
            {
                Operand = operand;
                Location = location;
                SourceOffset = sourceOffset;
                Size = size;
                IsVariadicUnnamed = isVariadicUnnamed;
                RegisterClass = registerClass;
                PassesAddress = passesAddress;
                CopyOffset = copyOffset;
            }
        }

        private void CollectArgumentSegments(
            List<PendingCallArgumentSegment> stackArguments,
            List<PendingCallArgumentSegment> registerArguments,
            LirOperand operand,
            AbiValue value,
            ref AbiCursor cursor,
            LirInstruction instruction,
            bool isVariadicUnnamed,
            int copyOffset)
        {
            if (value.PassingKind == AbiPassingKind.Void)
                return;
            if (value.PassingKind == AbiPassingKind.Unsupported)
                throw Unsupported(instruction, $"Unsupported ABI argument: {operand.Type.ToDisplayString()}.");

            var placement = CAbi.PlaceArgument(value, ref cursor, _stackArgumentSlotSize);
            var placed = placement.Value;

            // An indirect argument is the callee's own object, so the caller hands over its address
            if (placed.PassingKind == AbiPassingKind.Indirect)
            {
                AddPendingCallArgumentSegment(stackArguments, registerArguments, operand, placement.Locations[0], 0, _wordSize, isVariadicUnnamed, AbiRegisterClass.General, passesAddress: true, copyOffset);
                return;
            }

            if (operand.Kind == LirOperandKind.Segments)
            {
                if (!placement.KeepsClassification(value))
                    throw Unsupported(instruction, "Aggregate argument segments do not match where the argument travels.");
                for (var i = 0; i < placed.Segments.Length; i++)
                {
                    var part = operand.Parts[i];
                    AddPendingCallArgumentSegment(stackArguments, registerArguments, part, placement.Locations[i], 0, SizeOfStorage(part.Type), isVariadicUnnamed, placed.Segments[i].RegisterClass);
                }
                return;
            }

            if (placed.PassingKind == AbiPassingKind.MultiRegister)
            {
                for (var i = 0; i < placed.Segments.Length; i++)
                {
                    var segment = placed.Segments[i];
                    AddPendingCallArgumentSegment(stackArguments, registerArguments, operand, placement.Locations[i], segment.Offset, segment.Size, isVariadicUnnamed, segment.RegisterClass);
                }
                return;
            }

            AddPendingCallArgumentSegment(stackArguments, registerArguments, operand, placement.Locations[0], 0, Math.Min(SizeOfStorage(operand.Type), Math.Max(1, placed.Size)), isVariadicUnnamed, AbiRegisterClass.General);
        }

        private static void AddPendingCallArgumentSegment(
            List<PendingCallArgumentSegment> stackArguments,
            List<PendingCallArgumentSegment> registerArguments,
            LirOperand operand,
            AbiLocation location,
            int sourceOffset,
            int size,
            bool isVariadicUnnamed,
            AbiRegisterClass registerClass,
            bool passesAddress = false,
            int copyOffset = -1)
        {
            var segment = new PendingCallArgumentSegment(operand, location, sourceOffset, size, isVariadicUnnamed, registerClass, passesAddress, copyOffset);
            if (location.Kind == AbiLocationKind.Stack)
                stackArguments.Add(segment);
            else
                registerArguments.Add(segment);
        }

        private void EmitPendingCallArgumentSegments(List<PendingCallArgumentSegment> segments, LirInstruction instruction)
        {
            foreach (var segment in segments)
            {
                if (segment.PassesAddress)
                    StoreArgumentAddress(segment.Operand, segment.Location, segment.CopyOffset, instruction);
                else
                    StoreArgumentSegment(segment.Operand, segment.Location, segment.SourceOffset, segment.Size, instruction, segment.IsVariadicUnnamed, segment.RegisterClass);
            }
        }

        private void StoreArgumentAddress(LirOperand operand, AbiLocation location, int copyOffset, LirInstruction instruction)
        {
            X86Register address;
            if (copyOffset >= 0)
            {
                address = location.Kind == AbiLocationKind.Register ? ToX86Register(location.Register, _owner._machineTarget) : Scratch0;
                Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(address, _wordSize), Mem(X86Register.Rsp, copyOffset, _wordSize)));
            }
            else
                address = MaterializeScalarStorageAddress(operand, Scratch0, instruction);
            if (location.Kind == AbiLocationKind.Register)
            {
                MoveRegister(ToX86Register(location.Register, _owner._machineTarget), address, _wordSize);
                return;
            }

            if (location.Kind == AbiLocationKind.Stack)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Mov, OutgoingArgument(instruction, location, _wordSize), Reg(address, _wordSize)));
                return;
            }

            throw Unsupported(instruction, "Unsupported indirect ABI argument location.");
        }

        private void StoreArgumentSegment(LirOperand operand, AbiLocation location, int sourceOffset, int size, LirInstruction instruction, bool isVariadicUnnamed, AbiRegisterClass registerClass)
        {
            if (IsFloatType(operand.Type) && !RequiresBlockCopyStorage(operand.Type))
            {
                // xmm0 may already carry an earlier argument, so no argument is staged through it
                var fpDestination = location.Kind == AbiLocationKind.Register
                    ? ToX86Register(location.Register, _owner._machineTarget)
                    : BlockCopyScratch;
                var fpArgumentSource = LoadFloatingOperand(operand, fpDestination, instruction);
                if (location.Kind == AbiLocationKind.Register)
                {
                    EmitFloatingMove(fpDestination, fpArgumentSource, operand.Type);
                    DuplicateWindowsX64VariadicFloatingArgument(operand, fpDestination, location, isVariadicUnnamed, instruction);
                    return;
                }
                if (location.Kind == AbiLocationKind.Stack)
                {
                    EmitFloatingStore(OutgoingArgument(instruction, location, FloatingStorageSize(operand.Type)), fpArgumentSource, operand.Type);
                    return;
                }
                throw Unsupported(instruction, "Unsupported floating-point ABI argument location.");
            }

            if (operand.Type.Type is VectorType vector)
            {
                if (location.Kind == AbiLocationKind.Register)
                {
                    X86Register vectorDestination = ToX86Register(location.Register, _owner._machineTarget);
                    MoveVector(vectorDestination, LoadVector(operand, vectorDestination), vector.FixedSize);
                    return;
                }
                if (location.Kind != AbiLocationKind.Stack)
                    throw Unsupported(instruction, "Unsupported vector ABI argument location.");
                EmitOperandToMemory(operand, OutgoingArgument(instruction, location, vector.FixedSize), vector.FixedSize, instruction);
                return;
            }

            if (location.Kind == AbiLocationKind.Register)
            {
                if (RequiresBlockCopyStorage(operand.Type))
                {
                    var source = AggregateStorage(operand, Scratch0, instruction);
                    EmitSegmentLoad(registerClass, ToX86Register(location.Register, _owner._machineTarget),
                        Displaced(source, sourceOffset).WithSize(Math.Min(RegisterSize(operand.Type), size)));
                }
                else
                {
                    var source = LoadOperandForRead(operand, Scratch0, instruction, Math.Min(RegisterSize(operand.Type), size));
                    MoveIntoRegister(ToX86Register(location.Register, _owner._machineTarget), source, Math.Min(_wordSize, Math.Max(1, size)));
                }
                return;
            }

            if (location.Kind == AbiLocationKind.Stack)
            {
                var destination = OutgoingArgument(instruction, location, Math.Max(1, size));
                if (RequiresBlockCopyStorage(operand.Type))
                    EmitMemoryCopy(Displaced(AggregateStorage(operand, Scratch0, instruction), sourceOffset), destination, size);
                else
                {
                    var storeSize = Math.Min(RegisterSize(operand.Type), size);
                    var source = LoadOperandForRead(operand, Scratch0, instruction, storeSize);
                    if (source.Kind == X86OperandKind.Memory || (storeSize == 8 && (source.Kind == X86OperandKind.Immediate || source.Kind == X86OperandKind.Symbol)))
                    {
                        Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(Scratch0, storeSize), source));
                        source = Reg(Scratch0, storeSize);
                    }
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, destination.WithSize(storeSize), source));
                }
                return;
            }

            throw Unsupported(instruction, "Unsupported ABI argument location.");
        }

        private void DuplicateWindowsX64VariadicFloatingArgument(LirOperand operand, X86Register source, AbiLocation location, bool isVariadicUnnamed, LirInstruction instruction)
        {
            if (!isVariadicUnnamed || !_owner._machineTarget.Is64Bit || !TargetRegisterInfo.IsWindowsX64(_owner._target) || location.Kind != AbiLocationKind.Register)
                return;

            var vectorRegisters = TargetRegisterInfo.VectorArgumentRegisters(_owner._target);
            var integerRegisters = TargetRegisterInfo.IntegerArgumentRegisters(_owner._target);
            var machineRegister = ToMachineRegister(source);
            var slot = vectorRegisters.IndexOf(machineRegister);
            if (slot < 0 || slot >= integerRegisters.Length)
                return;

            var size = FloatingStorageSize(operand.Type);
            var temp = _allocation.Frame.FloatingImmediateTempOffset;
            EmitFloatingStore(Mem(FrameBase, temp, size), source, operand.Type);
            EmitLoadFromMemory(ToX86Register(integerRegisters[slot], _owner._machineTarget), Mem(FrameBase, temp, Math.Min(_wordSize, size)), false);
        }

        private static MachineRegister ToMachineRegister(X86Register register)
        {
            return register switch
            {
                X86Register.Xmm0 => MachineRegister.V0,
                X86Register.Xmm1 => MachineRegister.V1,
                X86Register.Xmm2 => MachineRegister.V2,
                X86Register.Xmm3 => MachineRegister.V3,
                X86Register.Xmm4 => MachineRegister.V4,
                X86Register.Xmm5 => MachineRegister.V5,
                X86Register.Xmm6 => MachineRegister.V6,
                X86Register.Xmm7 => MachineRegister.V7,
                X86Register.Xmm8 => MachineRegister.V8,
                X86Register.Xmm9 => MachineRegister.V9,
                X86Register.Xmm10 => MachineRegister.V10,
                X86Register.Xmm11 => MachineRegister.V11,
                X86Register.Xmm12 => MachineRegister.V12,
                X86Register.Xmm13 => MachineRegister.V13,
                X86Register.Xmm14 => MachineRegister.V14,
                X86Register.Xmm15 => MachineRegister.V15,
                _ => MachineRegister.Invalid,
            };
        }

        // No value lives in a caller-saved register across an unwind, so any of them can hold the selector while the exception moves into its register
        private void EmitLandingPad(LirInstruction instruction)
        {
            X86Register selector = ToX86Register(CAbi.LandingPadSelectorRegister(_owner._target), _owner._machineTarget);
            if (instruction.Result is LirVirtualRegister exception)
            {
                if (GetWritableRegister(exception, X86Register.Rax) == selector)
                {
                    MoveRegister(X86Register.Rcx, selector, 4);
                    selector = X86Register.Rcx;
                }
                LoadReturnValue(exception, instruction);
            }

            if (instruction.ParallelCopies is [LirParallelCopy copy])
            {
                X86Register destination = GetWritableRegister(copy.Destination, selector);
                MoveRegister(destination, selector, 4);
                StoreWritableRegisterIfSpilled(copy.Destination, destination);
            }
        }

        private void LoadReturnValue(LirVirtualRegister destination, LirInstruction instruction)
        {
            var value = CAbi.ClassifyValue(_owner._target, destination.Type, isReturn: true, isVariadicUnnamedArgument: false);
            if (IsFloatType(destination.Type))
            {
                if (value.PassingKind != AbiPassingKind.Scalar)
                    throw Unsupported(instruction, "Unsupported floating-point return ABI value.");
                var fpSegment = value.Segments.Length != 0 ? value.Segments[0] : new AbiSegment(0, value.Size, AbiRegisterClass.Vector);
                var fpReg = fpSegment.ReturnRegisters.Length == 0 ? MachineRegister.V0 : fpSegment.ReturnRegisters[0];
                var fpWritable = GetWritableRegister(destination, ToX86Register(fpReg, _owner._machineTarget));
                EmitFloatingMove(fpWritable, ToX86Register(fpReg, _owner._machineTarget), destination.Type);
                StoreWritableRegisterIfSpilled(destination, fpWritable);
                return;
            }
            if (value.PassingKind == AbiPassingKind.Indirect && destination.Type.Type is VectorType buffered)
            {
                EmitMemoryToDestination(RegMem(X86Register.Rax, buffered.FixedSize), destination, buffered.FixedSize);
                return;
            }
            if (value.PassingKind == AbiPassingKind.Void || value.PassingKind == AbiPassingKind.Indirect)
                return;

            if (value.PassingKind == AbiPassingKind.Scalar && value.Size == 16 && GimpleTypes.IsIntegerLike(destination.Type))
            {
                Emit(X86Instruction.Binary(X86InstrKind.Movdqu, FrameStorage(destination).WithSize(16), Reg(X86Register.Xmm0, 16)));
                return;
            }
            if (value.PassingKind == AbiPassingKind.Scalar && destination.Type.Type is VectorType vector)
            {
                X86Register vectorWritable = GetWritableRegister(destination, X86Register.Xmm0);
                MoveVector(vectorWritable, X86Register.Xmm0, vector.FixedSize);
                StoreWritableRegisterIfSpilled(destination, vectorWritable);
                return;
            }

            if (value.PassingKind == AbiPassingKind.Scalar)
            {
                var segment = value.Segments.Length != 0 ? value.Segments[0] : new AbiSegment(0, value.Size, AbiRegisterClass.General);
                var reg = segment.ReturnRegisters.Length == 0 ? MachineRegister.X0 : segment.ReturnRegisters[0];
                var writable = GetWritableRegister(destination, ToX86Register(reg, _owner._machineTarget));
                MoveRegister(writable, ToX86Register(reg, _owner._machineTarget), RegisterSize(destination.Type));
                StoreWritableRegisterIfSpilled(destination, writable);
                return;
            }

            if (value.PassingKind == AbiPassingKind.MultiRegister)
            {
                var storage = FrameStorage(destination);
                var loadCursor = new AbiCursor();
                foreach (var segment in value.Segments)
                {
                    var reg = NextReturnRegister(segment, ref loadCursor);
                    EmitSegmentStore(segment.RegisterClass, reg, Displaced(storage, segment.Offset).WithSize(Math.Min(segment.Size, _wordSize)));
                }
                return;
            }

            throw Unsupported(instruction, "Unsupported return ABI value.");
        }

        private void EmitVaStart(LirInstruction instruction)
        {
            if (instruction.Operands.Length == 1)
            {
                EmitVaStartStore(instruction);
                return;
            }

            if (instruction.Result is null)
                return;
            var dst = GetWritableRegister(instruction.Result, Scratch0);
            if (_allocation.Frame.HasVarArgsPointer)
                EmitLoadFromStack(dst, _allocation.Frame.VarArgsPointerOffset, _wordSize, false);
            else
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(dst, _wordSize), Reg(dst, _wordSize)));
            StoreWritableRegisterIfSpilled(instruction.Result, dst);
        }

        private void EmitVaStartStore(LirInstruction instruction)
        {
            var ap = LoadOperand(instruction.Operands[0], Scratch0, instruction, _wordSize);
            if (_sysVX64RegisterSaveAreaOffset >= 0)
            {
                var cursor = ComputeNamedArgumentCursor();
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(ap, 0, 4), Imm(cursor.Integer * 8)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(ap, 4, 4), Imm(SysVX64FpSaveAreaOffset + cursor.Vector * 16)));
                Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(Scratch1, _wordSize), Mem(FrameBase, IncomingStackOffset(cursor.Stack * _stackArgumentSlotSize), _wordSize)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(ap, 8, _wordSize), Reg(Scratch1, _wordSize)));
                Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(Scratch1, _wordSize), Mem(FrameBase, _sysVX64RegisterSaveAreaOffset, _wordSize)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(ap, 16, _wordSize), Reg(Scratch1, _wordSize)));
                return;
            }

            if (_allocation.Frame.HasVarArgsPointer)
                EmitLoadFromStack(Scratch1, _allocation.Frame.VarArgsPointerOffset, _wordSize, false);
            else
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(Scratch1, _wordSize), Reg(Scratch1, _wordSize)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, RegMem(ap, _wordSize), Reg(Scratch1, _wordSize)));
        }

        private AbiCursor ComputeNamedArgumentCursor()
        {
            var cursor = new AbiCursor();
            if (_allocation.Frame.HasHiddenReturnBuffer)
                _ = CAbi.AssignHiddenReturnBufferLocation(_owner._target, ref cursor, _stackArgumentSlotSize);
            var functionType = _function.Symbol?.FunctionType;
            if (functionType is not null)
            {
                foreach (var parameter in functionType.Parameters)
                {
                    var value = CAbi.ClassifyValue(_owner._target, parameter.Type, isReturn: false, isVariadicUnnamedArgument: false);
                    _ = CAbi.AssignArgumentLocation(value, ref cursor, _stackArgumentSlotSize);
                }
            }
            return cursor;
        }

        private void EmitVaArg(LirInstruction instruction)
        {
            if (instruction.Operands.Length is not (4 or 5))
                throw Unsupported(instruction, "VaArg expects a va_list pointer, kind, size, and alignment.");
            if (instruction.Result is null)
                return;

            var kind = ImmediateToInt32(instruction.Operands[1]);
            var size = Math.Max(1, ImmediateToInt32(instruction.Operands[2]));
            var align = Math.Max(1, ImmediateToInt32(instruction.Operands[3]));

            if (_owner._machineTarget.Is64Bit && !TargetRegisterInfo.IsWindowsX64(_owner._target))
                EmitSysVX64VaArg(instruction, kind, size, align);
            else
                EmitPointerVaArg(instruction, size, Math.Min(align, _wordSize));
        }

        private void EmitPointerVaArg(LirInstruction instruction, int size, int align)
        {
            var apAddress = LoadOperand(instruction.Operands[0], Scratch0, instruction, _wordSize);
            EmitLoadFromMemory(Scratch1, RegMem(apAddress, _wordSize), false);
            AlignPointerRegister(Scratch1, align);
            bool indirect = TargetRegisterInfo.IsWindowsX64(_owner._target) && size > 8;
            int slotSize = indirect ? _wordSize : AlignUp(size, _wordSize);
            var dst = GetWritableRegister(instruction.Result!, Scratch0);
            MoveRegister(dst, Scratch1, _wordSize);
            Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(Scratch1, _wordSize), Imm(slotSize)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, RegMem(apAddress, _wordSize), Reg(Scratch1, _wordSize)));
            if (indirect)
                EmitLoadFromMemory(dst, RegMem(dst, _wordSize), false);
            StoreWritableRegisterIfSpilled(instruction.Result!, dst);
        }

        private void EmitSysVX64VaArg(LirInstruction instruction, int kind, int size, int align)
        {
            var ap = LoadOperand(instruction.Operands[0], Scratch0, instruction, _wordSize);
            var overflowLabel = _owner.CreateLocalLabel(_functionLabel + "_va_overflow");
            var doneLabel = _owner.CreateLocalLabel(_functionLabel + "_va_done");

            if (instruction.Operands.Length == 5 && instruction.Operands[4].Type.Type is PointerType pointer &&
                CAbi.GathersVariadicAggregate(_owner._target, pointer.PointeeType, out AbiValue value))
            {
                EmitSysVX64GatheredVaArg(instruction, ap, value, overflowLabel);
            }
            else if (kind == 1 && size <= 8)
            {
                EmitSysVX64RegisterVaArg(ap, offsetField: 4, registerSaveAreaLimit: SysVX64RegisterSaveAreaSize, needed: 16, overflowLabel);
            }
            else if (kind == 0 && size <= 16)
            {
                EmitSysVX64RegisterVaArg(ap, offsetField: 0, registerSaveAreaLimit: SysVX64GpSaveAreaSize, needed: AlignUp(size, 8), overflowLabel);
            }
            else
            {
                Emit(X86Instruction.Branch(X86InstrKind.Jmp, X86Operand.SymbolOperand(overflowLabel, 4, X86ObjectRelocationKind.Relative32)));
            }

            Emit(X86Instruction.Branch(X86InstrKind.Jmp, X86Operand.SymbolOperand(doneLabel, 4, X86ObjectRelocationKind.Relative32)));
            _owner.DefineLabel(overflowLabel);
            EmitSysVX64OverflowVaArg(ap, size, align);
            _owner.DefineLabel(doneLabel);

            var dst = GetWritableRegister(instruction.Result!, Scratch0);
            MoveRegister(dst, Scratch1, _wordSize);
            StoreWritableRegisterIfSpilled(instruction.Result!, dst);
        }

        private void EmitSysVX64RegisterVaArg(X86Register ap, int offsetField, int registerSaveAreaLimit, int needed, string overflowLabel)
        {
            EmitLoadFromMemory(Scratch1, Mem(ap, offsetField, 4), false);
            Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(Scratch1, 4), Imm(registerSaveAreaLimit - needed)));
            Emit(X86Instruction.ConditionalBranch(X86Condition.A, X86Operand.SymbolOperand(overflowLabel, 4, X86ObjectRelocationKind.Relative32)));
            EmitLoadFromMemory(Scratch0, Mem(ap, 16, _wordSize), false);
            Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(Scratch0, _wordSize), Reg(Scratch1, _wordSize)));
            Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(Scratch1, 4), Imm(needed)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(ap, offsetField, 4), Reg(Scratch1, 4)));
            MoveRegister(Scratch1, Scratch0, _wordSize);
        }

        private void EmitSysVX64GatheredVaArg(LirInstruction instruction, X86Register ap, AbiValue value, string overflowLabel)
        {
            int vectors = value.Segments.Count(static segment => segment.RegisterClass == AbiRegisterClass.Vector);
            int generals = value.Segments.Length - vectors;
            if (generals != 0)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Cmp, Mem(ap, 0, 4), Imm(SysVX64GpSaveAreaSize - generals * 8)));
                Emit(X86Instruction.ConditionalBranch(X86Condition.A, X86Operand.SymbolOperand(overflowLabel, 4, X86ObjectRelocationKind.Relative32)));
            }
            Emit(X86Instruction.Binary(X86InstrKind.Cmp, Mem(ap, 4, 4), Imm(SysVX64RegisterSaveAreaSize - vectors * 16)));
            Emit(X86Instruction.ConditionalBranch(X86Condition.A, X86Operand.SymbolOperand(overflowLabel, 4, X86ObjectRelocationKind.Relative32)));

            foreach (AbiSegment segment in value.Segments)
            {
                bool vector = segment.RegisterClass == AbiRegisterClass.Vector;
                X86InstrKind move = segment.Size == 4 ? X86InstrKind.Movss : X86InstrKind.Movsd;
                EmitLoadFromMemory(Scratch1, Mem(ap, vector ? 4 : 0, 4), false);
                Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(Scratch1, _wordSize), Mem(ap, 16, _wordSize)));
                Emit(X86Instruction.Binary(move, Reg(FpScratch0, segment.Size), Mem(Scratch1, 0, segment.Size)));
                Emit(X86Instruction.Binary(X86InstrKind.Add, Mem(ap, vector ? 4 : 0, 4), Imm(vector ? 16 : 8)));
                X86Register gathered = LoadOperand(instruction.Operands[4], Scratch1, instruction, _wordSize);
                Emit(X86Instruction.Binary(move, Mem(gathered, segment.Offset, segment.Size), Reg(FpScratch0, segment.Size)));
            }
            MoveRegister(Scratch1, LoadOperand(instruction.Operands[4], Scratch1, instruction, _wordSize), _wordSize);
        }

        private void EmitSysVX64OverflowVaArg(X86Register ap, int size, int align)
        {
            EmitLoadFromMemory(Scratch1, Mem(ap, 8, _wordSize), false);
            AlignPointerRegister(Scratch1, align);
            MoveRegister(Scratch0, Scratch1, _wordSize);
            Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(Scratch0, _wordSize), Imm(AlignUp(size, _wordSize))));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(ap, 8, _wordSize), Reg(Scratch0, _wordSize)));
        }

        private void AlignPointerRegister(X86Register register, int alignment)
        {
            if (alignment <= 1)
                return;
            Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(register, _wordSize), Imm(alignment - 1)));
            Emit(X86Instruction.Binary(X86InstrKind.And, Reg(register, _wordSize), Imm(-alignment)));
        }

        private void EmitBranch(LirInstruction instruction)
        {
            if (instruction.Operands.Length == 2 && IsComparisonOperator(instruction.Operator))
            {
                EmitComparisonBranch(instruction);
                return;
            }

            if (instruction.Operands.Length != 1)
                throw Unsupported(instruction, "Branch expects one condition operand or two comparison operands.");
            var condition = instruction.Operands[0];
            var trueFallsThrough = IsFallthroughTarget(instruction.TrueTarget);
            var falseFallsThrough = IsFallthroughTarget(instruction.FalseTarget);
            if (IsFloatType(condition.Type))
            {
                var fpReg = LoadFloatingOperand(condition, FpScratch0, instruction);
                Emit(X86Instruction.Binary(FloatingCompareOpcode(condition.Type),
                    Reg(fpReg, FloatingStorageSize(condition.Type)), Reg(LoadFloatingZero(FpScratch1, condition.Type), FloatingStorageSize(condition.Type))));
                if (trueFallsThrough && !falseFallsThrough)
                {
                    Emit(X86Instruction.ConditionalBranch(X86Condition.P, Label(instruction.TrueTarget)));
                    Emit(X86Instruction.ConditionalBranch(X86Condition.E, Label(instruction.FalseTarget)));
                    return;
                }
                Emit(X86Instruction.ConditionalBranch(X86Condition.P, Label(instruction.TrueTarget)));
                Emit(X86Instruction.ConditionalBranch(X86Condition.Ne, Label(instruction.TrueTarget)));
                if (!falseFallsThrough)
                    EmitJump(instruction.FalseTarget);
                return;
            }
            if (IsX86WideInteger(condition.Type))
            {
                LoadWideIntegerOperand(condition, X86Register.Rax, X86Register.Rdx, instruction);
                Emit(X86Instruction.Binary(X86InstrKind.Or, Reg(X86Register.Rax, 4), Reg(X86Register.Rdx, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 4)));
                if (trueFallsThrough && !falseFallsThrough)
                {
                    Emit(X86Instruction.ConditionalBranch(X86Condition.E, Label(instruction.FalseTarget)));
                    return;
                }
                Emit(X86Instruction.ConditionalBranch(X86Condition.Ne, Label(instruction.TrueTarget)));
                if (!falseFallsThrough)
                    EmitJump(instruction.FalseTarget);
                return;
            }
            EmitZeroComparison(condition, instruction, RegisterSize(condition.Type), X86Condition.Ne);
            if (trueFallsThrough && !falseFallsThrough)
            {
                Emit(X86Instruction.ConditionalBranch(X86Condition.E, Label(instruction.FalseTarget)));
                return;
            }
            Emit(X86Instruction.ConditionalBranch(X86Condition.Ne, Label(instruction.TrueTarget)));
            if (!falseFallsThrough)
                EmitJump(instruction.FalseTarget);
        }

        private void EmitComparisonBranch(LirInstruction instruction)
        {
            var left = instruction.Operands[0];
            var right = instruction.Operands[1];

            if (IsFloatType(left.Type) || IsFloatType(right.Type))
            {
                var comparisonType = SelectFloatingOperationType(left.Type, right.Type, IsFloatType(left.Type) ? left.Type : right.Type);
                var (compared, against, relation) = OrientFloatingComparison(left, right, instruction.Operator);
                var (leftRegister, rightOperand) = LoadFloatingComparison(compared, against, comparisonType, instruction);
                Emit(X86Instruction.Binary(FloatingCompareOpcode(comparisonType), Reg(leftRegister, FloatingStorageSize(comparisonType)), rightOperand));
                EmitFloatingComparisonBranch(instruction, relation);
                return;
            }

            if (IsX86WideInteger(left.Type) || IsX86WideInteger(right.Type))
            {
                EmitWideComparisonBranch(instruction);
                return;
            }

            var size = Math.Max(RegisterSize(left.Type), RegisterSize(right.Type));
            X86Condition condition = SelectIntegerComparisonCondition(instruction.Operator, IsSignedIntegerType(left.Type));
            EmitIntegerComparison(left, right, instruction, size, condition);
            if (PrefersInvertedBranch(instruction))
            {
                Emit(X86Instruction.ConditionalBranch(InvertCondition(condition), Label(instruction.FalseTarget)));
                return;
            }

            Emit(X86Instruction.ConditionalBranch(condition, Label(instruction.TrueTarget)));
            if (!IsFallthroughTarget(instruction.FalseTarget))
                EmitJump(instruction.FalseTarget);
        }

        /// <summary>Reports whether the true target falls through, so branching on the negated condition removes the jump</summary>
        private bool PrefersInvertedBranch(LirInstruction instruction)
            => IsFallthroughTarget(instruction.TrueTarget) && !IsFallthroughTarget(instruction.FalseTarget);

        private static X86Condition InvertCondition(X86Condition condition)
            => (X86Condition)((byte)condition ^ 1);

        private void EmitFloatingComparisonBranch(LirInstruction instruction, string op)
        {
            switch (op)
            {
                case "==":
                    Emit(X86Instruction.ConditionalBranch(X86Condition.P, Label(instruction.FalseTarget)));
                    if (PrefersInvertedBranch(instruction))
                    {
                        Emit(X86Instruction.ConditionalBranch(X86Condition.Ne, Label(instruction.FalseTarget)));
                        return;
                    }
                    Emit(X86Instruction.ConditionalBranch(X86Condition.E, Label(instruction.TrueTarget)));
                    break;
                case "!=":
                    Emit(X86Instruction.ConditionalBranch(X86Condition.P, Label(instruction.TrueTarget)));
                    if (PrefersInvertedBranch(instruction))
                    {
                        Emit(X86Instruction.ConditionalBranch(X86Condition.E, Label(instruction.FalseTarget)));
                        return;
                    }
                    Emit(X86Instruction.ConditionalBranch(X86Condition.Ne, Label(instruction.TrueTarget)));
                    break;
                // An unordered result leaves CF set, so the inverted condition also selects the false target
                case ">":
                    if (PrefersInvertedBranch(instruction))
                    {
                        Emit(X86Instruction.ConditionalBranch(X86Condition.Be, Label(instruction.FalseTarget)));
                        return;
                    }
                    Emit(X86Instruction.ConditionalBranch(X86Condition.A, Label(instruction.TrueTarget)));
                    break;
                case ">=":
                    if (PrefersInvertedBranch(instruction))
                    {
                        Emit(X86Instruction.ConditionalBranch(X86Condition.B, Label(instruction.FalseTarget)));
                        return;
                    }
                    Emit(X86Instruction.ConditionalBranch(X86Condition.Ae, Label(instruction.TrueTarget)));
                    break;
                default:
                    throw Unsupported(instruction, $"Unsupported floating-point comparison branch operator '{op}'.");
            }

            if (!IsFallthroughTarget(instruction.FalseTarget))
                EmitJump(instruction.FalseTarget);
        }

        private void EmitWideComparisonBranch(LirInstruction instruction)
        {
            StoreWideIntegerOperandToTemp(instruction.Operands[1], 0, instruction);
            LoadWideIntegerOperand(instruction.Operands[0], X86Register.Rax, X86Register.Rdx, instruction);

            if (instruction.Operator is "==" or "!=")
            {
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rax, 4), WideTempMemory(0, 0)));
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(X86Register.Rdx, 4), WideTempMemory(0, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Or, Reg(X86Register.Rax, 4), Reg(X86Register.Rdx, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(X86Register.Rax, 4), Reg(X86Register.Rax, 4)));
                Emit(X86Instruction.ConditionalBranch(instruction.Operator == "==" ? X86Condition.E : X86Condition.Ne, Label(instruction.TrueTarget)));
                if (!IsFallthroughTarget(instruction.FalseTarget))
                    EmitJump(instruction.FalseTarget);
                return;
            }

            var signed = IsSignedIntegerType(instruction.Operands[0].Type);
            Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.Rdx, 4), WideTempMemory(0, 4)));
            var highTrue = instruction.Operator switch
            {
                "<" or "<=" => signed ? X86Condition.L : X86Condition.B,
                ">" or ">=" => signed ? X86Condition.G : X86Condition.A,
                _ => throw Unsupported(instruction, $"Unsupported wide comparison branch operator '{instruction.Operator}'."),
            };
            var highFalse = instruction.Operator switch
            {
                "<" or "<=" => signed ? X86Condition.G : X86Condition.A,
                ">" or ">=" => signed ? X86Condition.L : X86Condition.B,
                _ => throw Unsupported(instruction, $"Unsupported wide comparison branch operator '{instruction.Operator}'."),
            };
            Emit(X86Instruction.ConditionalBranch(highTrue, Label(instruction.TrueTarget)));
            Emit(X86Instruction.ConditionalBranch(highFalse, Label(instruction.FalseTarget)));
            Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.Rax, 4), WideTempMemory(0, 0)));
            var lowCondition = instruction.Operator switch
            {
                "<" => X86Condition.B,
                "<=" => X86Condition.Be,
                ">" => X86Condition.A,
                ">=" => X86Condition.Ae,
                _ => throw Unsupported(instruction, $"Unsupported wide comparison branch operator '{instruction.Operator}'."),
            };
            Emit(X86Instruction.ConditionalBranch(lowCondition, Label(instruction.TrueTarget)));
            if (!IsFallthroughTarget(instruction.FalseTarget))
                EmitJump(instruction.FalseTarget);
        }

        private static X86Condition SelectIntegerComparisonCondition(string op, bool signed)
            => op switch
            {
                "==" => X86Condition.E,
                "!=" => X86Condition.Ne,
                "<" => signed ? X86Condition.L : X86Condition.B,
                "<=" => signed ? X86Condition.Le : X86Condition.Be,
                ">" => signed ? X86Condition.G : X86Condition.A,
                ">=" => signed ? X86Condition.Ge : X86Condition.Ae,
                _ => throw new ArgumentOutOfRangeException(nameof(op)),
            };

        private static bool IsComparisonOperator(string op)
            => op is "==" or "!=" or "<" or "<=" or ">" or ">=";

        private void EmitSwitch(LirInstruction instruction)
        {
            if (instruction.Operands.Length == 0)
                throw Unsupported(instruction, "Switch expects selector operand.");
            if (IsX86WideInteger(instruction.Operands[0].Type))
            {
                LoadWideIntegerOperand(instruction.Operands[0], X86Register.Rax, X86Register.Rdx, instruction);
                foreach (var switchCase in instruction.SwitchCases)
                {
                    var next = _owner.CreateLocalLabel(_functionLabel + "_i64_switch_next");
                    var value = unchecked((ulong)ImmediateToInt64(switchCase.Value));
                    Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.Rdx, 4), Imm(unchecked((int)(value >> 32)))));
                    Emit(X86Instruction.ConditionalBranch(X86Condition.Ne, X86Operand.SymbolOperand(next, 4, X86ObjectRelocationKind.Relative32)));
                    Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(X86Register.Rax, 4), Imm(unchecked((int)value))));
                    Emit(X86Instruction.ConditionalBranch(X86Condition.E, Label(switchCase.Target)));
                    _owner.DefineLabel(next);
                }
                EmitJump(instruction.Target);
                return;
            }
            var size = RegisterSize(instruction.Operands[0].Type);
            if (TryEmitSwitchTable(instruction, size))
                return;
            var reg = LoadOperand(instruction.Operands[0], Scratch0, instruction, size);
            foreach (var switchCase in instruction.SwitchCases)
            {
                var caseValue = ImmediateToInt64(switchCase.Value);
                if (size == 8 && !FitsSignedInt32(caseValue))
                {
                    MoveIntoRegister(Scratch1, Imm(caseValue), size);
                    Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(reg, size), Reg(Scratch1, size)));
                }
                else
                {
                    Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(reg, size), Imm(caseValue)));
                }
                Emit(X86Instruction.ConditionalBranch(X86Condition.E, Label(switchCase.Target)));
            }
            EmitJump(instruction.Target);
        }

        private bool TryEmitSwitchTable(LirInstruction instruction, int size)
        {
            if (!LirJumpTable.SupportsSelector(_owner._target, size))
                return false;

            var values = new long[instruction.SwitchCases.Length];
            for (var i = 0; i < values.Length; i++)
                values[i] = ImmediateToInt64(instruction.SwitchCases[i].Value);
            if (!LirJumpTable.TryPlan(instruction.SwitchCases, values, instruction.Target,
                    size, IsSignedIntegerType(instruction.Operands[0].Type), out var plan))
                return false;

            var targetLabels = new string[plan.Targets.Length];
            for (var i = 0; i < targetLabels.Length; i++)
            {
                if (!_blockLabels.TryGetValue(plan.Targets[i], out var targetLabel))
                    return false;
                targetLabels[i] = targetLabel;
            }

            // A write at the selector width clears the rest of the register, which the scaled index needs
            var biased = plan.Minimum != 0;
            var index = LoadOperand(instruction.Operands[0], Scratch0, instruction, size);
            if (index != Scratch0 && (biased || size < _wordSize))
            {
                MoveRegister(Scratch0, index, size);
                index = Scratch0;
            }

            if (biased)
            {
                // sub takes a 32-bit immediate, which covers every bias of a 32-bit selector
                if (size <= 4 || FitsSignedInt32(plan.Minimum))
                {
                    Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(index, size), Imm(unchecked((int)plan.Minimum))));
                }
                else
                {
                    MoveIntoRegister(Scratch1, Imm(plan.Minimum), size);
                    Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(index, size), Reg(Scratch1, size)));
                }
            }

            Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(index, size), Imm(plan.Targets.Length - 1)));
            Emit(X86Instruction.ConditionalBranch(X86Condition.A, Label(instruction.Target)));

            // A 32-bit subtract already cleared the upper half, so the index scales as a full pointer
            bool relative = _owner._options.PositionIndependentCode && _owner._machineTarget.Is64Bit;
            EmitSymbolAddress(Scratch1, _owner.CreateJumpTable(targetLabels, relative));
            if (!relative)
            {
                Emit(X86Instruction.Branch(X86InstrKind.Jmp, X86Operand.Memory(Scratch1, 0, _wordSize, index, _wordSize)));
                return true;
            }
            Emit(X86Instruction.Binary(X86InstrKind.Movsxd, Reg(Scratch0, 8), X86Operand.Memory(Scratch1, 0, 4, index, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(Scratch0, 8), Reg(Scratch1, 8)));
            Emit(X86Instruction.Branch(X86InstrKind.Jmp, Reg(Scratch0, 8)));
            return true;
        }

        private void EmitReturn(LirInstruction instruction)
        {
            if (instruction.Operands.Length == 1 && instruction.Operands[0].Kind == LirOperandKind.Segments)
                MoveReturnSegments(instruction);
            else if (instruction.Operator == LirInstruction.BufferReturn)
                EmitLoadFromStack(X86Register.Rax, _allocation.Frame.HiddenReturnBufferOffset, _wordSize, false);
            else if (instruction.Operands.Length != 0)
                StoreReturnValue(instruction.Operands[0], instruction);
            if (_fallthroughBlock is null && !_epilogueEmitted)
                return;
            // An epilogue that is nothing but ret costs less in place than the jump to it
            if (!_allocation.Frame.HasDynamicStack && _frameSize == 0 && _savedGeneralRegisters.Count == 0 && _savedVectorRegisters.Count == 0)
                Emit(X86Instruction.Ret());
            else
                Emit(X86Instruction.Branch(X86InstrKind.Jmp, X86Operand.SymbolOperand(_epilogueLabel, 4, X86ObjectRelocationKind.Relative32)));
        }

        private void MoveReturnSegments(LirInstruction instruction)
        {
            var value = CAbi.ClassifyValue(_owner._target, _function.Symbol!.FunctionType!.ReturnType, isReturn: true, isVariadicUnnamedArgument: false);
            var parts = instruction.Operands[0].Parts;
            var destinations = new MachineRegister[parts.Length];
            var sources = new MachineRegister[parts.Length];
            for (var i = 0; i < destinations.Length; i++)
            {
                destinations[i] = CAbi.SegmentReturnRegister(value, i);
                sources[i] = _allocation.TryGetPhysicalRegister(parts[i], out var register) ? register : MachineRegister.Invalid;
            }

            var generalScratch = !_owner._machineTarget.Is64Bit ? MachineRegister.X1
                : TargetRegisterInfo.IsWindowsX64(_owner._target) ? MachineRegister.X6 : MachineRegister.X8;
            var vectorScratch = ToMachineRegister(BlockCopyScratch);
            foreach (var (move, from, to) in RegisterMoveSequencer.Order(destinations, sources,
                register => register >= MachineRegister.V0 && register <= MachineRegister.V31 ? vectorScratch : generalScratch))
            {
                var destination = ToX86Register(to, _owner._machineTarget);
                var type = move < 0 ? null : (QualifiedType?)parts[move].Type;
                if (from != MachineRegister.Invalid)
                {
                    var source = ToX86Register(from, _owner._machineTarget);
                    if (IsXmmRegister(destination))
                        EmitFloatingMove(destination, source, type ?? new QualifiedType(TypeCatalog.Instance.Double));
                    else
                        MoveRegister(destination, source, _wordSize);
                }
                else if (IsXmmRegister(destination))
                {
                    EmitFloatingMove(destination, LoadFloatingOperand(parts[move], destination, instruction), type!.Value);
                }
                else
                {
                    LoadOperandInto(parts[move], destination, instruction, RegisterSize(type!.Value));
                }
            }
        }

        private void EmitReturnBuffer(LirInstruction instruction)
        {
            var destination = GetWritableRegister(instruction.Result!, Scratch0);
            EmitLoadFromStack(destination, _allocation.Frame.HiddenReturnBufferOffset, _wordSize, false);
            StoreWritableRegisterIfSpilled(instruction.Result!, destination);
        }

        private static bool IsXmmRegister(X86Register register)
            => register >= X86Register.Xmm0 && register <= X86Register.Xmm15;

        private void StoreReturnValue(LirOperand operand, LirInstruction instruction)
        {
            var value = CAbi.ClassifyValue(_owner._target, operand.Type, isReturn: true, isVariadicUnnamedArgument: false);
            if (IsFloatType(operand.Type))
            {
                if (value.PassingKind == AbiPassingKind.Void)
                    return;
                if (value.PassingKind != AbiPassingKind.Scalar)
                    throw Unsupported(instruction, "Unsupported floating-point return ABI value.");
                var fpSegment = value.Segments.Length != 0 ? value.Segments[0] : new AbiSegment(0, value.Size, AbiRegisterClass.Vector);
                var fpReg = fpSegment.ReturnRegisters.Length == 0 ? MachineRegister.V0 : fpSegment.ReturnRegisters[0];
                var fpSource = LoadFloatingOperand(operand, FpScratch0, instruction);
                EmitFloatingMove(ToX86Register(fpReg, _owner._machineTarget), fpSource, operand.Type);
                return;
            }
            if (value.PassingKind == AbiPassingKind.Void)
                return;
            if (value.PassingKind == AbiPassingKind.Scalar && value.Size == 16 && GimpleTypes.IsIntegerLike(operand.Type))
            {
                Emit(X86Instruction.Binary(X86InstrKind.Movdqu, Reg(X86Register.Xmm0, 16), FrameStorage(operand.Register!).WithSize(16)));
                return;
            }
            if (value.PassingKind == AbiPassingKind.Scalar && operand.Type.Type is VectorType returned)
            {
                MoveVector(X86Register.Xmm0, LoadVector(operand, X86Register.Xmm0), returned.FixedSize);
                return;
            }

            if (value.PassingKind == AbiPassingKind.Indirect)
            {
                if (!_allocation.Frame.HasHiddenReturnBuffer)
                    throw Unsupported(instruction, "Hidden return buffer is required but not available.");
                EmitLoadFromStack(Scratch0, _allocation.Frame.HiddenReturnBufferOffset, _wordSize, false);
                if (operand.Type.Type is VectorType vector)
                {
                    EmitOperandToMemory(operand, RegMem(Scratch0, vector.FixedSize), vector.FixedSize, instruction);
                    MoveRegister(X86Register.Rax, Scratch0, _wordSize);
                    return;
                }
                var source = MaterializeScalarStorageAddress(operand, Scratch1, instruction, Scratch0);
                EmitMemoryCopy(RegMem(source, 1), RegMem(Scratch0, 1), SizeOfStorage(operand.Type));
                MoveRegister(X86Register.Rax, Scratch0, _wordSize);
                return;
            }

            if (value.PassingKind == AbiPassingKind.Scalar)
            {
                var segment = value.Segments.Length != 0 ? value.Segments[0] : new AbiSegment(0, value.Size, AbiRegisterClass.General);
                var reg = segment.ReturnRegisters.Length == 0 ? MachineRegister.X0 : segment.ReturnRegisters[0];

                // A register-sized aggregate is storage: load its bytes, not its address
                if (GimpleTypes.IsAggregate(operand.Type))
                {
                    var storage = MaterializeScalarStorageAddress(operand, AggregateReturnAddressScratch, instruction);
                    EmitSegmentLoad(segment.RegisterClass, ToX86Register(reg, _owner._machineTarget), RegMem(storage, Math.Min(value.Size, _wordSize)));
                    return;
                }

                MoveIntoRegister(ToX86Register(reg, _owner._machineTarget), LoadOperandForRead(operand, Scratch0, instruction, RegisterSize(operand.Type)), RegisterSize(operand.Type));
                return;
            }

            if (value.PassingKind == AbiPassingKind.MultiRegister)
            {
                var source = MaterializeScalarStorageAddress(operand, AggregateReturnAddressScratch, instruction);
                var storeCursor = new AbiCursor();
                foreach (var segment in value.Segments)
                {
                    var reg = NextReturnRegister(segment, ref storeCursor);
                    EmitSegmentLoad(segment.RegisterClass, reg, RegMem(source, Math.Min(segment.Size, _wordSize)).WithDisplacement(segment.Offset));
                }
                return;
            }

            throw Unsupported(instruction, "Unsupported return ABI value.");
        }

        // A vector segment lives in an xmm register, which the integer moves cannot reach
        private void EmitSegmentLoad(AbiRegisterClass registerClass, X86Register register, X86Operand slot)
        {
            if (registerClass == AbiRegisterClass.Vector)
                Emit(X86Instruction.Binary(slot.Size == 4 ? X86InstrKind.Movss : X86InstrKind.Movsd, Reg(register, slot.Size), slot));
            else
                EmitLoadFromMemory(register, slot, false);
        }

        private void EmitSegmentStore(AbiRegisterClass registerClass, X86Register register, X86Operand slot)
        {
            if (registerClass == AbiRegisterClass.Vector)
                Emit(X86Instruction.Binary(slot.Size == 4 ? X86InstrKind.Movss : X86InstrKind.Movsd, slot, Reg(register, slot.Size)));
            else
                Emit(X86Instruction.Binary(X86InstrKind.Mov, slot, Reg(register, slot.Size)));
        }

        // Segments of different classes draw from their own return registers, so each class counts separately
        private X86Register NextReturnRegister(AbiSegment segment, ref AbiCursor cursor)
        {
            var index = segment.RegisterClass switch
            {
                AbiRegisterClass.Vector => cursor.Vector++,
                AbiRegisterClass.Floating => cursor.Float++,
                _ => cursor.Integer++,
            };
            var reg = segment.ReturnRegisters.Length > index ? segment.ReturnRegisters[index] : MachineRegister.X0;
            return ToX86Register(reg, _owner._machineTarget);
        }

        private void EmitJump(LirBlock? target)
        {
            if (IsFallthroughTarget(target))
                return;
            Emit(X86Instruction.Branch(X86InstrKind.Jmp, Label(target)));
        }

        private bool IsFallthroughTarget(LirBlock? target)
            => target is not null && ReferenceEquals(JumpTarget(target), _fallthroughBlock);

        private void EmitValueCopy(LirVirtualRegister destination, LirOperand source, LirInstruction instruction)
        {
            if (destination.Type.Type is VectorType vector)
            {
                var writable = GetWritableRegister(destination, FpScratch0);
                MoveVector(writable, LoadVector(source, writable), vector.FixedSize);
                StoreWritableRegisterIfSpilled(destination, writable);
                return;
            }

            if (IsFloatType(destination.Type) || IsFloatType(source.Type))
            {
                if (!IsFloatType(destination.Type) || !IsFloatType(source.Type))
                    throw Unsupported(instruction, "Floating-point copy requires matching floating-point operands.");
                var writable = GetWritableRegister(destination, FpScratch0);
                var sourceReg = LoadFloatingOperand(source, writable, instruction);
                EmitFloatingPrecisionMove(writable, sourceReg, source.Type, destination.Type);
                StoreWritableRegisterIfSpilled(destination, writable);
                return;
            }
            if (IsX86WideInteger(destination.Type))
            {
                LoadWideIntegerOperand(source, X86Register.Rax, X86Register.Rdx, instruction);
                StoreWideIntegerResult(destination, X86Register.Rax, X86Register.Rdx);
                return;
            }
            if (RequiresBlockCopyStorage(destination.Type))
            {
                EmitOperandToMemory(source, FrameStorage(destination).WithSize(SizeOfStorage(destination.Type)),
                    SizeOfStorage(destination.Type), instruction);
                return;
            }

            var size = RegisterSize(destination.Type);
            if (TryEmitValueCopyToSpillSlot(destination, source, size, instruction))
                return;

            var dst = GetWritableRegister(destination, PreferredScratch(destination.Type));
            LoadOperandInto(source, dst, instruction, size);
            StoreWritableRegisterIfSpilled(destination, dst);
        }

        // A spilled destination is a memory operand, and a store reads its source wherever it already is
        private bool TryEmitValueCopyToSpillSlot(LirVirtualRegister destination, LirOperand source, int size, LirInstruction instruction)
        {
            var allocation = _allocation[destination];
            if (!allocation.IsSpilled)
                return false;
            if (RegisterSize(source.Type) != size || SizeOfStorage(source.Type) != SizeOfStorage(destination.Type))
                return false;

            var storeSize = Math.Min(size, SizeOfStorage(destination.Type));
            EmitOperandToMemory(source, Mem(FrameBase, allocation.StackOffset, storeSize), storeSize, instruction);
            return true;
        }

        private bool IsAlreadyZeroExtended(X86Register register, int valueSize)
        {
            var known = _owner.GetZeroExtendedBits(register);
            return known != 0 && known <= valueSize * 8;
        }

        private void EmitOperandToMemory(LirOperand source, X86Operand destination, int size, LirInstruction instruction)
        {
            if (source.Type.Type is VectorType vector)
            {
                Emit(X86Instruction.Binary(vector.FixedSize == 64 ? X86InstrKind.Movups : X86InstrKind.Movdqu, destination.WithSize(vector.FixedSize), Reg(LoadVector(source, FpScratch0), vector.FixedSize)));
                return;
            }

            if (source.Kind is LirOperandKind.Undefined or LirOperandKind.Void or LirOperandKind.None)
            {
                ZeroMemory(destination, size);
                return;
            }

            if (source.Kind == LirOperandKind.Immediate && source.Immediate is string text)
            {
                var label = _owner.CreateStringLiteral(text);
                if (size >= _wordSize)
                {
                    EmitSymbolAddress(Scratch1, label);
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, destination.WithSize(_wordSize), Reg(Scratch1, _wordSize)));
                }
                else
                    ZeroMemory(destination, size);
                return;
            }

            if (IsX86WideInteger(source.Type) && size >= 8)
            {
                LoadWideIntegerOperand(source, X86Register.Rax, X86Register.Rdx, instruction);
                Emit(X86Instruction.Binary(X86InstrKind.Mov, destination.WithSize(4), Reg(X86Register.Rax, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, destination.WithSize(4).WithDisplacement(destination.Displacement + 4), Reg(X86Register.Rdx, 4)));
                return;
            }

            if (RequiresBlockCopyStorage(source.Type))
            {
                var held = OperandUsesRegister(destination, Scratch0) ? Scratch0 : X86Register.Invalid;
                EmitMemoryCopy(AggregateStorage(source, Scratch1, instruction, held), destination, size);
                return;
            }

            if (IsFloatType(source.Type))
            {
                var fpValue = LoadFloatingOperand(source, FpScratch0, instruction);
                EmitFloatingStore(destination, fpValue, source.Type);
                return;
            }

            var storeSize = Math.Min(RegisterSize(source.Type), size);
            var integerValue = LoadOperandForRead(source, Scratch1, instruction, storeSize);
            if (integerValue.Kind == X86OperandKind.Memory && TryMoveWordThroughStack(integerValue, destination.WithSize(storeSize), Scratch1))
                return;
            if (integerValue.Kind == X86OperandKind.Memory || storeSize == 8 && !CanStoreQwordDirectly(integerValue))
            {
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(Scratch1, storeSize), integerValue));
                integerValue = Reg(Scratch1, storeSize);
            }
            Emit(X86Instruction.Binary(X86InstrKind.Mov, destination.WithSize(storeSize), integerValue));
        }

        private void EmitMemoryToDestination(X86Operand source, LirVirtualRegister destination, int size)
        {
            if (destination.Type.Type is VectorType vector)
            {
                var writable = GetWritableRegister(destination, FpScratch0);
                Emit(X86Instruction.Binary(vector.FixedSize == 64 ? X86InstrKind.Movups : X86InstrKind.Movdqu, Reg(writable, vector.FixedSize), source.WithSize(vector.FixedSize)));
                StoreWritableRegisterIfSpilled(destination, writable);
                return;
            }

            if (RequiresBlockCopyStorage(destination.Type))
            {
                EmitMemoryCopy(source, FrameStorage(destination), size);
                return;
            }

            if (IsFloatType(destination.Type))
            {
                var dst = GetWritableRegister(destination, FpScratch0);
                EmitFloatingLoad(dst, source, destination.Type);
                StoreWritableRegisterIfSpilled(destination, dst);
                return;
            }

            if (_allocation[destination].IsSpilled && SizeOfStorage(destination.Type) == _wordSize &&
                TryMoveWordThroughStack(source.WithSize(_wordSize), FrameStorage(destination).WithSize(_wordSize), Scratch0))
            {
                return;
            }

            {
                var dst = GetWritableRegister(destination, PreferredScratch(destination.Type));
                EmitLoadFromMemory(dst, source.WithSize(RegisterSize(destination.Type)), IsSignedIntegerType(destination.Type));
                StoreWritableRegisterIfSpilled(destination, dst);
            }
        }

        // i386 has too few registers to always borrow one, and has no red zone a push could overwrite
        private bool TryMoveWordThroughStack(X86Operand source, X86Operand destination, X86Register scratch)
        {
            if (_owner._machineTarget.Is64Bit || source.Size != _wordSize || destination.Size != _wordSize ||
                !IsScratchPlaceholder(scratch, out int role) || _scratchRoles[role] != X86Register.Invalid || TryFindFreeScratch((ScratchRole)role, out _))
            {
                return false;
            }
            Emit(X86Instruction.Unary(X86InstrKind.Push, source));
            Emit(X86Instruction.Unary(X86InstrKind.Pop, destination));
            return true;
        }

        private X86Register MaterializeScalarStorageAddress(LirOperand operand, X86Register scratch, LirInstruction instruction, X86Register reservedScratch = X86Register.Invalid)
        {
            if (IsX86WideInteger(operand.Type) && operand.Kind is LirOperandKind.Immediate or LirOperandKind.Undefined or LirOperandKind.Void or LirOperandKind.None)
            {
                StoreWideIntegerOperandToTemp(operand, 0, instruction);
                Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(scratch, _wordSize), Mem(FrameBase, _allocation.Frame.FloatingImmediateTempOffset, _wordSize)));
                return scratch;
            }
            if (operand.Kind == LirOperandKind.Register && operand.Register is not null)
                return MaterializeVirtualRegisterStorageAddress(operand.Register, scratch);
            if (operand.Kind == LirOperandKind.StackSlot && operand.StackSlot is not null)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(scratch, _wordSize), Mem(FrameBase, _allocation.Frame.StackSlotOffsets[operand.StackSlot], _wordSize)));
                return scratch;
            }
            if (operand.Kind == LirOperandKind.Symbol && operand.Symbol is not null)
            {
                EmitSymbolAddress(scratch, _owner.GetSymbolLabel(operand.Symbol));
                return scratch;
            }
            if (operand.Kind == LirOperandKind.Address && operand.Address is not null)
                return MaterializeAddress(operand.Address, scratch, instruction, reservedScratch);
            throw Unsupported(instruction, "Operand has no addressable storage.");
        }

        // Where an aggregate operand lies as one memory operand, taking the scratch register only when the addressing mode cannot reach it
        private X86Operand AggregateStorage(LirOperand operand, X86Register scratch, LirInstruction instruction, X86Register reservedScratch = X86Register.Invalid)
        {
            if (operand.Kind == LirOperandKind.Register && operand.Register is not null)
                return FrameStorage(operand.Register);
            if (operand.Kind == LirOperandKind.StackSlot && operand.StackSlot is not null)
                return Mem(FrameBase, _allocation.Frame.StackSlotOffsets[operand.StackSlot], 1);
            if (operand.Kind == LirOperandKind.Address && operand.Address is not null &&
                TryBuildAddressOperand(operand.Address, 1, scratch, X86Register.Invalid, instruction, out var built) && !built.IsRipRelative)
                return built;
            return RegMem(MaterializeScalarStorageAddress(operand, scratch, instruction, reservedScratch), 1);
        }

        private X86Operand FrameStorage(LirVirtualRegister register)
        {
            if (register.HomeSlot is not null)
                return Mem(FrameBase, _allocation.Frame.StackSlotOffsets[register.HomeSlot], 1);
            var allocation = _allocation[register];
            if (!allocation.IsSpilled)
                throw new NotSupportedException("Register-allocated aggregate storage is not addressable.");
            return Mem(FrameBase, allocation.StackOffset, 1);
        }

        private static X86Operand Displaced(X86Operand memory, long offset)
            => memory.WithDisplacement(memory.Displacement + offset);

        private X86Register MaterializeVirtualRegisterStorageAddress(LirVirtualRegister register, X86Register scratch)
        {
            if (register.HomeSlot is LirStackSlot home)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(scratch, _wordSize), Mem(FrameBase, _allocation.Frame.StackSlotOffsets[home], _wordSize)));
                return scratch;
            }

            var allocation = _allocation[register];
            if (allocation.IsSpilled)
                Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(scratch, _wordSize), Mem(FrameBase, allocation.StackOffset, _wordSize)));
            else
                throw new NotSupportedException("Register-allocated aggregate storage is not addressable.");
            return scratch;
        }

        /// <summary>Folds a LIR address into one memory operand, taking a scratch register for each part the addressing mode cannot express</summary>
        private bool TryBuildAddressOperand(
            LirAddress address,
            int size,
            X86Register primaryScratch,
            X86Register secondaryScratch,
            LirInstruction instruction,
            out X86Operand operand,
            int registerSize = 0)
        {
            operand = default;
            if (registerSize == 0)
                registerSize = _wordSize;

            var chain = new List<LirAddress>();
            var root = address;
            while (root.Kind is LirAddressKind.Field or LirAddressKind.Element)
            {
                if (root.BaseAddress is null)
                    return false;
                chain.Add(root);
                root = root.BaseAddress;
            }

            var takenScratchCount = 0;
            X86Register TakeScratch()
            {
                var scratch = takenScratchCount switch
                {
                    0 => primaryScratch,
                    1 => secondaryScratch,
                    _ => X86Register.Invalid,
                };
                takenScratchCount++;
                return scratch;
            }

            X86Register baseRegister;
            long displacement;
            string? ripSymbol = null;
            switch (root.Kind)
            {
                case LirAddressKind.StackSlot:
                    if (root.StackSlot is null)
                        return false;
                    baseRegister = FrameBase;
                    displacement = _allocation.Frame.StackSlotOffsets[root.StackSlot];
                    break;
                case LirAddressKind.Symbol:
                    // Rip-relative addressing has no index register, and 32-bit mode has no rip
                    if (root.Symbol is null || !_owner._machineTarget.Is64Bit || ChainNeedsIndexRegister(chain))
                        return false;
                    ripSymbol = _owner.GetSymbolLabel(root.Symbol);
                    if (_owner._options.IndirectExternalData && _owner._externalLabels.Contains(ripSymbol))
                        return false;
                    baseRegister = X86Register.Rip;
                    displacement = 0;
                    break;
                case LirAddressKind.Indirect:
                    if (root.BaseOperand is null)
                        return false;
                    displacement = 0;
                    if (ScratchNeeds.IsZeroBase(root) && ChainNeedsIndexRegister(chain))
                    {
                        baseRegister = X86Register.Invalid;
                    }
                    else if (root.BaseOperand.Kind == LirOperandKind.Register &&
                        root.BaseOperand.Register is not null &&
                        GetRegisterReadOperand(root.BaseOperand.Register, X86Register.Invalid, _wordSize) is X86Operand allocatedBase && allocatedBase.Kind == X86OperandKind.Register)
                    {
                        baseRegister = allocatedBase.Register;
                    }
                    else
                    {
                        baseRegister = TakeScratch();
                        if (baseRegister == X86Register.Invalid)
                            return false;
                        LoadOperandInto(root.BaseOperand, baseRegister, instruction, _wordSize);
                    }
                    break;
                default:
                    return false;
            }

            var indexRegister = X86Register.Invalid;
            var scale = 1;
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                var node = chain[i];
                displacement += node.Displacement;
                if (node.Kind == LirAddressKind.Field || node.Index is null)
                    continue;

                var index = node.Index;
                if (index.Kind == LirOperandKind.Immediate && index.Immediate is not string)
                {
                    displacement += ImmediateToInt64(index) * node.Scale;
                    continue;
                }

                if (indexRegister != X86Register.Invalid || node.Scale is not (1 or 2 or 4 or 8))
                    return false;

                // An index that is already a pointer-sized register needs no temporary of its own
                if (index.Kind == LirOperandKind.Register && index.Register is not null &&
                    RegisterSize(index.Register.Type) == registerSize &&
                    GetRegisterReadOperand(index.Register, X86Register.Invalid, _wordSize) is X86Operand allocatedIndex && allocatedIndex.Kind == X86OperandKind.Register)
                {
                    indexRegister = allocatedIndex.Register;
                    scale = node.Scale;
                    continue;
                }

                indexRegister = TakeScratch();
                if (indexRegister == X86Register.Invalid)
                    return false;

                LoadOperandInto(index, indexRegister, instruction, _wordSize);
                scale = node.Scale;
            }

            if (displacement < int.MinValue || displacement > int.MaxValue)
                return false;

            operand = ripSymbol is null
                ? X86Operand.Memory(baseRegister, displacement, Math.Max(1, size), indexRegister, scale)
                : X86Operand.RipRelative(ripSymbol, displacement, Math.Max(1, size));
            return true;
        }

        // Answered before anything is emitted, so the fallback path starts from a clean slate
        private static bool ChainNeedsIndexRegister(List<LirAddress> chain)
        {
            foreach (var node in chain)
            {
                if (node.Kind == LirAddressKind.Field || node.Index is null)
                    continue;
                if (node.Index.Kind != LirOperandKind.Immediate || node.Index.Immediate is string)
                    return true;
            }

            return false;
        }

        private X86Register MaterializeAddress(LirAddress address, X86Register scratch, LirInstruction instruction, X86Register reservedScratch = X86Register.Invalid)
        {
            switch (address.Kind)
            {
                case LirAddressKind.StackSlot:
                    if (address.StackSlot is null)
                        throw Unsupported(instruction, "Stack-slot address without stack slot.");
                    Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(scratch, _wordSize), Mem(FrameBase, _allocation.Frame.StackSlotOffsets[address.StackSlot], _wordSize)));
                    return scratch;
                case LirAddressKind.Symbol:
                    if (address.Symbol is null)
                        throw Unsupported(instruction, "Symbol address without symbol.");
                    EmitSymbolAddress(scratch, _owner.GetSymbolLabel(address.Symbol));
                    return scratch;
                case LirAddressKind.Indirect:
                    if (address.BaseOperand is null)
                        throw Unsupported(instruction, "Indirect address without base operand.");
                    LoadOperandInto(address.BaseOperand, scratch, instruction, _wordSize);
                    return scratch;
                case LirAddressKind.Element:
                    if (address.BaseAddress is null)
                        throw Unsupported(instruction, "Element address without base address.");
                    MaterializeAddress(address.BaseAddress, scratch, instruction, reservedScratch);
                    if (address.Index is not null)
                    {
                        // The index needs a temporary of its own
                        var indexScratch = SelectIndexScratch(scratch, reservedScratch);
                        if (indexScratch == X86Register.Invalid)
                        {
                            AddIndexWithoutScratch(scratch, address, instruction);
                            return scratch;
                        }
                        LoadOperandInto(address.Index, indexScratch, instruction, _wordSize);
                        if (address.Scale != 1)
                            Emit(X86Instruction.Ternary(X86InstrKind.Imul, Reg(indexScratch, _wordSize), Reg(indexScratch, _wordSize), Imm(address.Scale)));
                        Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(scratch, _wordSize), Reg(indexScratch, _wordSize)));
                    }
                    return scratch;
                case LirAddressKind.Field:
                    if (address.BaseAddress is null)
                        throw Unsupported(instruction, "Field address without base address.");
                    MaterializeAddress(address.BaseAddress, scratch, instruction, reservedScratch);
                    if (address.Displacement != 0)
                        Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(scratch, _wordSize), Imm(address.Displacement)));
                    return scratch;
                default:
                    throw Unsupported(instruction, $"Unsupported LIR address kind: {address.Kind}.");
            }
        }

        private X86Register SelectIndexScratch(X86Register addressScratch, X86Register reservedScratch)
        {
            if (Scratch0 != addressScratch && Scratch0 != reservedScratch)
                return Scratch0;
            if (Scratch1 != addressScratch && Scratch1 != reservedScratch)
                return Scratch1;
            return X86Register.Invalid;
        }

        private void AddIndexWithoutScratch(X86Register scratch, LirAddress address, LirInstruction instruction)
        {
            X86Operand index = LoadOperandForRead(address.Index!, scratch, instruction, _wordSize);
            if (index.Kind != X86OperandKind.Register || RegisterSize(address.Index!.Type) != _wordSize || address.Scale is not (1 or 2 or 4 or 8))
                throw Unsupported(instruction, "An indexed address has no free register for its index.");
            Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(scratch, _wordSize),
                X86Operand.Memory(scratch, 0, _wordSize, index.Register, (int)address.Scale)));
        }

        private void EmitSymbolAddress(X86Register destination, string symbol)
        {
            if (_owner._machineTarget.Is64Bit)
                Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(destination, _wordSize), X86Operand.RipRelative(symbol, 0, _wordSize)));
            else
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(destination, _wordSize), X86Operand.SymbolOperand(symbol, _wordSize, X86ObjectRelocationKind.Absolute32)));
        }

        private X86Operand LoadComparisonLeft(LirOperand left, LirOperand right, LirInstruction instruction, int size)
        {
            if (IsPendingFoldedLoad(left))
            {
                if (IsInPlaceSource(right, size) && TryReadFoldedLoad(left, size, out var memory))
                    return memory;
                EmitDeferredLoad(left);
            }
            if (left.Kind == LirOperandKind.Register &&
                left.Register is not null &&
                RegisterSize(left.Type) == size &&
                GetRegisterReadOperand(left.Register, X86Register.Invalid, size) is X86Operand inPlace && inPlace.Kind == X86OperandKind.Register)
            {
                return inPlace;
            }

            LoadOperandInto(left, Scratch0, instruction, size);
            return Reg(Scratch0, size);
        }

        private X86Operand LoadOperandForIntegerOperation(LirOperand operand, X86Register scratch, LirInstruction instruction, int size)
        {
            var value = LoadOperandForRead(operand, scratch, instruction, size);
            if (size == 8 && (value.Kind == X86OperandKind.Symbol || (value.Kind == X86OperandKind.Immediate && !FitsSignedInt32(value.Immediate))))
            {
                MoveIntoRegister(scratch, value, size);
                return Reg(scratch, size);
            }
            return value;
        }

        private X86Operand LoadOperandForRead(LirOperand operand, X86Register scratch, LirInstruction instruction, int size)
        {
            if (TryReadFoldedLoad(operand, size, out var folded))
                return folded;

            switch (operand.Kind)
            {
                case LirOperandKind.Immediate:
                    if (operand.Immediate is string text)
                        return SymbolAddressOperand(_owner.CreateStringLiteral(text));
                    return Imm(ConvertIntegerConstant(operand.Immediate));
                case LirOperandKind.Symbol:
                    if (operand.Symbol is null)
                        throw Unsupported(instruction, "Symbol operand without symbol.");
                    return SymbolAddressOperand(_owner.GetSymbolLabel(operand.Symbol));
                case LirOperandKind.Register:
                    if (operand.Register is null)
                        throw Unsupported(instruction, "Register operand without register.");
                    return GetRegisterReadOperand(operand.Register, scratch, size);
                case LirOperandKind.StackSlot:
                    if (operand.StackSlot is null)
                        throw Unsupported(instruction, "Stack slot operand without slot.");
                    return Mem(FrameBase, _allocation.Frame.StackSlotOffsets[operand.StackSlot], size);
                case LirOperandKind.Address:
                    if (operand.Address is null)
                        throw Unsupported(instruction, "Address operand without address.");
                    MaterializeAddress(operand.Address, scratch, instruction);
                    return Reg(scratch, _wordSize);
                case LirOperandKind.Undefined:
                case LirOperandKind.Void:
                case LirOperandKind.None:
                    return Imm(0);
                default:
                    throw Unsupported(instruction, $"Unsupported operand kind: {operand.Kind}.");
            }
        }

        private X86Register LoadOperand(LirOperand operand, X86Register scratch, LirInstruction instruction, int size)
        {
            var source = LoadOperandForRead(operand, scratch, instruction, size);
            if (source.Kind == X86OperandKind.Register)
                return source.Register;
            MoveIntoRegister(scratch, source, size);
            return scratch;
        }

        private void LoadOperandInto(LirOperand operand, X86Register destination, LirInstruction instruction, int size)
        {
            var sourceSize = operand.Kind == LirOperandKind.Register && operand.Register is not null
                ? RegisterSize(operand.Register.Type)
                : RegisterSize(operand.Type);
            var readSize = Math.Min(Math.Max(1, size), Math.Max(1, sourceSize));
            var source = LoadOperandForRead(operand, destination, instruction, readSize);
            if ((source.Kind == X86OperandKind.Register || source.Kind == X86OperandKind.Memory) && source.Size < size)
            {
                if (IsAlreadyWidened(source, operand.Type, size))
                {
                    MoveRegister(destination, source.Register, IsSignedIntegerType(operand.Type) && size == 8 ? 8 : 4);
                    return;
                }

                if (source.Size == 4 && size == 8)
                {
                    if (IsSignedIntegerType(operand.Type))
                        Emit(X86Instruction.Binary(X86InstrKind.Movsxd, Reg(destination, size), source.WithSize(4)));
                    else
                        Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(destination, 4), source.WithSize(4)));
                }
                else
                {
                    Emit(X86Instruction.Binary(IsSignedIntegerType(operand.Type) ? X86InstrKind.Movsx : X86InstrKind.Movzx, Reg(destination, size), source.WithSize(source.Size)));
                }
                return;
            }
            MoveIntoRegister(destination, source, size);
        }

        // The value may already sit in a register with its high bits as the widening would leave them
        private bool IsAlreadyWidened(X86Operand source, QualifiedType type, int size)
            => source.Kind == X86OperandKind.Register && IsIntegerLike(type) &&
               (IsSignedIntegerType(type) ? _owner.IsSignExtended(source.Register, source.Size * 8, size) : IsAlreadyZeroExtended(source.Register, source.Size));

        private X86Operand GetRegisterReadOperand(LirVirtualRegister register, X86Register scratch, int size)
        {
            var allocation = _allocation[register];
            if (!allocation.IsSpilled)
            {
                if (_useCallPreservationSources &&
                    _allocation.TryGetCallPreservation(_currentInstructionPosition, register, out var preservation))
                {
                    if (preservation.UsesRegister)
                        return Reg(ToX86Register(preservation.PreservationRegister, _owner._machineTarget), size);
                    return Mem(FrameBase, preservation.StackOffset, size);
                }
                return Reg(ToX86Register(allocation.PhysicalRegister, _owner._machineTarget), size);
            }
            return Mem(FrameBase, allocation.StackOffset, size);
        }

        // A load whose only reader is the very next instruction can become that reader's memory operand
        private void FindFoldableLoads()
        {
            var uses = new Dictionary<LirVirtualRegister, int>();
            foreach (var block in _function.Blocks)
            {
                foreach (var instruction in block.Instructions)
                    CountInstructionUses(instruction, uses);
            }

            foreach (var block in _function.Blocks)
            {
                for (var i = 0; i + 1 < block.Instructions.Length; i++)
                {
                    if (TryFindFoldableMask(block, i, uses))
                        continue;
                    var load = block.Instructions[i];
                    var consumer = block.Instructions[i + 1];
                    if (i + 2 < block.Instructions.Length && IsReadModifyWrite(load, consumer, block.Instructions[i + 2], uses))
                    {
                        _foldableLoads.Add(load.Result!, load);
                        _readModifyWrites.Add(consumer, block.Instructions[i + 2]);
                        continue;
                    }
                    if (TryGetReaderExtension(load, consumer, uses, out var extension))
                        _loadExtensions.Add(load, extension);
                    if (!IsFoldableLoad(load, consumer, uses))
                        continue;
                    _foldableLoads.Add(load.Result!, load);
                }
            }
        }

        // Bits above a loaded value's width are free, and a load with one re-extending reader fills them as that reader would
        private bool TryGetReaderExtension(LirInstruction load, LirInstruction consumer, Dictionary<LirVirtualRegister, int> uses, out (bool Signed, int Width) extension)
        {
            extension = default;
            if (load.Kind != LirInstructionKind.Load || load.Result is null || load.Address is null)
                return false;
            if (consumer.Kind is not (LirInstructionKind.Convert or LirInstructionKind.Cast) || consumer.Result is null || consumer.Operands.Length != 1 ||
                !ScratchNeeds.ReadsRegister(consumer.Operands[0], load.Result))
            {
                return false;
            }
            if (!uses.TryGetValue(load.Result, out var count) || count != 1)
                return false;

            var loaded = load.Result.Type;
            var read = consumer.Result.Type;
            if (!IsIntegerLike(loaded) || !IsIntegerLike(read) || IsBoolType(loaded) || IsBoolType(read) || IsX86WideInteger(read))
                return false;
            var loadedSize = SizeOfStorage(loaded);
            if (loadedSize < 4 && SizeOfStorage(read) == loadedSize && IsSignedIntegerType(loaded) != IsSignedIntegerType(read))
            {
                extension = (IsSignedIntegerType(read), 4);
                return true;
            }
            if (_owner._machineTarget.Is64Bit && loadedSize < 8 && RegisterSize(read) == 8 && IsSignedIntegerType(loaded))
            {
                extension = (true, 8);
                return true;
            }
            return false;
        }

        private bool IsFoldableLoad(LirInstruction load, LirInstruction consumer, Dictionary<LirVirtualRegister, int> uses)
        {
            if (load.Kind != LirInstructionKind.Load || load.Result is null || load.Address is null)
                return false;
            if (!uses.TryGetValue(load.Result, out var count) || count != 1)
                return false;

            var type = load.Result.Type;
            if (RequiresBlockCopyStorage(type) || IsX86WideInteger(type))
                return false;
            if (_allocation[load.Result].IsSpilled)
                return false;

            if (consumer.Kind == LirInstructionKind.Branch && consumer.Operands.Length == 1)
                return ScratchNeeds.ReadsRegister(consumer.Operands[0], load.Result) && (IsIntegerLike(type) || IsPointerLike(type));
            if (consumer.Kind == LirInstructionKind.MultiplyAdd)
                return _owner._machineTarget.Is64Bit && consumer.Operands.Any(operand => ScratchNeeds.ReadsRegister(operand, load.Result));
            if (consumer.Kind is not (LirInstructionKind.Binary or LirInstructionKind.Branch) || consumer.Operands.Length != 2)
                return false;
            if (consumer.Kind == LirInstructionKind.Binary ? consumer.Result is null : !IsComparisonOperator(consumer.Operator))
                return false;

            var loadIsLeft = ScratchNeeds.ReadsRegister(consumer.Operands[0], load.Result);
            if (!loadIsLeft && !ScratchNeeds.ReadsRegister(consumer.Operands[1], load.Result))
                return false;
            var other = consumer.Operands[loadIsLeft ? 1 : 0];
            return IsFloatType(type)
                ? IsFoldableFloatingRead(consumer, type, other, loadIsLeft)
                : IsFoldableIntegerRead(consumer, type, other, loadIsLeft);
        }

        private bool IsFoldableIntegerRead(LirInstruction consumer, QualifiedType type, LirOperand other, bool loadIsLeft)
        {
            // A narrower load reaches its reader through a widening move, which has nowhere to fold into
            if (SizeOfStorage(type) != RegisterSize(type))
                return false;
            if (IsFloatType(other.Type) || consumer.Result is not null && IsFloatType(consumer.Result.Type))
                return false;
            var size = RegisterSize(type);
            if (RegisterSize(other.Type) != size)
                return false;
            if (IsComparisonOperator(consumer.Operator))
                return other.Kind is LirOperandKind.Register or LirOperandKind.Immediate && (!loadIsLeft || IsInPlaceSource(other, size));
            if (consumer.Operator is "h*" or "/" or "%" or "<<" or ">>" or "rotl" or "rotr")
                return false;

            // The destination is written from the left operand first, so a load there has to be swapped to the right
            return !loadIsLeft || other.Kind == LirOperandKind.Register &&
                IsCommutativeInteger(consumer, consumer.Operands[0], consumer.Operands[1], RegisterSize(consumer.Result!.Type));
        }

        private bool IsFoldableFloatingRead(LirInstruction consumer, QualifiedType type, LirOperand other, bool loadIsLeft)
        {
            if (!_owner._machineTarget.Is64Bit || !IsFloat32(type) && !IsFloat64(type))
                return false;
            if (!IsFloatType(other.Type) || !SameFloatingType(other.Type, type))
                return false;
            if (IsComparisonOperator(consumer.Operator))
                return consumer.Operator is "==" or "!=" || loadIsLeft == (consumer.Operator is "<" or "<=");
            if (!IsFloatType(consumer.Result!.Type) || !SameFloatingType(consumer.Result.Type, type))
                return false;
            return consumer.Operator is "+" or "*" || !loadIsLeft && consumer.Operator is "-" or "/";
        }

        private bool IsInPlaceSource(LirOperand operand, int size)
            => operand.Kind switch
            {
                LirOperandKind.Immediate => operand.Immediate is not (string or float or double or decimal) &&
                    (size < 8 || FitsSignedInt32(ConvertIntegerConstant(operand.Immediate))),
                LirOperandKind.Register => operand.Register is not null && HasExactRegisterWidth(operand, size) && !_allocation[operand.Register].IsSpilled,
                _ => false,
            };

        private bool TryFindFoldableMask(LirBlock block, int index, Dictionary<LirVirtualRegister, int> uses)
        {
            LirInstruction mask = block.Instructions[index];
            LirInstruction consumer = block.Instructions[index + 1];
            if (!IsFoldableMask(mask, consumer, uses))
                return false;
            _foldableMasks.Add(mask, (consumer, consumer.Operands.Length == 1 || consumer.Operator is "==" or "!="));

            // test takes one memory operand at most, so a load folded into the and stays only where the other side is in place
            LirInstruction? load = index > 0 ? block.Instructions[index - 1] : null;
            if (load is not null && IsFoldableMaskLoad(load, mask, uses))
                _foldableLoads[load.Result!] = load;
            else if (load?.Result is not null)
                _foldableLoads.Remove(load.Result);
            return true;
        }

        // The and is emitted as a test, and the comparison with zero right after it reads the flags that leaves
        private bool IsFoldableMask(LirInstruction mask, LirInstruction consumer, Dictionary<LirVirtualRegister, int> uses)
        {
            if (mask.Kind != LirInstructionKind.Binary || mask.Operator != "&" || mask.Result is null || mask.Operands.Length != 2)
                return false;
            if (!uses.TryGetValue(mask.Result, out int count) || count != 1 || !IsTestable(mask.Result.Type))
                return false;
            int size = RegisterSize(mask.Result.Type);
            LirOperand left = mask.Operands[0];
            LirOperand right = mask.Operands[1];
            if (!(IsInPlaceSource(right, size) && HasExactRegisterWidth(left, size)) && !(IsInPlaceSource(left, size) && HasExactRegisterWidth(right, size)))
                return false;
            if (consumer.Kind == LirInstructionKind.Branch && consumer.Operands.Length == 1)
                return ScratchNeeds.ReadsRegister(consumer.Operands[0], mask.Result);
            return (consumer.Kind is LirInstructionKind.Branch or LirInstructionKind.Binary && consumer.Operands.Length == 2 ||
                    consumer.Kind == LirInstructionKind.Select && consumer.Operands.Length == 4) &&
                IsComparisonOperator(consumer.Operator) && ScratchNeeds.ReadsRegister(consumer.Operands[0], mask.Result) &&
                IsIntegerImmediate(consumer.Operands[1], 0) && RegisterSize(consumer.Operands[1].Type) == size;
        }

        private bool IsTestable(QualifiedType type)
            => (IsIntegerLike(type) || IsPointerLike(type)) && !IsX86WideInteger(type) && !RequiresBlockCopyStorage(type);

        private bool IsFoldableMaskLoad(LirInstruction load, LirInstruction mask, Dictionary<LirVirtualRegister, int> uses)
        {
            if (load.Kind != LirInstructionKind.Load || load.Result is null || load.Address is null || _allocation[load.Result].IsSpilled)
                return false;
            if (!uses.TryGetValue(load.Result, out int count) || count != 1)
                return false;
            bool loadIsLeft = ScratchNeeds.ReadsRegister(mask.Operands[0], load.Result);
            if (!loadIsLeft && !ScratchNeeds.ReadsRegister(mask.Operands[1], load.Result))
                return false;
            int size = RegisterSize(mask.Result!.Type);
            return SizeOfStorage(load.Result.Type) == size && IsInPlaceSource(mask.Operands[loadIsLeft ? 1 : 0], size);
        }

        private void EmitMaskTest(LirInstruction mask, LirInstruction consumer, bool zeroFlagOnly)
        {
            int size = RegisterSize(mask.Result!.Type);
            LirOperand tested = mask.Operands[0];
            LirOperand source = mask.Operands[1];
            if (!HasExactRegisterWidth(tested, size) || !IsInPlaceSource(source, size) || IsPendingFoldedLoad(source))
                (tested, source) = (source, tested);
            X86Operand target = LoadOperandForRead(tested, X86Register.Invalid, mask, size);
            X86Operand operand = LoadOperandForRead(source, X86Register.Invalid, mask, size);
            if (zeroFlagOnly && operand.Kind == X86OperandKind.Immediate && (ulong)operand.Immediate <= byte.MaxValue && size > 1 &&
                (_owner._machineTarget.Is64Bit || target.Kind == X86OperandKind.Memory))
            {
                size = 1;
            }
            Emit(X86Instruction.Binary(X86InstrKind.Test, target.WithSize(size), operand.Kind == X86OperandKind.Register ? operand.WithSize(size) : operand));
            _maskConsumer = consumer;
            _maskFlagsWrites = _owner.FlagsWrites;
        }

        private void EmitZeroComparison(LirOperand value, LirInstruction instruction, int size, X86Condition condition)
        {
            if (ReferenceEquals(instruction, _maskConsumer))
            {
                if (_owner.FlagsWrites != _maskFlagsWrites)
                    throw new InvalidOperationException("The flags of a folded and were overwritten before its consumer.");
                _maskConsumer = null;
                return;
            }
            if (IsPendingFoldedLoad(value) && TryReadFoldedLoad(value, SizeOfStorage(value.Type), out X86Operand memory))
            {
                Emit(X86Instruction.Binary(X86InstrKind.Cmp, memory, Imm(0)));
                return;
            }

            X86Operand operand = value.Kind == LirOperandKind.Register && value.Register is not null && RegisterSize(value.Type) == size
                ? GetRegisterReadOperand(value.Register, X86Register.Invalid, size)
                : default;
            if (operand.Kind == X86OperandKind.Memory)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Cmp, operand, Imm(0)));
                return;
            }
            if (operand.Kind != X86OperandKind.Register)
            {
                LoadOperandInto(value, Scratch0, instruction, size);
                operand = Reg(Scratch0, size);
            }
            if (!_owner.FlagsReflect(operand.Register, size, condition))
                Emit(X86Instruction.Binary(X86InstrKind.Test, operand, operand));
        }

        private bool IsReadModifyWrite(LirInstruction load, LirInstruction binary, LirInstruction store, Dictionary<LirVirtualRegister, int> uses)
        {
            if (load.Kind != LirInstructionKind.Load || load.Result is null || load.Address is null)
                return false;
            if (binary.Kind != LirInstructionKind.Binary || binary.Result is null || binary.Operands.Length != 2 ||
                binary.Operator is not ("+" or "-" or "&" or "|" or "^"))
            {
                return false;
            }
            if (store.Kind != LirInstructionKind.Store || store.Address is null || store.Operands.Length != 1 ||
                !ScratchNeeds.ReadsRegister(store.Operands[0], binary.Result))
            {
                return false;
            }
            if (!uses.TryGetValue(load.Result, out var loads) || loads != 1 || !uses.TryGetValue(binary.Result, out var results) || results != 1)
                return false;

            var type = load.Result.Type;
            var size = RegisterSize(type);
            if (!IsIntegerLike(type) || IsFloatType(type) || IsX86WideInteger(type) || SizeOfStorage(type) != size)
                return false;
            if (!IsIntegerLike(binary.Result.Type) || RegisterSize(binary.Result.Type) != size || SizeOfStorage(store.Address.ElementType) != size)
                return false;

            var loadIsLeft = ScratchNeeds.ReadsRegister(binary.Operands[0], load.Result);
            if (!loadIsLeft && (binary.Operator == "-" || !ScratchNeeds.ReadsRegister(binary.Operands[1], load.Result)))
                return false;
            var other = binary.Operands[loadIsLeft ? 1 : 0];
            return IsIntegerLike(other.Type) && IsInPlaceSource(other, size) && SameAddress(load.Address, store.Address);
        }

        private static bool SameAddress(LirAddress left, LirAddress right)
        {
            if (ReferenceEquals(left, right))
                return true;
            if (left.Kind != right.Kind || left.Scale != right.Scale || left.Displacement != right.Displacement ||
                !ReferenceEquals(left.StackSlot, right.StackSlot) || !ReferenceEquals(left.Symbol, right.Symbol) ||
                !ReferenceEquals(left.Field, right.Field))
            {
                return false;
            }
            if (!SameAddressOperand(left.BaseOperand, right.BaseOperand) || !SameAddressOperand(left.Index, right.Index))
                return false;
            if (left.BaseAddress is null || right.BaseAddress is null)
                return left.BaseAddress is null && right.BaseAddress is null;
            return SameAddress(left.BaseAddress, right.BaseAddress);
        }

        private static bool SameAddressOperand(LirOperand? left, LirOperand? right)
        {
            if (left is null || right is null)
                return left is null && right is null;
            return left.Kind == right.Kind && left.Kind switch
            {
                LirOperandKind.Register => ReferenceEquals(left.Register, right.Register),
                LirOperandKind.Immediate => Equals(left.Immediate, right.Immediate),
                LirOperandKind.Symbol => ReferenceEquals(left.Symbol, right.Symbol),
                LirOperandKind.StackSlot => ReferenceEquals(left.StackSlot, right.StackSlot),
                _ => false,
            };
        }

        private static void CountInstructionUses(LirInstruction instruction, Dictionary<LirVirtualRegister, int> uses)
        {
            foreach (var operand in instruction.Operands)
                CountOperandUse(operand, uses);
            foreach (var copy in instruction.ParallelCopies)
                CountOperandUse(copy.Source, uses);
            if (instruction.Address is not null)
                CountAddressUse(instruction.Address, uses);
        }

        private static void CountAddressUse(LirAddress address, Dictionary<LirVirtualRegister, int> uses)
        {
            if (address.BaseOperand is not null)
                CountOperandUse(address.BaseOperand, uses);
            if (address.Index is not null)
                CountOperandUse(address.Index, uses);
            if (address.BaseAddress is not null)
                CountAddressUse(address.BaseAddress, uses);
        }

        private static void CountOperandUse(LirOperand operand, Dictionary<LirVirtualRegister, int> uses)
        {
            if (operand.Kind != LirOperandKind.Register || operand.Register is null)
                return;
            uses.TryGetValue(operand.Register, out var count);
            uses[operand.Register] = count + 1;
        }

        // Scratch1 is free for the address: only the destination is written between here and the reader
        private bool TryReadFoldedLoad(LirOperand operand, int size, out X86Operand memory)
        {
            memory = default;
            if (operand.Kind != LirOperandKind.Register || operand.Register is null)
                return false;
            if (_foldedAddresses.TryGetValue(operand.Register, out var built))
            {
                memory = built.WithSize(Math.Max(1, size));
                return true;
            }
            if (!_foldableLoads.TryGetValue(operand.Register, out var load))
                return false;
            if (TryBuildAddressOperand(load.Address!, size, Scratch1, X86Register.Invalid, load, out memory))
            {
                _foldedAddresses.Add(operand.Register, memory);
                return true;
            }

            _foldableLoads.Remove(operand.Register);
            EmitLoad(load);
            return false;
        }

        private void EmitDeferredLoad(LirOperand operand)
        {
            if (operand.Kind != LirOperandKind.Register || operand.Register is null || !_foldableLoads.Remove(operand.Register, out var load))
                return;
            _foldedAddresses.Remove(operand.Register);
            EmitLoad(load);
        }

        private bool TryReadFloatingMemory(LirOperand operand, QualifiedType type, LirInstruction instruction, out X86Operand memory)
        {
            memory = default;
            if (!_owner._machineTarget.Is64Bit || !IsFloatType(operand.Type) || !SameFloatingType(operand.Type, type))
                return false;
            var size = FloatingStorageSize(type);
            if (operand.Kind == LirOperandKind.Immediate)
            {
                if (IsPositiveFloatingZero(operand.Immediate, type))
                    return false;
                memory = LiteralOperand(_owner.CreateFloatingLiteral(type, operand.Immediate), type);
                return true;
            }
            if (operand.Kind != LirOperandKind.Register || operand.Register is null)
                return false;
            if (TryReadFoldedLoad(operand, size, out memory))
                return true;
            memory = LoadOperandForRead(operand, X86Register.Invalid, instruction, size);
            return memory.Kind == X86OperandKind.Memory;
        }

        private bool IsSignedIntegerType(QualifiedType type)
            => GimpleTypes.IsIntegerLike(type) && GimpleTypes.IsSigned(type, _owner._target);

        private bool IsUnsignedIntegerType(QualifiedType type)
            => GimpleTypes.IsIntegerLike(type) && !GimpleTypes.IsSigned(type, _owner._target);

        private X86Register GetWritableRegister(LirVirtualRegister register, X86Register fallback)
        {
            var allocation = _allocation[register];
            return allocation.IsSpilled ? fallback : ToX86Register(allocation.PhysicalRegister, _owner._machineTarget);
        }

        private X86Register PreferredScratch(QualifiedType type)
            => IsFloatType(type) ? FpScratch0 : Scratch0;

        private void StoreWritableRegisterIfSpilled(LirVirtualRegister register, X86Register source)
        {
            var allocation = _allocation[register];
            if (!allocation.IsSpilled)
                return;
            if (register.Type.Type is VectorType vector)
            {
                Emit(X86Instruction.Binary(vector.FixedSize == 64 ? X86InstrKind.Movups : X86InstrKind.Movdqu, Mem(FrameBase, allocation.StackOffset, vector.FixedSize), Reg(source, vector.FixedSize)));
                return;
            }
            if (IsFloatType(register.Type))
            {
                EmitFloatingStore(Mem(FrameBase, allocation.StackOffset, FloatingStorageSize(register.Type)), source, register.Type);
                return;
            }
            EmitStoreToStack(source, allocation.StackOffset, Math.Min(RegisterSize(register.Type), SizeOfStorage(register.Type)));
        }

        private void MoveIntoRegister(X86Register destination, X86Operand source, int size)
        {
            if (source.Kind == X86OperandKind.Register && source.Register == destination && source.Size == size)
                return;

            if (source.Kind == X86OperandKind.Immediate && source.Immediate == 0 && size is 4 or 8)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(destination, 4), Reg(destination, 4)));
                return;
            }

            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(destination, size), source.WithSize(size)));
        }

        private void MoveRegister(X86Register destination, X86Register source, int size)
        {
            if (destination == source)
                return;
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(destination, size), Reg(source, size)));
        }

        private void EmitLoadFromStack(X86Register destination, int offset, int size, bool signed)
            => EmitLoadFromMemory(destination, Mem(FrameBase, offset, size), signed);

        private void EmitLoadFromMemory(X86Register destination, X86Operand source, bool signed, int width = 4)
        {
            var size = Math.Max(1, source.Size);
            var registerSize = Math.Max(size, width);
            if (size == registerSize)
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(destination, registerSize), source.WithSize(size)));
            else if (signed)
                Emit(X86Instruction.Binary(size == 4 ? X86InstrKind.Movsxd : X86InstrKind.Movsx, Reg(destination, registerSize), source.WithSize(size)));
            else
                Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(destination, registerSize), source.WithSize(size)));
        }

        private void EmitStoreToStack(X86Register source, int offset, int size)
            => Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(FrameBase, offset, size), Reg(source, size)));

        private void EmitStoreToMemory(X86Register source, X86Register baseRegister, int offset, int size)
            => Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(baseRegister, offset, size), Reg(source, size)));

        private void EmitMemoryCopy(X86Operand source, X86Operand destination, int size)
        {
            if (size <= 0)
                return;

            const int inlineThreshold = 64;
            const int vectorSize = 16;
            const int loopStride = 64;
            if (size <= inlineThreshold)
            {
                EmitInlineMemoryCopy(source, destination, size);
                return;
            }

            Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(BlockCopyCounter, _wordSize), source.WithSize(_wordSize)));
            Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(Scratch0, _wordSize), destination.WithSize(_wordSize)));
            MoveRegister(Scratch1, BlockCopyCounter, _wordSize);
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(BlockCopyCounter, _wordSize), Imm(size / loopStride)));

            var loop = _owner.CreateLocalLabel(_functionLabel + "_memcpy_loop");
            _owner.DefineLabel(loop);
            for (var offset = 0; offset < loopStride; offset += vectorSize)
            {
                Emit(X86Instruction.Binary(
                    X86InstrKind.Movdqu,
                    Reg(BlockCopyScratch, vectorSize),
                    RegMem(Scratch1, vectorSize).WithDisplacement(offset)));
                Emit(X86Instruction.Binary(
                    X86InstrKind.Movdqu,
                    RegMem(Scratch0, vectorSize).WithDisplacement(offset),
                    Reg(BlockCopyScratch, vectorSize)));
            }
            Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(Scratch1, _wordSize), Imm(loopStride)));
            Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(Scratch0, _wordSize), Imm(loopStride)));
            Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(BlockCopyCounter, _wordSize), Imm(1)));
            Emit(X86Instruction.ConditionalBranch(X86Condition.Ne, X86Operand.SymbolOperand(loop, 4, X86ObjectRelocationKind.Relative32)));

            EmitInlineMemoryCopy(RegMem(Scratch1, 1), RegMem(Scratch0, 1), size % loopStride);
        }

        private void EmitInlineMemoryCopy(X86Operand source, X86Operand destination, int size)
        {
            const int vectorSize = 16;
            var offset = 0;
            while (size - offset >= vectorSize)
            {
                Emit(X86Instruction.Binary(
                    X86InstrKind.Movdqu,
                    Reg(BlockCopyScratch, vectorSize),
                    source.WithSize(vectorSize).WithDisplacement(source.Displacement + offset)));
                Emit(X86Instruction.Binary(
                    X86InstrKind.Movdqu,
                    destination.WithSize(vectorSize).WithDisplacement(destination.Displacement + offset),
                    Reg(BlockCopyScratch, vectorSize)));
                offset += vectorSize;
            }

            EmitScalarMemoryCopyTail(
                source.WithDisplacement(source.Displacement + offset),
                destination.WithDisplacement(destination.Displacement + offset),
                size - offset);
        }

        private void EmitScalarMemoryCopyTail(X86Operand source, X86Operand destination, int size)
        {
            if (size <= 0)
                return;

            var scratch = SelectMemoryScratch(source, destination);
            var offset = 0;
            while (offset < size)
            {
                var chunk = SelectScalarBlockChunk(size - offset);
                Emit(X86Instruction.Binary(
                    X86InstrKind.Mov,
                    Reg(scratch, chunk),
                    source.WithSize(chunk).WithDisplacement(source.Displacement + offset)));
                Emit(X86Instruction.Binary(
                    X86InstrKind.Mov,
                    destination.WithSize(chunk).WithDisplacement(destination.Displacement + offset),
                    Reg(scratch, chunk)));
                offset += chunk;
            }
        }

        private void ZeroMemory(X86Operand destination, int size)
        {
            if (size <= 0)
                return;

            const int inlineThreshold = 64;
            const int vectorSize = 16;
            const int loopStride = 64;
            if (size <= inlineThreshold)
            {
                EmitInlineZeroMemory(destination, size);
                return;
            }

            Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(Scratch0, _wordSize), destination.WithSize(_wordSize)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(Scratch1, _wordSize), Imm(size / loopStride)));
            Emit(X86Instruction.Binary(X86InstrKind.Pxor, Reg(BlockCopyScratch, vectorSize), Reg(BlockCopyScratch, vectorSize)));

            var loop = _owner.CreateLocalLabel(_functionLabel + "_memzero_loop");
            _owner.DefineLabel(loop);
            for (var offset = 0; offset < loopStride; offset += vectorSize)
            {
                Emit(X86Instruction.Binary(
                    X86InstrKind.Movdqu,
                    RegMem(Scratch0, vectorSize).WithDisplacement(offset),
                    Reg(BlockCopyScratch, vectorSize)));
            }
            Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(Scratch0, _wordSize), Imm(loopStride)));
            Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(Scratch1, _wordSize), Imm(1)));
            Emit(X86Instruction.ConditionalBranch(X86Condition.Ne, X86Operand.SymbolOperand(loop, 4, X86ObjectRelocationKind.Relative32)));

            EmitInlineZeroMemory(RegMem(Scratch0, 1), size % loopStride);
        }

        private void EmitInlineZeroMemory(X86Operand destination, int size)
        {
            const int vectorSize = 16;
            var offset = 0;
            if (size >= vectorSize)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Pxor, Reg(BlockCopyScratch, vectorSize), Reg(BlockCopyScratch, vectorSize)));
                while (size - offset >= vectorSize)
                {
                    Emit(X86Instruction.Binary(
                        X86InstrKind.Movdqu,
                        destination.WithSize(vectorSize).WithDisplacement(destination.Displacement + offset),
                        Reg(BlockCopyScratch, vectorSize)));
                    offset += vectorSize;
                }
            }

            EmitScalarZeroTail(destination.WithDisplacement(destination.Displacement + offset), size - offset);
        }

        private void EmitScalarZeroTail(X86Operand destination, int size)
        {
            if (size <= 0)
                return;

            var scratch = SelectMemoryScratch(destination, X86Operand.None);
            Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(scratch, 4), Reg(scratch, 4)));
            var offset = 0;
            while (offset < size)
            {
                var chunk = SelectScalarBlockChunk(size - offset);
                Emit(X86Instruction.Binary(
                    X86InstrKind.Mov,
                    destination.WithSize(chunk).WithDisplacement(destination.Displacement + offset),
                    Reg(scratch, chunk)));
                offset += chunk;
            }
        }

        private int SelectScalarBlockChunk(int remaining)
        {
            if (_wordSize == 8 && remaining >= 8)
                return 8;
            if (remaining >= 4)
                return 4;
            if (remaining >= 2)
                return 2;
            return 1;
        }

        private X86Register SelectMemoryScratch(X86Operand first, X86Operand second)
        {
            if (!OperandUsesRegister(first, Scratch1) && !OperandUsesRegister(second, Scratch1))
                return Scratch1;
            if (!OperandUsesRegister(first, Scratch0) && !OperandUsesRegister(second, Scratch0))
                return Scratch0;
            if (!OperandUsesRegister(first, BlockCopyCounter) && !OperandUsesRegister(second, BlockCopyCounter))
                return BlockCopyCounter;
            throw new NotSupportedException("No scratch register is available for memory copy emission.");
        }

        private static bool OperandUsesRegister(X86Operand operand, X86Register register)
            => operand.Kind == X86OperandKind.Memory &&
               (operand.BaseRegister == register || operand.IndexRegister == register);

        private X86Operand SymbolAddressOperand(string symbol)
            => X86Operand.SymbolOperand(symbol, _wordSize, _wordSize == 8 ? X86ObjectRelocationKind.Absolute64 : X86ObjectRelocationKind.Absolute32);

        private X86Operand Label(LirBlock? target)
            => X86Operand.SymbolOperand(target is not null && _blockLabels.TryGetValue(target, out var label) ? label : _epilogueLabel, 4, X86ObjectRelocationKind.Relative32);

        private void DefineBlockLabel(LirBlock block)
        {
            if (_blockLabels.TryGetValue(block, out var label))
                _owner.DefineLabel(label);
            if (_owner._labelAddressBlocks.TryGetValue(block, out List<string>? addressLabels))
            {
                foreach (string addressLabel in addressLabels)
                    _owner.DefineLabel(addressLabel);
            }
        }

        private void Emit(X86Instruction instruction)
        {
            if (_placeholdersIssued)
                instruction = BindScratchPlaceholders(instruction);
            if (_owner._scratchBorrowed && instruction.Opcode is X86InstrKind.Jmp or X86InstrKind.Jcc or X86InstrKind.Ret or X86InstrKind.Call)
                RestoreBorrowedScratch();
            if (instruction.Opcode is X86InstrKind.Call or X86InstrKind.Ret)
                EmitVzeroupperBefore(instruction.Opcode);
            _owner.Emit(instruction);
        }

        private void EmitVzeroupperBefore(X86InstrKind opcode)
        {
            if (_vectorWidth > 16 && !PassesWideVector(opcode))
                _owner.Emit(new X86Instruction(X86InstrKind.Vzeroupper));
        }

        private bool PassesWideVector(X86InstrKind opcode)
            => opcode == X86InstrKind.Ret
                ? IsWideRegisterVector(_function.Symbol!.FunctionType!.ReturnType, isReturn: true)
                : _currentInstruction is LirInstruction call && call.Kind == LirInstructionKind.Call &&
                  call.Operands.Skip(1).Any(operand => IsWideRegisterVector(operand.Type, isReturn: false));

        private bool IsWideRegisterVector(QualifiedType type, bool isReturn)
            => type.Type is VectorType vector && vector.FixedSize > 16 &&
               CAbi.ClassifyValue(_owner._target, type, isReturn, isVariadicUnnamedArgument: false).PassingKind == AbiPassingKind.Scalar;

        private int IncomingStackOffset(int abiStackOffset)
            => checked(_frameSize + _savedGeneralRegisters.Count * _wordSize + abiStackOffset + _wordSize);

        private int SizeOfStorage(QualifiedType type)
            => StorageSize(_owner._target, type);

        private int RegisterSize(QualifiedType type)
            => RegisterWidth(_owner._target, type);

        private int PointerScale(QualifiedType pointerType)
        {
            if (pointerType.Type is PointerType pointer)
                return Math.Max(1, _owner._target.SizeOf(pointer.PointeeType));
            if (pointerType.Type is ArrayType array)
                return Math.Max(1, _owner._target.SizeOf(array.ElementType));
            return 1;
        }

        private bool RequiresBlockCopyStorage(QualifiedType type)
            => NeedsBlockCopy(_owner._target, type);

        private static X86Operand Reg(X86Register register, int size)
            => X86Operand.RegisterOperand(X86Registers.IsVector(register)
                ? X86Registers.Vector(X86Registers.Index(register), Math.Max(16, size)) : register, Math.Max(1, size));

        private static X86Operand Mem(X86Register baseRegister, long displacement, int size)
            => X86Operand.Memory(baseRegister, displacement, Math.Max(1, size));

        private static X86Operand RegMem(X86Register baseRegister, int size)
            => X86Operand.Memory(baseRegister, 0, Math.Max(1, size));

        private X86Operand StackPointer()
            => Reg(X86Register.Rsp, _wordSize);

        // Windows commits stack a guard page at a time, so deep allocations touch each page on the way down
        private void EmitStackAllocate(LirInstruction instruction)
        {
            const int PageSize = 4096;
            LoadOperandInto(instruction.Operands[0], Scratch0, instruction, _wordSize);
            Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(Scratch0, _wordSize), Imm(15)));
            Emit(X86Instruction.Binary(X86InstrKind.And, Reg(Scratch0, _wordSize), Imm(-16)));
            if (_owner._machineTarget.Abi is X86AbiKind.WindowsX64)
            {
                var probe = _owner.CreateLocalLabel(_functionLabel + "_stack_probe");
                var last = _owner.CreateLocalLabel(_functionLabel + "_stack_last");
                _owner.DefineLabel(probe);
                Emit(X86Instruction.Binary(X86InstrKind.Cmp, Reg(Scratch0, _wordSize), Imm(PageSize)));
                Emit(X86Instruction.ConditionalBranch(X86Condition.Be, X86Operand.SymbolOperand(last, 4, X86ObjectRelocationKind.Relative32)));
                Emit(X86Instruction.Binary(X86InstrKind.Sub, StackPointer(), Imm(PageSize)));
                Emit(X86Instruction.Binary(X86InstrKind.Or, Mem(X86Register.Rsp, 0, _wordSize), Imm(0)));
                Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(Scratch0, _wordSize), Imm(PageSize)));
                Emit(X86Instruction.Branch(X86InstrKind.Jmp, X86Operand.SymbolOperand(probe, 4, X86ObjectRelocationKind.Relative32)));
                _owner.DefineLabel(last);
            }
            Emit(X86Instruction.Binary(X86InstrKind.Sub, StackPointer(), Reg(Scratch0, _wordSize)));

            var destination = GetWritableRegister(instruction.Result!, Scratch0);
            Emit(X86Instruction.Binary(X86InstrKind.Lea, Reg(destination, _wordSize), Mem(X86Register.Rsp, _allocation.Frame.OutgoingArgumentAreaSize, _wordSize)));
            StoreWritableRegisterIfSpilled(instruction.Result!, destination);
        }

        private X86Register Scratch0
            => ResolveScratch(ScratchRole.General0);

        private X86Register Scratch1
            => ResolveScratch(ScratchRole.General1);

        // Free only at block copies, where LSRA clobbers the x64 accumulator and kills the managed i386 scratches
        private X86Register BlockCopyCounter
            => _owner._machineTarget.Is64Bit ? ToX86Register(TargetRegisterInfo.X86AccumulatorRegister(_owner._target), _owner._machineTarget) : X86Register.Rcx;

        private X86Register AggregateReturnAddressScratch
            => _owner._machineTarget.Is64Bit ? Scratch0 : X86Register.Rcx;

        private X86Register BlockCopyScratch
            => ResolveScratch(ScratchRole.VectorCopy);

        private X86Register VarArgsRegister
            => _owner._machineTarget.Is64Bit ? X86Register.R11 : X86Register.Rax;

        private X86Register FpScratch0
            => ResolveScratch(ScratchRole.Vector0);

        private X86Register FpScratch1
            => ResolveScratch(ScratchRole.Vector1);

        private X86Register OtherFloatingScratch(X86Register busy)
            => busy != FpScratch0 ? FpScratch0 : FpScratch1;

        private enum ScratchRole
        {
            General0,
            General1,
            Vector0,
            Vector1,
            VectorCopy,
        }

        private X86Register ScratchHome(ScratchRole role)
        {
            var is64Bit = _owner._machineTarget.Is64Bit;
            return role switch
            {
                ScratchRole.General0 => is64Bit ? X86Register.R10 : X86Register.Rax,
                ScratchRole.General1 => is64Bit ? X86Register.R11 : X86Register.Rdx,
                ScratchRole.Vector0 => X86Register.Xmm0,
                ScratchRole.Vector1 => X86Register.Xmm1,
                _ => !is64Bit ? X86Register.Xmm7 : TargetRegisterInfo.IsWindowsX64(_owner._target) ? X86Register.Xmm4 : X86Register.Xmm15,
            };
        }

        // Homes are free where their class was killed; elsewhere a role is a placeholder bound at its first use
        private X86Register ResolveScratch(ScratchRole role)
        {
            var home = ScratchHome(role);
            if (_currentInstruction is null || !_managedScratch.Contains(home) && home != _spareGeneralScratch && home != _spareVectorScratch)
                return home;
            var vector = role >= ScratchRole.Vector0;
            if ((_allocation.GetScratchKills(_currentInstructionPosition) & (vector ? ScratchClass.Floating : ScratchClass.General)) != 0)
                return home;
            _placeholdersIssued = true;
            return ScratchPlaceholder(role);
        }

        // The encoding leaves 17 to 31 unused, so nothing else can carry these values
        private static X86Register ScratchPlaceholder(ScratchRole role)
            => (X86Register)(17 + (int)role);

        private static bool IsScratchPlaceholder(X86Register register, out int role)
        {
            role = (int)register - 17;
            return role is >= 0 and <= (int)ScratchRole.VectorCopy;
        }

        private X86Instruction BindScratchPlaceholders(X86Instruction instruction)
        {
            return new X86Instruction(
                instruction.Opcode,
                BindScratchPlaceholders(instruction.Operand0),
                BindScratchPlaceholders(instruction.Operand1),
                BindScratchPlaceholders(instruction.Operand2),
                instruction.Condition,
                instruction.RawBytes,
                BindScratchPlaceholders(instruction.Operand3),
                instruction.OpMask,
                instruction.Zeroing,
                instruction.Rounding);
        }

        private X86Operand BindScratchPlaceholders(X86Operand operand)
        {
            foreach (var register in new[] { operand.Register, operand.BaseRegister, operand.IndexRegister })
            {
                if (IsScratchPlaceholder(register, out var role))
                    operand = Rename(operand, register, BindScratch((ScratchRole)role));
            }
            return operand.Kind == X86OperandKind.Register ? Reg(operand.Register, operand.Size) : operand;
        }

        private X86Register BindScratch(ScratchRole role)
        {
            ref var bound = ref _scratchRoles[(int)role];
            if (bound == X86Register.Invalid)
                bound = FindFreeScratch(role);

            var register = bound;
            var borrow = _borrowedScratch.FindIndex(entry => entry.Register == register);
            if (borrow >= 0 && !_borrowedScratch[borrow].Saved)
            {
                var parking = _borrowedScratch[borrow].Parking;
                _owner.Emit(IsXmmRegister(register)
                    ? X86Instruction.Binary(parking.Size == 64 ? X86InstrKind.Movups : X86InstrKind.Movdqu, parking, Reg(register, parking.Size))
                    : X86Instruction.Binary(X86InstrKind.Mov, parking, Reg(register, _wordSize)));
                _borrowedScratch[borrow] = (register, parking, true);
                _owner._scratchBorrowed = true;
            }
            return bound;
        }

        private X86Register FindFreeScratch(ScratchRole role)
            => TryFindFreeScratch(role, out X86Register free) ? free : BorrowScratch(role >= ScratchRole.Vector0);

        private bool TryFindFreeScratch(ScratchRole role, out X86Register free)
        {
            var vector = role >= ScratchRole.Vector0;
            free = ScratchHome(role);
            if (IsUnboundAndFree(free))
                return true;
            free = vector ? _spareVectorScratch : _spareGeneralScratch;
            if (Array.IndexOf(_scratchRoles, free) < 0)
                return true;
            foreach (var register in vector ? ManagedVectorRegisters(_owner._target) : ManagedGeneralRegisters(_owner._target))
            {
                free = ToX86Register(register, _owner._machineTarget);
                if (IsUnboundAndFree(free))
                    return true;
            }
            return false;
        }

        private bool IsUnboundAndFree(X86Register register)
        {
            if (!_managedScratch.Contains(register) || Array.IndexOf(_scratchRoles, register) >= 0)
                return false;
            var machine = register >= X86Register.Xmm0 ? ToMachineRegister(register) : ToManagedGeneralRegister(register);
            return _allocation.IsScratchFree(machine, _currentInstructionPosition);
        }

        private MachineRegister ToManagedGeneralRegister(X86Register register)
        {
            foreach (var candidate in ManagedGeneralRegisters(_owner._target))
            {
                if (ToX86Register(candidate, _owner._machineTarget) == register)
                    return candidate;
            }
            return MachineRegister.Invalid;
        }

        private X86Register BorrowScratch(bool vector)
        {
            var frame = _allocation.Frame;
            var slot = _borrowedScratch.Count * _vectorWidth;
            if (slot + _vectorWidth > frame.ScratchBorrowSize)
                throw new InvalidOperationException(
                    $"'{_functionLabel}' runs out of scratch registers at LIR position {_currentInstructionPosition}.");

            var referenced = new List<X86Register>();
            CollectInstructionRegisters(_currentInstruction!, referenced);
            foreach (var candidate in BorrowCandidates(vector))
            {
                if (candidate == FrameBase || Array.IndexOf(_scratchRoles, candidate) >= 0 || referenced.Contains(candidate))
                    continue;
                _borrowedScratch.Add((candidate, Mem(FrameBase, frame.ScratchBorrowOffset + slot, vector ? _vectorWidth : _wordSize), false));
                return candidate;
            }

            throw new InvalidOperationException(
                $"'{_functionLabel}' has no register to borrow at LIR position {_currentInstructionPosition}.");
        }

        // rax, rcx and rdx have fixed parts in division, shifts and returns, and xmm0 and xmm1 in returns
        private IEnumerable<X86Register> BorrowCandidates(bool vector)
        {
            if (vector)
            {
                var last = _owner._machineTarget.Is64Bit ? 15 : 7;
                for (var index = 2; index <= last; index++)
                    yield return (X86Register)((int)X86Register.Xmm0 + index);
                yield break;
            }

            yield return X86Register.Rbx;
            yield return X86Register.Rsi;
            yield return X86Register.Rdi;
            if (!_owner._machineTarget.Is64Bit)
                yield break;
            yield return X86Register.R12;
            yield return X86Register.R13;
            yield return X86Register.R14;
            yield return X86Register.R15;
            yield return X86Register.R8;
            yield return X86Register.R9;
            yield return X86Register.R10;
        }

        private void RestoreBorrowedScratch()
        {
            for (var i = _borrowedScratch.Count - 1; i >= 0; i--)
            {
                var (register, parking, saved) = _borrowedScratch[i];
                if (!saved)
                    continue;
                _owner.Emit(IsXmmRegister(register)
                    ? X86Instruction.Binary(parking.Size == 64 ? X86InstrKind.Movups : X86InstrKind.Movdqu, Reg(register, parking.Size), parking)
                    : X86Instruction.Binary(X86InstrKind.Mov, Reg(register, _wordSize), parking));
                _borrowedScratch[i] = (register, parking, false);
            }
            _owner._scratchBorrowed = false;
        }

        private void CollectInstructionRegisters(LirInstruction instruction, List<X86Register> registers)
        {
            void Add(LirVirtualRegister? register)
            {
                if (register is not null && _allocation.TryGetPhysicalRegister(register, out var physical))
                    registers.Add(ToX86Register(physical, _owner._machineTarget));
            }
            void AddOperand(LirOperand operand)
            {
                Add(operand.Register);
                if (operand.Address is not null)
                    AddAddress(operand.Address);
                foreach (var part in operand.Parts)
                    AddOperand(part);
            }
            void AddAddress(LirAddress address)
            {
                if (address.BaseOperand is not null)
                    AddOperand(address.BaseOperand);
                if (address.Index is not null)
                    AddOperand(address.Index);
                if (address.BaseAddress is not null)
                    AddAddress(address.BaseAddress);
            }

            Add(instruction.Result);
            foreach (var operand in instruction.Operands)
            {
                AddOperand(operand);
                if (operand.Register is not null && _foldableLoads.TryGetValue(operand.Register, out var load))
                    AddAddress(load.Address!);
            }
            if (instruction.Address is not null)
                AddAddress(instruction.Address);
            foreach (var copy in instruction.ParallelCopies)
            {
                Add(copy.Destination);
                AddOperand(copy.Source);
            }
        }

        private static X86Operand Imm(long value)
            => X86Operand.ImmediateOperand(value);

        private static int AlignUp(int value, int alignment)
        {
            if (alignment <= 1)
                return value;
            var remainder = value % alignment;
            return remainder == 0 ? value : checked(value + alignment - remainder);
        }

        private static int PositiveModulo(int value, int modulus)
        {
            if (modulus <= 1)
                return 0;
            var remainder = value % modulus;
            return remainder < 0 ? remainder + modulus : remainder;
        }

        private static int ImmediateToInt32(LirOperand operand)
        {
            var value = ImmediateToInt64(operand);
            if (value < int.MinValue || value > int.MaxValue)
                throw new OverflowException("Immediate does not fit Int32.");
            return (int)value;
        }

        private static long ImmediateToInt64(LirOperand operand)
        {
            if (operand.Kind != LirOperandKind.Immediate)
                throw new InvalidOperationException("Expected immediate operand.");
            return ConvertIntegerConstant(operand.Immediate);
        }

        private static bool FitsSignedInt32(long value)
            => value >= int.MinValue && value <= int.MaxValue;

        // An 8-byte store takes a register or an immediate sign-extended from 32 bits
        private static bool CanStoreQwordDirectly(X86Operand operand)
            => operand.Kind is not (X86OperandKind.Immediate or X86OperandKind.Symbol) ||
               operand.Kind == X86OperandKind.Immediate && FitsSignedInt32(operand.Immediate);

        private NotSupportedException Unsupported(LirInstruction instruction, string message)
            => new NotSupportedException($"{message} Function '{_function.Symbol?.Name ?? _functionLabel}', LIR instruction #{instruction.Ordinal}.");
    }

    internal static X86Register ToX86Register(MachineRegister register, X86Target target)
    {
        if (register >= MachineRegister.V0 && register <= MachineRegister.V31)
        {
            var index = (int)register - (int)MachineRegister.V0;
            return (X86Register)((int)X86Register.Xmm0 + index);
        }

        if (target.Is32Bit)
        {
            return register switch
            {
                MachineRegister.X0 => X86Register.Rax,
                MachineRegister.X1 => X86Register.Rcx,
                MachineRegister.X2 => X86Register.Rdx,
                MachineRegister.X3 => X86Register.Rbx,
                MachineRegister.X4 => X86Register.Rsi,
                MachineRegister.X5 => X86Register.Rdi,
                _ => throw new NotSupportedException($"Unsupported i386 machine register: {register}."),
            };
        }

        if (target.Abi == X86AbiKind.WindowsX64)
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
                MachineRegister.X10 => X86Register.Rbp,
                MachineRegister.X11 => X86Register.R12,
                MachineRegister.X12 => X86Register.R13,
                MachineRegister.X13 => X86Register.R14,
                MachineRegister.X14 => X86Register.R15,
                _ => throw new NotSupportedException($"Unsupported Windows x64 machine register: {register}."),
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
            MachineRegister.X10 => X86Register.Rbp,
            MachineRegister.X11 => X86Register.R12,
            MachineRegister.X12 => X86Register.R13,
            MachineRegister.X13 => X86Register.R14,
            MachineRegister.X14 => X86Register.R15,
            _ => throw new NotSupportedException($"Unsupported SysV x64 machine register: {register}."),
        };
    }

    private sealed class TextSectionBuilder
    {
        private readonly X86Target _target;
        private readonly X86InstructionBuilder _builder;
        private readonly List<X86ObjectRelocation> _relocations = new List<X86ObjectRelocation>();
        private readonly HashSet<string> _referenced = new HashSet<string>(StringComparer.Ordinal);

        public string Name { get; }
        public int ByteLength => _builder.Position;

        public TextSectionBuilder(X86Target target, string name)
        {
            _target = target ?? throw new ArgumentNullException(nameof(target));
            _builder = new X86InstructionBuilder(target);
            Name = name;
        }

        public bool HasLabel(string label)
            => _builder.HasLabel(label);

        public void DefineLabel(string label)
            => _builder.DefineLabel(label);

        public void Emit(X86Instruction instruction)
        {
            Reference(instruction.Operand0);
            Reference(instruction.Operand1);
            Reference(instruction.Operand2);
            _builder.Emit(instruction);
            EndsWithCall = instruction.Opcode == X86InstrKind.Call;
        }

        public void Reference(string symbol)
            => _referenced.Add(symbol);

        private void Reference(X86Operand operand)
        {
            if (operand.HasSymbol)
                _referenced.Add(operand.Symbol!);
        }

        public bool EndsWithCall { get; private set; }

        public void EmitAssembly(string text, string labelPrefix)
        {
            var program = X86Assembler.Assemble(text ?? string.Empty, _target);
            var renamedLabels = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var label in program.Text.Labels.Keys)
                renamedLabels[label] = labelPrefix + "_" + SanitizeSymbolName(label);

            var labelsByOffset = new Dictionary<int, List<string>>();
            foreach (var pair in program.Text.Labels)
            {
                if (!labelsByOffset.TryGetValue(pair.Value, out var labels))
                {
                    labels = new List<string>();
                    labelsByOffset.Add(pair.Value, labels);
                }

                labels.Add(renamedLabels[pair.Key]);
            }

            var offset = 0;
            foreach (var instruction in program.Text.Instructions)
            {
                DefineInlineLabels(labelsByOffset, offset);
                var rewritten = RewriteInlineLabelReferences(instruction, renamedLabels);
                Emit(rewritten);
                offset = checked(offset + X86CodeEncoder.GetEncodedLength(instruction, _target));
            }

            DefineInlineLabels(labelsByOffset, offset);
        }

        private void DefineInlineLabels(Dictionary<int, List<string>> labelsByOffset, int offset)
        {
            if (!labelsByOffset.TryGetValue(offset, out var labels))
                return;

            foreach (var label in labels)
                _builder.DefineLabel(label);
        }

        private static X86Instruction RewriteInlineLabelReferences(
            X86Instruction instruction,
            IReadOnlyDictionary<string, string> renamedLabels)
        {
            return instruction
                .WithOperand0(RewriteInlineLabelReference(instruction.Operand0, renamedLabels))
                .WithOperand1(RewriteInlineLabelReference(instruction.Operand1, renamedLabels))
                .WithOperand2(RewriteInlineLabelReference(instruction.Operand2, renamedLabels));
        }

        private static X86Operand RewriteInlineLabelReference(
            X86Operand operand,
            IReadOnlyDictionary<string, string> renamedLabels)
        {
            return operand.Symbol is not null && renamedLabels.TryGetValue(operand.Symbol, out var replacement)
                ? operand.WithSymbol(replacement, operand.RelocationKind, operand.Addend)
                : operand;
        }

        public void AddRelocation(int offset, string symbol, long addend, X86ObjectRelocationKind kind)
        {
            _relocations.Add(new X86ObjectRelocation(Name, offset, symbol, addend, kind));
            _referenced.Add(symbol);
        }

        public X86TextSection ToSection()
        {
            var section = _builder.ToTextSection();
            var labels = section.Labels.RemoveRange(section.Labels.Keys.Where(IsUnreferenced));
            return new X86TextSection(section.Instructions, labels, _relocations.ToImmutableArray());
        }

        private bool IsUnreferenced(string label)
            => label.StartsWith(".L", StringComparison.Ordinal) && !_referenced.Contains(label);
    }

    private sealed class DataSectionBuilder
    {
        private readonly List<byte> _data = new List<byte>();
        private readonly List<X86ObjectRelocation> _relocations = new List<X86ObjectRelocation>();

        public string Name { get; }
        public X86ObjectSectionKind Kind { get; }
        public int ByteLength => _data.Count;
        public int Alignment { get; private set; } = 1;

        public DataSectionBuilder(string name, X86ObjectSectionKind kind)
        {
            Name = name;
            Kind = kind;
        }

        public int Align(int alignment)
        {
            alignment = Math.Max(1, alignment);
            Alignment = Math.Max(Alignment, alignment);
            var aligned = AlignUp(ByteLength, alignment);
            EmitZero(aligned - ByteLength);
            return ByteLength;
        }

        public void DefineSymbol(string name, int offset, int size, X86ObjectSymbolBinding binding, List<X86ObjectSymbol> symbols)
            => symbols.Add(new X86ObjectSymbol(name, Name, offset, size, binding, X86ObjectSymbolKind.Object));

        public void AddRelocation(int offset, string symbol, long addend, X86ObjectRelocationKind kind)
            => _relocations.Add(new X86ObjectRelocation(Name, offset, symbol, addend, kind));

        public void EmitByte(byte value)
            => _data.Add(value);

        public void EmitBytes(byte[] bytes, int count)
        {
            for (var i = 0; i < count && i < bytes.Length; i++)
                _data.Add(bytes[i]);
        }

        public void EmitZero(int count)
        {
            for (var i = 0; i < count; i++)
                _data.Add(0);
        }

        public void EmitInteger(long value, int size)
        {
            var bytes = BitConverter.GetBytes(value);
            for (var i = 0; i < size; i++)
                _data.Add(i < bytes.Length ? bytes[i] : (byte)0);
        }

        public X86DataSection ToSection()
            => new X86DataSection(Name, Kind, Alignment, _data.ToImmutableArray(), 0, _relocations.ToImmutableArray());
    }

    private sealed class BssSectionBuilder
    {
        public string Name { get; }
        public int ByteLength { get; private set; }
        public int Alignment { get; private set; } = 1;

        public BssSectionBuilder(string name)
        {
            Name = name;
        }

        public int Allocate(int size, int alignment)
        {
            alignment = Math.Max(1, alignment);
            Alignment = Math.Max(Alignment, alignment);
            ByteLength = AlignUp(ByteLength, alignment);
            var offset = ByteLength;
            ByteLength = checked(ByteLength + Math.Max(0, size));
            return offset;
        }

        public void DefineSymbol(
            string name,
            int offset,
            int size,
            X86ObjectSymbolBinding binding,
            List<X86ObjectSymbol> symbols,
            bool isTentative = false)
            => symbols.Add(new X86ObjectSymbol(name, Name, offset, size, binding, X86ObjectSymbolKind.Object, isTentative));

        public X86DataSection ToSection()
            => new X86DataSection(Name, X86ObjectSectionKind.Bss, Alignment, ImmutableArray<byte>.Empty, ByteLength, ImmutableArray<X86ObjectRelocation>.Empty);
    }

    private static int AlignUp(int value, int alignment)
    {
        if (alignment <= 1)
            return value;
        var remainder = value % alignment;
        return remainder == 0 ? value : checked(value + alignment - remainder);
    }
}
